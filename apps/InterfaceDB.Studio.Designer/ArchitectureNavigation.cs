// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Tools.Designer.Analysis;

namespace InterfaceDB.Tools.Designer.Architecture;

public enum ArchitectureLevel { Namespaces, Projects, Interfaces, Connections }
public sealed record ArchitectureLocation(ArchitectureLevel Level, string? Focus = null, string? Project = null,
    bool FromGroupMap = false, string? Browse = null);
public sealed record ArchitectureEvidence(ArchitectureType Owner, RelationshipSite Site);
public sealed record ArchitectureConnection(ArchitectureType From, ArchitectureType To, RelationshipKind Kind,
    ArchitectureEvidence[] Evidence);

public sealed record MapNode(string Key, string Name, string Project, ArchitectureType? Type, int Interfaces, int Implementations)
{
    public string? NamespacePath { get; init; }
    public int NamespaceCount { get; init; }
    public bool IsNamespace => NamespacePath != null;
    public bool IsProject => Type == null && !IsNamespace;
    public bool IsGroup => Type == null;
    public string InterfaceLabel => Interfaces == 1 ? "1 interface" : $"{Interfaces:N0} interfaces";
    public string Detail => Type is { } type ? type.ProjectName :
        $"{InterfaceLabel} · {(Implementations == 1 ? "1 other type" : $"{Implementations:N0} other types")}";
    public string Title => Type != null ? $"{Type.FullName} · {Type.ProjectName}" : Project.Length > 0 ? Project : Name;
    public static string ProjectKey(string project) => "project:" + project;
    public static string NamespaceKey(string path) => "namespace:" + path;
}

public sealed record MapArrow(MapNode From, MapNode To, ArchitectureConnection[] Connections)
{
    public RelationshipKind? SingleKind { get; } = Connections.All(c => c.Kind == Connections[0].Kind) ? Connections[0].Kind : null;
    public int SiteCount { get; } = Connections.Sum(c => c.Evidence.Length);
}

/// <summary>Session state for exploring a scan. No filters here change the source index or the Design list.</summary>
public sealed class ArchitectureNavigation
{
    private static readonly StringComparer FileNames = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private readonly string _entry;
    private readonly ArchitectureGraph _graph;
    private readonly NamespaceTree _catalog;
    private readonly NamespaceSelection _selection;
    private ArchitectureType[] _scopeTypes = [];
    private readonly Dictionary<string, ArchitectureType> _byId;
    private readonly List<ArchitectureLocation> _history = [];
    private readonly HashSet<RelationshipKind> _enabled = [.. Enum.GetValues<RelationshipKind>()];
    private int _position;
    private string _solution = "";
    private bool _tests = true, _byContract = true, _interfacePairs;
    private bool _betweenNamespaces;
    private bool _groupBranches;
    private readonly Dictionary<string, string> _branchFor = new(StringComparer.Ordinal);
    private Dictionary<string, MapNode> _nodes = [];
    private ArchitectureConnection[] _candidates = [];

