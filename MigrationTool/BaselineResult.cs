namespace InterfaceDB.Tools.Migrations.Baselines;

public sealed record BaselineResult(string NewVersion, string? PreviousVersion, string Namespace);

