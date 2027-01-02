// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Contracts;

/// <summary>
/// Marks a storage contract interface as requiring encrypted repository storage.
/// The repository must be configured with a non-default encryption provider.
/// </summary>
[AttributeUsage(AttributeTargets.Interface, Inherited = false, AllowMultiple = false)]
public sealed class EncryptedStorageAttribute : Attribute
{
    public EncryptedStorageAttribute(string profileName = "")
    {
        ProfileName = profileName;
    }

    public string ProfileName { get; }
}
