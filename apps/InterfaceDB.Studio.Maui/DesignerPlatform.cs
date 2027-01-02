// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Tools.Designer.Analysis;

namespace InterfaceDB.Tools.Designer.Native;

internal sealed class DesignerPlatform(IPreferences preferences) : IDesignerPlatform
{
    private const string RecentsKey = "designer.source.1";
    private readonly List<string> _recent = Load(preferences);
    public IReadOnlyList<string> Recent => _recent;
#if WINDOWS
    public bool CanBrowse => true;
    public bool StartInArchitecture { get; } = Environment.GetCommandLineArgs().Skip(1)
        .Contains("--architecture", StringComparer.OrdinalIgnoreCase);
    public string? InitialPath { get; } = Environment.GetCommandLineArgs().Skip(1)
        .FirstOrDefault(s => s.StartsWith("--source=", StringComparison.OrdinalIgnoreCase))?["--source=".Length..];

    public async Task<string?> PickFolderAsync()
    {
        var picker = new Windows.Storage.Pickers.FolderPicker();
        picker.FileTypeFilter.Add("*");
        Attach(picker);
        return (await picker.PickSingleFolderAsync())?.Path;
    }

    public async Task<string?> PickProjectAsync()
    {
        var picker = new Windows.Storage.Pickers.FileOpenPicker();
        foreach (var extension in new[] { ".slnx", ".sln", ".csproj" }) picker.FileTypeFilter.Add(extension);
        Attach(picker);
        return (await picker.PickSingleFileAsync())?.Path;
    }

    private static void Attach(object picker)
    {
        var window = Application.Current?.Windows.FirstOrDefault()?.Handler?.PlatformView as Microsoft.UI.Xaml.Window
            ?? throw new InvalidOperationException("The main window is not ready.");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(window));
    }
#else
    public bool CanBrowse => false;
    public string? InitialPath => null;
    public Task<string?> PickFolderAsync() => Task.FromResult<string?>(null);
    public Task<string?> PickProjectAsync() => Task.FromResult<string?>(null);
#endif

    public Task CopyAsync(string text) => Clipboard.Default.SetTextAsync(text);

    public void Remember(string path)
    {
        if (path.Contains('\n') || path.Contains('\r')) return;
        _recent.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        _recent.Insert(0, path);
        if (_recent.Count > 6) _recent.RemoveRange(6, _recent.Count - 6);
        Persist();
    }

    public void Forget(string path)
    {
        _recent.Remove(path);
        Persist();
    }

    private void Persist()
    {
        try { preferences.Set(RecentsKey, string.Join('\n', _recent)); }
        catch (Exception) { System.Diagnostics.Trace.TraceWarning("Designer could not save recent paths."); }
    }

    private static List<string> Load(IPreferences preferences)
    {
        try { return [.. preferences.Get(RecentsKey, "").Split('\n', StringSplitOptions.RemoveEmptyEntries).Take(6)]; }
        catch (Exception) { return []; }
    }
}
