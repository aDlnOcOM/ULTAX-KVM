using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace Ultax;

internal sealed record UpdateRelease(Version Version, long Bytes, string Digest)
{
    internal const string Repository = "https://github.com/aDlnOcOM/ULTAX-KVM";
    internal const string Latest = "https://api.github.com/repos/aDlnOcOM/ULTAX-KVM/releases/latest";
    internal const long MaxBytes = 256L << 20;
    internal string Archive => $"ULTAXKVM-{Version}-win-x64.zip";
    internal string Url => $"{Repository}/releases/download/v{Version}/{Archive}";

    internal bool NewerThan(string installed)
    {
        var parts = installed.Split('+')[0].Split('-', 2);
        var current = System.Version.Parse(parts[0]);
        return Version > current || (Version == current && parts.Length > 1);
    }

    internal static UpdateRelease Parse(ReadOnlyMemory<byte> json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var tag = root.GetProperty("tag_name").GetString();
        if (root.GetProperty("draft").GetBoolean() || root.GetProperty("prerelease").GetBoolean() ||
            tag is not { Length: > 1 } || tag[0] != 'v' ||
            !System.Version.TryParse(tag[1..], out var version) || version.Build < 0 || version.Revision >= 0 ||
            tag != "v" + version)
            throw new InvalidDataException("Not a stable release.");
        var release = new UpdateRelease(version, 0, "");
        var assets = root.GetProperty("assets").EnumerateArray()
            .Where(a => a.GetProperty("name").GetString() == release.Archive).ToArray();
        if (assets.Length != 1) throw new InvalidDataException("Missing or ambiguous x64 package.");
        var asset = assets[0];
        var digest = asset.GetProperty("digest").GetString();
        long size = asset.GetProperty("size").GetInt64();
        if (asset.GetProperty("state").GetString() != "uploaded" ||
            asset.GetProperty("browser_download_url").GetString() != release.Url ||
            size is <= 0 or > MaxBytes || digest is not { Length: 71 } ||
            !digest.StartsWith("sha256:", StringComparison.Ordinal) || !digest[7..].All(char.IsAsciiHexDigit))
            throw new InvalidDataException("Unexpected package metadata.");
        return release with { Bytes = size, Digest = digest[7..].ToLowerInvariant() };
    }

    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.None
    }) { Timeout = Timeout.InfiniteTimeSpan };

    private static async Task<HttpResponseMessage> Get(Uri url, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("ULTAX-KVM-Updater/1.0");
        return await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
    }

    internal static async Task<UpdateRelease> Check(CancellationToken ct)
    {
        using var response = await Get(new(Latest), ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        const int max = 1024 * 1024;
        await response.Content.LoadIntoBufferAsync(max, ct).ConfigureAwait(false);
        return Parse(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
    }

    internal static bool IsAssetHost(Uri url) => url.IsAbsoluteUri && url.Scheme == Uri.UriSchemeHttps &&
        url.IsDefaultPort && url.UserInfo.Length == 0 &&
        url.Host is "release-assets.githubusercontent.com" or "objects.githubusercontent.com" or "github-releases.githubusercontent.com";

    internal async Task Download(string path, IProgress<int> progress, CancellationToken ct)
    {
        var url = new Uri(Url);
        for (int i = 0; i < 4; ++i)
        {
            using var response = await Get(url, ct).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Found or HttpStatusCode.MovedPermanently or
                HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                if (response.Headers.Location is not { } next || !IsAssetHost(next))
                    throw new InvalidDataException("Unexpected download host.");
                url = next;
                continue;
            }
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is long size && size != Bytes)
                throw new InvalidDataException("Download size changed.");
            using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
            byte[] buffer = new byte[81920];
            long total = 0;
            int previous = -1;
            while (true)
            {
                int count = await input.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (count == 0) break;
                total += count;
                if (total > Bytes) throw new InvalidDataException("Oversized download.");
                await output.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
                int percent = (int)(total * 100 / Bytes);
                if (percent != previous) progress.Report(previous = percent);
            }
            if (total != Bytes) throw new InvalidDataException("Incomplete package.");
            return;
        }
        throw new InvalidDataException("Unexpected redirects.");
    }

    internal async Task Verify(Stream stream, CancellationToken ct)
    {
        if (stream.Length != Bytes ||
            !Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false)).Equals(Digest, StringComparison.Ordinal))
            throw new InvalidDataException("SHA-256 mismatch.");
        stream.Position = 0;
    }
}
