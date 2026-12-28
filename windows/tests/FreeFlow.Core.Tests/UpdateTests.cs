using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FreeFlow.Core.Settings;
using FreeFlow.Core.Updates;

namespace FreeFlow.Core.Tests;

/// <summary>Update checks, verification and the exe swap, with throwaway keys and an in-process fake server.</summary>
internal static class UpdateTests
{
    private const string Exe = "FreeFlow-windows-x64.exe";
    private static readonly ECDsa Key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private static readonly string PublicKey = Convert.ToBase64String(Key.ExportSubjectPublicKeyInfo());
    private static readonly byte[] NewExe = Encoding.UTF8.GetBytes("synthetic new exe");
    private static readonly Version Current = new(0, 1, 5);

    private static string Sha(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private static byte[] Manifest(string version, byte[] exe) => JsonSerializer.SerializeToUtf8Bytes(new JsonObject
    {
        ["version"] = version,
        ["files"] = new JsonArray(new JsonObject { ["name"] = Exe, ["size"] = exe.Length, ["sha256"] = Sha(exe) }),
    });

    private static byte[] Sign(byte[] data, ECDsa? key = null) => (key ?? Key).SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);

    private static UpdateFile FileFor(byte[] exe) => new(Exe, exe.Length, Sha(exe));

    /// <summary>Serves releases and assets at GitHub's addresses; files redirect to GitHub's download host.</summary>
    private sealed class FakeGitHub : HttpMessageHandler
    {
        private readonly JsonArray _releases = [];
        private readonly Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);

        public string DownloadHost { get; set; } = "https://release-assets.githubusercontent.com";
        public List<Uri> Requests { get; } = [];

        public FakeGitHub Release(string version, string notes = "", byte[]? exe = null, byte[]? manifest = null, byte[]? signature = null, bool withSignature = true)
        {
            var tag = "windows-v" + version;
            manifest ??= Manifest(version, exe ?? NewExe);
            _files[$"/{tag}/{Exe}"] = exe ?? NewExe;
            _files[$"/{tag}/{UpdateManifest.FileName}"] = manifest;
            var assets = new JsonArray(new JsonObject { ["name"] = Exe, ["state"] = "uploaded" }, new JsonObject { ["name"] = UpdateManifest.FileName, ["state"] = "uploaded" });
            if (withSignature)
            {
                _files[$"/{tag}/{UpdateManifest.SignatureFileName}"] = signature ?? Sign(manifest);
                assets.Add(new JsonObject { ["name"] = UpdateManifest.SignatureFileName, ["state"] = "uploaded" });
            }

            _releases.Add(new JsonObject { ["tag_name"] = tag, ["draft"] = false, ["body"] = notes, ["published_at"] = "2026-01-02T03:04:05Z", ["assets"] = assets });
            return this;
        }

        public FakeGitHub OtherRelease(string tag)
        {
            _releases.Add(new JsonObject { ["tag_name"] = tag, ["draft"] = false, ["body"] = "", ["assets"] = new JsonArray() });
            return this;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Requests.Add(uri);
            T.Expect(request.Headers.Authorization is null, "update requests carry no credentials");
            const string downloads = "/blackenedstrang/freeflow/releases/download";
            if (uri.Host == "api.github.com") return Task.FromResult(Ok(Encoding.UTF8.GetBytes(_releases.ToJsonString())));
            if (uri.Host == "github.com" && uri.AbsolutePath.StartsWith(downloads, StringComparison.Ordinal))
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri(DownloadHost + uri.AbsolutePath[downloads.Length..]);
                return Task.FromResult(redirect);
            }

            return Task.FromResult(_files.TryGetValue(uri.AbsolutePath, out var file) ? Ok(file) : new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private static HttpResponseMessage Ok(byte[] body) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
    }

    private static async Task<UpdateException> Fails(Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (UpdateException ex)
        {
            return ex;
        }

        throw new TestFailure("expected UpdateException");
    }

    private static async Task<AvailableUpdate?> Check(FakeGitHub server, Version? current = null, string? publicKey = null)
    {
        using var client = new UpdateClient(UpdateFeed.GitHub, publicKey ?? PublicKey, server);
        return await client.CheckAsync(current ?? Current, Exe, CancellationToken.None).ConfigureAwait(false);
    }