    public SourceSolution[] Solutions { get; }
    public bool CanChooseSolution { get; }
    public ArchitectureLocation Location => _history[_position];
    public bool Projects => Location.Level == ArchitectureLevel.Projects;
    public bool Namespaces => Location.Level == ArchitectureLevel.Namespaces;
    public bool NamespaceMap => Namespaces && SelectedNamespaces.Length > 1;
    public bool Groups => Projects || NamespaceMap;
    public bool SourceCalls => Namespaces || Projects || Location.FromGroupMap;
    public NamespaceTree Tree { get; private set; }
    public NamespaceBranch? Browsing => Tree.Find(Location.Browse);
    public string? LastBrowse { get; private set; }
    public bool ScopeActive => _selection.Selected.Count > 0;
    public NamespaceBranch[] SelectedNamespaces { get; private set; } = [];
    public NamespacePick[] Selections { get; private set; } = [];
    public bool Includes(string path) => _selection.Selected.Contains(path);
    public BranchCheck Check(NamespaceBranch branch) => _selection.Check(branch);
    public bool CanFocus(ArchitectureType type) => !ScopeActive || Includes(type.Namespace);
    public MapNode? Focus => Location.Focus is { } key ? _nodes.GetValueOrDefault(key) : null;
    public bool CanBack => _position > 0;
    public bool CanForward => _position + 1 < _history.Count;
    public string Solution { get => _solution; set { _solution = value; RefreshScope(); } }
    public bool IncludeTests { get => _tests; set { _tests = value; RefreshScope(); } }
    public bool IncludeUnlinked { get; set; }
    public bool BetweenNamespaces { get => _betweenNamespaces; set { _betweenNamespaces = value; Rebuild(); } }
    public bool GroupBranches { get => _groupBranches; set { _groupBranches = value; Rebuild(); } }
    public bool CanGroupBranches { get; private set; }
    public bool Grouped => CanGroupBranches && GroupBranches;
    public bool ByContract { get => _byContract; set { _byContract = value; Rebuild(); } }
    public bool InterfacePairs { get => _interfacePairs; set { _interfacePairs = value; Rebuild(); } }
    public bool HasTests { get; }
    public int InterfaceCount { get; private set; }
    public MapNode[] ProjectList { get; private set; } = [];
    public MapNode[] Nodes { get; private set; } = [];
    public MapNode[] LinkedNodes { get; private set; } = [];
    public MapNode[] MapNodes => IncludeUnlinked || LinkedNodes.Length == 0 ? Nodes : LinkedNodes;
    public MapArrow[] Arrows { get; private set; } = [];
    public ArchitectureConnection[] Connections { get; private set; } = [];
    public IReadOnlyDictionary<RelationshipKind, int> Counts { get; private set; } = new Dictionary<RelationshipKind, int>();
    public IReadOnlyDictionary<string, int> Degree { get; private set; } = new Dictionary<string, int>();
    public int InternalCount { get; private set; }
    public bool AnyEnabled => _enabled.Count > 0;
    public bool Enabled(RelationshipKind kind) => _enabled.Contains(kind);

    public ArchitectureNavigation(SourceDesign source, ArchitectureNavigation? previous = null, string initialScope = "",
        ArchitectureLevel initialLevel = ArchitectureLevel.Projects)
    {
        _entry = source.Entry;
        if (previous != null && !FileNames.Equals(_entry, previous._entry)) previous = null;
        _graph = Disambiguate(source.Architecture);
        _byId = _graph.Types.Concat(_graph.OtherTypes).ToDictionary(t => t.Id);
        Tree = _catalog = new(_byId.Values, _graph.Declarations);
        _selection = new(_catalog, previous?._selection);
        Selections = [.. _selection.Picks(_catalog)];
        LastBrowse = previous?.LastBrowse;
        Solutions = source.Solutions;
        CanChooseSolution = source.Entry == source.Root && Solutions.Length > 0;
        HasTests = _byId.Values.Any(t => IsTest(t.Project)) || _graph.Declarations.Any(n => IsTest(n.Project));
        if (previous != null)
        {
            _tests = previous.IncludeTests;
            IncludeUnlinked = previous.IncludeUnlinked;
            _byContract = previous.ByContract;
            _interfacePairs = previous.InterfacePairs;
            _betweenNamespaces = previous.BetweenNamespaces;
            _groupBranches = previous.GroupBranches;
            _enabled = [.. previous._enabled];
            initialScope = previous.Solution;
        }
        _solution = Solutions.Any(s => s.File == initialScope) ? initialScope : "";
        _history.Add(previous?.Location ?? new(initialLevel));
        RefreshScope();
    }

    public void Browse(string? path) => Go(new(ArchitectureLevel.Namespaces, Browse: path));

