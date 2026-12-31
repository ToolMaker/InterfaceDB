using InterfaceDB.Tools.Designer.Workspace;

namespace InterfaceDB.Tools.Designer.Native;

internal interface IAppearancePreferences
{
    event Action<StudioAppearance>? Changed;
    StudioAppearance Read();
    void Save(StudioAppearance appearance);
}

internal sealed class AppearancePreferences(IPreferences storage) : IAppearancePreferences
{
    public event Action<StudioAppearance>? Changed;
    private const string Key = "studio.appearance.v1";

    public StudioAppearance Read()
    {
        try
        {
            var values = storage.Get(Key, "").Split('/');
            if (values is [var mode, var accent] &&
                Enum.TryParse<StudioColorMode>(mode, out var brightness) && Enum.IsDefined(brightness) &&
                Enum.TryParse<StudioAccent>(accent, out var color) && Enum.IsDefined(color))
                return new(brightness, color);
        }
        catch (Exception)
        {
            System.Diagnostics.Trace.TraceWarning("Studio could not load the device appearance preference.");
        }
        return StudioAppearance.Default;
    }

    public void Save(StudioAppearance appearance)
    {
        try { storage.Set(Key, $"{appearance.Mode}/{appearance.Accent}"); }
        catch (Exception)
        {
            // The current view still works if the device cannot persist preferences.
            System.Diagnostics.Trace.TraceWarning("Studio could not save the device appearance preference.");
        }
        Changed?.Invoke(appearance);
    }
}
