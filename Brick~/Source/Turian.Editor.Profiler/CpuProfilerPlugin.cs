namespace Turian.Editor.Profiling;

/// <summary>Adds capture and the Profiler panel to the running editor.</summary>
public sealed class CpuProfilerPlugin : ILivePlugin
{
    /// <summary>The profiler panel and command identity.</summary>
    public const string PanelId = "gaya.turian.profiler";

    /// <inheritdoc />
    public IDisposable Activate(LivePluginContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var play = context.Services.GetRequiredService<PlayModeService>();
        var capture = new StudioProfileCapture(context.Services.GetService<IEditorSettings>());
        var registration = new Registration(context, capture);
        try
        {
            capture.Attach(play);
            context.Panels.Register(new PanelDescriptor(PanelId, "Profiler", PanelPlacement.Bottom,
                sp => new ProfilerPanel(capture, play, sp.GetRequiredService<IEditorSaveDialog>(),
                    sp.GetRequiredService<SettingsService>(), sp.GetRequiredService<BackgroundTaskRunner>(),
                    sp.GetRequiredService<ILogger>()))
            { OpenByDefault = false });
            context.Commands.Register(new CommandDescriptor(PanelId, "Window: Profiler",
                static sp => sp.GetRequiredService<IShellHost>().ShowPanel(PanelId)) { MenuLabel = "Profiler" });
            context.Menus.Add(new MenuItemDescriptor(MenuIds.Project, PanelId, "3", 10));
            return registration;
        }
        catch
        {
            registration.Dispose();
            throw;
        }
    }

    sealed class Registration(LivePluginContext context, StudioProfileCapture capture) : IDisposable
    {
        public void Dispose()
        {
            context.Menus.Remove(PanelId);
            context.Commands.Remove(PanelId);
            context.Panels.Remove(PanelId);
            capture.Dispose();
        }
    }
}