    public static void TestVersionParsing()
    {
        T.Expect(UpdateVersion.TryParse("0.1.12", out var v) && v == new Version(0, 1, 12), "plain version");
        T.Expect(UpdateVersion.TryParseTag("windows-v0.1.12", out _), "tag");
        T.Expect(new Version(0, 1, 12) > new Version(0, 1, 9), "numeric, not text, order");
        foreach (var bad in new[] { "", "1.2", "1.2.3.4", "1.2.x", "-1.2.3", " 1.2.3", "1.2.99999999999" }) T.Expect(!UpdateVersion.TryParse(bad, out _), "rejects " + bad);
        T.Expect(!UpdateVersion.TryParseTag("v1.2.3", out _), "macOS release tags are not Windows updates");
    }

    public static async Task TestFindsNewestReleaseWithNotes()
    {
        var update = await Check(new FakeGitHub().Release("0.1.4", "old").Release("0.1.6", "fix six").Release("0.1.10", "fix ten").OtherRelease("v9.9.9").OtherRelease("dev")).ConfigureAwait(false);
        T.Equal(update!.Version, new Version(0, 1, 10));
        T.Expect(update.Notes.IndexOf("fix ten", StringComparison.Ordinal) is >= 0 and var ten && ten < update.Notes.IndexOf("fix six", StringComparison.Ordinal), "newest notes first");
        T.Expect(!update.Notes.Contains("old", StringComparison.Ordinal), "no notes for versions already installed");
    }

    public static async Task TestNoUpdateForSameOrOlderVersion()
    {
        T.Equal(await Check(new FakeGitHub().Release("0.1.5").Release("0.1.4")).ConfigureAwait(false), null);
        T.Equal(await Check(new FakeGitHub()).ConfigureAwait(false), null);
    }

    public static async Task TestIncompleteReleaseIsPassedOver()
    {
        var update = await Check(new FakeGitHub().Release("0.1.7", withSignature: false).Release("0.1.6")).ConfigureAwait(false);
        T.Equal(update!.Version, new Version(0, 1, 6));
    }

    public static async Task TestRejectsBadSignatures()
    {
        using var otherKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var manifest = Manifest("0.1.6", NewExe);
        await Fails(() => Check(new FakeGitHub().Release("0.1.6", manifest: manifest, signature: Sign(manifest, otherKey)))).ConfigureAwait(false);
        await Fails(() => Check(new FakeGitHub().Release("0.1.6", manifest: Manifest("0.1.6", [1, 2, 3]), signature: Sign(manifest)))).ConfigureAwait(false);
        await Fails(() => Check(new FakeGitHub().Release("0.1.6", manifest: manifest, signature: [1, 2, 3]))).ConfigureAwait(false);
        await Fails(() => Check(new FakeGitHub().Release("0.1.6"), publicKey: "not a key")).ConfigureAwait(false);
        await Fails(() => Check(new FakeGitHub().Release("0.1.6"), publicKey: "")).ConfigureAwait(false);
    }

    public static async Task TestRejectsOldManifestReplayedUnderNewTag()
    {
        var old = Manifest("0.1.2", NewExe);
        var error = await Fails(() => Check(new FakeGitHub().Release("0.1.9", manifest: old, signature: Sign(old)))).ConfigureAwait(false);
        T.Expect(error.Message.Contains("does not match", StringComparison.Ordinal), error.Message);
    }

