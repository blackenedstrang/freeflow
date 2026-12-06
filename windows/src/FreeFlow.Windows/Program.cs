using FreeFlow.Core.Settings;
using FreeFlow.Windows.Platform;
using FreeFlow.Windows.UI;
using Microsoft.Win32;

namespace FreeFlow.Windows;

internal static class Program
{
    [STAThread]
    private static int Main()
    {
        // One instance per user session: a second keyboard hook would double-handle shortcuts.
        using var mutex = new Mutex(initiallyOwned: true, @"Local\FreeFlow.Windows.SingleInstance", out var createdNew);
        if (!createdNew)
        {
            MessageBox.Show("FreeFlow is already running. Look for its icon in the notification area (system tray).", "FreeFlow", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 0;
        }

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => ReportUnexpected(e.Exception);

        var directory = TestMode.DataDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FreeFlow");
        SettingsStore store;
        try
        {
            store = new SettingsStore(directory, new DpapiProtector());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show("FreeFlow could not open its settings folder: " + ex.Message, "FreeFlow", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }

        // A WindowsFormsSynchronizationContext must exist before the controller captures it.
        using var bootstrap = new Control();
        _ = bootstrap.Handle;
        SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());

        using var controller = new AppController(store, TestMode.LoadAudioPcm());
        try
        {
            controller.Start();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            MessageBox.Show("FreeFlow could not install its keyboard shortcut handler: " + ex.Message, "FreeFlow", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }

        void OnSessionSwitch(object? sender, SessionSwitchEventArgs e) => controller.HandleSessionSwitch();
        SystemEvents.SessionSwitch += OnSessionSwitch;
        try
        {
            using var context = new TrayApplicationContext(controller);
            Application.Run(context);
        }
        finally
        {
            SystemEvents.SessionSwitch -= OnSessionSwitch;
        }

        return 0;
    }

    /// <summary>Shows a generic message; never includes transcripts, clipboard or other user content.</summary>
    private static void ReportUnexpected(Exception ex)
    {
        MessageBox.Show(
            "FreeFlow hit an unexpected error and recovered (" + ex.GetType().Name + "). If dictation misbehaves, quit and restart FreeFlow from the tray menu.",
            "FreeFlow",
            MessageBoxButtons.OK,
            MessageBoxIcon.Warning);
    }
}
