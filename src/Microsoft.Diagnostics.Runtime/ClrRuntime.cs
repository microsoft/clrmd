// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.Diagnostics.Runtime.AbstractDac;
using Microsoft.Diagnostics.Runtime.DacImplementation;
using Microsoft.Diagnostics.Runtime.Implementation;
using Microsoft.Diagnostics.Runtime.Interfaces;
using Microsoft.Diagnostics.Runtime.StressLogs;

namespace Microsoft.Diagnostics.Runtime
{
    /// <summary>
    /// Represents a single runtime in a target process or crash dump.  This serves as the primary
    /// entry point for getting diagnostic information.
    /// </summary>
    public sealed class ClrRuntime : IClrRuntime
    {
        private readonly IServiceProvider _services;
        private volatile ClrHeap? _heap;
        private ImmutableArray<ClrThread> _threads;
        // ImmutableArray<T> is a struct and cannot be marked volatile, so the lock-free
        // double-checked reads of _threads/_handles below use these volatile flags as the
        // acquire/release barrier that publishes the array contents safely.
        private volatile bool _threadsPublished;
        private volatile DomainAndModules? _domainAndModules;
        private ImmutableArray<ClrHandle> _handles;
        private volatile bool _handlesPublished;

        private IAbstractRuntime? _runtime;
        private IAbstractComHelpers? _comHelpers;
        private IAbstractMethodLocator? _methodLocator;
        private IAbstractDacController? _controller;

        private StressLog? _stressLog;
        private string? _stressLogFailureReason;
        private bool _stressLogProbed;
        private readonly object _stressLogGate = new();
        private readonly object _runtimeCacheLock = new();

        internal ClrRuntime(ClrInfo clrInfo, IServiceProvider services)
        {
            ClrInfo = clrInfo;
            DataTarget = clrInfo.DataTarget;
            _services = services;
        }

        /// <summary>
        /// Flushes the DAC cache.  This function MUST be called any time you expect to call the same function
        /// but expect different results.  For example, after walking the heap, you need to call Flush before
        /// attempting to walk the heap again.  After calling this function, you must discard ALL ClrMD objects
        /// you have cached other than DataTarget and ClrRuntime and re-request the objects and data you need.
        /// (e.g. if you want to use the ClrHeap object after calling flush, you must call ClrRuntime.GetHeap
        /// again after Flush to get a new instance.)
        /// </summary>
        public void FlushCachedData()
        {
            _controller ??= GetService<IAbstractDacController>();
            if (_controller is null || !_controller.CanFlush)
                 throw new NotSupportedException($"This version of CLR debugging does not support flushing the runtime.");

            _controller.Flush();

            // Reset the managed caches under the same lock their builders publish under, so a
            // builder that is mid-population cannot republish pre-flush data after the reset.
            lock (_runtimeCacheLock)
            {
                _domainAndModules = null;
                // Clear the published flag (volatile) before resetting the array so a racing
                // reader either sees the old published array or falls into the lock to rebuild.
                _threadsPublished = false;
                _threads = default;
                _handlesPublished = false;
                _handles = default;
                _heap = null;
            }

            lock (_stressLogGate)
            {
                _stressLog?.Dispose();
                _stressLog = null;
                _stressLogFailureReason = null;
                _stressLogProbed = false;
            }
        }

        /// <summary>
        /// Returns whether this version of CLR diagnostics supports flushing data.
        /// </summary>
        public bool CanFlushData => GetService<IAbstractDacController>() is not null;

        /// <summary>
        /// Gets the CLR TLS slot index for this runtime, or null if it is unavailable.
        /// </summary>
        public uint? TlsSlotIndex => GetDacRuntime().TlsSlotIndex;

        internal T? GetService<T>() where T: class => (T?)_services.GetService(typeof(T));
        internal T GetServiceOrThrow<T>() where T : class => (T?)_services.GetService(typeof(T)) ?? throw new NotSupportedException($"This version of ClrMD does not support {typeof(T).FullName}");

