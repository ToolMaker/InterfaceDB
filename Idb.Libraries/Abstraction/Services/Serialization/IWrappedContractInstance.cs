// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Repositories.Envelopes;

// Internal capability shared by adapters, indexes and cache policy. The backing
// implementation is for metadata/index discovery; caller reads use a materialized copy.
internal interface IWrappedContractInstance<TContract>
{
    TContract Implementation { get; }
    TContract CreateImplementationCopy();
}
