using FreeFlow.Core.Settings;
using FreeFlow.Windows.Platform;
using FreeFlow.Windows.UI;
using Microsoft.Win32;

namespace FreeFlow.Windows;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // The downloaded new version runs as a helper that replaces the installed exe (see UpdateProcess).
        if (args.Length > 0 && args[0] == UpdateProcess.ApplyArgument) return UpdateProcess.RunHelper(args);
        var finishToken = args.Length == 2 && args[0] == UpdateProcess.FinishArgument ? args[1] : null;
        if (finishToken is not null && TestMode.FailAfterUpdate) return 1;
        var updateFailed = args.Length == 1 && args[0] == UpdateProcess.FailedArgument;

        // One instance per user session: a second keyboard hook would double-handle shortcuts.
        using var mutex = new Mutex(initiallyOwned: true, @"Local\FreeFlow.Windows.SingleInstance", out var createdNew);
        if (!createdNew && !((finishToken is not null || updateFailed) && WaitForPreviousInstance(mutex)))
        {
            // The user started FreeFlow again during the update; that copy stays, without a second message.
            if (finishToken is not null || updateFailed) return 1;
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
            using var context = new TrayApplicationContext(controller, updateFailed);
            if (finishToken is not null)
            {
                // First idle moment of the message loop: hook, tray and settings all came up.
                void ReportOnce(object? sender, EventArgs e)
                {
                    Application.Idle -= ReportOnce;
                    UpdateProcess.ReportStarted(finishToken);
                }

                Application.Idle += ReportOnce;
            }

            Application.Run(context);
        }
        finally
        {
            SystemEvents.SessionSwitch -= OnSessionSwitch;
        }

        return 0;
    }

    /// <summary>After an update the previous process may need a moment to disappear.</summary>
    private static bool WaitForPreviousInstance(Mutex mutex)
    {
        try
        {
            return mutex.WaitOne(TimeSpan.FromSeconds(15));
        }
        catch (AbandonedMutexException)
        {
            return true;
        }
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