        private IAbstractRuntime GetDacRuntime() => _runtime ??= (IAbstractRuntime?)_services.GetService(typeof(IAbstractRuntime)) ?? throw new NotSupportedException($"Could not construct an {nameof(IAbstractRuntime)} for this runtime.");

        /// <summary>
        /// Returns the target-space address of this runtime's stress log,
        /// or 0 if stress logging is not enabled or the DAC does not support
        /// the lookup.
        /// </summary>
        internal ulong GetStressLogAddress()
        {
            // The stress-log address only flows through the SOS DAC, not the
            // abstract runtime contract. Reach into the DAC implementation
            // directly when present; return 0 otherwise so callers get a
            // consistent "stress log unavailable" signal.
            object? svc = _services.GetService(typeof(IAbstractRuntime));
            if (svc is DacImplementation.DacRuntime dacRuntime)
                return dacRuntime.GetStressLogAddress();
            return 0;
        }

        /// <summary>
        /// The runtime's stress log, or <see langword="null"/> if stress
        /// logging is disabled, the DAC does not provide a stress log
        /// address, or the log fails validation. Use
        /// <see cref="TryGetStressLog"/> if you need a description of the
        /// failure. The returned instance is owned by this runtime and is
        /// disposed when <see cref="FlushCachedData"/> is called; callers
        /// should not dispose it themselves.
        /// </summary>
        public StressLog? StressLog
        {
            get
            {
                EnsureStressLogProbed();
                return _stressLog;
            }
        }

        /// <summary>
        /// Try to get the runtime's stress log. On success, <paramref name="stressLog"/>
        /// is populated; on failure, <paramref name="failureReason"/> contains
        /// a human-readable explanation. The returned instance is owned by
        /// this runtime and is disposed when <see cref="FlushCachedData"/> is
        /// called; callers should not dispose it themselves.
        /// </summary>
        public bool TryGetStressLog([NotNullWhen(true)] out StressLog? stressLog,
                                    [NotNullWhen(false)] out string? failureReason)
        {
            EnsureStressLogProbed();
            stressLog = _stressLog;
            failureReason = stressLog is null
                ? (_stressLogFailureReason ?? "Stress log is unavailable.")
                : null;
            return stressLog is not null;
        }

        private void EnsureStressLogProbed()
        {
            if (_stressLogProbed) return;
            lock (_stressLogGate)
            {
                if (_stressLogProbed) return;

                // Prefer the structured DAC stress-log contract and fall back to the
                // raw memory parser at the DAC-reported address when it is unavailable.
                IAbstractStressLog? dac = GetService<IAbstractStressLog>();
                if (dac is not null)
                {
                    ContractStressLog.TryOpen(DataTarget, dac, out _stressLog, out _stressLogFailureReason);
                }
                else
                {
                    ulong address = GetStressLogAddress();
                    if (address != 0)
                        StressLog.TryOpen(DataTarget, address, out _stressLog, out _stressLogFailureReason);
                    else
                        _stressLogFailureReason = "Stress logging is not enabled for this runtime, or the DAC does not expose the stress log.";
                }

                _stressLogProbed = true;
            }
        }

        private IAbstractComHelpers? TryGetComHelpers() => _comHelpers ??= GetServiceOrThrow<IAbstractComHelpers>();

        private IAbstractMethodLocator? TryGetMethodLocator() => _methodLocator ??= GetService<IAbstractMethodLocator>();

        /// <summary>
        /// Gets the <see cref="ClrInfo"/> of the current runtime.
        /// </summary>
        public ClrInfo ClrInfo { get; }

        /// <summary>
        /// Gets the <see cref="DataTarget"/> associated with this runtime.
        /// </summary>
        public DataTarget DataTarget { get; }

        /// <summary>
        /// Returns whether you are allowed to call into the transitive closure of ClrMD objects created from
        /// this runtime on multiple threads.
        /// </summary>
        public bool IsThreadSafe => DataTarget.DataReader.IsThreadSafe;

        /// <summary>
        /// Gets the list of appdomains in the process.
        /// </summary>
        public ImmutableArray<ClrAppDomain> AppDomains => GetAppDomainData().AppDomains;

