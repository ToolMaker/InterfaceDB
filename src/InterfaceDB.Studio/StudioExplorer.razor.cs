// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using Microsoft.AspNetCore.Components;

namespace InterfaceDB.Tools.Designer.Workspace;

/// <summary>Read-only, self-contained Blazor UI. Supply one authenticated client per session.</summary>
public partial class StudioExplorer : IDisposable
{
    [Parameter, EditorRequired] public IStudioClient Client { get; set; } = default!;
    [Parameter] public string WorkspaceName { get; set; } = "Workspace";
    [Parameter] public string? InitialAlias { get; set; }
    [Parameter] public bool IsSample { get; set; }
    [Parameter] public EventCallback OnClose { get; set; }
    [Parameter] public StudioAppearance Appearance { get; set; } = StudioAppearance.Default;
    [Parameter] public EventCallback<StudioAppearance> AppearanceChanged { get; set; }

    private StudioAppearance _appearance;
    private StudioAppearance? _suppliedAppearance;
    private IStudioClient? _bound;
    private StudioCatalogue? _design;
    private StudioContract? _selected;
    private StudioPage? _page;
    private StudioPageRead? _read;
    private readonly Dictionary<string, StudioLayerState> _layers = new(StringComparer.Ordinal);
    private StudioLayerState? ActiveLayers => _selected is null ? null : _layers.GetValueOrDefault(_selected.Alias);
    private int _row;
    private bool _data;
    private bool _busy;
    private bool _denied;
    private bool _failed;
    private bool _disposed;
    private string _search = "";
    private CancellationTokenSource? _operation;
    private CancellationTokenSource? _expiry;

    private IEnumerable<StudioContract> Filtered => _design!.Contracts.Where(c =>
        c.Name.Contains(_search.Trim(), StringComparison.OrdinalIgnoreCase) ||
        c.Alias.Contains(_search.Trim(), StringComparison.OrdinalIgnoreCase));

    protected override Task OnParametersSetAsync()
    {
        ArgumentNullException.ThrowIfNull(Client);
        if (_suppliedAppearance != Appearance)
        {
            _appearance = Appearance;
            _suppliedAppearance = Appearance;
        }
        if (ReferenceEquals(_bound, Client)) return Task.CompletedTask;
        Clear();
        _bound = Client;
        return Reload();
    }

    private Task ApplyAppearance(StudioAppearance choice)
    {
        _appearance = choice;
        return AppearanceChanged.InvokeAsync(choice);
    }

    private void Stop()
    {
        _operation?.Cancel();
        _operation = null;
        _busy = false;
        _page = null;
        _read = null;
        _row = 0;
    }

    private void Clear()
    {
        Stop();
        _expiry?.Cancel();
        _expiry = null;
        _design = null;
        _layers.Clear();
        _selected = null;
        _denied = _failed = _data = false;
        _search = "";
    }

