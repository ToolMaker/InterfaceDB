// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Contracts;

namespace InterfaceDB.Repositories.Envelopes;

// Internal only. A staged envelope contains detached plaintext and must be sealed
// before it is exposed to a serializer, revision policy or cache.
internal interface IStagedEnvelopeLifecycle<T> where T : class, IStoredContract<T>
{
    IObjectEnvelope<T> Stage(T entity);
    void Seal(IObjectEnvelope<T> envelope);
}