        /// <summary>
        /// Gets the System AppDomain for Desktop CLR (<see langword="null"/> on .NET Core).
        /// </summary>
        public ClrAppDomain? SystemDomain => GetAppDomainData().SystemDomain;

        /// <summary>
        /// Gets the Shared AppDomain for Desktop CLR (<see langword="null"/> on .NET Core).
        /// </summary>
        public ClrAppDomain? SharedDomain => GetAppDomainData().SharedDomain;

        public ClrModule BaseClassLibrary => GetAppDomainData().BaseClassLibrary!;

        /// <summary>
        /// Gets information about CLR's ThreadPool.  May return null if we could not obtain
        /// ThreadPool data from the target process or dump.
        /// </summary>
        public ClrThreadPool? ThreadPool
        {
            get
            {
                ClrThreadPool result = new(this, GetService<IAbstractLegacyThreadPool>());
                return result.Initialized ? result : null;
            }
        }

        /// <summary>
        /// Gets all managed threads in the process.  Only threads which have previously run managed
        /// code will be enumerated.
        /// </summary>
        public ImmutableArray<ClrThread> Threads
        {
            get
            {
                if (_threadsPublished)
                    return _threads;

                // Serialize cache population: concurrent DAC EnumerateThreads calls can
                // truncate each other and the CAS winner's partial result would become
                // the permanent cached value.
                lock (_runtimeCacheLock)
                {
                    if (_threadsPublished)
                        return _threads;

                    IAbstractThreadHelpers? threadHelpers = GetService<IAbstractThreadHelpers>();
                    ImmutableArray<ClrThread>.Builder builder = ImmutableArray.CreateBuilder<ClrThread>();

                    int max = DataTarget.Options.Limits.MaxThreads;
                    foreach (ClrThreadInfo data in GetDacRuntime().EnumerateThreads(max))
                    {
                        if (builder.Count >= max)
                            break;

                        builder.Add(new ClrThread(DataTarget.DataReader, this, threadHelpers, data));
                    }

                    _threads = builder.MoveOrCopyToImmutable();
                    _threadsPublished = true;
                    return _threads;
                }
            }
        }

        /// <summary>
        /// Returns a ClrAppDomain by its address.
        /// </summary>
        /// <param name="appDomain">The address of an AppDomain.  This is the pointer to CLR's internal runtime
        /// structure.</param>
        /// <returns>The ClrAppDomain corresponding to this address, or null if none were found.</returns>
        public ClrAppDomain? GetAppDomainByAddress(ulong appDomain) => GetAppDomainData().GetDomainByAddress(appDomain);

        /// <summary>
        /// Returns a ClrMethod by its internal runtime handle (on desktop CLR this is a MethodDesc).
        /// </summary>
        /// <param name="methodHandle">The method handle (MethodDesc) to look up.</param>
        /// <returns>The ClrMethod for the given method handle, or <see langword="null"/> if no method was found.</returns>
        public ClrMethod? GetMethodByHandle(ulong methodHandle)
        {
            if (methodHandle == 0)
                return null;

            IAbstractMethodLocator? locator = TryGetMethodLocator();
            if (locator is null)
                return null;

            if (!locator.GetMethodInfo(methodHandle, out MethodInfo mi))
                return null;

            ulong mt = locator.GetMethodHandleContainingType(methodHandle);
            if (mt == 0)
                return null;

            ClrType? type = Heap.GetTypeByMethodTable(mt);
            if (type is null)
                return null;

            return type.GetOrCreateMethod(mi);
        }

        /// <summary>
        /// Gets the <see cref="ClrType"/> corresponding to the given MethodTable.
        /// </summary>
        /// <param name="methodTable">The ClrType.MethodTable for the requested type.</param>
        /// <returns>A ClrType object, or <see langword="null"/> if no such type exists.</returns>
        public ClrType? GetTypeByMethodTable(ulong methodTable) => Heap.GetTypeByMethodTable(methodTable);

