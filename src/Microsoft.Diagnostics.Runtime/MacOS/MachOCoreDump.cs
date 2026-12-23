// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Diagnostics.Runtime.MacOS.Structs;
using Microsoft.Diagnostics.Runtime.Utilities;
using Native = Microsoft.Diagnostics.Runtime.MacOS.MacOSProcessDataReader.Native;

namespace Microsoft.Diagnostics.Runtime.MacOS
{
    internal sealed unsafe class MachOCoreDump : IDisposable
    {
        internal readonly DataTargetLimits _limits;

        private readonly object _sync = new();
        private readonly Stream _stream;
        private bool _leaveOpen;

        private readonly MachHeader64 _header;
        private readonly MachOSegment[] _segments;

        internal IReadOnlyList<MachOSegment> Segments => _segments;
        private MachOModule? _dylinker;

        private volatile Dictionary<ulong, MachOModule>? _modules;

        public ImmutableDictionary<uint, thread_state_t> Threads { get; }

        public uint ProcessId { get; }

        public Architecture Architecture => _header.CpuType switch
        {
            MachOCpuType.X86 => Architecture.X86,
            MachOCpuType.X86_64 => Architecture.X64,
            MachOCpuType.ARM => Architecture.Arm,
            MachOCpuType.ARM64 => Architecture.Arm64,
            _ => (Architecture)(-1)
        };

        public MachOCoreReader Parent { get; }

