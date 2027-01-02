// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InterfaceDB.Networking.Tcp;
using InterfaceDB.Networking.Tcp.Protocol;
using InterfaceDB.Security.Authentication;

namespace InterfaceDB.Security.Authorization;

/// <summary>Server-owned authorization input. RequestedScope is an untrusted selector, never a grant.</summary>
public sealed record DataAccessContext(AuthenticatedIdentity? Identity, string StoreAlias,
    string? RequestedScope, EncodedStoreCapabilities RequiredCapabilities);

/// <summary>
/// Resolves and authorizes the data boundary for one registration. Return null to deny.
/// Called at admission and before every operation/notification; implementations must be thread-safe.
/// The returned scope must remain unchanged for the lifetime of a session.
/// </summary>
public interface IDataAccessPolicy
{
    DataAccessScope? Authorize(DataAccessContext context);
}

/// <summary>An immutable server-derived partition. Only its opaque identity is sent to clients.</summary>
public sealed record DataAccessScope
{
    public static DataAccessScope Unrestricted { get; } = new("");
    private DataAccessScope(string partition) => Partition = partition;
    internal string Partition { get; }
    public string Identity => Partition.Length == 0 ? "unrestricted-v1" : Partition;

    /// <summary>Authority and scope must come from trusted server policy or validated claims.</summary>
    public static DataAccessScope Partitioned(string authority, string scope)
    {
        var authBytes = ValidateAndCount(authority);
        var scopeBytes = ValidateAndCount(scope);
        var total = LengthPrefixSize(authBytes) + authBytes + LengthPrefixSize(scopeBytes) + scopeBytes;
        byte[]? rented = null;
        Span<byte> buffer = total <= 512
            ? stackalloc byte[512]
            : (rented = ArrayPool<byte>.Shared.Rent(total));
        try
        {
            var offset = WriteLengthPrefixedUtf8(buffer, authority, authBytes);
            offset += WriteLengthPrefixedUtf8(buffer[offset..], scope, scopeBytes);
            Span<byte> hash = stackalloc byte[32];
            SHA256.HashData(buffer[..offset], hash);
            return new(FormatPartition(hash));
        }
        finally
        {
            if (rented is not null)
            {
                rented.AsSpan(0, total).Clear();
                ArrayPool<byte>.Shared.Return(rented, clearArray: false);
            }
        }
    }

    private static int ValidateAndCount(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("A nonempty, bounded scope identity is required.");
        var count = Encoding.UTF8.GetByteCount(value);
        if (count > 4096)
            throw new ArgumentException("A nonempty, bounded scope identity is required.");
        return count;
    }

    private static int LengthPrefixSize(int byteCount) => byteCount < 0x80 ? 1 : 2;

    private static int WriteLengthPrefixedUtf8(Span<byte> destination, string value, int byteCount)
    {
        int offset = 0;
        uint v = (uint)byteCount;
        while (v >= 0x80)
        {
            destination[offset++] = (byte)(v | 0x80);
            v >>= 7;
        }
        destination[offset++] = (byte)v;
        offset += Encoding.UTF8.GetBytes(value, destination[offset..]);
        return offset;
    }

    private static string FormatPartition(ReadOnlySpan<byte> hash)
    {
        // "idbp1." (6) + 64 uppercase hex chars + "." (1) = 71 chars
        var state = (
            BinaryPrimitives.ReadUInt64BigEndian(hash),
            BinaryPrimitives.ReadUInt64BigEndian(hash[8..]),
            BinaryPrimitives.ReadUInt64BigEndian(hash[16..]),
            BinaryPrimitives.ReadUInt64BigEndian(hash[24..]));
        return string.Create(ScopedEncodedStore.PrefixBytes, state, static (chars, s) =>
        {
            "idbp1.".AsSpan().CopyTo(chars);
            WriteHex64(s.Item1, chars.Slice(6, 16));
            WriteHex64(s.Item2, chars.Slice(22, 16));
            WriteHex64(s.Item3, chars.Slice(38, 16));
            WriteHex64(s.Item4, chars.Slice(54, 16));
            chars[70] = '.';
        });
    }

    private static void WriteHex64(ulong value, Span<char> destination)
    {
        const string Hex = "0123456789ABCDEF";
        for (int i = 15; i >= 0; i--)
        {
            destination[i] = Hex[(int)(value & 0xF)];
            value >>= 4;
        }
    }
}