        /// <summary>
        /// Enumerates a list of GC handles currently in the process.  Note that this list may be incomplete
        /// depending on the state of the process when we attempt to walk the handle table.
        /// </summary>
        /// <returns>An enumeration of GC handles in the process.</returns>
        public IEnumerable<ClrHandle> EnumerateHandles()
        {
            if (_handlesPublished)
                return _handles;

            // Serialize cache population: SOSDac.EnumerateHandles is a stateful DAC
            // enumerator and concurrent calls on the same SOSDac can return truncated
            // (or wildly wrong) results, manifesting as off-by-one or order-of-magnitude
            // root-count mismatches during parallel EnumerateRoots() calls.
            lock (_runtimeCacheLock)
            {
                if (_handlesPublished)
                    return _handles;

                ImmutableArray<ClrHandle>.Builder builder = ImmutableArray.CreateBuilder<ClrHandle>();
                foreach (ClrHandleInfo info in GetDacRuntime().EnumerateHandles())
                    builder.Add(new ClrHandle(this, info));

                _handles = builder.MoveOrCopyToImmutable();
                _handlesPublished = true;
                return _handles;
            }
        }

        /// <summary>
        /// Gets the GC heap of the process.
        /// </summary>
        public ClrHeap Heap
        {
            get
            {
                ClrHeap? heap = _heap;
                if (heap is not null)
                    return heap;

                // Serialize cache population so we never construct two ClrHeap
                // instances for the same runtime (each carries its own internal
                // caches; readers obtaining different heaps would observe
                // divergent state).
                lock (_runtimeCacheLock)
                {
                    heap = _heap;
                    if (heap is null)
                    {
                        IAbstractHeap? heapHelpers = GetService<IAbstractHeap>();
                        IAbstractTypeHelpers? typeHelpers = GetService<IAbstractTypeHelpers>();

                        // These are defined as non-nullable but just in case, double check we have a non-null instance.
                        if (heapHelpers is null || typeHelpers is null)
                            throw new InvalidDataException("Unable to create a ClrHeap for this runtime. This may indicate that the CLR wasn't fully initialized at the time the dump was taken, or the dump is corrupt or truncated.");

                        heap = new(this, DataTarget.DataReader, heapHelpers, typeHelpers);
                        _heap = heap;
                    }

                    return heap;
                }
            }
        }

        IClrThreadPool? IClrRuntime.ThreadPool => ThreadPool;

        IClrHeap IClrRuntime.Heap => Heap;

        ImmutableArray<IClrAppDomain> IClrRuntime.AppDomains => AppDomains.CastArray<IClrAppDomain>();

        IClrAppDomain? IClrRuntime.SharedDomain => SharedDomain;

        IClrAppDomain? IClrRuntime.SystemDomain => SystemDomain;

        ImmutableArray<IClrThread> IClrRuntime.Threads => Threads.CastArray<IClrThread>();

        IClrInfo IClrRuntime.ClrInfo => ClrInfo;

        IDataTarget IClrRuntime.DataTarget => DataTarget;

        IClrModule IClrRuntime.BaseClassLibrary => BaseClassLibrary;

        /// <summary>
        /// Attempts to get a ClrMethod for the given instruction pointer.  This will return NULL if the
        /// given instruction pointer is not within any managed method.
        /// </summary>
        public ClrMethod? GetMethodByInstructionPointer(ulong ip)
        {
            IAbstractMethodLocator? locator = TryGetMethodLocator();
            if (locator is null)
                return null;

            ulong md = locator.GetMethodHandleByInstructionPointer(ip);
            return GetMethodByHandle(md);
        }

        /// <summary>
        /// Enumerate all managed modules in the runtime.
        /// </summary>
        public IEnumerable<ClrModule> EnumerateModules() => GetAppDomainData().Modules;

        internal IEnumerable<ClrModule> EnumerateModulesInLookupOrder() =>
            GetAppDomainData().InLookupOrder(DataTarget.CacheOptions.CacheTypes &&
                                            DataTarget.DataReader is IDumpFileMemorySource or LockFreeMmfDataReader);

