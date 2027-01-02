// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Development.Samples.TcpRepository;
using InterfaceDB.Networking.Tcp.Records;
using InterfaceDB.Security.Authorization;

namespace InterfaceDB.Development.Samples.TcpStore.Host;

/// <summary>Example only. One profile per authenticated subject. The host counts accepted saves.</summary>
internal sealed class ProfileWritePolicy : ITcpRecordWritePolicy<IExampleProfile>
{
    public bool PrepareSave(DataAccessContext context, string recordId, IExampleProfile? current, IExampleProfile candidate)
    {
        if (!Authorized(context, recordId) || string.IsNullOrWhiteSpace(candidate.DisplayName)
            || candidate.DisplayName.Length > 100 || candidate.DisplayName.Any(char.IsControl))
            return false;
        candidate.DisplayName = candidate.DisplayName.Trim();
        candidate.Counter = checked((current?.Counter ?? 0) + 1);
        return true;
    }

    public bool AllowDelete(DataAccessContext context, string recordId, IExampleProfile current)
        => Authorized(context, recordId);

    private static bool Authorized(DataAccessContext context, string recordId)
        => context.Identity?.SecurityIdentity is not null && recordId == "ExampleProfile";
}
