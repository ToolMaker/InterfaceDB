using System.Security.Claims;
using System.Security.Cryptography;
using Idb.Libraries.Abstractions.Services.Encryption;
using Idb.Transport.Repositories;
using Idb.Authentication;
using Idb.Libraries.Abstractions.Attributes;
using Idb.Libraries.Abstractions.Dtos;
using Idb.Libraries.Abstractions.Services.Serialization;
using MessagePack;

namespace InterfaceDB.Transport.Tests;

internal sealed class TestScopeKeys : IRotatingKeyProvider, IRepositoryKeyResolver
{
    internal readonly Dictionary<string, byte[]> Keys = new() { ["initial"] = RandomNumberGenerator.GetBytes(32) };
    internal string Active = "initial";
    internal List<RepositoryKeyScope> Lookups { get; } = [];
    public string GetActiveKeyId() => Active;
    public ReadOnlyMemory<byte> GetCurrentKey() => GetKey(Active);
    public ReadOnlyMemory<byte> GetKey(string keyId) => Keys.TryGetValue(keyId, out var bytes)
        ? bytes : throw new CryptographicException("Unavailable key.");
    public ValueTask<IRotatingKeyProvider> ResolveAsync(RepositoryKeyScope scope, CancellationToken cancellationToken = default)
    {
        lock (Lookups) Lookups.Add(scope);
        return ValueTask.FromResult<IRotatingKeyProvider>(this);
    }
    internal void Rotate()
    {
        Keys.Add("next", RandomNumberGenerator.GetBytes(32));
        Active = "next";
    }
}

[StorageAccess(StorageAccessMode.User)]
[StorageScope(VersionTag = "1.0.0")]
public interface IPrivateNote : IStoredContract<IPrivateNote>
{
    [SearchIndex] string Name { get; set; }
    int Score { get; set; }
}

[MessagePackObject(keyAsPropertyName: true, AllowPrivate = true)]
public sealed class PrivateNote : IPrivateNote
{
    public string Name { get; set; } = "";
    public int Score { get; set; }
    [IgnoreMember] public IObjectEnvelope<IPrivateNote>? Envelope { get; private set; }
}

internal sealed class DirectoryLogin(string user) : IClientCredentialsProvider, IClientAccountSession
{
    internal string? User { get; set; } = user;
    public ValueTask<AuthenticationCredentials> GetCredentialsAsync(CancellationToken token = default) =>
        ValueTask.FromResult(new AuthenticationCredentials("directory", "fixture-" + User));
    public ValueTask<AccountIdentity?> GetCurrentAccountAsync(CancellationToken token = default) =>
        ValueTask.FromResult(User is null ? null : new AccountIdentity(DirectoryAuthentication.Authority, User));
}

internal sealed class DirectoryAuthentication : IAuthenticationProvider
{
    public const string Authority = "directory.example.test";
    public bool RequiresDataIsolation => true;
    public bool Valid { get; set; } = true;

    public ValueTask<AuthenticatedIdentity> AuthenticateAsync(AuthenticationCredentials credentials, CancellationToken token = default)
    {
        if (credentials.Scheme != "directory") throw new UnauthorizedAccessException();
        var user = credentials.Secret switch
        {
            "fixture-alice" => "alice", "fixture-bob" => "bob", "fixture-carol" => "carol",
            _ => throw new UnauthorizedAccessException()
        };
        var account = new SecurityIdentity(Authority, user, new Dictionary<string, IReadOnlyCollection<string>>
        {
            ["Family"] = user == "carol" ? ["south"] : ["north"]
        });
        // The directory provides no JWT or claims. The account and grants come from its own data.
        return ValueTask.FromResult(new AuthenticatedIdentity(new ClaimsPrincipal(new ClaimsIdentity("directory")),
            DateTimeOffset.UtcNow.AddMinutes(5), "test-directory", account));
    }

    public ValueTask<bool> IsSessionValidAsync(AuthenticatedIdentity identity, CancellationToken token = default) =>
        ValueTask.FromResult(Valid && identity.SecurityIdentity?.Authority == Authority);
}
