// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace InterfaceDB.Tools.Designer;

public interface IDesignViewport
{
    ValueTask<int> FitAsync(ElementReference canvas);
    ValueTask RevealAsync(ElementReference results);
}

public sealed class DesignViewport(IJSRuntime js) : IDesignViewport
{
    public async ValueTask<int> FitAsync(ElementReference canvas)
    {
        try { return Math.Clamp(await js.InvokeAsync<int>("idbViewport.fit", canvas), 50, 100); }
        catch (JSException) { return 100; }
    }

    public async ValueTask RevealAsync(ElementReference results)
    {
        try { await js.InvokeVoidAsync("idbViewport.reveal", results); }
        catch (JSException) { /* The workspace can close while the view is changing. */ }
    }
}
