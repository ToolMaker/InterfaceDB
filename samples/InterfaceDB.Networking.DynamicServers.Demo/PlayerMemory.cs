// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Repositories;
using Microsoft.Extensions.DependencyInjection;

namespace InterfaceDB.Development.Samples.Networking.DynamicServers;

[StorageScope(VersionTag = "1.0.0")]
public interface IMove : IStoredContract<IMove>
{
    [SearchIndex] int Tick { get; set; }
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