    public static async Task TestDownloadVerifiesAndCleansUp()
    {
        var dir = T.TempDirectory();
        try
        {
            var path = Path.Combine(dir, "0.1.6", "FreeFlow.exe");
            using (var client = new UpdateClient(UpdateFeed.GitHub, PublicKey, new FakeGitHub().Release("0.1.6")))
            {
                var update = await client.CheckAsync(Current, Exe, CancellationToken.None).ConfigureAwait(false);
                await client.DownloadAsync(update!, path, null, CancellationToken.None).ConfigureAwait(false);
                T.SequenceEqual(File.ReadAllBytes(path), NewExe);
            }

            var signed = Manifest("0.1.6", NewExe);
            var sameSize = NewExe.ToArray();
            sameSize[0] ^= 1;
            foreach (var tampered in new[] { sameSize, [.. NewExe, 1], NewExe[..^1] })
            {
                using var client = new UpdateClient(UpdateFeed.GitHub, PublicKey, new FakeGitHub().Release("0.1.6", exe: tampered, manifest: signed));
                var update = await client.CheckAsync(Current, Exe, CancellationToken.None).ConfigureAwait(false);
                await Fails(() => client.DownloadAsync(update!, path, null, CancellationToken.None)).ConfigureAwait(false);
                T.Expect(!File.Exists(path), "a tampered download is deleted");
            }
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    public static async Task TestRedirectsOnlyToGitHub()
    {
        foreach (var host in new[] { "https://evil.example.invalid", "http://release-assets.githubusercontent.com", "https://release-assets.githubusercontent.com.evil.example.invalid" })
        {
            var server = new FakeGitHub { DownloadHost = host }.Release("0.1.6");
            await Fails(() => Check(server)).ConfigureAwait(false);
            T.Expect(server.Requests.All(r => r.Scheme == "https" && r.Host is "api.github.com" or "github.com"), "nothing is requested from " + host);
        }

        T.Expect(!UpdateFeed.GitHub.Allows(new Uri("https://github.com@evil.example.invalid/")), "user info can't disguise a host");
    }

    public static void TestSwapCommitAndRollback()
    {
        var dir = T.TempDirectory();
        try
        {
            var (target, download) = (Path.Combine(dir, "FreeFlow.exe"), Path.Combine(dir, "download.exe"));
            File.WriteAllText(target, "old");
            File.WriteAllBytes(download, NewExe);
            var installer = new UpdateInstaller(target, attempts: 1);

            installer.Swap(download, FileFor(NewExe));
            T.SequenceEqual(File.ReadAllBytes(target), NewExe);
            T.Equal(File.ReadAllText(installer.BackupPath), "old");
            T.Equal(installer.Rollback(), true);
            T.Equal(File.ReadAllText(target), "old");
            T.Equal(installer.Rollback(), false);

            installer.Swap(download, FileFor(NewExe));
            installer.Commit();
            T.SequenceEqual(File.ReadAllBytes(target), NewExe);
            T.Expect(!File.Exists(installer.BackupPath) && !File.Exists(installer.IncomingPath), "no leftovers");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    public static void TestSwapKeepsOldExeWhenVerificationFails()
    {
        var dir = T.TempDirectory();
        try
        {
            var (target, download) = (Path.Combine(dir, "FreeFlow.exe"), Path.Combine(dir, "download.exe"));
            File.WriteAllText(target, "old");
            File.WriteAllText(download, "changed after download");
            var installer = new UpdateInstaller(target, attempts: 1);
            T.Throws<UpdateException>(() => installer.Swap(download, FileFor(NewExe)));
            T.Equal(File.ReadAllText(target), "old");
            T.Expect(!File.Exists(installer.IncomingPath) && !File.Exists(installer.BackupPath), "no leftovers");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    public static void TestFailedReplacementKeepsOldExeAndLeavesNoCopies()
    {
        var dir = T.TempDirectory();
        try
        {
            var download = Path.Combine(dir, "download.exe");
            File.WriteAllBytes(download, NewExe);
            var target = Path.Combine(dir, "FreeFlow.exe");
            File.WriteAllText(target, "old");
            var installer = new UpdateInstaller(target, attempts: 1);
            Directory.CreateDirectory(installer.BackupPath); // The backup can't be written.
            T.Throws<UnauthorizedAccessException>(() => installer.Swap(download, FileFor(NewExe)));
            T.Equal(File.ReadAllText(target), "old");
            T.Expect(!File.Exists(installer.IncomingPath), "no leftovers");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    public static void TestUpdateSettingsAreClamped()
    {
        var settings = new AppSettings { UpdateCheckIntervalHours = 0, SkippedUpdateVersion = null! };
        settings.Normalize();
        T.Equal(settings.UpdateCheckIntervalHours, 1);
        T.Equal(settings.SkippedUpdateVersion, "");
        T.Equal(new AppSettings().AutomaticUpdateChecks, true);
    }

    /// <summary>Checks files made by the release script (.github/scripts/windows-update-manifest.sh) when a test run provides them.</summary>
    public static void TestReleaseScriptOutputVerifies()
    {
        if (Environment.GetEnvironmentVariable("FREEFLOW_RELEASE_DIR") is not { Length: > 0 } dir) return;
        var key = File.ReadAllText(Path.Combine(dir, "public-key.txt"));
        var manifest = UpdateManifest.VerifyAndParse(File.ReadAllBytes(Path.Combine(dir, UpdateManifest.FileName)), File.ReadAllBytes(Path.Combine(dir, UpdateManifest.SignatureFileName)), key);
        T.Expect(manifest.Files.Count > 0, "lists files");
        foreach (var file in manifest.Files) UpdateManifest.VerifyFile(Path.Combine(dir, file.Name), file);
    }
}
