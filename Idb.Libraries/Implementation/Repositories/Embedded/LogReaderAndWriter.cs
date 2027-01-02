// Copyright (c) 2027 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Engine.Revisions;
using InterfaceDB.Engine.Storage;
using InterfaceDB.Engine.Storage.Records;
using InterfaceDB.Repositories.Envelopes;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;

namespace InterfaceDB.Repositories.Adapters.Embedded;

// A single non-owning view supplies all three legacy interfaces.
internal sealed class LogReaderAndWriter<TContract>(IEnvelopeRepository<TContract> owner,
    IRevisionFloor revisions, string provider) :
    IReaderAndWriter<TContract>, IObjectReader<TContract>, IObjectWriter<TContract>, IRevisionFloor
    where TContract : class, IStoredContract<TContract>
{
    public IObjectReader<TContract> Reader => this;
    public IObjectWriter<TContract> Writer => this;
    public long ReadRevisionFloor() => revisions.ReadRevisionFloor();

    public async Task<TContract> ReadAsync(FileInfo file, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        var envelope = await owner.GetPhysicalAsync(Path.GetFileNameWithoutExtension(file.Name), cancellationToken)
            .ConfigureAwait(false);
        return envelope?.ObjectInstance ?? throw new FileNotFoundException($"{provider} object was not found.", file.FullName);
    }

    public ValueTask<TContract> WriteAsync(TContract envelope, CancellationToken cancellationToken = default)
        => owner.WriteAsync(envelope, cancellationToken);

    public ValueTask<IReadOnlyList<TContract>> WriteManyAsync(IEnumerable<TContract> envelopes,
        CancellationToken cancellationToken = default) => owner.WriteManyAsync(envelopes, cancellationToken);
}
