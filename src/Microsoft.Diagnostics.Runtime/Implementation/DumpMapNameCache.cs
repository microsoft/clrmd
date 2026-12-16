// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;

namespace Microsoft.Diagnostics.Runtime.Implementation;

// Owned by a single heap/type factory. Never stores ClrTypes or the answer to a name search.
internal sealed class DumpMapNameCache(DumpMapNameCache.ReadName read)
{
    internal delegate string? ReadName(ulong module, ulong methodTable, int token, out bool fromMethodTable);
    private readonly ConcurrentDictionary<(ulong Module, ulong MethodTable, int Token), string> _names = new();

    internal string? GetName(ulong module, ulong methodTable, int token)
    {
        var key = (module, methodTable, token);
        if (_names.TryGetValue(key, out string? name))
            return name;

        name = DacNameParser.Parse(read(module, methodTable, token, out bool fromMethodTable));
        if (fromMethodTable && name is not null && !string.IsNullOrWhiteSpace(name))
            _names.TryAdd(key, name);

        return name;
    }
}