// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Linq;
using Microsoft.Diagnostics.Runtime.Implementation;
using Xunit;

namespace Microsoft.Diagnostics.Runtime.Tests;

public class CachedTypeViewTests
{
    [Fact]
    public void ModuleCandidatesPreserveOrderAndReflectNewTypes()
    {
        using DataTarget target = TestTargets.Types.LoadFullDump();
        using ClrRuntime runtime = target.ClrVersions.Single().CreateRuntime();
        ClrHeap heap = runtime.Heap;
        var factory = new ClrTypeFactory(heap, heap.ObjectType.Helpers, heap.Helpers.State);
        ulong core = heap.ObjectType.Module.Address;
        var before = factory.EnumerateModuleCandidates(core);
        ClrType foo = runtime.GetModule("sharedlibrary.dll").GetTypeByName("Foo");
        Assert.NotNull(foo);
        Assert.NotEqual(core, foo.Module.Address);
        Assert.Empty(factory.EnumerateModuleCandidates(foo.Module.Address));

        ClrType added = factory.GetOrCreateType(foo.MethodTable, 0);
        ClrType text = factory.CreateStringType();
        Assert.Same(added, Assert.Single(factory.EnumerateModuleCandidates(foo.Module.Address)));
        Assert.Same(factory.ObjectType, Assert.Single(before));
        var current = factory.EnumerateModuleCandidates(core);
        Assert.Equal(factory.EnumerateCachedTypes().Where(t => t.Module.Address == core), current);

        ClrType replacement = factory.CreateStringType();
        Assert.Same(text, current.Last());
        Assert.Same(replacement, factory.EnumerateModuleCandidates(core).Last());
    }

    [Fact]
    public void DumpSnapshotsAreStableAcrossInsertionAndReplacement()
    {
        using DataTarget target = TestTargets.Types.LoadFullDump();
        using ClrRuntime runtime = target.ClrVersions.Single().CreateRuntime();
        ClrHeap heap = runtime.Heap;
        var factory = new ClrTypeFactory(heap, heap.ObjectType.Helpers, heap.Helpers.State);
        var initial = factory.EnumerateCachedTypes();
        Assert.Same(initial, factory.EnumerateCachedTypes());

        ClrType original = factory.GetOrCreateType(heap.StringType.MethodTable, 0);
        Assert.NotNull(original);
        var inserted = factory.EnumerateCachedTypes();
        Assert.DoesNotContain(original, initial);
        Assert.Contains(original, inserted);

        ClrType replacement = factory.CreateStringType();
        var replaced = factory.EnumerateCachedTypes();
        Assert.NotSame(original, replacement);
        Assert.Same(original, inserted.Single(t => t.MethodTable == original.MethodTable));
        Assert.Same(replacement, replaced.Single(t => t.MethodTable == original.MethodTable));

        target.CacheOptions.CacheTypes = false;
        Assert.NotSame(replaced, factory.EnumerateCachedTypes());
    }
}