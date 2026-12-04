using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FrameExtracting.App.Updates;

internal sealed record ReleaseUpdate(string Tag, Version Version, string Asset, long Size, byte[] Digest)
{
    public Uri Notes => new($"{GitHubUpdates.Repository}/releases/tag/{Tag}");
    public Uri Download => new($"{GitHubUpdates.Repository}/releases/download/{Tag}/{Asset}");
}

internal static class GitHubUpdates
{
    internal const string Repository = "https://github.com/CWXDEV/FrameExtracting";
    internal const long ArchiveLimit = 512L * 1024 * 1024;
    private const string LatestRelease = "https://api.github.com/repos/CWXDEV/FrameExtracting/releases/latest";
    private static readonly HttpClient Client = CreateClient();

    internal static string? AssetName => RuntimeInformation.ProcessArchitecture == Architecture.X64
        ? OperatingSystem.IsWindows() ? "FrameExtracting-win-x64.zip"
        : OperatingSystem.IsLinux() ? "FrameExtracting-linux-x64.tar.gz" : null
        : null;

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = 2 * 1024 * 1024 };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("FrameExtracting-Updater/1.0");
        return client;
    }

    internal static bool TryParseVersion(string? value, out Version version, out bool prerelease)
    {
        version = null!;
        prerelease = false;
        if (string.IsNullOrEmpty(value)) return false;
        var dash = value.IndexOf('-');
        var core = dash < 0 ? value : value[..dash];
        if (!Version.TryParse(core, out var number) || number.Build < 0 || number.Revision >= 0 || number.ToString() != core)
            return false;
        if (dash >= 0)
        {
            foreach (var part in value[(dash + 1)..].Split('.'))
            {
                if (part.Length == 0) return false;
                foreach (var character in part)
                    if (!char.IsAsciiLetterOrDigit(character) && character != '-') return false;
            }
        }

        version = number;
        prerelease = dash >= 0;
        return true;
    }

    internal static bool IsNewer(Version release, string installed) =>
        TryParseVersion(installed, out var current, out var prerelease) &&
        (release > current || (release == current && prerelease));

    internal static async Task<ReleaseUpdate?> CheckAsync(string assetName, CancellationToken cancellation, HttpClient? client = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, LatestRelease);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await (client ?? Client).SendAsync(request, cancellation).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellation).ConfigureAwait(false);
        var release = json.RootElement;
        var tag = release.GetProperty("tag_name").GetString();
        if (tag is null || !tag.StartsWith('v') || !TryParseVersion(tag[1..], out var version, out var prerelease) || prerelease ||
            release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean())
            throw new InvalidDataException("GitHub returned an invalid stable release.");

        foreach (var asset in release.GetProperty("assets").EnumerateArray())
        {
            if (asset.GetProperty("name").GetString() != assetName || asset.GetProperty("state").GetString() != "uploaded") continue;
            if (asset.GetProperty("size").GetInt64() is not (> 0 and <= ArchiveLimit) ||
                !asset.TryGetProperty("digest", out var field) || field.GetString() is not { Length: 71 } digest ||
                !digest.StartsWith("sha256:", StringComparison.Ordinal))
                break;
            var hash = new byte[32];
            if (Convert.FromHexString(digest.AsSpan(7), hash, out _, out _) == System.Buffers.OperationStatus.Done)
                return new(tag, version, assetName, asset.GetProperty("size").GetInt64(), hash);
            break;
        }

        throw new InvalidDataException("GitHub has no verified package for this platform.");
    }

    internal static async Task DownloadAsync(ReleaseUpdate update, string path, IProgress<int> progress, CancellationToken cancellation)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromMinutes(15));
        using var response = await Client.GetAsync(update.Download, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var source = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        await CopyVerifiedAsync(source, output, update, progress, timeout.Token).ConfigureAwait(false);
    }

    internal static async Task CopyVerifiedAsync(Stream source, Stream output, ReleaseUpdate update,
        IProgress<int>? progress, CancellationToken cancellation)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long total = 0;
        var percent = -1;
        int read;
        while ((read = await source.ReadAsync(buffer, cancellation).ConfigureAwait(false)) > 0)
        {
            total += read;
            if (total > update.Size) throw new InvalidDataException("The update exceeds its published size.");
            hash.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), cancellation).ConfigureAwait(false);
            var nextPercent = (int)(100 * total / update.Size);
            if (nextPercent != percent)
            {
                percent = nextPercent;
                progress?.Report(percent);
            }
        }

        if (total != update.Size || !CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), update.Digest))
            throw new InvalidDataException("The update did not match its published size or SHA-256 checksum.");
    }
}
