// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace Microsoft.Diagnostics.Runtime.Tests
{
    public class FinalizationQueueTests
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void TestAllFinalizableObjects(bool singleFile)
        {
            using DataTarget dt = TestTargets.FinalizationQueue.LoadFullDump(singleFile);
            using ClrRuntime runtime = dt.ClrVersions.Single().CreateRuntime();
            Stats stats = GetStats(runtime.Heap.EnumerateFinalizableObjects());

            Assert.Equal(42, stats.A);
            Assert.Equal(13, stats.B);
            Assert.Equal(25, stats.C);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void TestFinalizerQueueObjects(bool singleFile)
        {
            using DataTarget dt = TestTargets.FinalizationQueue.LoadFullDump(singleFile);
            using ClrRuntime runtime = dt.ClrVersions.Single().CreateRuntime();
            Stats stats = GetStats(runtime.Heap.EnumerateFinalizerRoots().Select(r => r.Object));

            Assert.Equal(42, stats.A);
            Assert.Equal(0, stats.B);
            Assert.Equal(0, stats.C);
        }

        [Fact]
        public void TestGenerationalFinalizableObjects()
        {
            using DataTarget dt = TestTargets.FinalizationQueue.LoadFullDump(false);
            using ClrRuntime runtime = dt.ClrVersions.Single().CreateRuntime();
            foreach (ClrSubHeap subHeap in runtime.Heap.SubHeaps)
            {
                int count = subHeap.FinalizationPointers.Length;
                Assert.True(count >= 4, $"Unexpected finalization pointer count {count}.");
                Assert.Equal(3, subHeap.GenerationalFinalizableObjects.Length);
                for (int generation = 0; generation < 3; generation++)
                {
                    ulong start = subHeap.FinalizationPointers[count - 4 - generation];
                    ulong stop = subHeap.FinalizationPointers[count - 3 - generation];
                    MemoryRange expected = start <= stop ? new(start, stop) : default;
                    Assert.Equal(expected, subHeap.GenerationalFinalizableObjects[generation]);
                }
            }
        }

        private static Stats GetStats(IEnumerable<ClrObject> objs)
        {
            Stats stats = new();
            foreach (ClrObject obj in objs)
            {
                ClrType type = obj.Type;
                if (type.Name == "SampleA")
                    stats.A++;
                else if (type.Name == "SampleB")
                    stats.B++;
                else if (type.Name == "SampleC")
                    stats.C++;
            }

            return stats;
        }

        private sealed class Stats
        {
            public int A;
            public int B;
            public int C;
        }
    }
}