        /// <summary>
        /// Enumerates all native heaps that CLR has allocated.  This method is used to give insights into
        /// what native memory ranges are owned by CLR.  For example, this is the information enumerated
        /// by SOS's !eeheap and "!ext maddress".
        /// </summary>
        /// <returns>An enumeration of heaps.</returns>
        public IEnumerable<ClrNativeHeapInfo> EnumerateClrNativeHeaps()
        {
            // Enumerate the JIT code heaps.
            foreach (ClrJitManager jitMgr in EnumerateJitManagers())
                foreach (ClrNativeHeapInfo heap in jitMgr.EnumerateNativeHeaps())
                    yield return heap;

            HashSet<ulong> visited = new();

            // Ensure we are working on a consistent set of domains/modules
            DomainAndModules domainData = GetAppDomainData();

            // Walk domains
            if (domainData.SystemDomain is not null)
            {
                visited.Add(domainData.SystemDomain.LoaderAllocator);
                foreach (ClrNativeHeapInfo heap in domainData.SystemDomain.EnumerateLoaderAllocatorHeaps())
                    yield return heap;
            }

            if (domainData.SharedDomain is not null)
            {
                visited.Add(domainData.SharedDomain.LoaderAllocator);
                foreach (ClrNativeHeapInfo heap in domainData.SharedDomain.EnumerateLoaderAllocatorHeaps())
                    yield return heap;
            }

            foreach (ClrAppDomain domain in domainData.AppDomains)
            {
                if (domain.LoaderAllocator == 0 || visited.Add(domain.LoaderAllocator))
                    foreach (ClrNativeHeapInfo heap in domain.EnumerateLoaderAllocatorHeaps())
                        yield return heap;
            }

            // Walk modules.  We do this after domains to ensure we don't enumerate
            // previously enumerated LoaderAllocators.
            foreach (ClrModule module in domainData.Modules)
            {
                // We don't want to skip modules with no address, as we might have
                // multiple of those with unique heaps.
                if (module.Address == 0 || visited.Add(module.Address))
                {
                    if (module.ThunkHeap != 0 && visited.Add(module.ThunkHeap))
                        foreach (ClrNativeHeapInfo heap in module.EnumerateThunkHeap())
                            yield return heap;

                    // LoaderAllocator may be shared with its parent domain.  We only have a
                    // unique LoaderAllocator in the case of collectable assemblies.
                    if (module.LoaderAllocator != 0 && visited.Add(module.LoaderAllocator))
                        foreach (ClrNativeHeapInfo heap in module.EnumerateLoaderAllocatorHeaps())
                            yield return heap;
                }
            }

            IAbstractClrNativeHeaps? nativeHeaps = GetService<IAbstractClrNativeHeaps>();
            if (nativeHeaps is not null)
            {
                foreach (ClrNativeHeapInfo gcFreeRegion in nativeHeaps.EnumerateGCFreeRegions())
                {
                    yield return gcFreeRegion;
                }

                foreach (ClrNativeHeapInfo handleHeap in nativeHeaps.EnumerateHandleTableRegions())
                {
                    yield return handleHeap;
                }

                foreach (ClrNativeHeapInfo bkRegions in nativeHeaps.EnumerateGCBookkeepingRegions())
                {
                    yield return bkRegions;
                }
            }
        }

        public IEnumerable<ClrSyncBlockCleanupData> EnumerateSyncBlockCleanupData()
        {
            IAbstractClrNativeHeaps? nativeHeaps = GetService<IAbstractClrNativeHeaps>();
            if (nativeHeaps is not null)
                return nativeHeaps.EnumerateSyncBlockCleanupData();

            return Enumerable.Empty<ClrSyncBlockCleanupData>();
        }

        public IEnumerable<ClrRcwCleanupData> EnumerateRcwCleanupData()
        {
            IAbstractComHelpers? helpers = TryGetComHelpers();
            if (helpers is not null)
                return helpers.EnumerateRcwCleanupData();

            return Enumerable.Empty<ClrRcwCleanupData>();
        }

        internal RuntimeCallableWrapper? CreateRCWForObject(ulong obj)
        {
            IAbstractComHelpers? helpers = TryGetComHelpers();
            if (helpers is not null && helpers.GetRcwInfo(obj, out RcwInfo info))
                return new(this, info);

            return null;
        }

