// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Tools.Designer.Analysis;
using InterfaceDB.Tools.Designer.Architecture;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;

namespace InterfaceDB.Tools.Designer;

public partial class InterfaceBrowser
{
    [Parameter, EditorRequired] public DesignNavigation Nav { get; set; } = default!;
    [Parameter] public EventCallback<DesignInterface> OnDraft { get; set; }
    [Parameter] public EventCallback OnHome { get; set; }
    [Parameter] public EventCallback OnChangeFolder { get; set; }
    [Parameter] public EventCallback OnNew { get; set; }

    private static readonly (string Name, string Icon)[] Tabs = [("Design", "design"), ("Architecture", "architecture"), ("C# source", "source"), ("Compare", "compare")];
    private ArchitecturePane? _architecture;
    private bool InArchitecture => _view == "Architecture" && !_summary;
    private SourceDesign Source => Nav.Source;
    private DesignInterface? Selected => Nav.Selected;
    private DesignField? _field;
    private DesignUsage? _usage;
    private string _view { get => Nav.View; set => Nav.View = value; }
    private string _drawer = "";
    private int _part;
    private bool _hideList, _hideInspector, _summary;
    private string? _notice;
    private HashSet<string> _duplicates = [];
    private ElementReference _review, _filter, _canvas, _results;
    private string? _revealed;
    private bool _focusSearch;
    private int? Highlight => _field is not null && _field.Source.File == Selected?.Parts[_part].File ? _field.Source.Line : null;
    private static string Pressed(bool value) => value ? "true" : "false";

    protected override void OnInitialized()
    {
        _duplicates = Source.Interfaces.GroupBy(i => i.Name).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (firstRender)
        {
            await _review.FocusAsync(preventScroll: true);
            if (Selected is not null && _view == "Design" && !Nav.HasZoom)
            {
                Nav.FitOnOpen(await Viewport.FitAsync(_canvas));
                if (Nav.Zoom != 100) StateHasChanged();
            }
        }
        if (InArchitecture) return;
        if (_focusSearch)
        {
            _focusSearch = false;
            await _filter.FocusAsync();
        }
        if ((!_hideList || _drawer == "show-list") && Selected != null && Selected.Id != _revealed)
        {
            _revealed = Selected.Id;
            await Viewport.RevealAsync(_results);
        }
    }

    private async Task Fit() => Nav.Zoom = await Viewport.FitAsync(_canvas);

    private void ToggleList()
    {
        _revealed = null;
        _hideList = !_hideList;
        _drawer = _drawer == "show-list" ? "" : "show-list";
    }

    private void ToggleInspector()
    {
        _hideInspector = !_hideInspector;
        _drawer = _drawer == "show-details" ? "" : "show-details";
    }

    private void CloseDrawer() => _drawer = "";
    private void HideDetails() { _hideInspector = true; CloseDrawer(); }
    private void ShowSummary() { _summary = !_summary; CloseDrawer(); }
    private void ChooseScope(string file) { Nav.Search = ""; Nav.Scope = file; ResetSelection(); }
    private void Filter(bool stored) { Nav.StoredOnly = stored; ResetSelection(); }
    private void Clear() { Nav.Reset(); ResetSelection(); }
    private void Move(int direction) { Nav.Move(direction); ResetSelection(); CloseDrawer(); }
    private void Select(string id) { Nav.Select(id); ResetSelection(); _view = "Design"; CloseDrawer(); }
    private void ChangeTab(string name)
    {
        if (_view == "Architecture") _revealed = null;
        _view = name;
        _summary = false;
        CloseDrawer();
    }

    private void ArchitectureChanged()
    {
        if (Nav.Architecture.Focus?.Type is { IsInterface: true } type && Selected?.Id != type.Id)
        {
            Nav.Select(type.Id);
            ResetSelection();
            _revealed = null;
        }
    }

    private void ResetSelection()
    {
        _part = 0;
        _usage = null;
        _field = null;
        _notice = null;
        _summary = false;
    }

    private void ShowField(DesignField field)
    {
        _field = field;
        _usage = null;
        _hideInspector = false;
        _drawer = "show-details";
    }

    private void Inspect(DesignUsage usage)
    {
        _usage = usage;
        _field = null;
        _hideInspector = false;
        _drawer = "show-details";
    }

    private void ShowHeader()
    {
        _usage = null;
        _field = null;
        _hideInspector = false;
        _drawer = "show-details";
    }

    private void ViewSource(CodeSite site)
    {
        if (Selected is null) return;
        if (_field?.OwnerId is { } ownerId && Selected.Id != ownerId && Nav.Find(ownerId) is { } parent)
        {
            Nav.Select(parent.Id);
            _usage = null;
        }
        _part = Math.Max(0, Array.FindLastIndex(Selected.Parts, p => p.File == site.File && p.Line <= site.Line));
        ChangeTab("C# source");
    }

    private Task CopySource() => Copy(Selected!.Parts[_part].Code, "C# copied");
    private Task CopyPath(string file) => Copy(Path.Combine(Source.Root, file), "Path copied");
    private async Task Copy(string value, string message)
    {
        try { await Platform.CopyAsync(value); _notice = message; }
        catch (Exception) { _notice = "Clipboard unavailable"; }
    }

    private void SearchKey(KeyboardEventArgs e)
    {
        if (e.Key == "Enter" && Nav.Visible.Length > 0) Select(Nav.Visible[0].Id);
        if (e.Key == "Escape") Nav.Search = "";
    }

    private void Shortcuts(KeyboardEventArgs e)
    {
        if (InArchitecture)
        {
            if (e.Key == "Escape") _architecture?.Escape();
            if (e.CtrlKey && e.Key.Equals("k", StringComparison.OrdinalIgnoreCase)) _architecture?.Search();
            return;
        }
        if (e.Key == "Escape") { _summary = false; CloseDrawer(); }
        if (e.CtrlKey && e.Key.Equals("k", StringComparison.OrdinalIgnoreCase))
        {
            _hideList = false;
            _drawer = "show-list";
            _revealed = null;
            _focusSearch = true;
        }
    }
}
