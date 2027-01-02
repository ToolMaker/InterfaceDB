// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Tools.Designer.Analysis;
using InterfaceDB.Tools.Designer.Architecture;
using Microsoft.AspNetCore.Components;

namespace InterfaceDB.Tools.Designer.Editing;

public partial class DraftEditor
{
    [Inject] private IDraftLanguage Language { get; set; } = default!;
    [Inject] private IDraftWriter Writer { get; set; } = default!;
    [Inject] private IDesignerPlatform Platform { get; set; } = default!;
    [Parameter, EditorRequired] public string InitialCode { get; set; } = "";
    [Parameter] public string? Origin { get; set; }
    [Parameter] public DesignInterface[] Choices { get; set; } = [];
    [Parameter] public EventCallback OnClose { get; set; }

    private const int MaxHistory = 50;
    private readonly List<string> _history = [];
    private int _cursor = -1;
    private string _code = "", _baseline = "";
    private DraftInfo _info = default!;
    private bool _raw, _discard, _saving, _chooseDestination;
    private string _directory = "";
    private string? _error, _status;
    private string _name = "", _namespace = "", _version = "";
    private string _indexPolicy = "", _access = "", _membership = "", _profile = "";
    private bool _encryptContract;
    private bool _header;
    private int? _editing;
    private string _fieldName = "", _type = "", _search = "", _target = "", _key = "", _customTarget = "";
    private const string ManualTarget = "<custom>";
    private bool _encrypted, _compressed, _allowSearchIndex, _cacheDecrypted;
    private bool IsString => _type.Trim().TrimEnd('?') is "string" or "String" or "System.String" or "global::System.String";
    private DesignInterface[] _targets = [];
    private string[] _keys = [];
    private bool Editing => _header || _editing != null;
    private bool Busy => _discard || _saving || _chooseDestination;
    private bool Valid => _info.Errors.Length == 0;
    private bool Dirty => _code != _baseline;
    private static readonly string[] Types = ["Guid", "string", "int", "long", "bool", "decimal", "double", "DateTimeOffset", "DateOnly", "TimeOnly", "DateTime", "byte[]", "Guid?", "string?", "int?", "decimal?", "List<string>"];
    private static readonly (string Mode, string Label)[] Modes =
    [
        ("Inherit", "Inherit"), ("Exclude", "Exclude"), ("Default", "Default"),
        ("Exact", "Exact"), ("Range", "Range"), ("Exact | Range", "Exact + range"),
        ("Prefix", "Prefix"), ("Suffix", "Suffix"), ("Contains", "Contains"),
        ("Exact | Prefix", "Exact + prefix"), ("All", "All scalar modes"),
        ("FullText", "Full text"), ("Vector", "Vector"),
        ("FullText | Vector", "Full text + vector"), ("Exact | FullText", "Exact + full text"),
        ("Exact | Vector", "Exact + vector"), ("Exact | FullText | Vector", "Exact + full text + vector")
    ];

    protected override void OnInitialized()
    {
        _baseline = InitialCode;
        _targets = [.. Choices.Where(c => !c.Nested && !c.DisplayName.Contains('<') && c.Fields.Length > 0)
            .DistinctBy(c => c.QualifiedName)
            .OrderByDescending(c => c.Stored).ThenBy(c => c.Name)];
        Change(InitialCode);
    }

    private void Change(string source)
    {
        if (source == _code && _cursor >= 0) return;
        if (_cursor + 1 < _history.Count) _history.RemoveRange(_cursor + 1, _history.Count - _cursor - 1);
        _history.Add(source);
        if (_history.Count > MaxHistory) _history.RemoveAt(0);
        Load(_history.Count - 1);
    }

    private void Load(int position)
    {
        _code = _history[_cursor = position];
        _info = Language.Inspect(_code);
        CancelForm();
        _status = null;
    }

    private void ChangeSource(ChangeEventArgs e) => Change(e.Value?.ToString() ?? "");

    private void EditHeader()
    {
        CancelForm();
        _name = _info.Name;
        _namespace = _info.Namespace;
        _version = _info.Version;
        (_indexPolicy, _access, _membership, _encryptContract, _profile) = _info.Storage;
        _header = true;
    }

