using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;

namespace Spotlight.Services;

public sealed record UpdateCheckResult(
    bool IsUpdateAvailable,
    string CurrentVersion,
    string LatestVersion,
    string? ReleaseNotes,
    string? InstallerDownloadUrl,
    string? ReleasePageUrl,
    string? ErrorMessage);

/// <summary>
/// GitHub Releases uzerinden uygulama guncellemelerini denetler ve kurulum dosyasini indirir.
/// </summary>
public static class UpdateService
{
    private const string UserAgentHeader = "Spotlight/1.2.1";
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    private static readonly HttpClient HttpClient = new();

    /// <summary>
    /// Calisan uygulamanin surumunu Major.Minor.Build biciminde dondurur.
    /// </summary>
    public static string GetCurrentVersion()
    {
        Version? version = Assembly.GetExecutingAssembly().GetName().Version;
        if (version is null)
            return "1.0.0";

        int major = Math.Max(0, version.Major);
        int minor = Math.Max(0, version.Minor);
        int build = Math.Max(0, version.Build);
        return $"{major}.{minor}.{build}";
    }

    /// <summary>
    /// GitHub Releases API yanitini ayristirir ve surum karsilastirmasi yapar.
    /// </summary>
    public static UpdateCheckResult ParseReleaseJson(string json, string currentVersion)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new UpdateCheckResult(
                false,
                currentVersion,
                currentVersion,
                null,
                null,
                null,
                "Empty release payload.");
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;

            string rawTag = root.TryGetProperty("tag_name", out JsonElement tagEl) && tagEl.ValueKind == JsonValueKind.String
                ? tagEl.GetString() ?? string.Empty
                : string.Empty;

            string latestVersion = rawTag.Trim().TrimStart('v', 'V');
            if (string.IsNullOrWhiteSpace(latestVersion))
                latestVersion = currentVersion;

            string? releaseNotes = root.TryGetProperty("body", out JsonElement bodyEl) && bodyEl.ValueKind == JsonValueKind.String
                ? bodyEl.GetString()
                : null;

            string? releasePageUrl = root.TryGetProperty("html_url", out JsonElement urlEl) && urlEl.ValueKind == JsonValueKind.String
                ? urlEl.GetString()
                : null;

            string? installerUrl = FindInstallerAssetUrl(root);

            bool isUpdateAvailable = TryParseComparableVersion(latestVersion, out Version? latestParsed)
                && TryParseComparableVersion(currentVersion, out Version? currentParsed)
                && latestParsed! > currentParsed!;

            return new UpdateCheckResult(
                isUpdateAvailable,
                currentVersion,
                latestVersion,
                releaseNotes,
                installerUrl,
                releasePageUrl,
                null);
        }
        catch (JsonException ex)
        {
            return new UpdateCheckResult(
                false,
                currentVersion,
                currentVersion,
                null,
                null,
                null,
                ex.Message);
        }
    }

    /// <summary>
    /// Belirtilen GitHub deposunun en son surumunu denetler.
    /// </summary>
    public static async Task<UpdateCheckResult> CheckForUpdatesAsync(string repo, CancellationToken ct)
    {
        string currentVersion = GetCurrentVersion();

        if (string.IsNullOrWhiteSpace(repo))
        {
            return new UpdateCheckResult(
                false,
                currentVersion,
                currentVersion,
                null,
                null,
                null,
                "Repository name is empty.");
        }

        string requestUri = $"https://api.github.com/repos/{repo.Trim()}/releases/latest";

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(RequestTimeout);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgentHeader);
            request.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");

            using HttpResponseMessage response = await HttpClient
                .SendAsync(request, HttpCompletionOption.ResponseContentRead, timeoutCts.Token)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return new UpdateCheckResult(
                    false,
                    currentVersion,
                    currentVersion,
                    null,
                    null,
                    null,
                    $"HTTP {(int)response.StatusCode} ({response.ReasonPhrase})");
            }

            string json = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
            return ParseReleaseJson(json, currentVersion);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new UpdateCheckResult(
                false,
                currentVersion,
                currentVersion,
                null,
                null,
                null,
                "Update check timed out.");
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult(
                false,
                currentVersion,
                currentVersion,
                null,
                null,
                null,
                ex.Message);
        }
    }

    /// <summary>
    /// Kurulum dosyasini gecici klasore indirir ve yerel dosya yolunu dondurur.
    /// Ilerleme 0.0 ile 1.0 arasinda bildirilir.
    /// </summary>
    public static async Task<string> DownloadInstallerAsync(
        string downloadUrl,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(downloadUrl))
            throw new ArgumentException("Download URL cannot be empty.", nameof(downloadUrl));

        string tempDir = Path.Combine(Path.GetTempPath(), "Spotlight-Update");
        Directory.CreateDirectory(tempDir);
        string destinationPath = Path.Combine(tempDir, "Spotlight-Setup.exe");

        using var request = new HttpRequestMessage(HttpMethod.Get, downloadUrl);
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgentHeader);

        using HttpResponseMessage response = await HttpClient
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);

        response.EnsureSuccessStatusCode();

        long? totalBytes = response.Content.Headers.ContentLength;

        await using Stream contentStream = await response.Content
            .ReadAsStreamAsync(ct)
            .ConfigureAwait(false);

        await using var fileStream = new FileStream(
            destinationPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 81920,
            useAsync: true);

        byte[] buffer = new byte[81920];
        long totalRead = 0;
        int bytesRead;

        while ((bytesRead = await contentStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), ct).ConfigureAwait(false);
            totalRead += bytesRead;

            if (totalBytes is > 0)
                progress?.Report(Math.Clamp((double)totalRead / totalBytes.Value, 0.0, 1.0));
        }

        await fileStream.FlushAsync(ct).ConfigureAwait(false);
        progress?.Report(1.0);

        return destinationPath;
    }

    private static string? FindInstallerAssetUrl(JsonElement root)
    {
        if (!root.TryGetProperty("assets", out JsonElement assetsEl) || assetsEl.ValueKind != JsonValueKind.Array)
            return null;

        string? fallbackExeUrl = null;

        foreach (JsonElement asset in assetsEl.EnumerateArray())
        {
            string? name = asset.TryGetProperty("name", out JsonElement nameEl) && nameEl.ValueKind == JsonValueKind.String
                ? nameEl.GetString()
                : null;

            string? url = asset.TryGetProperty("browser_download_url", out JsonElement dlEl) && dlEl.ValueKind == JsonValueKind.String
                ? dlEl.GetString()
                : null;

            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url))
                continue;

            if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                continue;

            if (name.StartsWith("Spotlight-Setup-", StringComparison.OrdinalIgnoreCase))
                return url;

            fallbackExeUrl ??= url;
        }

        return fallbackExeUrl;
    }

    private static bool TryParseComparableVersion(string raw, out Version? normalized)
    {
        normalized = null;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        string cleaned = raw.Trim().TrimStart('v', 'V');
        int suffixIndex = cleaned.IndexOfAny(['-', '+']);
        if (suffixIndex > 0)
            cleaned = cleaned[..suffixIndex];

        if (!Version.TryParse(cleaned, out Version? parsed))
            return false;

        normalized = new Version(
            Math.Max(0, parsed.Major),
            Math.Max(0, parsed.Minor),
            Math.Max(0, parsed.Build),
            Math.Max(0, parsed.Revision));
        return true;
    }
}