        public MachOCoreDump(MachOCoreReader parent, Stream stream, bool leaveOpen, string displayName, DataTargetLimits? limits = null)
        {
            _limits = limits ?? new DataTargetLimits();
            Parent = parent;

            fixed (MachHeader64* header = &_header)
                if (stream.Read(new Span<byte>(header, sizeof(MachHeader64))) != sizeof(MachHeader64))
                    throw new IOException($"Failed to read header from {displayName}.");

            if (_header.Magic != MachHeader64.Magic64)
                throw new InvalidDataException($"'{displayName}' does not have a valid Mach-O header.");

            if (_header.NumberCommands > _limits.MaxMachOLoadCommands)
                throw new InvalidDataException($"Mach-O file '{displayName}' reports {_header.NumberCommands} load commands, which exceeds the maximum of {_limits.MaxMachOLoadCommands}.");

            _stream = stream;
            _leaveOpen = leaveOpen;

            List<SpecialThreadInfoEntry> threadEntries = new();
            List<thread_state_t> contexts = new();
            List<MachOSegment> segments = new((int)_header.NumberCommands);
            Span<byte> stateBuffer = stackalloc byte[1024];

            for (int i = 0; i < _header.NumberCommands; i++)
            {
                long position = stream.Position;
                LoadCommandHeader loadCommand = default;
#if NET7_0_OR_GREATER
                stream.ReadExactly(new Span<byte>(&loadCommand, sizeof(LoadCommandHeader)));
#else
                stream.Read(new Span<byte>(&loadCommand, sizeof(LoadCommandHeader)));
#endif

                long next = position + loadCommand.Size;

                // Ensure forward progress: each load command must be at least header-sized.
                if (loadCommand.Size < sizeof(LoadCommandHeader))
                    throw new InvalidDataException($"Mach-O file '{displayName}' contains a load command with invalid size {loadCommand.Size}.");

                switch (loadCommand.Kind)
                {
                    case LoadCommandType.Segment64:
                        Segment64LoadCommand seg = default;
#if NET7_0_OR_GREATER
                        stream.ReadExactly(new Span<byte>(&seg, sizeof(Segment64LoadCommand)));
#else
                        stream.Read(new Span<byte>(&seg, sizeof(Segment64LoadCommand)));
#endif

                        if (seg.VMAddr == SpecialThreadInfoHeader.SpecialThreadInfoAddress ||
                            seg.VMAddr == SpecialThreadInfoHeader.SpecialThreadInfoLegacyAddress)
                        {
                            stream.Position = (long)seg.FileOffset;

                            SpecialThreadInfoHeader threadInfo = Read<SpecialThreadInfoHeader>(stream);
                            if (threadInfo.Signature != SpecialThreadInfoHeader.SpecialThreadInfoSignature)
                            {
                                segments.Add(new MachOSegment(seg));
                            }
                            else
                            {
                                if (threadInfo.NumberThreadEntries > _limits.MaxThreads)
                                    throw new InvalidDataException($"Mach-O file '{displayName}' reports {threadInfo.NumberThreadEntries} thread entries, which exceeds the maximum of {_limits.MaxThreads}.");

                                // A dump has one; the last wins, so that repeated ones do not add up past the limit.
                                threadEntries.Clear();
                                ProcessId = threadInfo.ProcessId;
                                for (int j = 0; j < threadInfo.NumberThreadEntries; j++)
                                    threadEntries.Add(Read<SpecialThreadInfoEntry>(stream));
                            }
                        }
                        else
                        {
                            segments.Add(new MachOSegment(seg));
                        }
                        break;

                    case LoadCommandType.Thread:
                        thread_state_t threadState = default;
                        bool hasState = false;
                        while (stream.Position < next)
                        {
                            if (next - stream.Position < 8)
                            {
                                // 64-bit Mach-O load commands may end in zero padding to preserve 8-byte alignment.
                                while (stream.Position < next)
                                {
                                    if (stream.ReadByte() != 0)
                                        throw new InvalidDataException("Truncated Mach-O thread state header.");
                                }
                                break;
                            }

                            uint flavor = Read<uint>(stream);
                            uint count = Read<uint>(stream);
                            if (count > (ulong)(next - stream.Position) / sizeof(uint))
                            {
                                // createdump of .NET 10 and 11 writes a struct that has 8 bytes of alignment in front of
                                // the arm64 NEON state. That state is read 8 bytes early, which leaves 8 bytes behind it
                                // that can hold anything.
                                if (hasState)
                                    break;

                                throw new InvalidDataException("Mach-O thread state exceeds its load command.");
                            }

                            long stateEnd = stream.Position + (long)count * sizeof(uint);
                            if (Architecture == Architecture.X64 && flavor is Native.x86_THREAD_STATE or Native.x86_FLOAT_STATE or Native.x86_DEBUG_STATE or Native.x86_AVX_STATE or Native.x86_AVX512_STATE)
                            {
                                if (count < 2)
                                    throw new InvalidDataException("Truncated Mach-O combined thread state header.");

                                flavor = Read<uint>(stream);
                                uint innerCount = Read<uint>(stream);
                                if (innerCount > count - 2)
                                    throw new InvalidDataException("Mach-O combined thread state exceeds its container.");
                                count = innerCount;
                            }

                            int size = thread_state_t.StateSize(Architecture, flavor);
                            if (size > 0)
                            {
                                if (count * (ulong)sizeof(uint) < (ulong)size)
                                    throw new InvalidDataException("Truncated Mach-O thread state.");

                                Span<byte> state = stateBuffer.Slice(0, size);
                                int read = 0;
                                while (read < size)
                                {
                                    int bytesRead = stream.Read(state.Slice(read));
                                    if (bytesRead == 0)
                                        throw new EndOfStreamException();
                                    read += bytesRead;
                                }
                                switch (Architecture, flavor)
                                {
                                    case (Architecture.X64, Native.x86_THREAD_STATE64):
                                        threadState.x64 = MemoryMarshal.Read<x86_thread_state64_t>(state);
                                        break;
                                    case (Architecture.Arm64, Native.ARM_THREAD_STATE64):
                                        threadState.arm = MemoryMarshal.Read<arm_thread_state64_t>(state);
                                        break;
                                    case (Architecture.X64, Native.x86_DEBUG_STATE64):
                                    case (Architecture.Arm64, Native.ARM_DEBUG_STATE64):
                                        threadState.Debug = state.ToArray();
                                        break;
                                    default:
                                        threadState.FloatingPoint = state.ToArray();
                                        break;
                                }
                            }
                            stream.Position = stateEnd;
                            hasState = true;
                        }
                        contexts.Add(threadState);
                        break;
                }

                stream.Seek(next, SeekOrigin.Begin);
            }

            segments.Sort((x, y) => x.Address.CompareTo(y.Address));
            _segments = segments.ToArray();

            Dictionary<ulong, uint> threadIds = new();
            foreach (SpecialThreadInfoEntry threadEntry in threadEntries)
                threadIds[threadEntry.StackPointer] = threadEntry.ThreadId;

            Dictionary<uint, thread_state_t> threadContexts = new();
            for (int i = 0; i < contexts.Count; i++)
            {
                ulong esp = default;
                switch (_header.CpuType)
                {
                    case MachOCpuType.X86_64:
                        esp = contexts[i].x64.__rsp;
                        break;
                    case MachOCpuType.ARM64:
                        esp = contexts[i].arm.__sp;
                        break;
                }

                // createdump writes the thread entries in the order of the thread commands. The stack pointer alone does
                // not identify a thread: several can have a stack pointer of 0.
                uint threadId;
                if (i < threadEntries.Count && threadEntries[i].StackPointer == esp)
                    threadId = threadEntries[i].ThreadId;
                else if (!threadIds.TryGetValue(esp, out threadId))
                    threadId = (uint)i; // Use the index as the thread id if the special thread info memory section doesn't exist

                // A malformed dump can still name a thread twice; keep the first rather than fail to load the dump.
                if (!threadContexts.ContainsKey(threadId))
                    threadContexts.Add(threadId, contexts[i]);
            }
            Threads = threadContexts.ToImmutableDictionary();
        }

        private static T Read<T>(Stream stream) where T : unmanaged
        {
            T value;
#if NET7_0_OR_GREATER
            stream.ReadExactly(new Span<byte>(&value, sizeof(T)));
#else
            stream.Read(new Span<byte>(&value, sizeof(T)));
#endif
            return value;
        }

        public MachOModule? GetModuleByBaseAddress(ulong baseAddress)
        {
            Dictionary<ulong, MachOModule> modules = ReadModules();

            modules.TryGetValue(baseAddress, out MachOModule? result);
            return result;
        }