    private async Task Run(Func<CancellationToken, Task> load)
    {
        if (_disposed) return;
        Stop();
        _denied = _failed = false;
        _busy = true;
        using var request = _operation = new CancellationTokenSource();
        try
        {
            await load(request.Token);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!request.IsCancellationRequested)
            {
                Clear();
                _denied = ex is UnauthorizedAccessException;
                _failed = !_denied;
            }
        }
        finally
        {
            if (_operation == request)
            {
                _operation = null;
                _busy = false;
            }
        }
    }

    private Task Reload()
    {
        var alias = _selected?.Alias ?? InitialAlias;
        var data = _data;
        // Keep only viewing choices. Never reissue a read for a different alias, or turn
        // cache-only into a repository read after a capability or policy change.
        var choices = _layers.ToDictionary(x => x.Key, x => (x.Value.Records, x.Value.Reports, x.Value.Group));
        var client = Client;
        Clear();
        return Run(async token =>
        {
            var design = await client.GetCatalogueAsync(token);
            StudioLayerInfo[] layers = client is IStudioLayerClient enabled
                ? await enabled.DescribeLayersAsync(token) : [];
            token.ThrowIfCancellationRequested();
            if (design.ExpiresAt <= DateTimeOffset.UtcNow) throw new UnauthorizedAccessException();
            foreach (var info in layers)
            {
                var registered = design.Contracts.SingleOrDefault(c => c.Alias == info.Alias);
                if (registered is null) continue;
                if (!registered.CanRead && (info.RecordCache || info.ReportCache || info.Dimensions.Length != 0) ||
                    info.Dimensions.Concat(info.Measures).Any(n => !registered.Fields.Any(f => f.Name == n && f.Visible && !f.Encrypted)))
                    throw new UnauthorizedAccessException();
                var next = new StudioLayerState(info);
                if (choices.TryGetValue(info.Alias, out var previous))
                {
                    if (StudioLayerInfo.ValidDefault(previous.Records, info.RecordCache)) next.Records = previous.Records;
                    if (previous.Group is { } group && info.Dimensions.Contains(group.Dimension) &&
                        (group.Measure is null || info.Measures.Contains(group.Measure)) &&
                        StudioLayerInfo.ValidDefault(previous.Reports, info.ReportCache))
                    {
                        next.Reports = previous.Reports;
                        next.Group = group;
                    }
                }
                _layers.Add(info.Alias, next);
            }
            _design = design;
            _selected = design.Contracts.FirstOrDefault(c => c.Alias == alias) ?? design.Contracts.FirstOrDefault();
            _ = ExpireAsync(design.ExpiresAt, _expiry = new());
            _data = data && _selected is { CanRead: true } && _selected.Alias == alias &&
                (!choices.TryGetValue(alias!, out var previousPage) || previousPage.Records != CacheRead.CacheOnly ||
                 ActiveLayers?.Records == CacheRead.CacheOnly);
            if (_data) await Fetch(client, _selected!, 0, token);
        });
    }

    private async Task ExpireAsync(DateTimeOffset deadline, CancellationTokenSource timer)
    {
        try
        {
            while (true)
            {
                var wait = deadline - DateTimeOffset.UtcNow;
                if (wait <= TimeSpan.Zero) break;
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Clamp(wait.TotalMilliseconds, 1, 86_400_000)), timer.Token);
            }
            await InvokeAsync(() =>
            {
                if (_disposed || _expiry != timer) return;
                Clear();
                _denied = true;
                StateHasChanged();
            });
        }
        catch (OperationCanceledException) when (timer.IsCancellationRequested) { }
        finally { timer.Dispose(); }
    }

    private async Task Fetch(IStudioClient client, StudioContract contract, int offset, CancellationToken token,
        CacheRead? requested = null)
    {
        var mode = requested ?? ActiveLayers?.Records ?? CacheRead.Bypass;
        var read = mode != CacheRead.Bypass && client is IStudioLayerClient enabled
            ? await enabled.ReadRecordsAsync(contract.Alias, offset, mode, token) : null;
        var page = read is null ? await client.ReadPageAsync(contract.Alias, offset, token) : read.Page;
        token.ThrowIfCancellationRequested();
        if (_design is null || _design.ExpiresAt <= DateTimeOffset.UtcNow ||
            (page is not null && (page.Alias != contract.Alias || page.Offset != offset || page.Rows.Length > StudioLimits.PageSize)))
            throw new UnauthorizedAccessException();
        _read = read;
        _lastOffset = offset;
        _page = page;
    }

    private int _lastOffset;
    private Task RefreshPage()
    {
        if (_selected is not { CanRead: true } contract) return Task.CompletedTask;
        var mode = ActiveLayers is { Records: not CacheRead.Bypass } ? CacheRead.Refresh : CacheRead.Bypass;
        return Run(token => Fetch(Client, contract, _lastOffset, token, mode));
    }

    private Task RunReport(bool refresh)
    {
        if (_selected is not { CanRead: true } contract || Client is not IStudioLayerClient client ||
            ActiveLayers is not { Group: { } group } state || _busy) return Task.CompletedTask;
        state.Report = null;
        var mode = refresh && state.Reports != CacheRead.Bypass ? CacheRead.Refresh : state.Reports;
        return Run(async token =>
        {
            var report = await client.ReadReportAsync(contract.Alias, group, mode, token);
            token.ThrowIfCancellationRequested();
            if (_design is null || _design.ExpiresAt <= DateTimeOffset.UtcNow) throw new UnauthorizedAccessException();
            if (state == ActiveLayers && group == state.Group) state.Report = report;
        });
    }

    private Task Move(int offset)
    {
        if (_selected is not { CanRead: true } contract || !StudioLimits.ValidOffset(offset))
            return Task.CompletedTask;
        return Run(token => Fetch(Client, contract, offset, token));
    }

    private Task Select(string alias)
    {
        var contract = _design?.Contracts.FirstOrDefault(c => c.Alias == alias);
        if (contract is null || contract == _selected) return Task.CompletedTask;
        Stop();
        if (ActiveLayers is { } prior) prior.Report = null;
        _selected = contract;
        _search = "";
        return _data ? Move(0) : Task.CompletedTask;
    }

    private Task SwitchView(bool data)
    {
        if (data == _data) return Task.CompletedTask;
        Stop();
        if (ActiveLayers is { } prior) prior.Report = null;
        _data = data;
        return _data ? Move(0) : Task.CompletedTask;
    }

    private Task Close()
    {
        Clear();
        _bound = null;
        return OnClose.InvokeAsync();
    }

    public void Dispose()
    {
        _disposed = true;
        Clear();
        _bound = null;
    }
}
