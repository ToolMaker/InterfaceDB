// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Contracts;

/// <summary>
/// Store a string separately and decompress on demand through its interface.
/// Changing this attribute changes the contract schema. Use a new contract
/// version and migrate existing rows. Compression alone provides no secrecy.
/// </summary>
[AttributeUsage(AttributeTargets.Property, Inherited = true, AllowMultiple = false)]
public sealed class CompressedStorageFieldAttribute : Attribute;
