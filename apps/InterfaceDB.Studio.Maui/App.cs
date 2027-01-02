// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using InterfaceDB.Tools.Designer.Workspace;
using Microsoft.AspNetCore.Components.WebView;
using Microsoft.AspNetCore.Components.WebView.Maui;

namespace InterfaceDB.Tools.Designer.Native;

internal sealed class App(WorkspaceLifetime session, IAppearancePreferences preferences) : Application
{
    protected override Window CreateWindow(IActivationState? activationState)
    {
        var browser = new BlazorWebView { HostPage = "wwwroot/index.html" };
        browser.RootComponents.Add(new RootComponent { Selector = "#app", ComponentType = typeof(StudioShell) });
        // Keep the WebView local. Only the project credit can open the system browser here.
        browser.UrlLoading += (_, args) =>
        {
            if (args.UrlLoadingStrategy == UrlLoadingStrategy.OpenExternally &&
                args.Url.OriginalString == "https://github.com/ToolMaker/InterfaceDB")
                return;
            if (args.UrlLoadingStrategy != UrlLoadingStrategy.OpenInWebView)
                args.UrlLoadingStrategy = UrlLoadingStrategy.CancelLoad;
        };
        var page = new ContentPage
        {
            Title = "Interface DB Designer",
            Content = browser,
            BackgroundColor = Color.FromArgb("#f6f9fb"),
            SafeAreaEdges = new Microsoft.Maui.SafeAreaEdges(SafeAreaRegions.Container)
        };
        var window = new Window(page) { Title = page.Title };
        var appearance = preferences.Read();
        void ApplyChrome(StudioAppearance value)
        {
            appearance = value;
            var dark = value.Mode == StudioColorMode.Dark ||
                (value.Mode == StudioColorMode.System && RequestedTheme == AppTheme.Dark);
            page.BackgroundColor = Color.FromArgb(dark ? "#18242e" : "#f6f9fb");
#if ANDROID
            if (window.Handler?.PlatformView is Android.App.Activity { Window: { } native } &&
                AndroidX.Core.View.WindowCompat.GetInsetsController(native, native.DecorView) is { } bars)
            {
                bars.AppearanceLightStatusBars = !dark;
                bars.AppearanceLightNavigationBars = !dark;
            }
#endif
        }

        void OnThemeChanged(object? sender, AppThemeChangedEventArgs args) => ApplyChrome(appearance);
        preferences.Changed += ApplyChrome;
        RequestedThemeChanged += OnThemeChanged;
        window.Created += (_, _) => ApplyChrome(appearance);
        window.Activated += (_, _) => ApplyChrome(appearance);
#if WINDOWS || MACCATALYST
        window.Width = 1360;
        window.Height = 860;
        window.MinimumWidth = 380;
        window.MinimumHeight = 440;
#endif
        window.Destroying += async (_, _) =>
        {
            preferences.Changed -= ApplyChrome;
            RequestedThemeChanged -= OnThemeChanged;
            try { await session.CloseAsync(); }
            catch (Exception) { System.Diagnostics.Trace.TraceWarning("Studio could not finish releasing the workspace on close."); }
        };
        return window;
    }
}
