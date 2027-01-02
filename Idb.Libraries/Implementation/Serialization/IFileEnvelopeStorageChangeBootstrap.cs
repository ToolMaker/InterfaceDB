// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Storage.Files;

/// <summary>
/// Internal hand-off used by the file repository to bring its initial cache snapshot online
/// without leaving a gap in which file-system notifications can be lost.
/// </summary>
internal interface IFileEnvelopeStorageChangeBootstrap
{
    ValueTask StartBufferingAsync(CancellationToken cancellationToken = default);

    ValueTask CompleteBootstrapAsync(
        IReadOnlyCollection<string> loadedProviderLocators,
        CancellationToken cancellationToken = default);
}
