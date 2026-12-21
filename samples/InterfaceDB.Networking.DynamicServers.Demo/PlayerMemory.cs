using Idb.Libraries.Abstractions.Attributes;
using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Services.Repository;
using Idb.Libraries.Abstractions.Services.Serialization;
using Idb.Libraries.Implementation.Extensions;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Networking.DynamicServers.Demo;

[StorageScope(VersionTag = "1.0.0")]
public interface IMove : IStoredContract<IMove>
{
    int Tick { get; set; }
    int X { get; set; }
}

public sealed class Move : IMove
{
    public int Tick { get; set; }
    public int X { get; set; }
    public IObjectEnvelope<IMove>? Envelope { get; private set; }
}

internal sealed class PlayerMemory : IAsyncDisposable
{
    private const string Key = "movement";
    private readonly Dictionary<string, ServiceProvider> _players = [];

    public async Task SaveAndVerifyAsync(string id, Update value)
    {
        if (!_players.TryGetValue(id, out var services))
            _players[id] = services = new ServiceCollection().AddMemoryRepository<IMove>(Key).BuildServiceProvider();
        var store = services.GetRequiredKeyedService<IRepository<IMove>>(Key);
        await store.SaveAsync(new Move { Tick = value.Tick, X = value.X });
        var saved = await store.QuerySingleAsync(e => e.Tick == value.Tick);
        if (saved.X != value.X) throw new InvalidOperationException("The stored event did not match.");
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var player in _players.Values) await player.DisposeAsync();
    }
}
