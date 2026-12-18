using System.Runtime.InteropServices;
using System.Text.Json;

namespace GitCraft.Services;

/// <summary>
/// A newer GitCraft release found on GitHub, with the zip that matches the running process.
/// </summary>
public sealed record UpdateRelease(
    Version Version,
    string Tag,
    string Notes,
    string PageUrl,
    string AssetName,
    string DownloadUrl,
    long Size,
    string? Sha256)
{
    public string DisplayVersion => UpdateReleaseParser.Format(Version);
}

/// <summary>
/// Pure logic behind the updater (no network, no UI) so it can be smoke-tested: reading the
/// GitHub "latest release" JSON, comparing versions and choosing the zip for this machine.
/// </summary>
public static class UpdateReleaseParser
{
    /// <summary>
    /// Parses a release tag such as <c>v1.8.0</c> or <c>1.8</c> into a three-part version.
    /// Returns null for anything else (pre-release suffixes like <c>-beta</c> are not updates).
    /// </summary>
    public static Version? ParseVersion(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;

        var text = tag.Trim();
        if (text.StartsWith('v') || text.StartsWith('V')) text = text[1..];
        if (!Version.TryParse(text, out var parsed)) return null;
        return Normalize(parsed);
    }

    /// <summary>
    /// Drops the revision part and turns missing parts into zeros, so 1.7.0 (a tag) and
    /// 1.7.0.0 (an assembly version) compare as equal.
    /// </summary>
    public static Version Normalize(Version version)
        => new(Math.Max(version.Major, 0), Math.Max(version.Minor, 0), Math.Max(version.Build, 0));

    public static string Format(Version version)
    {
        var normalized = Normalize(version);
        return $"{normalized.Major}.{normalized.Minor}.{normalized.Build}";
    }

    /// <summary>The runtime identifier used in release zip names: <c>win-x64</c> or <c>win-arm64</c>.</summary>
    public static string? RuntimeIdentifierFor(Architecture architecture) => architecture switch
    {
        Architecture.X64 => "win-x64",
        Architecture.Arm64 => "win-arm64",
        _ => null
    };

    /// <summary>The release zip name for a version and runtime, as the release workflow writes it.</summary>
    public static string AssetNameFor(Version version, string runtimeIdentifier)
        => $"GitCraft-v{Format(version)}-{runtimeIdentifier}.zip";

    /// <summary>Reads <c>sha256:&lt;hex&gt;</c> into lowercase hex; null when absent or not a SHA-256.</summary>
    public static string? ParseSha256Digest(string? digest)
    {
        if (string.IsNullOrWhiteSpace(digest)) return null;

        const string prefix = "sha256:";
        var text = digest.Trim();
        if (!text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;

        var hex = text[prefix.Length..].ToLowerInvariant();
        if (hex.Length != 64) return null;
        foreach (var c in hex)
        {
            if (c is not (>= '0' and <= '9' or >= 'a' and <= 'f')) return null;
        }

        return hex;
    }

    /// <summary>
    /// Reads the JSON of <c>GET /repos/{owner}/{repo}/releases/latest</c> and returns the release
    /// when it is newer than <paramref name="current"/> and has a zip for
    /// <paramref name="runtimeIdentifier"/>. Drafts, pre-releases, unparsable tags and releases
    /// without a matching zip return null. Never throws.
    /// </summary>
    public static UpdateRelease? ParseLatest(string json, Version current, string runtimeIdentifier)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (GetBool(root, "draft") || GetBool(root, "prerelease")) return null;

            var tag = GetString(root, "tag_name");
            var version = ParseVersion(tag);
            if (tag is null || version is null) return null;
            if (version <= Normalize(current)) return null;

            if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var expectedName = AssetNameFor(version, runtimeIdentifier);
            foreach (var asset in assets.EnumerateArray())
            {
                var name = GetString(asset, "name");
                if (!string.Equals(name, expectedName, StringComparison.OrdinalIgnoreCase)) continue;

                var url = GetString(asset, "browser_download_url");
                if (!IsGitHubHttpsUrl(url)) return null;

                var size = asset.TryGetProperty("size", out var sizeElement)
                           && sizeElement.ValueKind == JsonValueKind.Number
                           && sizeElement.TryGetInt64(out var bytes)
                    ? bytes
                    : 0;

                return new UpdateRelease(
                    version,
                    tag,
                    GetString(root, "body") ?? string.Empty,
                    IsGitHubHttpsUrl(GetString(root, "html_url")) ? GetString(root, "html_url")! : string.Empty,
                    name!,
                    url!,
                    size,
                    ParseSha256Digest(GetString(asset, "digest")));
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>True when a release should be offered: newer than what runs and not the version the user skipped.</summary>
    public static bool ShouldOffer(UpdateRelease? release, string? skippedVersion)
    {
        if (release is null) return false;
        var skipped = ParseVersion(skippedVersion);
        return skipped is null || release.Version != skipped;
    }

    private static bool IsGitHubHttpsUrl(string? url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri)
           && uri.Scheme == Uri.UriSchemeHttps
           && string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase);

    private static string? GetString(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool GetBool(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
}
