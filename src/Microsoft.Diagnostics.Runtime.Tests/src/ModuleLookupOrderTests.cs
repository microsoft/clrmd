// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Globalization;
using System.Linq;
using Xunit;

namespace Microsoft.Diagnostics.Runtime.Tests;

public class ModuleLookupOrderTests
{
    [Fact]
    public void ReuseOrderOnlyForTheSameInventoryAndReadOnlyCulture()
    {
        using DataTarget target = TestTargets.Types.LoadFullDump();
        using ClrRuntime runtime = target.ClrVersions.Single().CreateRuntime();
        CultureInfo original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            var order = runtime.EnumerateModulesInLookupOrder();
            Assert.Equal(runtime.EnumerateModules().OrderBy(m => m.Name ?? ""), order);
            Assert.Same(order, runtime.EnumerateModulesInLookupOrder());

            CultureInfo.CurrentCulture = (CultureInfo)original.Clone();
            Assert.NotSame(order, runtime.EnumerateModulesInLookupOrder());
            Assert.Equal(runtime.EnumerateModules().OrderBy(m => m.Name ?? ""), runtime.EnumerateModulesInLookupOrder());

            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            runtime.FlushCachedData();
            var refreshed = runtime.EnumerateModulesInLookupOrder();
            Assert.NotSame(order, refreshed);
            Assert.Equal(runtime.EnumerateModules().OrderBy(m => m.Name ?? ""), refreshed);
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }
}