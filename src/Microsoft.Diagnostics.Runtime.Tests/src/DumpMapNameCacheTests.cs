// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable

using Microsoft.Diagnostics.Runtime.Implementation;
using Xunit;

namespace Microsoft.Diagnostics.Runtime.Tests;

public class DumpMapNameCacheTests
{
    [Fact]
    public void RetryFallbacksAndMissingNamesUntilMethodTableProvidesAName()
    {
        int reads = 0;
        string? Read(ulong module, ulong methodTable, int token, out bool fromMethodTable)
        {
            fromMethodTable = ++reads > 2;
            return reads switch { 1 => "Fallback", 2 => null, 3 => " ", _ => $"Resolved{reads}" };
        }

        var cache = new DumpMapNameCache(Read);
        Assert.Equal("Fallback", cache.GetName(1, 2, 3));
        Assert.Null(cache.GetName(1, 2, 3));
        Assert.Equal(" ", cache.GetName(1, 2, 3));
        Assert.Equal("Resolved4", cache.GetName(1, 2, 3));
        Assert.Equal("Resolved4", cache.GetName(1, 2, 3));
        Assert.Equal("Resolved5", cache.GetName(9, 2, 3));
        Assert.Equal("Resolved6", cache.GetName(1, 9, 3));
        Assert.Equal("Resolved7", cache.GetName(1, 2, 9));
        Assert.Equal("Resolved8", new DumpMapNameCache(Read).GetName(1, 2, 3));
    }
}