// Reserved for a policy that never partitions data. Keep this within the
// host trust boundary. External policies still receive conservative handling.
internal interface IUnrestrictedDataAccessPolicy : IDataAccessPolicy { }

/// <summary>Explicit no-op data policy. Transport authentication and alias authorization still apply.</summary>
public sealed class UnrestrictedDataAccessPolicy : IUnrestrictedDataAccessPolicy
{
    public static UnrestrictedDataAccessPolicy Instance { get; } = new();
    public DataAccessScope? Authorize(DataAccessContext context) =>
        context.RequestedScope is null ? DataAccessScope.Unrestricted : null;
}

/// <summary>Private data owned by the authenticated authority and stable account ID.</summary>
public sealed class SubjectDataAccessPolicy : IDataAccessPolicy
{
    public EncodedStoreCapabilities AllowedCapabilities { get; }
    public SubjectDataAccessPolicy(EncodedStoreCapabilities allowedCapabilities = EncodedStoreCapabilities.All)
        => AllowedCapabilities = allowedCapabilities;

    public DataAccessScope? Authorize(DataAccessContext context)
    {
        if (context.RequestedScope is not null || (context.RequiredCapabilities & ~AllowedCapabilities) != 0
            || context.Identity?.SecurityIdentity is not { } account) return null;
        return DataAccessScope.Partitioned(account.Authority, account.UserId);
    }
}

/// <summary>
/// Shared data for one group/account claim value. A configured group pins the registration;
/// otherwise the client must select a membership, or have exactly one membership.
/// Configure Keycloak's access-token mapper to emit this claim. No identity-provider calls are made.
/// </summary>
public sealed class ClaimDataAccessPolicy : IDataAccessPolicy
{
    private sealed record CachedAuthority(string Authority, string Serialized);
    private CachedAuthority? _cachedAuthority;
    public string ClaimType { get; }
    public string? Scope { get; }
    public EncodedStoreCapabilities AllowedCapabilities { get; }

    public ClaimDataAccessPolicy(string claimType, string? scope = null,
        EncodedStoreCapabilities allowedCapabilities = EncodedStoreCapabilities.All)
    {
        TransportValidation.ControlString(claimType, false);
        if (scope is not null) TransportValidation.ControlString(scope, false);
        ClaimType = claimType; Scope = scope; AllowedCapabilities = allowedCapabilities;
    }

    public DataAccessScope? Authorize(DataAccessContext context)
    {
        if ((context.RequiredCapabilities & ~AllowedCapabilities) != 0
            || context.Identity?.SecurityIdentity is not { } account
            || !account.Memberships.TryGetValue(ClaimType, out var memberships)) return null;
        var selected = Scope ?? context.RequestedScope ?? (memberships.Count == 1 ? SingleValue(memberships) : null);
        if (selected is null || (Scope is not null && context.RequestedScope is not null && context.RequestedScope != Scope)
            || !memberships.Contains(selected)) return null;
        // Structured authority keeps groups separate from user partitions and from other claim types/issuers.
        var cached = Volatile.Read(ref _cachedAuthority);
        string structuredAuthority;
        if (cached is not null && string.Equals(cached.Authority, account.Authority, StringComparison.Ordinal))
        {
            structuredAuthority = cached.Serialized;
        }
        else
        {
            structuredAuthority = JsonSerializer.Serialize(new[] { "claim-v1", account.Authority, ClaimType });
            Volatile.Write(ref _cachedAuthority, new(account.Authority, structuredAuthority));
        }
        return DataAccessScope.Partitioned(structuredAuthority, selected);
    }

    internal static string? SingleValue(IReadOnlyCollection<string> values)
    {
        foreach (var value in values) return value;
        return null;
    }
}

/// <summary>Composition adapter for application-specific roles/permissions and scope resolution.</summary>
public sealed class DelegateDataAccessPolicy(Func<DataAccessContext, DataAccessScope?> authorize) : IDataAccessPolicy
{
    private readonly Func<DataAccessContext, DataAccessScope?> _authorize = authorize ?? throw new ArgumentNullException(nameof(authorize));
    public DataAccessScope? Authorize(DataAccessContext context) => _authorize(context);
}
