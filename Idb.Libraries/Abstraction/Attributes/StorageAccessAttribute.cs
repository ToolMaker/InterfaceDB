// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Contracts;

/// <summary>Data boundaries enforced by the authenticated host for a typed repository.</summary>
public enum StorageAccessMode
{
    User = 1,
    Membership = 2,
    Shared = 3
}

/// <summary>
/// Declares an authenticated repository's data boundary. User selects the signed-in account,
/// Membership a provider-assigned set such as Family, and Shared the authorized shared dataset.
/// Bind the interface on the server using ForContract. Standalone embedded files have no login.
/// </summary>
[AttributeUsage(AttributeTargets.Interface, AllowMultiple = false, Inherited = false)]
public sealed class StorageAccessAttribute : Attribute
{
    public StorageAccessMode Mode { get; }
    public string? Membership { get; }

    public StorageAccessAttribute(StorageAccessMode mode, string? membership = null)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        if (mode == StorageAccessMode.Membership ? string.IsNullOrWhiteSpace(membership) : membership is not null)
            throw new ArgumentException("Only membership access requires a membership name.", nameof(membership));
        Mode = mode;
        Membership = membership;
    }

    internal static StorageAccessAttribute? Resolve(Type contract)
    {
        var declarations = contract.GetInterfaces().Prepend(contract)
            .SelectMany(type => type.GetCustomAttributes(typeof(StorageAccessAttribute), inherit: false))
            .Cast<StorageAccessAttribute>().ToArray();
        if (declarations.Length == 0) return null;
        var first = declarations[0];
        if (declarations.Any(d => d.Mode != first.Mode || d.Membership != first.Membership))
            throw new InvalidOperationException("Inherited storage access declarations must agree.");
        return first;
    }
}
