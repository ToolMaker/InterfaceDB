// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Contracts;

/// <summary>
/// Marks an interface property as an encrypted storage field.
/// Access through the InterfaceDB contract proxy decrypts on get and encrypts on set.
/// </summary>
[AttributeUsage(AttributeTargets.Property, Inherited = true, AllowMultiple = false)]
public sealed class EncryptedStorageFieldAttribute : Attribute
{
    public EncryptedStorageFieldAttribute(string profileName = "")
    {
        ProfileName = profileName;
    }

    public string ProfileName { get; }

    /// <summary>Opt in to keeping the first decrypted string on this reader's proxy until it
    /// is overwritten or collected. Disabled by default. Never caches mutable values.</summary>
    public bool CacheDecryptedString { get; init; }

    /// <summary>Allow an explicit SearchIndex on this field. Derived values will be
    /// searchable in authorized memory. Any persisted catalog requires protection.</summary>
    public bool AllowSearchIndex { get; init; }
}
