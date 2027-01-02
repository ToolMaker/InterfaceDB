// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Reflection;
using System.Security.Claims;
using InterfaceDB.Contracts;
using InterfaceDB.Repositories;
using InterfaceDB.Security.Authentication;

namespace InterfaceDB.Development.Tests.Tools.Designer;

public interface IProtected
{
    [EncryptedStorageField("private-profile")]
    string Secret { get; }
}

[StorageAccess(StorageAccessMode.User)]
public interface IExample : IStoredContract<IExample>, IProtected
{
    string Name { get; }
    string Hidden { get; }
}

public sealed class Example(string name) : IExample
{
    public string Name => name;
    public string Secret => throw new AssertFailedException("Encrypted getter invoked.");
    public string Hidden => throw new AssertFailedException("Unselected getter invoked.");
    public IObjectEnvelope<IExample>? Envelope => throw new AssertFailedException("Envelope accessed.");
}

// Throw on every member outside Studio's narrow read surface.
public class ReadProbe<T> : DispatchProxy, IReportSource<T>, IRepositoryReadProfile where T : class, IStoredContract<T>
{
    public RepositoryPlacement Placement { get; set; } = RepositoryPlacement.Local;
    public StorageObjectCacheMode? ObjectCacheMode => StorageObjectCacheMode.MetadataOnly;
    public bool SupportsDetachedReads { get; set; } = true;
    public bool SupportsReportScan { get; set; } = true;
    public int Scans { get; private set; }
    public IAsyncEnumerable<T> ScanForReportAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!SupportsReportScan) throw new AssertFailedException("Unapproved scan.");
        ++Scans;
        return Enumerate();
    }

    public T[] Items { get; set; } = [];
    public int Enumerated { get; private set; }
    public Action? OnRead { get; set; }
    public Func<Task>? BeforeReadAsync { get; set; }

    public static IRepository<T> From(params T[] items)
    {
        var repository = Create<IRepository<T>, ReadProbe<T>>();
        ((ReadProbe<T>)repository).Items = items;
        return repository;
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
    {
        "get_RepositoryType" => ContractRepositoryType.SegmentCore,
        "get_RunningVersion" => "2.1.0",
        "QueryManyAsync" => Enumerate(),
        _ => throw new AssertFailedException("Unexpected repository operation " + targetMethod?.Name)
    };

    private async IAsyncEnumerable<T> Enumerate()
    {
        if (BeforeReadAsync is { } before) await before();
        await Task.Yield();
        foreach (var item in Items)
        {
            OnRead?.Invoke();
            Enumerated++;
            yield return item;
        }
    }
}

internal static class Fixture
{
    public const string Issuer = "https://identity.example.test/realms/studio";

    public static AuthenticatedIdentity Identity(string name, string role = "designer",
        string issuer = Issuer, int seconds = 120, Claim[]? claims = null,
        IReadOnlyDictionary<string, IReadOnlyCollection<string>>? memberships = null)
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("role", role), .. claims ?? []], "test", "sub", "role"));
        return new(principal, DateTimeOffset.UtcNow.AddSeconds(seconds), issuer,
            new SecurityIdentity(issuer, name, memberships));
    }
}
