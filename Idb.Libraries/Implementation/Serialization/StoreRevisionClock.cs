using Idb.Core.Revisions;
using Idb.Libraries.Abstractions.Services.Serialization;
using Idb.Storage.Files;

namespace Idb.Libraries.Implementation.Serialization;

internal sealed class StoreRevisionClock : IRevisionTimestampGenerator, IRevisionFloor
{
    private readonly FileRevisionClock _clock;

    internal StoreRevisionClock(string root, IFilePublication? publication = null)
    {
        publication ??= PlatformFilePublication.Instance;
        _clock = new FileRevisionClock(root, new MonotonicRevisionClock().Next,
            publication.EnsureDirectory, publication.Replace);
    }

    public long ReadRevisionFloor() => _clock.ReadRevisionFloor();
    public long Next(long observed) => _clock.Next(observed);
}