    public void SelectNamespace(string path, bool include, bool directOnly = false)
    {
        if (_catalog.Find(path) is not { } branch || directOnly && !branch.HasContent) return;
        if (!ScopeActive && include) IncludeUnlinked = true;
        _selection.Set(_catalog, branch, include, directOnly);
        Selections = [.. _selection.Picks(_catalog)];
        if (!ScopeActive) IncludeUnlinked = _betweenNamespaces = _groupBranches = false;
        if (Namespaces) _history[_position] = Location with { Focus = null };
        Rebuild();
    }

    public void ClearNamespaces()
    {
        _selection.Clear();
        _betweenNamespaces = false;
        _groupBranches = false;
        Selections = [];
        IncludeUnlinked = false;
        if (Namespaces) _history[_position] = Location with { Focus = null };
        Rebuild();
    }

    public void Toggle(RelationshipKind kind)
    {
        if (!_enabled.Remove(kind)) _enabled.Add(kind);
        Apply();
    }

    public void ShowAll(bool enabled)
    {
        _enabled.Clear();
        if (enabled) _enabled.UnionWith(Enum.GetValues<RelationshipKind>());
        Apply();
    }

    public void Only(RelationshipKind kind)
    {
        _enabled.Clear();
        _enabled.Add(kind);
        Apply();
    }

    public void Open(MapNode node)
    {
        if (node.IsProject) Go(new(ArchitectureLevel.Projects, node.Key));
        else if (node.IsNamespace) Go(new(ArchitectureLevel.Namespaces, node.Key, Browse: node.NamespacePath));
        else OpenType(node.Key);
    }

    public void OpenType(string id)
    {
        if (!_byId.TryGetValue(id, out var type) || !CanFocus(type)) return;
        if (!type.IsInterface) _interfacePairs = false;
        if (!_tests && IsTest(type.Project)) IncludeTests = true;
        if (_solution.Length != 0 && !Solutions.Any(s => s.File == _solution && s.Projects.Contains(type.Project, FileNames)))
            Solution = "";
        Go(new(ArchitectureLevel.Interfaces, id, Location.Project == type.Project ? type.Project : null));
    }

    public void Go(ArchitectureLocation next)
    {
        var before = Location;
        if (Location != next)
        {
            if (CanForward) _history.RemoveRange(_position + 1, _history.Count - _position - 1);
            _history.Add(next);
            if (_history.Count > 80) _history.RemoveAt(0);
            _position = _history.Count - 1;
        }
        Arrived(before);
    }

    public void Move(int delta)
    {
        if (_position + delta < 0 || _position + delta >= _history.Count) return;
        var before = Location;
        _position += delta;
        Arrived(before);
    }

    private void Arrived(ArchitectureLocation before)
    {
        // Pure browsing must not redraw, recenter or reset a zoomed selection.
        if (Namespaces && before.Level == Location.Level && before.Focus == null && Location.Focus == null &&
            (Location.Browse == null || Browsing != null)) LastBrowse = Location.Browse;
        else Rebuild();
    }

    public void ListCurrent() => Go(new(ArchitectureLevel.Connections, Location.Focus, Location.Project, SourceCalls, Location.Browse));

    private static ArchitectureGraph Disambiguate(ArchitectureGraph graph)
    {
        var labels = new Dictionary<string, string>();
        var duplicateProjects = graph.Types.Concat(graph.OtherTypes).Select(t => t.Project).Distinct()
            .GroupBy(Path.GetFileNameWithoutExtension, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1);
        foreach (var group in duplicateProjects)
        {
            var folders = group.ToDictionary(p => p, p =>
            {
                var parent = Path.GetDirectoryName(p);
                if (Path.GetFileName(parent) == group.Key) parent = Path.GetDirectoryName(parent);
                return (parent ?? "").Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
            });
            var depth = 1;
            string Suffix(string[] parts) => parts.Length == 0 ? "root" : string.Join("/", parts.TakeLast(depth));
            while (depth < folders.Values.Max(f => f.Length) &&
                   folders.Values.Select(Suffix).Distinct().Count() < folders.Count)
                depth++;
            var unique = folders.Values.Select(Suffix).Distinct().Count() == folders.Count;
            foreach (var folder in folders)
                labels[folder.Key] = unique ? $"{group.Key} · {Suffix(folder.Value)}" : folder.Key;
        }
        ArchitectureType Label(ArchitectureType type) => labels.TryGetValue(type.Project, out var name)
            ? type with { ProjectName = name } : type;
        return labels.Count == 0 ? graph : graph with
        {
            Types = [.. graph.Types.Select(Label)], OtherTypes = [.. graph.OtherTypes.Select(Label)]
        };
    }

