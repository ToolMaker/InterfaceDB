// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Engine.Storage.Files;

namespace InterfaceDB.Serialization;

internal static class BoundedStoredPayload
{
    internal static async ValueTask<byte[]> ReadFileAsync(
        string path,
        int maximumPayloadBytes,
        CancellationToken cancellationToken = default)
    {
        await using var source = await FileRecordStorage.OpenReadAsync(path, 4096, cancellationToken).ConfigureAwait(false);
        return await BoundedPayloadStream.ReadStreamAsync(source, maximumPayloadBytes, cancellationToken).ConfigureAwait(false);
    }
}
