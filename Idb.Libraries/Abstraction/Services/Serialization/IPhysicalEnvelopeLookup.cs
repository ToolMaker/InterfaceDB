// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Repositories.Envelopes;

/// <summary>Optional exact-key membership lookup that does not materialize object payloads.</summary>
public interface IPhysicalEnvelopeLookup
{
    /// <summary>
    /// Checks the provider's current physical-key metadata, initializing it if needed.
    /// Logical group aliases must not be accepted. External changes follow the provider's
    /// normal metadata refresh policy; this is not a payload integrity check.
    /// </summary>
    ValueTask<bool> ExistsPhysicalAsync(string physicalKey, CancellationToken cancellationToken = default);
}
