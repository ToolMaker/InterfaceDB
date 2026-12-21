using Idb.Studio.Transport;

namespace Idb.Studio.Native;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();
        builder.UseMauiApp<App>();
        builder.Services.AddMauiBlazorWebView();
        builder.Services.AddSingleton(Preferences.Default);
        builder.Services.AddSingleton<IAppearancePreferences, AppearancePreferences>();
        builder.Services.AddSingleton<IStudioDeviceSignIn, KeycloakDeviceSignIn>();
        builder.Services.AddSingleton<IWorkspaceFactory, WorkspaceFactory>();
        builder.Services.AddSingleton<WorkspaceLifetime>();
        return builder.Build();
    }
}
