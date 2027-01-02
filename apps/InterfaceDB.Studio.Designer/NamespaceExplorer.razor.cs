// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;

namespace InterfaceDB.Tools.Designer.Architecture;

public partial class NamespaceExplorer
{
    [Parameter, EditorRequired] public ArchitectureNavigation Nav { get; set; } = default!;
    [Parameter] public EventCallback OnChange { get; set; }
    [Parameter] public EventCallback<string> OnDesign { get; set; }
    [Parameter] public EventCallback<string> OpenType { get; set; }

    private const int PageSize = 80;
    private ElementReference _search;
    private int _limit = PageSize;
    private string _query = "";
    private string? _lastPath;
    private bool _collapsed, _expanded, _focus;
    private bool Collapsed => _collapsed && Nav.ScopeActive;

    private static string IncludeLabel(NamespaceBranch branch) => $"Include {branch.FullName} and all descendants";
    private static string Count(int count, string name) => count == 1 ? $"1 {name}" : $"{count:N0} {name}s";

    private NamespaceBranch[] Matches()
    {
        var term = _query.Trim();
        if (term == "") return Nav.Browsing?.Children ?? Nav.Tree.Roots;
        return [.. Nav.Tree.All.Where(b => b.FullName.Contains(term, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(b => b.Name.Equals(term, StringComparison.OrdinalIgnoreCase))];
    }

    private async Task Drill(string? path)
    {
        Clear();
        Nav.Browse(path);
        await OnChange.InvokeAsync();
    }

    private async Task Mark(NamespaceBranch item, bool value, bool directOnly = false)
    {
        Nav.SelectNamespace(item.Path, value, directOnly);
        _expanded = false;
        await OnChange.InvokeAsync();
    }

    public void Reveal()
    {
        _collapsed = false;
        Clear();
        StateHasChanged();
    }

    public void Search() { _focus = true; Reveal(); }
    public bool Escape()
    {
        if (_query == "" && !_expanded) return false;
        if (_query != "") Clear();
        else _expanded = false;
        StateHasChanged();
        return true;
    }

    private void Toggle() { _collapsed = !Collapsed; _expanded = false; }
    private void Restart() => _limit = PageSize;
    private void Clear() { _query = ""; Restart(); }
    private async Task KeyDown(KeyboardEventArgs e)
    {
        if (e.Key == "Enter" && _query.Trim().Length > 0 && Matches().FirstOrDefault() is { } item)
            await Drill(item.Path);
    }

    protected override void OnParametersSet()
    {
        if (_lastPath != Nav.Location.Browse)
        {
            _lastPath = Nav.Location.Browse;
            _collapsed = false;
            Clear();
        }
        if (!Nav.ScopeActive) _expanded = _collapsed = false;
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!_focus) return;
        _focus = false;
        await _search.FocusAsync();
    }
}
