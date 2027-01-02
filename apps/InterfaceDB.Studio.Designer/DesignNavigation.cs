// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Tools.Designer.Analysis;
using InterfaceDB.Tools.Designer.Architecture;

namespace InterfaceDB.Tools.Designer;

public sealed class DesignNavigation
{
    private readonly Dictionary<string, DesignInterface> _lookup;
    private readonly HashSet<string> _primary;
    private readonly List<string> _history = [];
    private int _position = -1;
    private string _search = "", _scope = "", _project = "";
    private bool _stored;

    public SourceDesign Source { get; }
    public DesignInterface? Selected { get; private set; }
    public DesignInterface[] Visible { get; private set; } = [];
    public string[] Projects { get; private set; } = [];
    public bool CanGoBack => _position > 0;
    public bool CanGoForward => _position >= 0 && _position < _history.Count - 1;
    public string Search { get => _search; set { _search = value; Filter(); } }
    public string Scope { get => _scope; set { _scope = value; _project = ""; Filter(selectFirst: true, fallbackToAll: true); } }
    public string Project { get => _project; set { _project = value; Filter(selectFirst: true, fallbackToAll: true); } }
    public bool StoredOnly { get => _stored; set { _stored = value; Filter(selectFirst: true); } }
    public int InScope { get; private set; }
    public int StoredCount { get; private set; }
    private int? _zoom;
    public int Zoom { get => _zoom ?? 100; set => _zoom = value; }
    public bool HasZoom => _zoom.HasValue;
    public string View { get; set; } = "Design";
    private ArchitectureNavigation? _architecture;
    public ArchitectureNavigation Architecture => _architecture ??= new(Source, initialScope: Scope, initialLevel: ArchitectureLevel.Namespaces);

