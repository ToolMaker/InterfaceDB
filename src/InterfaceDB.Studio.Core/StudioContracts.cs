// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Security.Authentication;

namespace InterfaceDB.Tools.Designer.Workspace;

/// <summary>The complete surface consumed by the Razor components. No writers or credential access.</summary>
public interface IStudioClient
{
    ValueTask<StudioCatalogue> GetCatalogueAsync(CancellationToken cancellationToken = default);
    ValueTask<StudioPage> ReadPageAsync(string alias, int offset, CancellationToken cancellationToken = default);
}

/// <summary>Trusted host entry point. Supply only the identity produced by the authentication provider.</summary>
public interface IStudioHost
{
    StudioCatalogue GetCatalogue(AuthenticatedIdentity identity);
    ValueTask<StudioPage> ReadPageAsync(AuthenticatedIdentity identity, string alias, int offset, CancellationToken cancellationToken = default);
}

/// <summary>The caller's security boundary remains at the host. No physical paths, keys or identities on the wire.</summary>
public sealed record StudioCatalogue(DateTimeOffset ExpiresAt, StudioContract[] Contracts, StudioLink[] Links);
public sealed record StudioContract(string Alias, string Name, string Version, string Storage, string Access,
    bool CanRead, string[] Implementations, string[] BaseInterfaces, string[] Attributes, StudioField[] Fields);
public sealed record StudioField(string Name, string Type, string DeclaredBy, string[] Attributes,
    bool Encrypted, bool Visible);
public sealed record StudioLink(string Source, string SourceProperty, string Target, string TargetProperty);
public sealed record StudioPage(string Alias, int Offset, int? NextOffset, StudioRow[] Rows);
public sealed record StudioRow(StudioCell[] Cells);
public sealed record StudioCell(string Name, string? Value, StudioCell[]? Members = null)
{
    // Never emit values through incidental diagnostic formatting.
    public override string ToString() => Name;
}

public static class StudioLimits
{
    public const int PageSize = 20;
    public const int MaximumOffset = 1_000_000;
    public const int MaximumCharacters = 512;
    public const int MaximumMembersPerRow = 128;
    public const int MaximumDepth = 3;
    public const int MaximumPageCharacters = 100_000;

    public static bool ValidOffset(int offset) => offset is >= 0 and <= MaximumOffset && offset % PageSize == 0;
    public static bool ValidAlias(string? alias) => alias is { Length: > 0 and <= 96 }
        && alias.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');
}
