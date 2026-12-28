using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FreeFlow.Core.Updates;

/// <param name="Notes">Plain-text release notes for every release newer than the installed one, newest first.</param>
public sealed record AvailableUpdate(Version Version, string Tag, DateTimeOffset? PublishedAt, string Notes, UpdateFile File);

/// <summary>Where updates come from. Only the end-to-end test uses anything but <see cref="GitHub"/>.</summary>
public sealed record UpdateFeed(Uri ReleasesApi, Uri DownloadBase, IReadOnlySet<string> AllowedHosts, bool AllowHttp = false)
{
    public static readonly UpdateFeed GitHub = new(
        new Uri("https://api.github.com/repos/blackenedstrang/freeflow/releases?per_page=30"),
        new Uri("https://github.com/blackenedstrang/freeflow/releases/download/"),
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "api.github.com", "github.com", "objects.githubusercontent.com", "release-assets.githubusercontent.com",
        });

    public bool Allows(Uri uri) =>
        (uri.Scheme == Uri.UriSchemeHttps || (AllowHttp && uri.Scheme == Uri.UriSchemeHttp))
        && uri.UserInfo.Length == 0 && AllowedHosts.Contains(uri.Host);
}

/// <summary>
/// Finds and downloads updates with anonymous GETs: no API keys, settings or user data are sent.
/// Redirects (GitHub uses them for release files) are followed only to the feed's allowed hosts.
/// </summary>
public sealed class UpdateClient : IDisposable
{
    private const int MaxRedirects = 5;
    private const int MaxReleaseListBytes = 4 * 1024 * 1024;
    private const int MaxNotesLength = 20_000;
    private static readonly TimeSpan MetadataTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(60);

    private readonly UpdateFeed _feed;
    private readonly string _publicKey;
    private readonly HttpClient _http;