        public IEnumerable<MachOModule> EnumerateModules()
        {
            return ReadModules().Values;
        }

        public T ReadMemory<T>(ulong address)
            where T : unmanaged
        {
            T t = default;

            int read = ReadMemory(address, new Span<byte>(&t, sizeof(T)));
            if (read == sizeof(T))
                return t;

            return default;
        }

        public int ReadMemory(ulong address, Span<byte> buffer)
        {
            if (address == 0)
                return 0;

            int read = 0;
            while (buffer.Length > 0 && FindSegmentContaining(address, out MachOSegment seg))
            {
                ulong offset = address - seg.Address;
                int len = (int)Math.Min((ulong)buffer.Length, seg.Size - offset);
                if (len == 0)
                    break;

                long position = (long)(seg.FileOffset + offset);
                lock (_sync)
                {
                    _stream.Seek(position, SeekOrigin.Begin);
                    int count = _stream.Read(buffer.Slice(0, len));
                    if (count == 0)
                        break;

                    read += count;
                    address += (uint)count;
                    buffer = buffer.Slice(count);
                }
            }

            return read;
        }

        internal string ReadAscii(ulong address)
        {
            StringBuilder sb = new();

            int read = 0;
            Span<byte> buffer = new byte[32];

            while (read < _limits.MaxMachOAsciiLength)
            {
                int count = ReadMemory(address + (uint)read, buffer);
                if (count <= 0)
                    return sb.ToString();

                for (int k = 0; k < count; k++)
                    if (buffer[k] == 0)
                        return sb.ToString();
                    else
                        sb.Append((char)buffer[k]);

                read += count;
            }

            return sb.ToString();
        }

        private Dictionary<ulong, MachOModule> ReadModules()
        {
            if (_modules != null)
                return _modules;

            _dylinker ??= FindDylinker(firstPass: true) ?? FindDylinker(firstPass: false);

            if (_dylinker != null && _dylinker.TryLookupSymbol("dyld_all_image_infos", out ulong dyld_allImage_address))
            {
                DyldAllImageInfos allImageInfo = ReadMemory<DyldAllImageInfos>(dyld_allImage_address);

                if (allImageInfo.infoArrayCount > _limits.MaxModules)
                    throw new InvalidDataException($"Mach-O core dump reports {allImageInfo.infoArrayCount} modules, which exceeds the maximum of {_limits.MaxModules}.");

                DyldImageInfo[] allImages = new DyldImageInfo[allImageInfo.infoArrayCount];

                fixed (DyldImageInfo* ptr = allImages)
                {
                    int count = ReadMemory(allImageInfo.infoArray.ToUInt64(), new Span<byte>(ptr, sizeof(DyldImageInfo) * allImages.Length)) / sizeof(DyldImageInfo);

                    Dictionary<ulong, MachOModule> modules = new(count);
                    for (int i = 0; i < count; i++)
                    {
                        ref DyldImageInfo image = ref allImages[i];

                        string path = ReadAscii(image.ImageFilePath.ToUInt64());
                        ulong baseAddress = image.ImageLoadAddress.ToUInt64();
                        modules[baseAddress] = new MachOModule(this, baseAddress, path);
                    }

                    _modules = modules;
                    return modules;
                }
            }

            return _modules = new Dictionary<ulong, MachOModule>();
        }

        private MachOModule? FindDylinker(bool firstPass)
        {
            const uint skip = 0x1000;
            const uint firstPassAttemptCount = 8;
            ulong maxSearch = (ulong)_limits.MaxMachODylinkerSearchBytes;
            foreach (MachOSegment seg in _segments)
            {
                ulong start = 0;
                ulong end = Math.Min(seg.FileSize, maxSearch);

                if (firstPass)
                    end = Math.Min(end, skip * firstPassAttemptCount);
                else
                    start = skip * firstPassAttemptCount;

                for (ulong offset = start; offset < end; offset += skip)
                {
                    MachHeader64 header = ReadMemory<MachHeader64>(seg.Address + offset);
                    if (header.Magic == MachHeader64.Magic64 && header.FileType == MachOFileType.Dylinker)
                    {
                        return new MachOModule(this, seg.Address + offset, "dylinker");
                    }
                }
            }
            return null;
        }

        private bool FindSegmentContaining(ulong address, out MachOSegment seg)
        {
            int lower = 0;
            int upper = _segments.Length - 1;

            while (lower <= upper)
            {
                int mid = (lower + upper) >> 1;
                ref MachOSegment curr = ref _segments[mid];

                if (address < curr.Address)
                {
                    upper = mid - 1;
                }
                else if (address >= curr.Address + curr.Size)
                {
                    lower = mid + 1;
                }
                else
                {
                    seg = curr;
                    return true;
                }
            }

            seg = default;
            return false;
        }

        public void Dispose()
        {
            if (!_leaveOpen)
            {
                _leaveOpen = true; // allow multiple calls to Dispose without throwing
                _stream.Dispose();
            }
        }
    }
}