        internal ComCallableWrapper? CreateCCWForObject(ulong obj)
        {
            IAbstractComHelpers? helpers = TryGetComHelpers();
            if (helpers is not null && helpers.GetCcwInfo(obj, out CcwInfo info))
                return new(this, info);

            return null;
        }

        /// <summary>
        /// Enumerates native heaps that the JIT has allocated.
        /// </summary>
        /// <returns>An enumeration of heaps.</returns>
        public IEnumerable<ClrJitManager> EnumerateJitManagers()
        {
            return GetDacRuntime().EnumerateClrJitManagers().Select(info => new ClrJitManager(this, info, GetService<IAbstractClrNativeHeaps>()));
        }

        /// <summary>
        /// Gets the name of a JIT helper function.
        /// </summary>
        /// <param name="address">Address of a possible JIT helper function.</param>
        /// <returns>The name of the JIT helper function or <see langword="null"/> if <paramref name="address"/> isn't a JIT helper function.</returns>
        public string? GetJitHelperFunctionName(ulong address) => GetDacRuntime().GetJitHelperFunctionName(address);

        /// <summary>
        /// Cleans up all resources and releases them.  You may not use this ClrRuntime or any object it transitively
        /// created after calling this method.
        /// </summary>
        public void Dispose()
        {
            FlushCachedData();
            if (_services is IDisposable disposable)
                disposable.Dispose();
        }

        private DomainAndModules GetAppDomainData()
        {
            DomainAndModules? data = _domainAndModules;
            if (data is not null)
                return data;

            // Serialize cache population: InitAppDomainData performs heavy DAC
            // enumeration of AppDomains and Modules. Concurrent callers would
            // race on the underlying DAC (truncating results) AND the previous
            // unguarded `_domainAndModules = data` write left the "winner" as
            // whichever thread happened to assign last.
            lock (_runtimeCacheLock)
            {
                data = _domainAndModules;
                if (data is null)
                {
                    data = InitAppDomainData();
                    _domainAndModules = data;
                }
                return data;
            }
        }

        private DomainAndModules InitAppDomainData()
        {
            DataTargetLimits limits = DataTarget.Options.Limits;
            Dictionary<ulong, ClrModule> modules = new();
            string bclName = ClrInfo.Flavor == ClrFlavor.Core ? "SYSTEM.PRIVATE.CORELIB" : "MSCORLIB";

            ClrAppDomain? system = null, shared = null;
            ClrModule? bcl = null;

            int domainCount = 0;
            ImmutableArray<ClrAppDomain>.Builder builder = ImmutableArray.CreateBuilder<ClrAppDomain>();
            foreach (AppDomainInfo domainInfo in GetDacRuntime().EnumerateAppDomains(limits.MaxAppDomains))
            {
                if (domainCount++ >= limits.MaxAppDomains)
                    break;

                ClrAppDomain domain = new(this, domainInfo, GetService<IAbstractClrNativeHeaps>());

                switch (domainInfo.Kind)
                {
                    case AppDomainKind.Normal:
                        builder.Add(domain);
                        break;

                    case AppDomainKind.System:
                        system = domain;
                        break;

                    case AppDomainKind.Shared:
                        shared = domain;
                        break;

                    default:
                        throw new InvalidDataException($"Unknown domain kind: {domainInfo.Kind}");
                }

                IAbstractModuleHelpers moduleHelpers = GetServiceOrThrow<IAbstractModuleHelpers>();
                IAbstractClrNativeHeaps? nativeHeaps = GetService<IAbstractClrNativeHeaps>();
                ImmutableArray<ClrModule>.Builder moduleBuilder = ImmutableArray.CreateBuilder<ClrModule>();
                foreach (ulong moduleAddress in GetDacRuntime().GetModuleList(domain.Address, limits.MaxModules - modules.Count))
                {
                    if (modules.Count >= limits.MaxModules)
                        break;

                    if (!modules.TryGetValue(moduleAddress, out ClrModule? module))
                    {
                        module = new(domain, moduleAddress, moduleHelpers, nativeHeaps, DataTarget.DataReader);
                        modules.Add(moduleAddress, module);
                    }

                    moduleBuilder.Add(module);
                    if (bcl is null && module.Name is not null)
                    {
                        try
                        {
                            string fileName = Path.GetFileNameWithoutExtension(module.Name);
                            if (fileName.Equals(bclName, StringComparison.OrdinalIgnoreCase))
                                bcl = module;
                        }
                        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
                        {
                        }
                    }
                }

                domain.Modules = moduleBuilder.MoveOrCopyToImmutable();
            }

            // Content-based BCL fallback
            if (bcl is null)
            {
                IAbstractHeap? heap = GetService<IAbstractHeap>();
                IAbstractTypeHelpers? typeHelpers = GetService<IAbstractTypeHelpers>();
                ulong objectMt = heap?.State.ObjectMethodTable ?? 0;
                if (objectMt != 0
                    && typeHelpers is not null
                    && typeHelpers.GetTypeInfo(objectMt, out TypeInfo info)
                    && info.ModuleAddress != 0)
                {
                    modules.TryGetValue(info.ModuleAddress, out bcl);
                }
            }

            return new(system, shared, builder.MoveOrCopyToImmutable(), modules.Values.ToArray(), bcl);
        }

