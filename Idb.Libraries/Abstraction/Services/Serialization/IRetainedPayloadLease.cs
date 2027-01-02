// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Engine.Revisions;

/// <summary>Provider-neutral ownership of encoded history, separate from logical envelope revisions.</summary>
public interface IRetainedPayloadLease : IDisposable
{
    Guid RecordId { get; }
    string Key { get; }
    IRetainedPayloadUse AcquireUse();
    void Renew(TimeSpan duration);
    ValueTask<byte[]> ReadAsync(CancellationToken cancellationToken = default);
}

public interface IRetainedPayloadUse : IDisposable
{
    bool IsSameIncarnation { get; }
    ValueTask<byte[]> ReadAsync(CancellationToken cancellationToken = default);
}
