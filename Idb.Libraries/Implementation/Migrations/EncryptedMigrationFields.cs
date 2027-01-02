// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Reflection;
using InterfaceDB.Security.Encryption;
using InterfaceDB.Serialization;

namespace InterfaceDB.Contracts.Migrations;

internal static class EncryptedMigrationFields
{
    internal static void Restore(IMigration migration, IDictionary<string, EncryptedFieldValue>? fields, IEncryptor encryptor,
        byte[]? recordContext, IFieldValueCodec fieldValues, StorageCompressionOptions? compression = null)
    {
        if (fields is not { Count: > 0 }) return;
        var table = StorageFieldMap.FromWire(fields);
        var strings = new StringFieldCodec(compression);

        // Use only properties declared by the registered migration type and its interfaces.
        // Persisted type-name metadata must never select a runtime type for deserialization.
        var type = migration.GetType();
        var properties = type.GetProperties(BindingFlags.Instance | BindingFlags.Public)
            .Concat(type.GetInterfaces().SelectMany(static contract => contract.GetProperties()))
            .Where(static property => property.GetIndexParameters().Length == 0
                && property.GetMethod is { IsPublic: true }
                && property.SetMethod is { IsPublic: true })
            .ToLookup(static property => property.Name, StringComparer.Ordinal);
        PropertyInfo Resolve(string name, bool raw)
        {
            var candidates = properties[name].ToArray();
            if (candidates.Length == 0
                || candidates.Select(static property => property.PropertyType).Distinct().Count() != 1
                || candidates.Select(property => ResolveSetter(type, property)).Distinct().Count() != 1)
            {
                throw new InvalidDataException(
                    $"Encrypted source field '{name}' requires an unambiguous writable property on migration '{type.FullName}'.");
            }
            if (raw && (candidates[0].PropertyType != typeof(string)
                || candidates.Any(p => p.IsDefined(typeof(EncryptedStorageFieldAttribute)))
                || !candidates.Any(p => p.IsDefined(typeof(CompressedStorageFieldAttribute)))))
                throw new InvalidDataException("Unprotected source strings require an explicit matching migration declaration.");
            return candidates[0];
        }

        if (table is IStorageStringFrames map)
            foreach (var (name, bytes) in map.Strings)
                Resolve(name, raw: true).SetValue(migration, fieldValues.Decode(typeof(string), strings.Unpack(bytes)));

        if (table.Count == 0) return;
        if (encryptor is not IContextualEncryptor contextual || recordContext is null)
            throw new InvalidDataException("Encrypted migration fields require the source record context.");
        foreach (var field in table)
        {
            var property = Resolve(field.Key, raw: false);
            if (field.Value?.Ciphertext is not { Length: > 0 } ciphertext)
                throw new InvalidDataException($"Encrypted source field '{field.Key}' has no ciphertext.");

            // Restore under the SOURCE record context before Up() changes fields or identity.
            var plain = StorageFieldEncryption.Decrypt(contextual, ciphertext, StorageFieldEncryption.Context(recordContext, field.Key));
            if (field.Value.PropertyTypeName == StorageFieldMap.ProtectedString && property.PropertyType != typeof(string))
                throw new InvalidDataException("A compressed source field must be a string.");
            var value = fieldValues.Decode(property.PropertyType,
                field.Value.PropertyTypeName == StorageFieldMap.ProtectedString ? strings.Unpack(plain) : plain);
            property.SetValue(migration, value);
        }
    }

    private static MethodInfo ResolveSetter(Type implementationType, PropertyInfo property)
    {
        var setter = property.SetMethod!;
        if (property.DeclaringType!.IsInterface)
        {
            var map = implementationType.GetInterfaceMap(property.DeclaringType);
            setter = map.TargetMethods[Array.IndexOf(map.InterfaceMethods, setter)];
        }
        return setter.GetBaseDefinition();
    }

}
