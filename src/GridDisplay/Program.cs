using GridDisplay.Forms;
using GridDisplay.Services;

namespace GridDisplay;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        AppPaths.Initialize(args);

        // Before anything builds a caption, the update applier included: it reports in the UI
        // language too.
        L.UseSavedSetting(SetStore.SettingsPath);

        // A staged build relaunches itself with this switch to replace the installed files.
        // It runs headless and must not bring the wall up — see UpdateInstaller.
        if (args.Length > 0 && args[0] == UpdateInstaller.ApplySwitch)
        {
            UpdateInstaller.RunApply(args);
            return;
        }

        Application.Run(new MainForm());
    }

    /// <summary>Set named with <c>--set "이름"</c>, or empty.</summary>
    internal static string RequestedSet => AppPaths.RequestedSet;
}
