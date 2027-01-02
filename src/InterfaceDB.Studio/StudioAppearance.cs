// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

namespace InterfaceDB.Tools.Designer.Workspace;

public enum StudioColorMode { Light, Dark, System }

public enum StudioAccent { Teal, Blue, Violet, Rose, Amber, Forest }

/// <summary>A presentation preference, independent of the workspace, credentials and repository.</summary>
public readonly record struct StudioAppearance(StudioColorMode Mode, StudioAccent Accent)
{
    public static StudioAppearance Default => new(StudioColorMode.Light, StudioAccent.Teal);
}
