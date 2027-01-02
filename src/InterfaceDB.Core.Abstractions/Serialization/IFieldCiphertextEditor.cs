// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;
using InterfaceDB.Serialization;

namespace InterfaceDB.Security.Encryption;

// The binary codec can preserve unknown entity/extension bytes when changing the encrypted field map.
// Other codecs must prove they round-trip the original bytes before editing that map.
internal interface IFieldCiphertextEditor<T> where T : class, IStoredContract<T>
{
    IObjectEnvelope<T> ReadComplete(byte[] data);
    byte[] Edit(byte[] data, IDictionary<string, EncryptedFieldValue> fields, bool replace);
}