    private string NamespaceOf(ArchitectureType type) => Grouped ? _branchFor[type.Namespace] : type.Namespace;

    public bool Involves(ArchitectureConnection connection, MapNode node) => node.IsNamespace
        ? NamespaceOf(connection.From) == node.NamespacePath || NamespaceOf(connection.To) == node.NamespacePath
        : node.IsProject
        ? connection.From.Project == node.Project || connection.To.Project == node.Project
        : connection.From.Id == node.Key || connection.To.Id == node.Key;

    private void RefreshScope()
    {
        var solution = Solutions.FirstOrDefault(s => s.File == _solution);
        var members = solution?.Projects.ToHashSet(FileNames);
        bool Visible(string project) => (members == null || members.Contains(project)) && (_tests || !IsTest(project));
        _scopeTypes = _graph.Types.Where(t => Visible(t.Project)).ToArray();
        Tree = members == null && _tests ? _catalog : new NamespaceTree(
            _byId.Values.Where(t => Visible(t.Project)), _graph.Declarations.Where(n => Visible(n.Project)));
        Rebuild();
    }

    private MapNode[] NamespaceNodes()
    {
        SelectedNamespaces = [.. Tree.All.Where(b => Includes(b.Path) && b.HasContent)];
        _branchFor.Clear();
        foreach (var pick in Selections)
            foreach (var name in pick.Members) _branchFor[name] = pick.Branch.Path;
        var count = SelectedNamespaces.Select(b => _branchFor[b.Path]).Distinct().Count();
        CanGroupBranches = count > 1 && count < SelectedNamespaces.Length;
        return [.. SelectedNamespaces.GroupBy(b => Grouped ? _branchFor[b.Path] : b.Path).Select(g =>
        {
            var total = g.Sum(n => n.Direct.Length);
            var interfaces = g.Sum(n => n.Direct.Count(t => t.IsInterface));
            return new MapNode(MapNode.NamespaceKey(g.Key), Tree.Find(g.Key)!.FullName, "", null, interfaces, total - interfaces)
                { NamespacePath = g.Key, NamespaceCount = g.Count() };
        })];
    }

