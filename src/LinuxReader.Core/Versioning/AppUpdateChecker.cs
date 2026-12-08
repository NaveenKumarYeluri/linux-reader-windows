using System.Net.Http.Headers;
using System.Text.Json;

namespace LinuxReader.Core.Versioning;

/// <summary>
/// Represents metadata about the latest published GitHub release compared against the running version.
/// </summary>
public sealed record ReleaseUpdateInfo(
    string LatestVersionTag,
    string ReleaseName,
    string ReleaseUrl,
    DateTimeOffset? PublishedAt,
    bool IsUpdateAvailable);

/// <summary>
/// Wraps the result of an asynchronous release check, capturing either parsed release info or an error summary.
/// </summary>
public sealed record ReleaseUpdateCheckResult(
    ReleaseUpdateInfo? Info,
    string? ErrorMessage)
{
    public bool Succeeded => Info is not null && ErrorMessage is null;
}

/// <summary>
/// Queries GitHub Releases to detect newer versions and parses SemVer tags safely.
/// </summary>
public static class AppUpdateChecker
{
    public const string ReleasesApiUrl = "https://api.github.com/repos/NaveenKumarYeluri/linux-reader-windows/releases/latest";
    public const string ReleasesPageUrl = "https://github.com/NaveenKumarYeluri/linux-reader-windows/releases";

    private static readonly HttpClient SharedHttpClient = CreateDefaultHttpClient();

    private static HttpClient CreateDefaultHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(8)
        };
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    /// <summary>
    /// Parses a version string such as "v1.3.1", "1.4.0-rc.1+abc", or "1.3" into a normalized 4-part <see cref="Version"/>.
    /// </summary>
    public static bool TryParseSemVer(string? rawVersion, out Version version, out bool isPreRelease)
    {
        version = new Version(0, 0, 0, 0);
        isPreRelease = false;

        if (string.IsNullOrWhiteSpace(rawVersion))
            return false;

        string trimmed = rawVersion.Trim();
        if (trimmed.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[1..];

        int plusIndex = trimmed.IndexOf('+');
        if (plusIndex >= 0)
            trimmed = trimmed[..plusIndex];

        int hyphenIndex = trimmed.IndexOf('-');
        if (hyphenIndex >= 0)
        {
            isPreRelease = true;
            trimmed = trimmed[..hyphenIndex];
        }

        string[] parts = trimmed.Split('.');
        if (parts.Length < 2 || parts.Length > 4)
            return false;

        Span<int> numericParts = stackalloc int[4];
        for (int i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], out int val) || val < 0)
                return false;
            numericParts[i] = val;
        }

        version = new Version(numericParts[0], numericParts[1], numericParts[2], numericParts[3]);
        return true;
    }

    /// <summary>
    /// Returns true if <paramref name="candidateVersion"/> represents a strictly newer version than <paramref name="currentVersion"/>.
    /// </summary>
    public static bool IsNewerVersion(string? currentVersion, string? candidateVersion)
    {
        if (!TryParseSemVer(currentVersion, out Version current, out bool currentPre))
            return false;
        if (!TryParseSemVer(candidateVersion, out Version candidate, out bool candidatePre))
            return false;

        int cmp = candidate.CompareTo(current);
        if (cmp != 0)
            return cmp > 0;

        // Same numeric triple: stable release supersedes a pre-release build
        return currentPre && !candidatePre;
    }

    /// <summary>
    /// Extracts release metadata from a GitHub Releases API JSON payload and computes update availability.
    /// </summary>
    public static ReleaseUpdateInfo? ParseLatestReleaseJson(string json, string currentVersion)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            string? tagName = root.TryGetProperty("tag_name", out var tagProp) && tagProp.ValueKind == JsonValueKind.String
                ? tagProp.GetString()?.Trim()
                : null;

            if (string.IsNullOrWhiteSpace(tagName) || !TryParseSemVer(tagName, out _, out _))
                return null;

            string releaseName = root.TryGetProperty("name", out var nameProp) && nameProp.ValueKind == JsonValueKind.String
                ? nameProp.GetString()?.Trim() ?? tagName
                : tagName;

            if (string.IsNullOrWhiteSpace(releaseName))
                releaseName = tagName;

            string? rawUrl = root.TryGetProperty("html_url", out var urlProp) && urlProp.ValueKind == JsonValueKind.String
                ? urlProp.GetString()?.Trim()
                : null;

            string safeUrl = SanitizeGitHubReleaseUrl(rawUrl);

            DateTimeOffset? publishedAt = null;
            if (root.TryGetProperty("published_at", out var pubProp) && pubProp.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(pubProp.GetString(), out DateTimeOffset parsedDate))
            {
                publishedAt = parsedDate;
            }

            string normalizedTag = tagName.StartsWith("v", StringComparison.OrdinalIgnoreCase)
                ? "v" + tagName[1..]
                : "v" + tagName;

            bool isUpdateAvailable = IsNewerVersion(currentVersion, tagName);
            return new ReleaseUpdateInfo(normalizedTag, releaseName, safeUrl, publishedAt, isUpdateAvailable);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Ensures any release link points over HTTPS to github.com; otherwise falls back to the repository releases page.
    /// </summary>
    public static string SanitizeGitHubReleaseUrl(string? candidateUrl)
    {
        if (!string.IsNullOrWhiteSpace(candidateUrl) &&
            Uri.TryCreate(candidateUrl, UriKind.Absolute, out Uri? uri) &&
            uri.Scheme == Uri.UriSchemeHttps &&
            string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
        {
            return uri.AbsoluteUri;
        }

        return ReleasesPageUrl;
    }

    /// <summary>
    /// Checks the GitHub Releases API for a newer version without throwing on network or HTTP failures.
    /// </summary>
    public static async Task<ReleaseUpdateCheckResult> CheckLatestReleaseAsync(
        string currentVersion,
        HttpClient? httpClient = null,
        CancellationToken cancellationToken = default)
    {
        HttpClient client = httpClient ?? SharedHttpClient;

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, ReleasesApiUrl);
            string uaVersion = currentVersion.TrimStart('v', 'V').Replace(' ', '-');
            if (string.IsNullOrWhiteSpace(uaVersion)) uaVersion = "1.0.0";
            request.Headers.UserAgent.TryParseAdd($"LinuxReaderWindows/{uaVersion}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

            using HttpResponseMessage response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return new ReleaseUpdateCheckResult(
                    null,
                    $"GitHub returned HTTP {(int)response.StatusCode} ({response.ReasonPhrase ?? "Error"}).");
            }

            string json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            ReleaseUpdateInfo? info = ParseLatestReleaseJson(json, currentVersion);
            if (info is null)
            {
                return new ReleaseUpdateCheckResult(null, "Unable to parse release information returned by GitHub.");
            }

            return new ReleaseUpdateCheckResult(info, null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new ReleaseUpdateCheckResult(null, "Update check timed out while contacting GitHub.");
        }
        catch (OperationCanceledException)
        {
            return new ReleaseUpdateCheckResult(null, "Update check canceled.");
        }
        catch (HttpRequestException ex)
        {
            return new ReleaseUpdateCheckResult(null, $"Unable to reach GitHub: {ex.Message}");
        }
        catch (Exception ex)
        {
            return new ReleaseUpdateCheckResult(null, $"Update check failed: {ex.Message}");
        }
    }
}
