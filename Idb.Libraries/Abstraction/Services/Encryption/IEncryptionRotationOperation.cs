// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;

namespace InterfaceDB.Security.Encryption;

public interface IEncryptionRotationOperation<TContract>
    where TContract : class, IStoredContract<TContract>
{
    ValueTask<EncryptionRotationResult> RotateAllAsync(
        CancellationToken cancellationToken = default);
}

public sealed record EncryptionRotationResult(
    int ScannedPayloads,
    int ReencryptedPayloads,
    int UnchangedPayloads);
