using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using NetFix.Models;

namespace NetFix.Services;

public static class ComponentVersionService
{
    private const string ZapretRepo = "Flowseal/zapret-discord-youtube";
    private const string TgWsProxyRepo = "Flowseal/tg-ws-proxy";
    private const string DefaultZapretDir = @"C:\Zapret";
    private static readonly string[] TgWsExeNames = ["TgWsProxy.exe", "tg-ws-proxy.exe", "tgwsproxy.exe"];

    public static async Task<(bool needsUpdate, string reason)> CheckIfUpdateNeededAsync(AppSettings settings)
    {
        try
        {
            string zapretPath = ResolveZapretPath(settings);
            string tgWsPath = ResolveTgWsPath(settings);

            bool zapretInstalled = settings.EnableZapret && File.Exists(zapretPath);
            bool tgWsInstalled = settings.EnableTgWsProxy && File.Exists(tgWsPath);

            if (!zapretInstalled && !tgWsInstalled)
                return (true, "Компоненты не установлены");

            bool zapretNeedsUpdate = false;
            bool tgWsNeedsUpdate = false;

            if (zapretInstalled)
            {
                var current = GetInstalledZapretVersion(zapretPath);
                var latest = await GetLatestGitHubVersionAsync(ZapretRepo);
                zapretNeedsUpdate = IsOutdated(current, latest);
            }

            if (tgWsInstalled)
            {
                var current = GetInstalledTgWsProxyVersion(tgWsPath);
                var latest = await GetLatestGitHubVersionAsync(TgWsProxyRepo);
                tgWsNeedsUpdate = IsOutdated(current, latest);
            }

            if (!zapretNeedsUpdate && !tgWsNeedsUpdate)
                return (false, "Все компоненты актуальны");

            string components = zapretNeedsUpdate && tgWsNeedsUpdate
                ? "Zapret и TgWsProxy"
                : zapretNeedsUpdate ? "Zapret" : "TgWsProxy";

            return (true, $"Доступно обновление для {components}");
        }
        catch
        {
            return (false, "Не удалось проверить версии");
        }
    }

    public static string? GetInstalledZapretVersion(string serviceBatPath)
    {
        try
        {
            var zapretDir = Path.GetDirectoryName(serviceBatPath);
            if (string.IsNullOrEmpty(zapretDir))
                return null;

            // в bat версия живая; version.txt раньше могли записать с GitHub без обновления файлов
            var fromBat = ReadLocalVersion(serviceBatPath);
            if (fromBat != null)
                return fromBat;

            var versionFile = Path.Combine(zapretDir, "version.txt");
            if (File.Exists(versionFile))
            {
                var fromFile = File.ReadAllText(versionFile).Trim();
                if (LooksLikeVersion(fromFile))
                    return fromFile;
            }

            var readmeFiles = Directory.GetFiles(zapretDir, "README*", SearchOption.TopDirectoryOnly);
            if (readmeFiles.Length > 0)
            {
                var content = File.ReadAllText(readmeFiles[0]);
                var match = Regex.Match(content, @"version[:\s]+([0-9.]+)", RegexOptions.IgnoreCase);
                if (match.Success)
                    return match.Groups[1].Value;
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    public static string? GetInstalledTgWsProxyVersion(string exePath)
    {
        try
        {
            var dir = Path.GetDirectoryName(exePath);
            if (!string.IsNullOrEmpty(dir))
            {
                var versionFile = Path.Combine(dir, "tgwsproxy_version.txt");
                if (File.Exists(versionFile))
                {
                    var version = File.ReadAllText(versionFile).Trim();
                    if (!string.IsNullOrEmpty(version))
                        return version;
                }
            }

            var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(exePath);
            if (!string.IsNullOrEmpty(info.ProductVersion))
                return info.ProductVersion.Trim();
            if (!string.IsNullOrEmpty(info.FileVersion))
                return info.FileVersion.Trim();

            return null;
        }
        catch
        {
            return null;
        }
    }

    public static bool LooksLikeVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return false;
        version = version.Trim().TrimStart('v');
        return Regex.IsMatch(version, @"^[0-9]+(\.[0-9]+)+");
    }

    public static string ResolveZapretPath(AppSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.ZapretPath))
        {
            if (File.Exists(settings.ZapretPath))
                return settings.ZapretPath;

            if (Directory.Exists(settings.ZapretPath))
            {
                var bat = Path.Combine(settings.ZapretPath, "service.bat");
                if (File.Exists(bat))
                    return bat;
            }
        }

        var fallback = Path.Combine(DefaultZapretDir, "service.bat");
        return File.Exists(fallback) ? fallback : settings.ZapretPath ?? "";
    }

