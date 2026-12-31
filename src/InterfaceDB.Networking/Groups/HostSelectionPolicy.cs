using System.Collections.Immutable;

namespace InterfaceDB.Networking.Routing.Groups;

internal sealed class HostSelectionPolicy(GroupingOptions options) : IHostSelectionPolicy
{
    public string Select(ImmutableArray<string> members, IReadOnlyList<HostCandidate> candidates,
        GroupSession? previous, long tick)
    {
        TimeSpan Primary(HostCandidate host) => options.Objective == PlacementObjective.LowestMeanRtt
            ? host.Delay.MeanRtt : host.Delay.WorstRtt;

        var best = candidates.OrderBy(Primary).ThenBy(c => c.Delay.WorstRtt)
            .ThenBy(c => c.Delay.MeanRtt).ThenBy(c => c.Delay.Spread)
            .ThenBy(c => c.WorstLoss).ThenBy(c => c.WorstJitter)
            .ThenByDescending(c => c.RemainingKbps)
            .ThenBy(c => c.HostId, StringComparer.Ordinal).First();
        if (previous != null && candidates.FirstOrDefault(c => c.HostId == previous.HostId) is { } incumbent &&
            (tick - previous.StartedAtTick < options.MinimumResidenceTicks ||
             Primary(incumbent) - Primary(best) < options.MinimumHostImprovement))
            return incumbent.HostId;
        return best.HostId;
    }
}
