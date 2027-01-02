// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Indexes;
using InterfaceDB.Security.Encryption;

namespace InterfaceDB.Repositories.Adapters.Embedded;

// Catalog eligibility and cleanup must use the same encryption binding. Each
// provider supplies only its own historical catalog and staging name rules.
internal readonly struct LogCatalog(string root, IEncryptor encryptor, bool recordProtection,
    IIndexCatalogProtection? protection)
{
    internal string Path { get; } = System.IO.Path.Combine(root, "search-indexes");
    internal IIndexCatalogProtection? Protection => protection;
    internal bool Enabled => !recordProtection && (encryptor.IsPassthrough || protection is not null);

    internal void Prepare(Func<string, bool> isCatalogFile)
    {
        if ((encryptor.IsPassthrough && Enabled) || !Directory.Exists(Path)) return;
        foreach (var path in Directory.EnumerateFiles(Path, "*", SearchOption.TopDirectoryOnly))
        {
            var name = System.IO.Path.GetFileName(path);
            if (protection is not null && name.StartsWith(SearchIndexProtection.FilePrefix, StringComparison.Ordinal)
                && name.EndsWith(".idbsidx", StringComparison.Ordinal)) continue;
            if (isCatalogFile(name)) File.Delete(path);
        }
    }
}