    public DesignNavigation(SourceDesign source, DesignNavigation? last = null)
    {
        Source = source;
        _lookup = source.Interfaces.ToDictionary(i => i.Id);
        _primary = source.Solutions.Where(s => Path.GetDirectoryName(s.File) == "")
            .SelectMany(s => s.Projects).ToHashSet(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        _stored = source.Interfaces.Any(i => i.Stored);
        if (last != null && last.Source.Entry == source.Entry)
        {
            _scope = source.Solutions.Any(s => s.File == last.Scope) ? last.Scope : "";
            _project = source.Projects.Contains(last.Project) ? last.Project : "";
            _search = last.Search;
            _stored = last.StoredOnly;
            View = last.View == "Architecture" ? last.View :
                source.Interfaces.Length == 0 || last.View == "Compare" && source.Interfaces.Length < 2 ? "Design" : last.View;
            if (last._architecture != null) _architecture = new(source, last._architecture);
            Zoom = last.Zoom;
            if (last.Selected is { } selected) Selected = _lookup.GetValueOrDefault(selected.Id);
        }
        Filter(selectFirst: true);
        if (_position < 0 && Selected != null) Record(Selected.Id);
    }

    public void Reset()
    {
        _scope = _search = _project = "";
        _stored = false;
        Filter(selectFirst: true);
    }

    // Avoid shrinking a large contract to unreadable text on first open. The Fit button
    // still allows an overview, and a user-selected zoom always survives rescan.
    public void FitOnOpen(int measured)
    {
        _zoom ??= measured is >= 90 and <= 100 ? measured : 100;
    }

    public void Select(string id)
    {
        if (!_lookup.TryGetValue(id, out var target) || Selected == target) return;
        Show(target);
        Record(id);
    }

    public void Move(int offset)
    {
        if (_position + offset < 0 || _position + offset >= _history.Count) return;
        _position += offset;
        Show(_lookup[_history[_position]]);
    }

    public DesignInterface? Find(string? id) => id == null ? null : _lookup.GetValueOrDefault(id);

    private void Show(DesignInterface target)
    {
        Selected = target;
        if (Visible.Contains(target)) return;
        _search = "";
        if (!target.Stored) _stored = false;
        if (target.Project != _project) _project = "";
        if (!Projects.Contains(target.Project)) _scope = "";
        Filter();
    }

    private void Record(string id)
    {
        if (_position < _history.Count - 1) _history.RemoveRange(_position + 1, _history.Count - _position - 1);
        _history.Add(id);
        if (_history.Count > 100) _history.RemoveAt(0);
        _position = _history.Count - 1;
    }

    private void Filter(bool selectFirst = false, bool fallbackToAll = false)
    {
        var solution = Source.Solutions.FirstOrDefault(s => s.File == _scope);
        var comparison = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var members = solution?.Projects.ToHashSet(comparison);
        var choices = Source.Interfaces.Where(i => members == null || members.Contains(i.Project)).ToArray();
        Projects = [.. choices.Select(i => i.Project).Distinct().OrderBy(Path.GetFileNameWithoutExtension)];
        var candidates = choices.Where(i => _project.Length == 0 || i.Project == _project).ToArray();
        StoredCount = candidates.Count(i => i.Stored);
        InScope = candidates.Length;
        if (fallbackToAll && InScope > 0 && StoredCount == 0) _stored = false;
        var terms = _search.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Visible = [.. candidates.Where(i => (!_stored || i.Stored) && terms.All(term => Matches(i, term)))
            .OrderByDescending(i => terms.Length > 0 && i.Name.Equals(_search.Trim(), StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(i => _primary.Contains(i.Project))];
        if (Selected is null || selectFirst && !Visible.Contains(Selected))
        {
            Selected = Visible.FirstOrDefault();
            if (Selected is not null) Record(Selected.Id);
        }
    }

    private static bool Matches(DesignInterface item, string term)
    {
        bool Has(string value) => value.Contains(term, StringComparison.OrdinalIgnoreCase);
        return Has(item.QualifiedName) || Has(item.DisplayName) || Has(item.ProjectName) || item.Version is { } version && Has(version)
            || item.Fields.Any(f => Has(f.Name) || Has(f.Type) || f.Attributes.Any(Has))
            || item.Bases.Any(Has) || item.OtherMembers.Any(Has) || item.Usages.Any(u => Has(u.Name))
            || item.Attributes.Any(Has) || item.Parts.Any(p => Has(p.File));
    }
}

public sealed record DeclarationChange(string Name, string[] Left, string[] Right)
{
    public static DeclarationChange[] Compare(DesignInterface left, DesignInterface right)
    {
        var differences = new List<DeclarationChange>();
        Add("Attributes", left.Attributes, right.Attributes);
        Add("Base interfaces", left.Bases, right.Bases);
        Add("Other members", left.OtherMembers, right.OtherMembers);
        return [.. differences];

        void Add(string name, string[] before, string[] after)
        {
            var removed = before.Except(after).ToArray();
            var added = after.Except(before).ToArray();
            if (removed.Length > 0 || added.Length > 0) differences.Add(new(name, removed, added));
        }
    }
}

public sealed record FieldChange(string Kind, string Name, DesignField? Left, DesignField? Right)
{
    public static FieldChange[] Compare(DesignInterface left, DesignInterface right)
    {
        var before = left.Fields.DistinctBy(f => f.Name).ToDictionary(f => f.Name);
        var after = right.Fields.DistinctBy(f => f.Name).ToDictionary(f => f.Name);
        return [.. before.Keys.Union(after.Keys).Select(name =>
        {
            var a = before.GetValueOrDefault(name);
            var b = after.GetValueOrDefault(name);
            var kind = a is null ? "Added" : b is null ? "Removed" :
                a.Type == b.Type && a.Accessors == b.Accessors && a.Index == b.Index && a.Encrypted == b.Encrypted &&
                a.Attributes.SequenceEqual(b.Attributes) ? "Same" : "Changed";
            return new FieldChange(kind, name, a, b);
        })];
    }
}
