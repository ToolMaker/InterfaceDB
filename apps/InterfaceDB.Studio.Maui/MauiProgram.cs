using InterfaceDB.Tools.Designer.Analysis;
using InterfaceDB.Tools.Designer.Editing;
using InterfaceDB.Tools.Designer.Workspace.Transport;

namespace InterfaceDB.Tools.Designer.Native;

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
        builder.Services.AddSingleton<IDesignerPlatform, DesignerPlatform>();
        builder.Services.AddScoped<IDesignViewport, DesignViewport>();
        builder.Services.AddSingleton<ISourceDiscovery, SourceDiscovery>();
        builder.Services.AddSingleton<ISourceScanner, CSharpSourceScanner>();
        builder.Services.AddSingleton<ICodeHighlighter, CSharpHighlighter>();
        builder.Services.AddSingleton<IDraftLanguage, CSharpDraftLanguage>();
        builder.Services.AddSingleton<IDraftWriter, DraftWriter>();
        return builder.Build();
    }
}