    private void Rebuild()
    {
        if (Namespaces)
        {
            if (Location.Browse != null && Browsing == null) _history[_position] = Location with { Browse = null };
            LastBrowse = Location.Browse;
        }
        var namespaces = NamespaceNodes();
        // Limit both endpoints before attributing any call to an interface. A call made
        // outside the chosen branches must never reappear through a projected caller.
        ArchitectureType[] types = ScopeActive ? [.. SelectedNamespaces.SelectMany(b => b.Direct)]
            : Namespaces ? [] : _scopeTypes;
        var ids = types.Select(t => t.Id).ToHashSet();
        ProjectList = [.. types.GroupBy(t => t.Project)
            .Select(g => new MapNode(MapNode.ProjectKey(g.Key), g.First().ProjectName, g.Key, null,
                g.Count(t => t.IsInterface), g.Count(t => !t.IsInterface)))
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Project, StringComparer.Ordinal)];
        var project = Location.Project;
        if (project != null && !ProjectList.Any(p => p.Project == project))
        {
            project = null;
            _history[_position] = Location with { Project = null };
        }
        var pairs = !SourceCalls && _interfacePairs;
        if (Location.Focus is { } selected && !ProjectList.Any(p => p.Key == selected) &&
            !namespaces.Any(n => n.Key == selected && (NamespaceMap || Location.FromGroupMap)) &&
            (!ids.Contains(selected) || (pairs && !_byId[selected].IsInterface)))
            _history[_position] = Location with { Focus = null };
        // Keep the real declaring project on the project map. At the type level a call can
        // be shown against its implementing interface, while keeping its original evidence.
        var focusClass = Location.Focus is { } key && _byId.GetValueOrDefault(key) is { IsInterface: false } ? key : null;
        var connections = new Dictionary<(string From, string To, RelationshipKind Kind), List<ArchitectureEvidence>>();
        foreach (var edge in _graph.Edges)
        {
            if (!ids.Contains(edge.From) || !ids.Contains(edge.To)) continue;
            var owner = _byId[edge.From];
            foreach (var site in edge.Sites)
            {
                var from = !SourceCalls && _byContract && edge.From != focusClass && site.ContractId is { } linked &&
                    linked != edge.To && ids.Contains(linked) ? linked : edge.From;
                var caller = _byId[from];
                if (pairs && !caller.IsInterface) continue;
                if (_betweenNamespaces && SelectedNamespaces.Length > 1 && NamespaceOf(caller) == NamespaceOf(_byId[edge.To])) continue;
                if (project != null && Location.Focus is null && (caller.Project != project || _byId[edge.To].Project != project)) continue;
                var tuple = (from, edge.To, edge.Kind);
                if (!connections.TryGetValue(tuple, out var sites)) connections.Add(tuple, sites = []);
                sites.Add(new(owner, site));
            }
        }
        _candidates = [.. connections.Select(c => new ArchitectureConnection(_byId[c.Key.From], _byId[c.Key.To],
            c.Key.Kind, [.. c.Value]))];
        var nodes = types.Where(t => !pairs || t.IsInterface).Select(t =>
            new MapNode(t.Id, t.Name, t.Project, t, t.IsInterface ? 1 : 0, t.IsInterface ? 0 : 1)).ToArray();
        _nodes = ProjectList.Concat(namespaces).Concat(nodes).ToDictionary(n => n.Key);
        if (Location.Focus is { } current && !_nodes.ContainsKey(current))
            _history[_position] = Location with { Focus = null };
        Nodes = Projects ? ProjectList : NamespaceMap ? namespaces : [.. nodes.Where(t => project == null || t.Project == project)
            .OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase).ThenBy(t => t.Key, StringComparer.Ordinal)];
        InterfaceCount = Nodes.Sum(t => t.Interfaces);
        if (Focus is { } focus)
            _candidates = [.. _candidates.Where(c => Involves(c, focus))];
        Counts = _candidates.GroupBy(c => c.Kind).ToDictionary(g => g.Key, g => g.Count());
        Apply();
    }

    private void Apply()
    {
        Connections = [.. _candidates.Where(c => _enabled.Contains(c.Kind))];
        string Key(ArchitectureType type) => Projects ? MapNode.ProjectKey(type.Project)
            : NamespaceMap ? MapNode.NamespaceKey(NamespaceOf(type)) : type.Id;
        Arrows = [.. Connections.GroupBy(c => (From: Key(c.From), To: Key(c.To)))
            .Select(g => new MapArrow(_nodes[g.Key.From], _nodes[g.Key.To], [.. g.OrderBy(c => c.Kind)]))];
        InternalCount = Arrows.Where(a => a.From.Key == a.To.Key).Sum(a => a.Connections.Length);
        Degree = Arrows.SelectMany(a => new[] { a.From.Key, a.To.Key }.Distinct().Select(key => (key, a.Connections.Length)))
            .GroupBy(x => x.key).ToDictionary(g => g.Key, g => g.Sum(p => p.Length));
        LinkedNodes = [.. Nodes.Where(n => Degree.ContainsKey(n.Key))];
    }

    private static bool IsTest(string project) => Path.GetFileNameWithoutExtension(project)
        .Split('.', '-', '_').Any(s => s.Equals("Test", StringComparison.OrdinalIgnoreCase) ||
            s.EndsWith("Tests", StringComparison.OrdinalIgnoreCase));
}
