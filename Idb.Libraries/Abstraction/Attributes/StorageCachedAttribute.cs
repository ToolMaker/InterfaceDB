// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Contracts;

/// <summary>
/// Marks a concrete storage implementation as eligible for retaining object instances in the envelope cache.
/// Envelope metadata remains cached regardless of this attribute.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = true, AllowMultiple = false)]
public sealed class StorageCachedAttribute : Attribute;