    public static string ResolveTgWsPath(AppSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.TgWsProxyPath) && File.Exists(settings.TgWsProxyPath))
            return settings.TgWsProxyPath;

        string zapretDir = "";
        var zapretPath = ResolveZapretPath(settings);
        if (File.Exists(zapretPath))
            zapretDir = Path.GetDirectoryName(zapretPath) ?? "";

        foreach (var dir in new[] { zapretDir, DefaultZapretDir })
        {
            var found = FindTgWsInDir(dir);
            if (found != null)
                return found;
        }

        return settings.TgWsProxyPath ?? "";
    }

    public static bool BindExistingComponentPaths(AppSettings settings)
    {
        bool changed = false;

        var zapret = ResolveZapretPath(settings);
        if (File.Exists(zapret) &&
            !string.Equals(settings.ZapretPath, zapret, StringComparison.OrdinalIgnoreCase))
        {
            settings.ZapretPath = zapret;
            changed = true;
        }

        var tgWs = ResolveTgWsPath(settings);
        if (File.Exists(tgWs) &&
            !string.Equals(settings.TgWsProxyPath, tgWs, StringComparison.OrdinalIgnoreCase))
        {
            settings.TgWsProxyPath = tgWs;
            changed = true;
        }

        return changed;
    }

    public static bool IsNewerVersion(string version1, string version2)
    {
        try
        {
            version1 = version1.TrimStart('v').Trim();
            version2 = version2.TrimStart('v').Trim();

            var (numPart1, suffix1) = SplitVersionAndSuffix(version1);
            var (numPart2, suffix2) = SplitVersionAndSuffix(version2);

            if (Version.TryParse(numPart1, out var v1) && Version.TryParse(numPart2, out var v2))
            {
                int comparison = v1.CompareTo(v2);
                if (comparison != 0)
                    return comparison > 0;

                if (string.IsNullOrEmpty(suffix1) && !string.IsNullOrEmpty(suffix2))
                    return true;
                if (!string.IsNullOrEmpty(suffix1) && string.IsNullOrEmpty(suffix2))
                    return false;

                return string.Compare(suffix1, suffix2, StringComparison.OrdinalIgnoreCase) > 0;
            }

            return string.Compare(version1, version2, StringComparison.OrdinalIgnoreCase) > 0;
        }
        catch
        {
            return false;
        }
    }

    // без нормальной версии лучше не качать заново
    private static bool IsOutdated(string? current, string? latest)
        => LooksLikeVersion(current) && LooksLikeVersion(latest) && IsNewerVersion(latest!, current!);

    private static string? ReadLocalVersion(string serviceBatPath)
    {
        if (!File.Exists(serviceBatPath))
            return null;

        foreach (var line in File.ReadLines(serviceBatPath))
        {
            var match = Regex.Match(
                line,
                @"LOCAL_VERSION\s*=\s*""?([0-9]+\.[0-9]+(?:\.[0-9]+)?)""?",
                RegexOptions.IgnoreCase);
            if (match.Success)
                return match.Groups[1].Value;
        }

        return null;
    }

    private static string? FindTgWsInDir(string dir)
    {
        if (string.IsNullOrEmpty(dir))
            return null;

        foreach (var name in TgWsExeNames)
        {
            var path = Path.Combine(dir, name);
            if (File.Exists(path))
                return path;
        }

        return null;
    }

    private static async Task<string?> GetLatestGitHubVersionAsync(string repo)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("NetFix/1.0");

            var json = await http.GetStringAsync($"https://api.github.com/repos/{repo}/releases/latest");
            using var doc = JsonDocument.Parse(json);
            var version = doc.RootElement.GetProperty("tag_name").GetString() ?? "";
            return version.TrimStart('v');
        }
        catch
        {
            return null;
        }
    }

    private static (string numericPart, string suffix) SplitVersionAndSuffix(string version)
    {
        int firstLetterIndex = -1;
        for (int i = 0; i < version.Length; i++)
        {
            if (char.IsLetter(version[i]))
            {
                firstLetterIndex = i;
                break;
            }
        }

        if (firstLetterIndex == -1)
            return (version, "");

        return (version.Substring(0, firstLetterIndex), version.Substring(firstLetterIndex));
    }
}