        private sealed class DomainAndModules
        {
            private sealed class LookupOrder(CultureInfo culture, ReadOnlyCollection<ClrModule> modules)
            {
                internal readonly CultureInfo Culture = culture;
                internal readonly ReadOnlyCollection<ClrModule> Modules = modules;
            }

            private volatile LookupOrder? _lookupOrder;

            public ClrAppDomain? SystemDomain { get; }
            public ClrAppDomain? SharedDomain { get; }
            public ImmutableArray<ClrAppDomain> AppDomains { get; }
            public ReadOnlyCollection<ClrModule> Modules { get; }
            public ClrModule? BaseClassLibrary { get; }

            internal IEnumerable<ClrModule> InLookupOrder(bool allowReuse)
            {
                IOrderedEnumerable<ClrModule> Sort() => Modules.OrderBy(m => m.Name ?? "");

                CultureInfo culture = CultureInfo.CurrentCulture;
                if (!allowReuse || !culture.IsReadOnly || culture.GetType() != typeof(CultureInfo))
                    return Sort();

                // This inventory is replaced on flush. Publish the exact culture and its stable sort together.
                LookupOrder? order = _lookupOrder;
                if (order is null || !ReferenceEquals(order.Culture, culture))
                    _lookupOrder = order = new(culture, Array.AsReadOnly(Sort().ToArray()));

                return order.Modules;
            }

            internal ClrAppDomain? GetDomainByAddress(ulong address)
            {
                if (SystemDomain is not null && SystemDomain.Address == address)
                    return SystemDomain;

                if (SharedDomain is not null && SharedDomain.Address == address)
                    return SharedDomain;

                return AppDomains.FirstOrDefault(x => x.Address == address);
            }

            public DomainAndModules(ClrAppDomain? system, ClrAppDomain? shared, ImmutableArray<ClrAppDomain> domains, ClrModule[] modules, ClrModule? bcl)
            {
                SystemDomain = system;
                SharedDomain = shared;
                AppDomains = domains;
                Modules = Array.AsReadOnly(modules.ToArray());
                BaseClassLibrary = bcl;
            }
        }


        IEnumerable<IClrRoot> IClrRuntime.EnumerateHandles() => EnumerateHandles().Cast<IClrRoot>();

        IEnumerable<IClrJitManager> IClrRuntime.EnumerateJitManagers() => EnumerateJitManagers().Cast<IClrJitManager>();

        IEnumerable<IClrModule> IClrRuntime.EnumerateModules() => EnumerateModules().Cast<IClrModule>();

        IClrMethod? IClrRuntime.GetMethodByHandle(ulong methodHandle) => GetMethodByHandle(methodHandle);

        IClrMethod? IClrRuntime.GetMethodByInstructionPointer(ulong ip) => GetMethodByInstructionPointer(ip);

        IClrType? IClrRuntime.GetTypeByMethodTable(ulong methodTable) => GetTypeByMethodTable(methodTable);
    }
}