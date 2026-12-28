using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows.Automation;

namespace FreeFlow.E2E;

/// <summary>
/// Updates a throwaway copy of FreeFlow from a local release server, the way a user would: the update
/// window appears, "Install now" is pressed, and the app comes back as the new version.
/// </summary>
internal static class UpdateScenario
{
    private const string ExeName = "FreeFlow-windows-x64.exe";

    /// <param name="oldExe">A build with an update key and a lower version.</param>
    /// <param name="releases">One folder per version, each holding signed release files made with the same key.</param>
    public static void Run(string oldExe, string releases)
    {
        var root = Path.Combine(Path.GetTempPath(), "freeflow-e2e-update-" + Guid.NewGuid().ToString("N"));
        var installed = Path.Combine(root, "install", "FreeFlow.exe");
        var data = Path.Combine(root, "data");
        Directory.CreateDirectory(Path.GetDirectoryName(installed)!);
        Directory.CreateDirectory(data);
        File.Copy(oldExe, installed);
        var oldHash = Hash(installed);
        // Folder names are versions; "broken" holds a signed file that is not a working FreeFlow.
        var good = Directory.GetDirectories(releases).Single(d => !d.EndsWith("-broken", StringComparison.Ordinal));
        var broken = Directory.GetDirectories(releases).Single(d => d.EndsWith("-broken", StringComparison.Ordinal));
        var newHash = Hash(Path.Combine(good, ExeName));
        using var provider = new FakeProvider();
        try
        {
            Program.Seed(data, provider.BaseUrl, "http://localhost:1/v1", updateChecks: true);

            Console.WriteLine("-- the new version does not run on this PC");
            using (var server = new ReleaseServer(broken, Path.GetFileName(broken).Replace("-broken", "", StringComparison.Ordinal)))
            {
                var app = Start(installed, data, server.Url);
                PressInstall(app);
                Program.Check(Program.WaitUntil(TimeSpan.FromSeconds(60), () => UpdateWindowShows(app, "did not start")), "A build that does not start is reported");
                Program.Check(!app.HasExited && Hash(installed) == oldHash, "The current version keeps running, unchanged");
                KillAll(installed);
            }

            using var goodServer = new ReleaseServer(good, Path.GetFileName(good));
            Console.WriteLine("-- the new version fails after it was installed");
            var failing = Start(installed, data, goodServer.Url, failAfterUpdate: true);
            PressInstall(failing);
            Program.Check(Program.WaitUntil(TimeSpan.FromSeconds(90), () => failing.HasExited), "The app closes for the update");
            Program.Check(Program.WaitUntil(TimeSpan.FromSeconds(60), () => Hash(installed) == newHash), "The new version is installed first");
            Program.Check(
                Program.WaitUntil(TimeSpan.FromSeconds(120), () => Running(installed).Count == 1 && !File.Exists(installed + ".old") && Hash(installed) == oldHash),
                "The previous version is restored and started again");
            KillAll(installed);

            Console.WriteLine("-- a normal update");
            var current = Start(installed, data, goodServer.Url);
            PressInstall(current);
            Program.Check(Program.WaitUntil(TimeSpan.FromSeconds(90), () => current.HasExited), "The old version closes for the update");
            Program.Check(Program.WaitUntil(TimeSpan.FromSeconds(120), () => Running(installed).Count == 1 && !File.Exists(installed + ".old")), "The new version started and the old one was removed");
            Program.Check(Hash(installed) == newHash, "The installed exe is the new version");
            var updated = Running(installed).FirstOrDefault();
            Thread.Sleep(5000);
            Program.Screenshot("update-3-after");
            Program.Check(updated is { HasExited: false }, "The new version keeps running");
            if (updated is not null)
            {
                Program.Check(!Program.VisibleWindowTitles(updated.Id).Contains("FreeFlow Setup"), "Settings and API key survived the update (no setup window)");
                Program.Check(!Program.VisibleWindowTitles(updated.Id).Contains("FreeFlow Update"), "The new version does not offer itself again");
            }

            Program.Check(!File.Exists(installed + ".new"), "No temporary files are left next to the exe");
        }
        catch (Exception ex)
        {
            Program.Check(false, "Unexpected test error: " + ex);
            Program.Screenshot("update-error");
        }
        finally
        {
            KillAll(installed);
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static Process Start(string exe, string data, string feed, bool failAfterUpdate = false)
    {
        var info = new ProcessStartInfo(exe) { UseShellExecute = false };
        info.Environment["FREEFLOW_E2E"] = "1";
        info.Environment["FREEFLOW_DATA_DIR"] = data;
        info.Environment["FREEFLOW_UPDATE_FEED"] = feed;
        if (failAfterUpdate) info.Environment["FREEFLOW_FAIL_AFTER_UPDATE"] = "1";
        return Process.Start(info)!;
    }

    private static void PressInstall(Process app)
    {
        AutomationElement? button = null;
        var found = Program.WaitUntil(TimeSpan.FromSeconds(40), () => (button = Find(app, e => e.Current.ControlType == ControlType.Button && e.Current.Name == "Install now")) is not null);
        Program.Screenshot("update-1-offered");
        Program.Check(found, "The update window appears by itself");
        if (button is null) return;
        ((InvokePattern)button.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
    }

    private static bool UpdateWindowShows(Process app, string text)
    {
        var shown = Find(app, e => e.Current.Name.Contains(text, StringComparison.Ordinal)) is not null;
        if (shown) Program.Screenshot("update-2-failed");
        return shown;
    }

    private static AutomationElement? Find(Process app, Func<AutomationElement, bool> match)
    {
        try
        {
            foreach (var window in Program.VisibleWindows(app.Id))
            {
                foreach (AutomationElement element in AutomationElement.FromHandle(window).FindAll(TreeScope.Subtree, Condition.TrueCondition))
                {
                    if (match(element)) return element;
                }
            }
        }
        catch (ElementNotAvailableException)
        {
        }

        return null;
    }

    private static List<Process> Running(string exe) => Process.GetProcesses().Where(p =>
    {
        try
        {
            return string.Equals(p.MainModule?.FileName, exe, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }).ToList();

    private static void KillAll(string installed)
    {
        foreach (var process in Process.GetProcessesByName("FreeFlow"))
        {
            Program.TryKill(process);
            process.WaitForExit(5000);
        }

        _ = installed;
    }

    private static string Hash(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        catch (IOException)
        {
            return ""; // Being replaced right now; callers poll.
        }
    }

    /// <summary>The two GitHub endpoints the updater uses, for one release.</summary>
    private sealed class ReleaseServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly string _folder;
        private readonly string _tag;

        public ReleaseServer(string folder, string version)
        {
            _folder = folder;
            _tag = "windows-v" + version;
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            Url = $"http://localhost:{((IPEndPoint)probe.LocalEndpoint).Port}/";
            probe.Stop();
            _listener.Prefixes.Add(Url);
            _listener.Start();
            new Thread(Serve) { IsBackground = true }.Start();
        }

        public string Url { get; }

        private void Serve()
        {
            while (true)
            {
                try
                {
                    var context = _listener.GetContext();
                    var path = context.Request.Url!.AbsolutePath;
                    byte[]? body = null;
                    if (path == "/releases")
                    {
                        body = Encoding.UTF8.GetBytes(new JsonArray(new JsonObject
                        {
                            ["tag_name"] = _tag,
                            ["draft"] = false,
                            ["published_at"] = "2026-01-02T03:04:05Z",
                            ["body"] = "Synthetic release notes.",
                            ["assets"] = new JsonArray(Directory.GetFiles(_folder).Select(f => (JsonNode)new JsonObject { ["name"] = Path.GetFileName(f), ["state"] = "uploaded" }).ToArray()),
                        }).ToJsonString());
                    }
                    else if (path.StartsWith($"/download/{_tag}/", StringComparison.Ordinal) && File.Exists(Path.Combine(_folder, Path.GetFileName(path))))
                    {
                        body = File.ReadAllBytes(Path.Combine(_folder, Path.GetFileName(path)));
                    }

                    context.Response.StatusCode = body is null ? 404 : 200;
                    if (body is not null) context.Response.OutputStream.Write(body);
                    context.Response.Close();
                }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
                {
                    if (!_listener.IsListening) return;
                }
            }
        }

        public void Dispose() => _listener.Close();
    }
}
