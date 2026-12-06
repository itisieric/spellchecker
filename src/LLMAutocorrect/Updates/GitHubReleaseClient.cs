using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LLMAutocorrect.Updates;

internal sealed record ReleaseCandidate(Version Version, long Size, string Hash, Uri Download);

internal sealed class GitHubReleaseClient(HttpClient http)
{
    internal const string Repository = "itisieric/spellchecker";
    private static readonly Uri Latest = new($"https://api.github.com/repos/{Repository}/releases/latest");
    private const int MaxMetadataBytes = 256 * 1024;
    internal const int MaxExecutableBytes = 32 * 1024 * 1024;

    internal static HttpClient CreateHttpClient() => new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false
    }) { Timeout = Timeout.InfiniteTimeSpan };

    internal async Task<ReleaseCandidate?> FindAsync(Version installed, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Latest);
        request.Headers.UserAgent.ParseAdd($"Spellchecker/{installed}");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var metadata = new MemoryStream();
        await CopyBoundedAsync(input, metadata, MaxMetadataBytes, cancellationToken);
        return ReadCandidate(metadata.ToArray(), installed);
    }

    internal static ReleaseCandidate? ReadCandidate(ReadOnlySpan<byte> json, Version installed)
    {
        var release = JsonSerializer.Deserialize<Release>(json);
        if (release is not { Draft: false, Prerelease: false, Tag: ['v', ..] } ||
            !AppVersion.TryParseStable(release.Tag[1..], out var version) || version <= installed) return null;

        var expectedUrl = new Uri($"https://github.com/{Repository}/releases/download/{release.Tag}/{AppVersion.ExecutableName}");
        var executables = release.Assets?.Where(asset => asset?.Name == AppVersion.ExecutableName).ToArray();
        if (executables is not [var asset] || asset is not { State: "uploaded", Size: > 0 and <= MaxExecutableBytes } ||
            asset.Download != expectedUrl.AbsoluteUri || asset.Digest is not { Length: 71 } ||
            !asset.Digest.StartsWith("sha256:", StringComparison.Ordinal) || !IsHash(asset.Digest[7..]))
            throw new InvalidDataException("Release has no verifiable Windows executable.");

        return new ReleaseCandidate(version, asset.Size, asset.Digest[7..], expectedUrl);
    }

    internal async Task DownloadAsync(ReleaseCandidate release, string destination, CancellationToken cancellationToken)
    {
        var uri = release.Download;
        for (var redirects = 0; redirects <= 3; redirects++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd($"Spellchecker/{AppVersion.Current}");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.StatusCode is HttpStatusCode.Moved or HttpStatusCode.Found or HttpStatusCode.SeeOther
                or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                if (response.Headers.Location is not { } location || !IsReleaseCdn(location))
                    throw new InvalidDataException("Unrecognized release download redirect.");
                uri = location;
                continue;
            }

            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is long length && length != release.Size)
                throw new InvalidDataException("Unexpected release download length.");
            await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
            await using (var file = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192, true))
            {
                var received = await CopyBoundedAsync(input, file, release.Size, cancellationToken);
                if (received != release.Size) throw new InvalidDataException("Incomplete release download.");
            }
            ValidateFile(destination, release.Hash, release.Version);
            return;
        }
        throw new InvalidDataException("Too many release download redirects.");
    }

    internal static void ValidateFile(string path, string hash, Version version)
    {
        using var file = File.OpenRead(path);
        if (file.Length is <= 0 or > MaxExecutableBytes || !IsHash(hash) ||
            !Convert.ToHexString(SHA256.HashData(file)).Equals(hash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Release checksum did not match.");
        if (!AppVersion.MatchesExecutable(path, version))
            throw new InvalidDataException("Release executable version did not match.");
    }

    internal static bool IsHash(string value) => value.Length == 64 && value.All(Uri.IsHexDigit);

    private static bool IsReleaseCdn(Uri uri) => uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps &&
        uri.IsDefaultPort && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0 &&
        uri.Host is "release-assets.githubusercontent.com" or "objects.githubusercontent.com";

    private static async Task<long> CopyBoundedAsync(Stream source, Stream destination, long limit,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[32 * 1024];
        long total = 0;
        while (await source.ReadAsync(buffer.AsMemory(), cancellationToken) is var count && count > 0)
        {
            total += count;
            if (total > limit) throw new InvalidDataException("Release data exceeded its size limit.");
            await destination.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
        }
        return total;
    }

    private sealed record Release(
        [property: JsonPropertyName("tag_name")] string? Tag,
        [property: JsonPropertyName("draft")] bool? Draft,
        [property: JsonPropertyName("prerelease")] bool? Prerelease,
        [property: JsonPropertyName("assets")] Asset?[]? Assets);

    private sealed record Asset(
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("state")] string? State,
        [property: JsonPropertyName("size")] long Size,
        [property: JsonPropertyName("digest")] string? Digest,
        [property: JsonPropertyName("browser_download_url")] string? Download);
}