    private void EditField(int index)
    {
        CancelForm();
        _editing = index;
        var field = index < 0 ? new DraftField("", "string", "Inherit", false) : _info.Fields[index];
        _fieldName = field.Name;
        _type = field.Type;
        _search = field.Search;
        _encrypted = field.Encrypted;
        _compressed = field.Compressed;
        _allowSearchIndex = field.AllowSearchIndex;
        _cacheDecrypted = field.CacheDecryptedString;
        _target = field.Target ?? "";
        _customTarget = "";
        _key = field.TargetKey ?? "";
        SetKeys();
    }

    private void SetKeys()
    {
        var target = _targets.FirstOrDefault(c => c.QualifiedName == _target || c.Name == _target);
        _keys = target?.Fields.Select(f => f.Name).ToArray() ?? [];
    }

    private void ChangeTarget()
    {
        _customTarget = "";
        SetKeys();
        _key = _keys.FirstOrDefault(k => k == "Id") ?? _keys.FirstOrDefault() ?? "";
    }

    private void EncryptionChanged()
    {
        _allowSearchIndex = false;
        _cacheDecrypted = false;
        if (_encrypted) _search = "Exclude";
    }

    private void SearchConsentChanged()
    {
        if (!_allowSearchIndex) _search = "Exclude";
        else if (_search is "Exclude" or "Inherit") _search = "Default";
    }

    private void ApplyHeader() => Edit(() => Language.Header(_code, _name.Trim(), _namespace.Trim(), _version.Trim(),
        new(_indexPolicy, _access, _membership.Trim(), _encryptContract, _profile.Trim())));

    private void ApplyField() => Edit(() => Language.SetField(_code, _editing!.Value,
        new(_fieldName.Trim(), _type.Trim(), _search, _encrypted,
            _target switch { "" => null, ManualTarget => _customTarget.Trim(), _ => _target },
            _key.Length == 0 ? null : _key.Trim())
        {
            Compressed = _compressed,
            AllowSearchIndex = _encrypted && _allowSearchIndex,
            CacheDecryptedString = _encrypted && _cacheDecrypted
        }));

    private void Move(int index, int? destination) => Edit(() => Language.MoveOrDelete(_code, index, destination));

    private void Edit(Func<string> action)
    {
        try
        {
            var next = action();
            var errors = Language.Inspect(next).Errors;
            if (errors.Length > 0) { _error = errors[0]; return; }
            Change(next);
            CancelForm();
        }
        catch (ArgumentException e) { _error = e.Message; }
        catch (InvalidOperationException) { _error = "This declaration requires editing the C# directly."; }
    }

    private void CancelForm()
    {
        _header = false;
        _editing = null;
        _error = null;
    }

    private async Task Copy()
    {
        _error = null;
        try { await Platform.CopyAsync(_code); _status = "C# copied"; }
        catch (Exception) { _error = "Clipboard unavailable. Select the text in Edit C#."; }
    }

    private async Task Browse()
    {
        _error = null;
        try { _directory = await Platform.PickFolderAsync() ?? _directory; }
        catch (Exception) { _error = "Couldn’t open the folder picker. Paste a folder path."; }
    }

    private async Task Save()
    {
        if (_saving || !Valid) return;
        _saving = true;
        _status = _error = null;
        try
        {
            var path = await Writer.SaveNewAsync(_directory.Trim().Trim('"'), _code);
            _baseline = _code;
            _status = $"Created {path}";
            _chooseDestination = false;
        }
        catch (ArgumentException e) { _error = e.Message; }
        catch (IOException) { _error = $"Couldn’t create {_info.FileName}. Check the folder or choose a new name. Existing files are never replaced."; }
        catch (Exception) { _error = "Couldn’t write the file. Check folder permissions or copy the C#."; }
        finally { _saving = false; }
    }

    private Task Close()
    {
        if (Dirty || Editing) { _discard = true; return Task.CompletedTask; }
        return OnClose.InvokeAsync();
    }
}
