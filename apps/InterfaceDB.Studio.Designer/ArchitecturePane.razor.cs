// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;

namespace InterfaceDB.Tools.Designer.Architecture;

public partial class ArchitecturePane
{
    [Parameter, EditorRequired] public ArchitectureNavigation Nav { get; set; } = default!;
    [Parameter, EditorRequired] public string Root { get; set; } = "";
    [Parameter] public EventCallback<string> OnDesign { get; set; }
    [Parameter] public EventCallback OnChange { get; set; }

    private ElementReference _search, _dialog;
    private NamespaceExplorer? _explorer;
    private bool _focusSearch, _focusDetails, _drawer, _hidden;
    private string _query = "";
    private int _limit = 80;
    private MapArrow? _inspect;
    private bool _isList => Nav.Location.Level == ArchitectureLevel.Connections;
    private string _target => Nav.Projects ? "project" : "type";
    private string ScopeName => Nav.Solution.Length == 0 ? "Entire folder" : Path.GetFileName(Nav.Solution);
    private string ProjectName => Nav.ProjectList.FirstOrDefault(n => n.Project == Nav.Location.Project)?.Name ?? ScopeName;
    private string LevelName => Nav.Projects ? "Project map" : _isList ? "Connections" :
        Nav.NamespaceMap ? "Namespace map" : Nav.Namespaces ? "Type map" : "Interface map";
    private string MapTitle => Nav.Grouped && Nav.NamespaceMap ? $"{Nav.Nodes.Length} branches · {Nav.SelectedNamespaces.Length} namespaces" :
        !Nav.ScopeActive || Nav.Location.Project != null ? ProjectName :
        Nav.SelectedNamespaces.Length == 1 ? Nav.SelectedNamespaces[0].FullName : $"{Nav.SelectedNamespaces.Length} namespaces";
    private bool HasFilters => Nav.ScopeActive || Nav.Solution.Length > 0 || !Nav.IncludeTests || Nav.InterfacePairs || !Nav.ByContract ||
        Nav.Location.Project != null || !RelationshipDisplay.Kinds.All(Nav.Enabled);
    private string ProjectFilter
    {
        get => Nav.Location.Project == null ? "" : MapNode.ProjectKey(Nav.Location.Project);
        set => Nav.Go(new(Nav.Location.Level, null, Nav.ProjectList.FirstOrDefault(p => p.Key == value)?.Project));
    }

    private MapNode[] Results()
    {
        var terms = _query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var items = Nav.Nodes.Where(n => terms.All(t =>
            n.Name.Contains(t, StringComparison.OrdinalIgnoreCase) || n.Title.Contains(t, StringComparison.OrdinalIgnoreCase)));
        return [.. items.OrderByDescending(n => n.Name.Equals(_query.Trim(), StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(n => n.Type is { IsInterface: true }).ThenByDescending(n => Nav.Degree.GetValueOrDefault(n.Key))
            .ThenBy(n => n.Name, StringComparer.OrdinalIgnoreCase)];
    }

    public void TogglePanel() { _hidden = !_hidden; _drawer = !_drawer; StateHasChanged(); }
    public void Search()
    {
        if (_inspect != null) return;
        if (Nav.Namespaces)
        {
            _drawer = false;
            _explorer?.Search();
        }
        else { _drawer = true; _hidden = false; _focusSearch = true; }
        StateHasChanged();
    }
    public void Escape()
    {
        if (_inspect != null) _inspect = null;
        else if (Nav.Namespaces && _explorer?.Escape() == true) return;
        else if (_query != "") ClearSearch();
        else _drawer = false;
        StateHasChanged();
    }
    public async Task ChangeLevel(ArchitectureLevel level)
    {
        if (level == ArchitectureLevel.Namespaces)
        {
            _explorer?.Reveal();
            Nav.Browse(Nav.Namespaces ? null : Nav.LastBrowse);
        }
        else Nav.Go(new(level));
        await Navigated();
    }
    private async Task Browse(string? path)
    {
        Nav.Browse(path);
        _explorer?.Reveal();
        await Navigated();
    }
    private async Task RemovePick(NamespacePick pick)
    {
        Nav.SelectNamespace(pick.Branch.Path, false, pick.DirectOnly);
        await Changed();
    }
    private async Task ClearPicks()
    {
        Nav.ClearNamespaces();
        await Changed();
    }
    public async Task Move(int delta) { Nav.Move(delta); await Navigated(); }
    public async Task OpenType(string id) { Nav.OpenType(id); await Navigated(); }
    private async Task Open(MapNode node) { Nav.Open(node); await Navigated(); }
    private async Task OpenProject(MapNode project)
    {
        Nav.Go(new(ArchitectureLevel.Interfaces, Project: project.Project));
        await Navigated();
    }
    private async Task ListFocus()
    {
        Nav.ListCurrent();
        await Navigated();
    }
    private async Task Overview()
    {
        Nav.Go(Nav.Location with { Focus = null });
        await Navigated();
    }
    private async Task Navigated()
    {
        _drawer = false;
        ClearSearch();
        await Changed();
    }
    private async Task Changed()
    {
        _inspect = null;
        await OnChange.InvokeAsync();
    }
    private void ClearSearch() { _query = ""; _limit = 80; }
    private async Task Reset()
    {
        Nav.ClearNamespaces();
        Nav.Solution = "";
        Nav.IncludeTests = true;
        Nav.IncludeUnlinked = false;
        Nav.ByContract = true;
        Nav.InterfacePairs = false;
        Nav.ShowAll(true);
        await ChangeLevel(Nav.Location.Level);
    }
    private void Inspect(MapArrow arrow) { _inspect = arrow; _focusDetails = true; _drawer = false; }
    private async Task OnSearch(KeyboardEventArgs e)
    {
        if (e.Key == "Enter" && Results().FirstOrDefault() is { } node) await Open(node);
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (_focusSearch)
        {
            _focusSearch = false;
            await _search.FocusAsync();
        }
        if (_focusDetails && _inspect != null)
        {
            _focusDetails = false;
            await _dialog.FocusAsync(preventScroll: true);
        }
    }
}
