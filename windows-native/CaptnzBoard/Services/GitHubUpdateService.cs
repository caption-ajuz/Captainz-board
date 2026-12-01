using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace CaptnzBoard.Services;

public sealed class GitHubUpdateInfo
{
    public string Version { get; init; } = string.Empty;
    public string InstallerUrl { get; init; } = string.Empty;
    public string InstallerFileName { get; init; } = string.Empty;
}

public static class GitHubUpdateService
{
    private const string LatestReleaseApi =
        "https://api.github.com/repos/caption-ajuz/Captainz-board/releases/latest";

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(15)
    };

    static GitHubUpdateService()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd($"CaptnzBoard-Windows/{App.CurrentVersion}");
        Http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
    }

    public static async Task<GitHubUpdateInfo?> CheckForUpdateAsync()
    {
        try
        {
            using var resp = await Http.GetAsync(LatestReleaseApi);
            if (!resp.IsSuccessStatusCode) return null;

            string json = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            string tagName = root.TryGetProperty("tag_name", out var tagProp)
                ? tagProp.GetString()?.Trim() ?? string.Empty
                : string.Empty;

            string remoteVersion = tagName.TrimStart('v', 'V');
            if (string.IsNullOrWhiteSpace(remoteVersion)) return null;

            if (!IsNewerVersion(remoteVersion, App.CurrentVersion))
                return null;

            string installerUrl = string.Empty;
            string installerName = $"Captnz.Board_{remoteVersion}_x64-setup.exe";

            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    string name = asset.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty;
                    if (name.EndsWith("-setup.exe", StringComparison.OrdinalIgnoreCase) ||
                        name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        installerName = name;
                        installerUrl = asset.TryGetProperty("browser_download_url", out var url)
                            ? url.GetString() ?? string.Empty
                            : string.Empty;
                        break;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(installerUrl)) return null;

            return new GitHubUpdateInfo
            {
                Version = remoteVersion,
                InstallerUrl = installerUrl,
                InstallerFileName = installerName
            };
        }
        catch
        {
            return null;
        }
    }

    public static async Task DownloadAndRunInstallerAsync(
        GitHubUpdateInfo update,
        IProgress<double>? progress = null)
    {
        string tempInstaller = Path.Combine(Path.GetTempPath(), update.InstallerFileName);

        using (var downloadClient = new HttpClient { Timeout = TimeSpan.FromMinutes(5) })
        {
            downloadClient.DefaultRequestHeaders.UserAgent.ParseAdd($"CaptnzBoard-Windows/{App.CurrentVersion}");
            using var resp = await downloadClient.GetAsync(update.InstallerUrl, HttpCompletionOption.ResponseHeadersRead);
            resp.EnsureSuccessStatusCode();

            long? totalBytes = resp.Content.Headers.ContentLength;
            await using var contentStream = await resp.Content.ReadAsStreamAsync();
            await using var fileStream = new FileStream(tempInstaller, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);

            byte[] buffer = new byte[81920];
            long totalRead = 0;
            int read;
            while ((read = await contentStream.ReadAsync(buffer)) > 0)
            {
                await fileStream.WriteAsync(buffer.AsMemory(0, read));
                totalRead += read;
                if (totalBytes is > 0)
                    progress?.Report((double)totalRead / totalBytes.Value);
            }
        }

        string currentExe = Environment.ProcessPath ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Programs", "Captnz Board", "CaptnzBoard.exe");

        int pid = Environment.ProcessId;
        string helperCmd = Path.Combine(Path.GetTempPath(), $"captnz_update_{pid}.cmd");

        // Wait for current process to exit, run silent installer, then relaunch CaptnzBoard.exe
        string script = $"""
            @echo off
            :waitloop
            tasklist /FI "PID eq {pid}" 2>NUL | find /I "{pid}" >NUL
            if not errorlevel 1 (
                timeout /t 1 /nobreak >NUL
                goto waitloop
            )
            "{tempInstaller}" /SILENT /NORESTART
            if exist "{currentExe}" (
                start "" "{currentExe}"
            ) else (
                start "" "%LOCALAPPDATA%\Programs\Captnz Board\CaptnzBoard.exe"
            )
            del "%~f0"
            """;

        await File.WriteAllTextAsync(helperCmd, script);

        Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c \"{helperCmd}\"",
            CreateNoWindow = true,
            UseShellExecute = false,
            WindowStyle = ProcessWindowStyle.Hidden
        });
    }

    internal static bool IsNewerVersion(string remote, string current)
    {
        var rParts = remote.Split('.', '-').Select(p => int.TryParse(p, out int v) ? v : 0).ToArray();
        var cParts = current.Split('.', '-').Select(p => int.TryParse(p, out int v) ? v : 0).ToArray();
        int maxLen = Math.Max(rParts.Length, cParts.Length);
        for (int i = 0; i < maxLen; i++)
        {
            int r = i < rParts.Length ? rParts[i] : 0;
            int c = i < cParts.Length ? cParts[i] : 0;
            if (r > c) return true;
            if (r < c) return false;
        }
        return false;
    }
}
