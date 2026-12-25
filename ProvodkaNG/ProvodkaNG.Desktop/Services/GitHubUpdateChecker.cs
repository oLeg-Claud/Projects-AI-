using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace ProvodkaNG.Desktop.Services;

public enum ReleaseUpdateStatus { Available, NoStableRelease, NotNewer, InvalidRelease, Unavailable }

public sealed record ReleaseUpdateInfo(Version Version, string InstallerName, bool HasChecksum)
{
    public Uri ReleasePage => GitHubUpdateChecker.ReleasePageFor(Version);
}

public sealed record ReleaseUpdateResult(ReleaseUpdateStatus Status, ReleaseUpdateInfo? Release = null);

public interface IReleaseUpdateChecker
{
    Task<ReleaseUpdateResult> CheckAsync(Version currentVersion, CancellationToken cancellationToken);
}

/// <summary>
/// Read-only metadata check for the fixed public stable Releases channel. This service
/// cannot download or execute an installer and never accepts a repository/token from
/// the application settings or release metadata.
/// </summary>
public sealed class GitHubUpdateChecker : IReleaseUpdateChecker
{
    public const string Repository = "oLeg-Claud/Projects-AI-";
    internal const string LatestEndpoint = "https://api.github.com/repos/" + Repository + "/releases/latest";
    internal const int MaxResponseBytes = 1024 * 1024;
    internal const int MaxVersionComponent = 65534; // same as ReleaseVersion.ps1 and assembly version
    private static readonly HttpClient DefaultHttp = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseDefaultCredentials = false
    });
    private readonly HttpClient _http;
    private readonly TimeSpan _timeout;

    public GitHubUpdateChecker() : this(DefaultHttp, TimeSpan.FromSeconds(8)) { }

    internal GitHubUpdateChecker(HttpClient http, TimeSpan timeout)
    {
        _http = http;
        _timeout = timeout;
    }

    public async Task<ReleaseUpdateResult> CheckAsync(Version currentVersion, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_timeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, LatestEndpoint);
            request.Headers.UserAgent.Add(new ProductInfoHeaderValue("ProvodkaNG", "update-check"));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            request.Headers.Add("X-GitHub-Api-Version", "2026-03-10");

            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                .ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return new(ReleaseUpdateStatus.NoStableRelease);
            if (!response.IsSuccessStatusCode)
                return new(ReleaseUpdateStatus.Unavailable);
            if (response.Content.Headers.ContentLength > MaxResponseBytes)
                return new(ReleaseUpdateStatus.InvalidRelease);

            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            using var memory = new MemoryStream();
            var buffer = new byte[8192];
            while (true)
            {
                int read = await stream.ReadAsync(buffer, deadline.Token).ConfigureAwait(false);
                if (read == 0) break;
                if (memory.Length + read > MaxResponseBytes)
                    return new(ReleaseUpdateStatus.InvalidRelease);
                memory.Write(buffer, 0, read);
            }
            memory.Position = 0;
            using var doc = await JsonDocument.ParseAsync(memory, cancellationToken: deadline.Token).ConfigureAwait(false);
            return Parse(doc.RootElement, Normalize(currentVersion));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(ReleaseUpdateStatus.Unavailable); // bounded timeout (including content streaming)
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return new(ReleaseUpdateStatus.Unavailable);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return new(ReleaseUpdateStatus.InvalidRelease);
        }
    }

    public static Version Normalize(Version version) =>
        new(version.Major, version.Minor, Math.Max(0, version.Build), Math.Max(0, version.Revision));

    public static Uri ReleasePageFor(Version version) =>
        new($"https://github.com/{Repository}/releases/tag/v{Normalize(version).ToString(4)}");

    public static string InstallerNameFor(Version version) =>
        $"ProvodkaNG-{Normalize(version).ToString(4)}-win-x64-Setup.exe";

    public static bool IsValidOffer(ReleaseUpdateInfo? release, Version currentVersion) =>
        release is not null &&
        release.Version.Build >= 0 && release.Version.Revision >= 0 &&
        release.Version.Major <= MaxVersionComponent && release.Version.Minor <= MaxVersionComponent &&
        release.Version.Build <= MaxVersionComponent && release.Version.Revision <= MaxVersionComponent &&
        release.Version > Normalize(currentVersion) &&
        string.Equals(release.InstallerName, InstallerNameFor(release.Version), StringComparison.Ordinal);

    internal static ReleaseUpdateResult Parse(JsonElement release, Version currentVersion)
    {
        if (release.ValueKind != JsonValueKind.Object ||
            !RequiredFalse(release, "draft") || !RequiredFalse(release, "prerelease"))
            return new(ReleaseUpdateStatus.InvalidRelease);
        if (!TryParseTag(GetString(release, "tag_name"), out Version? version))
            return new(ReleaseUpdateStatus.InvalidRelease);
        if (!IsExactUrl(GetString(release, "html_url"), ReleasePageFor(version).AbsoluteUri))
            return new(ReleaseUpdateStatus.InvalidRelease);

        if (version <= Normalize(currentVersion))
            return new(ReleaseUpdateStatus.NotNewer);

        if (!release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            return new(ReleaseUpdateStatus.InvalidRelease);
        var expectedName = InstallerNameFor(version);
        int executables = 0, validInstallers = 0, checksums = 0;
        bool validChecksum = false;

        foreach (var asset in assets.EnumerateArray())
        {
            if (asset.ValueKind != JsonValueKind.Object)
                return new(ReleaseUpdateStatus.InvalidRelease);
            string? name = GetString(asset, "name");
            if (name is null)
                return new(ReleaseUpdateStatus.InvalidRelease);

            if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                executables++;
                if (string.Equals(name, expectedName, StringComparison.Ordinal) && IsUploadedAsset(asset, version, name))
                    validInstallers++;
            }
            else if (string.Equals(name, expectedName + ".sha256", StringComparison.OrdinalIgnoreCase))
            {
                checksums++;
                validChecksum = string.Equals(name, expectedName + ".sha256", StringComparison.Ordinal) &&
                    IsUploadedAsset(asset, version, name);
            }
        }

        // Exactly one installer for this version, no variants that could confuse the operator.
        // A checksum asset is optional metadata, not proof of authenticity or byte verification.
        if (executables != 1 || validInstallers != 1 || checksums > 1 || checksums == 1 && !validChecksum)
            return new(ReleaseUpdateStatus.InvalidRelease);

        return new(ReleaseUpdateStatus.Available, new(version, expectedName, validChecksum));
    }

    private static bool TryParseTag(string? tag, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Version? version)
    {
        version = null;
        if (tag is null || tag.Length < 8 || tag[0] != 'v') return false;
        string number = tag[1..];
        var parts = number.Split('.');
        if (parts.Length != 4) return false;
        foreach (string part in parts)
            if (part.Length == 0 || part.Any(c => c < '0' || c > '9') ||
                (part.Length > 1 && part[0] == '0') ||
                !int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out int component) ||
                component > MaxVersionComponent)
                return false;
        return Version.TryParse(number, out version) && version.ToString(4) == number;
    }

    private static bool RequiredFalse(JsonElement item, string key) =>
        item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.False;

    private static string? GetString(JsonElement item, string key) =>
        item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool IsUploadedAsset(JsonElement asset, Version version, string name) =>
        GetString(asset, "state") == "uploaded" &&
        asset.TryGetProperty("size", out var size) && size.ValueKind == JsonValueKind.Number &&
        size.TryGetInt64(out long bytes) && bytes > 0 &&
        IsExactUrl(GetString(asset, "browser_download_url"),
            $"https://github.com/{Repository}/releases/download/v{version.ToString(4)}/{name}");

    private static bool IsExactUrl(string? supplied, string expected) =>
        string.Equals(supplied, expected, StringComparison.Ordinal);
}
