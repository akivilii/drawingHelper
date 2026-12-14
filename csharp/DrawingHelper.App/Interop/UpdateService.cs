using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32;

namespace DrawingHelper.App.Interop;

/// <summary>A newer release found on GitHub.</summary>
public sealed record UpdateInfo(Version Version, string Tag, string SetupUrl, string? ChecksumsUrl, string PageUrl);

/// <summary>
/// Checks the latest GitHub release, downloads the installer, verifies its SHA-256 against the
/// release's SHA256SUMS.txt, and tells whether this copy is an installed one or the portable ZIP.
/// </summary>
public static class UpdateService
{
    private const string Owner = "akivilii";
    private const string Repo = "drawingHelper";
    private const string SetupAssetName = "DrawingHelperSetup.exe";
    private const string ChecksumsAssetName = "SHA256SUMS.txt";
    private const string UninstallRegKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\DrawingHelper";
    private const long MaxSetupBytes = 300L * 1024 * 1024;

    private static readonly string LatestApiUrl = $"https://api.github.com/repos/{Owner}/{Repo}/releases/latest";
    private static readonly string AllowedDownloadPrefix = $"https://github.com/{Owner}/{Repo}/releases/download/";
    public static readonly string ReleasesPageUrl = $"https://github.com/{Owner}/{Repo}/releases/latest";

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("DrawingHelper-Updater");
        return http;
    }

    public static Version CurrentVersion
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0);
            return new Version(v.Major, v.Minor, Math.Max(0, v.Build));
        }
    }

    /// <summary>True when this exe runs from the folder the installer registered (not the portable ZIP).</summary>
    public static bool IsInstalledCopy()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(UninstallRegKey);
            if (key?.GetValue("InstallLocation") is not string installDir || string.IsNullOrWhiteSpace(installDir))
                return false;

            string here = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd('\\', '/');
            string there = Path.GetFullPath(installDir).TrimEnd('\\', '/');
            return string.Equals(here, there, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Returns the latest release if it is newer than this app, otherwise null.</summary>
    public static async Task<UpdateInfo?> CheckAsync(CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, LatestApiUrl);
        req.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var resp = await Http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        var root = doc.RootElement;

        string tag = root.GetProperty("tag_name").GetString() ?? "";
        if (!Version.TryParse(tag.TrimStart('v', 'V'), out var latest))
            return null;
        latest = new Version(latest.Major, latest.Minor, Math.Max(0, latest.Build));
        if (latest <= CurrentVersion)
            return null;

        string? setupUrl = null, sumsUrl = null;
        if (root.TryGetProperty("assets", out var assets))
        {
            foreach (var asset in assets.EnumerateArray())
            {
                string? name = asset.GetProperty("name").GetString();
                string? url = asset.GetProperty("browser_download_url").GetString();
                if (url is null || !url.StartsWith(AllowedDownloadPrefix, StringComparison.Ordinal))
                    continue;
                if (name == SetupAssetName) setupUrl = url;
                else if (name == ChecksumsAssetName) sumsUrl = url;
            }
        }
        if (setupUrl is null)
            return null;

        string page = root.TryGetProperty("html_url", out var h) && h.GetString() is { } p ? p : ReleasesPageUrl;
        return new UpdateInfo(latest, tag, setupUrl, sumsUrl, page);
    }

    /// <summary>Downloads the installer to a temp folder and verifies its checksum. Returns the file path.</summary>
    public static async Task<string> DownloadSetupAsync(UpdateInfo info, IProgress<int>? progress = null, CancellationToken ct = default)
    {
        if (info.ChecksumsUrl is null)
            throw new InvalidOperationException("릴리스에 SHA256SUMS.txt가 없어 설치 파일을 검증할 수 없습니다.");

        string sums = await Http.GetStringAsync(info.ChecksumsUrl, ct);
        string? expected = sums
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Where(parts => parts.Length == 2 && parts[1] == SetupAssetName)
            .Select(parts => parts[0])
            .FirstOrDefault();
        if (expected is null)
            throw new InvalidOperationException("SHA256SUMS.txt에 설치 파일 해시가 없습니다.");

        string dir = Path.Combine(Path.GetTempPath(), "DrawingHelperUpdate");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, $"DrawingHelperSetup-{info.Version}.exe");

        using (var resp = await Http.GetAsync(info.SetupUrl, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            resp.EnsureSuccessStatusCode();
            long? total = resp.Content.Headers.ContentLength;
            if (total > MaxSetupBytes)
                throw new InvalidOperationException("설치 파일 크기가 비정상적으로 큽니다.");

            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using var dst = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
            var buffer = new byte[81920];
            long read = 0;
            int n;
            while ((n = await src.ReadAsync(buffer, ct)) > 0)
            {
                read += n;
                if (read > MaxSetupBytes)
                    throw new InvalidOperationException("설치 파일 크기가 비정상적으로 큽니다.");
                await dst.WriteAsync(buffer.AsMemory(0, n), ct);
                if (total is > 0)
                    progress?.Report((int)(read * 100 / total.Value));
            }
        }

        string actual;
        await using (var fs = File.OpenRead(path))
            actual = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct));

        if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(path);
            throw new InvalidOperationException("받은 설치 파일의 해시가 맞지 않아 삭제했습니다. 잠시 후 다시 시도하세요.");
        }
        return path;
    }
}
