// Copyright (c) 2026 Ernie Gunning.
//
// Licensed under the MIT License.
// See LICENSES/MIT.txt in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Globalization;
using InterfaceDB.Networking.Routing;

namespace InterfaceDB.Development.Samples.Networking;

// Input data for a repeatable simulation. A live deployment uses its own probe or echo channel.
internal sealed class TraceProbe : IRouteProbe
{
    internal static readonly string[] Hosts = ["ZA", "EU", "US", "AS", "middle"];

    // Rows are player regions. Columns are host regions. Values are hypothetical RTTs in ms.
    private static readonly int[,] Delays =
    {
        {  10, 300, 315, 245, 165 },
        { 173,  24, 125, 174, 130 },
        { 269, 155,  16, 220, 195 },
        { 220, 178, 218,  16, 188 }
    };

    public ValueTask<PathMeasurement?> MeasureAsync(NetworkRoute route, long requiredKbps, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (route.Flow.Stream == "placement")
        {
            var player = int.Parse(route.Flow.Source.AsSpan(1), CultureInfo.InvariantCulture);
            var host = Array.IndexOf(Hosts, route.Flow.Destination);
            var ms = Delays[player / 25, host] +
                (player < 25 && host == 1 ? player % 2 * 50 : player % 5 * 2);
            return ValueTask.FromResult<PathMeasurement?>(new(TimeSpan.FromMilliseconds(ms), TimeSpan.Zero, 0, 1000));
        }

        var batch = route.Flow.Stream == "batch";
        var delay = route.NextHop switch { "peer" => 12, "edge" => 48, _ => batch ? 350 : 92 };
        return ValueTask.FromResult<PathMeasurement?>(new(TimeSpan.FromMilliseconds(delay), TimeSpan.Zero,
            0, batch ? 64 : 1000, route.IsDirect ? 0 : 1));
    }
}