    public UpdateClient(UpdateFeed feed, string publicKey, HttpMessageHandler? handler = null)
    {
        _feed = feed;
        _publicKey = publicKey;
        _http = new HttpClient(handler ?? new SocketsHttpHandler
        {
            UseCookies = false,
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(15),
        })
        { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("FreeFlow-Windows-Updater/1.0");
    }

    /// <summary>The newest verified release above <paramref name="current"/> that has a build named <paramref name="fileName"/>, or null.</summary>
    public async Task<AvailableUpdate?> CheckAsync(Version current, string fileName, CancellationToken ct)
    {
        var releases = ParseReleases(await GetBytesAsync(_feed.ReleasesApi, MaxReleaseListBytes, ct).ConfigureAwait(false))
            .Where(r => r.Version > current)
            .OrderByDescending(r => r.Version)
            .ToList();
        // A release whose files are still being uploaded (or that failed to publish) is passed over.
        if (releases.FirstOrDefault(r => r.Assets.Contains(UpdateManifest.FileName) && r.Assets.Contains(UpdateManifest.SignatureFileName) && r.Assets.Contains(fileName)) is not { } latest)
        {
            return null;
        }

        var manifestBytes = await GetBytesAsync(AssetUrl(latest.Tag, UpdateManifest.FileName), UpdateManifest.MaxManifestBytes, ct).ConfigureAwait(false);
        var signature = await GetBytesAsync(AssetUrl(latest.Tag, UpdateManifest.SignatureFileName), 1024, ct).ConfigureAwait(false);
        var manifest = UpdateManifest.VerifyAndParse(manifestBytes, signature, _publicKey);
        // The signed version must match the tag, so an old signed manifest cannot be replayed under a newer tag.
        if (!UpdateVersion.TryParse(manifest.Version, out var signedVersion) || signedVersion != latest.Version)
        {
            throw new UpdateException("The update's version does not match its signature. It was not installed.");
        }

        var file = manifest.Files.FirstOrDefault(f => f.Name == fileName) ?? throw new UpdateException("The update has no build for this PC.");
        var notes = string.Join("\n\n", releases.Where(r => r.Version <= latest.Version).Select(r => $"FreeFlow {r.Version}\n{r.Notes}".TrimEnd()));
        return new AvailableUpdate(latest.Version, latest.Tag, latest.PublishedAt, notes.Length > MaxNotesLength ? notes[..MaxNotesLength] + "…" : notes, file);
    }

    /// <summary>Downloads the update to <paramref name="destination"/> and verifies it. A failed or tampered file is deleted.</summary>
    public async Task DownloadAsync(AvailableUpdate update, string destination, IProgress<double>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        try
        {
            using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
            stall.CancelAfter(StallTimeout);
            using var response = await GetAsync(AssetUrl(update.Tag, update.File.Name), stall.Token).ConfigureAwait(false);
            await using (var source = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false))
            await using (var target = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[128 * 1024];
                long total = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, stall.Token).ConfigureAwait(false)) > 0)
                {
                    stall.CancelAfter(StallTimeout); // Only a stalled download times out, not a slow one.
                    total += read;
                    if (total > update.File.Size) throw new UpdateException("The downloaded update is larger than expected. It was not installed.");
                    await target.WriteAsync(buffer.AsMemory(0, read), stall.Token).ConfigureAwait(false);
                    progress?.Report((double)total / update.File.Size);
                }
            }

            UpdateManifest.VerifyFile(destination, update.File);
        }
        catch (Exception ex)
        {
            TryDelete(destination);
            throw ex switch
            {
                UpdateException => ex,
                OperationCanceledException when ct.IsCancellationRequested => ex,
                OperationCanceledException => new UpdateException("The download stalled. Try again later.", ex),
                HttpRequestException or IOException => new UpdateException("The update could not be downloaded. Check your connection and disk space.", ex),
                _ => ex,
            };
        }
    }

    public void Dispose() => _http.Dispose();

    private Uri AssetUrl(string tag, string name) => new(_feed.DownloadBase, Uri.EscapeDataString(tag) + "/" + Uri.EscapeDataString(name));

    private sealed record Release(Version Version, string Tag, DateTimeOffset? PublishedAt, string Notes, HashSet<string> Assets);

    private static List<Release> ParseReleases(byte[] json)
    {
        try
        {
            var result = new List<Release>();
            foreach (var node in JsonNode.Parse(json) as JsonArray ?? throw new JsonException("not a list"))
            {
                if (node is not JsonObject release || (bool?)release["draft"] == true) continue;
                var tag = (string?)release["tag_name"];
                if (!UpdateVersion.TryParseTag(tag, out var version)) continue;
                var assets = (release["assets"] as JsonArray ?? []).OfType<JsonObject>()
                    .Where(a => (string?)a["state"] is null or "uploaded")
                    .Select(a => (string?)a["name"]).OfType<string>().ToHashSet(StringComparer.Ordinal);
                DateTimeOffset? published = DateTimeOffset.TryParse((string?)release["published_at"], System.Globalization.CultureInfo.InvariantCulture, out var date) ? date : null;
                result.Add(new Release(version, tag!, published, ((string?)release["body"] ?? "").Trim(), assets));
            }

            return result;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            throw new UpdateException("The update server sent an unexpected answer.", ex);
        }
    }

    private async Task<byte[]> GetBytesAsync(Uri url, int maxBytes, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(MetadataTimeout);
        try
        {
            using var response = await GetAsync(url, timeout.Token).ConfigureAwait(false);
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var result = new MemoryStream();
            var buffer = new byte[16 * 1024];
            int read;
            while ((read = await stream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) > 0)
            {
                if (result.Length + read > maxBytes) throw new UpdateException("The update server sent an unexpected answer.");
                result.Write(buffer, 0, read);
            }

            return result.ToArray();
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new UpdateException("The update check timed out.", ex);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new UpdateException("Could not reach GitHub to check for updates.", ex);
        }
    }

    private async Task<HttpResponseMessage> GetAsync(Uri url, CancellationToken ct)
    {
        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            if (!_feed.Allows(url)) throw new UpdateException("The update server redirected to an unexpected address. Nothing was downloaded.");
            var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect
                && response.Headers.Location is { } location)
            {
                response.Dispose();
                url = new Uri(url, location);
                continue;
            }

            if (response.StatusCode == HttpStatusCode.OK) return response;
            var status = (int)response.StatusCode;
            response.Dispose();
            throw new UpdateException(status is 403 or 429
                ? "GitHub is limiting requests right now. Try again later."
                : $"The update server answered with an error (HTTP {status}).");
        }

        throw new UpdateException("The update server redirected too many times.");
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
