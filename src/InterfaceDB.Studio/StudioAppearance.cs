namespace InterfaceDB.Tools.Designer.Workspace;

public enum StudioColorMode { Light, Dark, System }

public enum StudioAccent { Teal, Blue, Violet, Rose, Amber, Forest }

/// <summary>A presentation preference, independent of the workspace, credentials and repository.</summary>
public readonly record struct StudioAppearance(StudioColorMode Mode, StudioAccent Accent)
{
    public static StudioAppearance Default => new(StudioColorMode.Light, StudioAccent.Teal);
}
