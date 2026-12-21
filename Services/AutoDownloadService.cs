using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using NetFix.Models;
using NetFix.Services.Mods;

namespace NetFix.Services;

public static class AutoDownloadService
{
    private const string ZapretRepo = "Flowseal/zapret-discord-youtube";
    private const string TgWsProxyRepo = "Flowseal/tg-ws-proxy";
    private static readonly string InstallDir = @"C:\Zapret";
    private static readonly string[] TgWsExeNames = ["TgWsProxy.exe", "tg-ws-proxy.exe", "tgwsproxy.exe"];

    private static readonly string[] ProtectedListFiles =
    [
        "ipset-exclude-user.txt",
        "list-exclude-user.txt",
        "list-general-user.txt"
    ];

    public static async Task<bool> AutoInstallAllAsync(
        Action<string> onLog,
        Action<double> onProgress,
        Action<string> onError,
        bool preserveLists = false,
        bool forceReserve = false,
        bool forceReplace = false)
    {
        string tempInstallDir = Path.Combine(Path.GetTempPath(), $"NetFix_Zapret_Temp_{Guid.NewGuid()}");
        string zapretZipPath = Path.Combine(Path.GetTempPath(), "zapret_autoinstall.zip");

        try
        {
            onLog("=== Запуск автоматической установки ===");
            onLog("Подготовка папки установки...");

            bool zapretWasRunning = await ZapretConfigService.IsZapretUpAsync();
            bool tgWsWasRunning = HasTgWsProcess();

            var currentSettings = SettingsService.Load();
            string mainInstallDir = ResolveInstallDir(currentSettings);

            try
            {
                var existing = FindExistingInstall(mainInstallDir, currentSettings, onLog);
                Directory.CreateDirectory(tempInstallDir);

                var zapret = await FetchZapretAsync(
                    existing, mainInstallDir, zapretZipPath,
                    forceReserve, forceReplace,
                    onLog, onProgress, onError);
                if (!zapret.Ok)
                    return false;

                if (!zapret.Skipped)
                {
                    bool unpacked = await UnpackZapretAsync(
                        zapret.ArchivePath, tempInstallDir, mainInstallDir,
                        zapretWasRunning, preserveLists,
                        onLog, onProgress, onError);
                    if (!unpacked)
                        return false;
                }

                onLog("Проверяю результат установки...");
                if (!IsInstallationSuccessful(mainInstallDir))
                {
                    onError($"❌ Установка завершена, но не найдены необходимые файлы в {mainInstallDir}\n\nВозможные причины:\n• Архив поврежден\n• Неправильная структура архива\n• Защита системы от перезаписи важных файлов");
                    return false;
                }

                var serviceBat = FindFile(mainInstallDir, "service.bat");
                onLog($"✅ service.bat найден: {serviceBat}");
                onProgress(0.60);

                var tgWs = await FetchTgWsAsync(
                    existing, forceReserve, forceReplace,
                    onLog, onProgress, onError);
                if (!tgWs.Ok)
                    return false;

                if (!tgWs.Skipped)
                {
                    if (!await PlaceTgWsAsync(tgWs, mainInstallDir, tgWsWasRunning, onLog, onError))
                        return false;
                }

                SaveInstalledPaths(serviceBat, tgWs.ExePath, zapret.Info, tgWs.Info, onLog);
                await RestartAfterInstallAsync(
                    zapretWasRunning, tgWsWasRunning,
                    zapret.Skipped, tgWs.Skipped,
                    tgWs.ExePath, onLog);

                onProgress(1.0);
                onLog("");
                onLog("✓ Установка завершена успешно!");
                onLog("Можно закрыть окно и начать использовать приложение.");
                return true;
            }
            finally
            {
                CleanupTemp(tempInstallDir, zapretZipPath);
            }
        }
        catch (NotSupportedException ex)
        {
            onError($"❌ Ошибка формата архива: {ex.Message}");
            return false;
        }
        catch (UnauthorizedAccessException ex)
        {
            onError($"❌ Ошибка доступа: {ex.Message}\n\nПопробуйте запустить приложение от имени администратора.");
            return false;
        }
        catch (Exception ex)
        {
            onError($"❌ Неизвестная ошибка: {ex.Message}");
            return false;
        }
    }

    private static ExistingInstall FindExistingInstall(
        string installDir, AppSettings settings, Action<string> onLog)
    {
        var existing = new ExistingInstall();

        if (!Directory.Exists(installDir))
        {
            onLog($"📂 Создаю папку {installDir}...");
            return existing;
        }

        existing.ServiceBat = FindFile(installDir, "service.bat");
        existing.TgWsExe = FindExistingTgWs(installDir, settings.TgWsProxyPath);

        if (existing.HasZapret || existing.HasTgWs)
        {
            onLog("⚠️ Найдена существующая установка:");
            if (existing.HasZapret)
                onLog("   • Zapret (service.bat)");
            if (existing.HasTgWs)
                onLog("   • TgWsProxy (TgWsProxy.exe)");
            onLog("🔄 Обновляю файлы (с заменой существующих)...");
        }
        else
        {
            onLog($"📌 Обнаружена папка {installDir}, обновляю файлы...");
        }

        onLog("Создаю временную папку для установки...");
        return existing;
    }

    private static async Task<ZapretFetch> FetchZapretAsync(
        ExistingInstall existing,
        string installDir,
        string zipPath,
        bool forceReserve,
        bool forceReplace,
        Action<string> onLog,
        Action<double> onProgress,
        Action<string> onError)
    {
        var result = new ZapretFetch();
        bool useLocal = forceReserve;

        if (!forceReplace && existing.HasZapret && IsInstallationSuccessful(installDir))
        {
            var installedVer = ComponentVersionService.GetInstalledZapretVersion(existing.ServiceBat!);
            if (await CanKeepCurrentAsync(installedVer, ZapretRepo, forceReserve))
            {
                result.Skipped = true;
                result.Info = new ReleaseInfo { Version = installedVer ?? "установлен", DownloadUrl = "local://zapret" };
                onLog($"✅ Zapret уже на месте{(string.IsNullOrEmpty(installedVer) ? "" : $" ({installedVer})")} — не скачиваю заново");
                onProgress(0.40);
                return result;
            }
        }

        if (!useLocal)
        {
            try
            {
                onLog("Получаю информацию о последней версии Zapret...");
                result.Info = await GetLatestReleaseInfoAsync(ZapretRepo);
                if (result.Info != null)
                {
                    onProgress(0.10);
                    onLog($"✅ Найдена версия Zapret: {result.Info.Version}");
                    onLog($"Загружаю архив по ссылке: {result.Info.DownloadUrl}");

                    result.ArchivePath = await DownloadFileAsync(
                        result.Info.DownloadUrl, zipPath, p => onProgress(0.10 + p * 0.30));

                    if (result.ArchivePath == null)
                    {
                        onLog("⚠️ Ошибка при скачивании архива Zapret с GitHub.");
                        useLocal = true;
                    }
                }
                else
                {
                    onLog("⚠️ Не удалось получить информацию о последней версии Zapret с GitHub.");
                    useLocal = true;
                }
            }
            catch (Exception ex)
            {
                onLog($"⚠️ Ошибка работы с GitHub для Zapret: {ex.Message}");
                useLocal = true;
            }
        }

        if (useLocal && existing.HasZapret && !forceReplace)
        {
            var manifest = ReserveComponentProvider.GetManifest();
            string? installedVer = ComponentVersionService.GetInstalledZapretVersion(existing.ServiceBat!);
            if (manifest != null && !string.IsNullOrEmpty(installedVer) &&
                (installedVer == manifest.Zapret.Version ||
                 ComponentVersionService.IsNewerVersion(installedVer, manifest.Zapret.Version)))
            {
                onLog($"⚠️ Связь с GitHub отсутствует. Установленная версия Zapret ({installedVer}) новее или равна резервной ({manifest.Zapret.Version}), оставляю текущие файлы без изменений.");
                result.Skipped = true;
                result.Info = new ReleaseInfo { Version = installedVer, DownloadUrl = "local://zapret" };
                return result;
            }
        }

        if (useLocal)
        {
            onLog("ℹ️ Переключаюсь на встроенный архив Zapret...");
            var manifest = ReserveComponentProvider.GetManifest();
            if (manifest is null)
            {
                onError("❌ Не удалось загрузить манифест встроенных резервных копий.");
                result.Ok = false;
                return result;
            }

            result.Info = new ReleaseInfo { Version = manifest.Zapret.Version, DownloadUrl = "embedded://zapret" };
            onProgress(0.10);
            onLog("ℹ️ Атрибуция компонентов резервной копии:");
            onLog($"   • Zapret: bol-van/Flowseal (лицензия MIT, версия: {manifest.Zapret.Version} от {manifest.Zapret.ReleaseDate})");
            onLog($"Копирую встроенный архив Zapret (версия: {result.Info.Version})...");

            using (var srcStream = ReserveComponentProvider.GetZapretStream())
            {
                if (srcStream is null)
                {
                    onError("❌ Встроенный ресурс Zapret не найден.");
                    result.Ok = false;
                    return result;
                }

                using var destStream = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None);
                await srcStream.CopyToAsync(destStream);
            }

            onLog("Проверяю контрольную сумму архива Zapret...");
            if (!await ReserveComponentProvider.VerifyFileHashAsync(zipPath, manifest.Zapret.Sha256))
            {
                onError("❌ Ошибка проверки целостности резервной копии Zapret (хэш не совпадает).\n\nВозможные причины:\n• Файл резервной копии поврежден в процессе сборки\n• Резервный архив был модифицирован сторонней программой\n\nРекомендуется выполнить ручную установку или перекачать NetFix.");
                result.Ok = false;
                return result;
            }

            result.ArchivePath = zipPath;
            onProgress(0.40);
        }

        if (string.IsNullOrEmpty(result.ArchivePath))
        {
            onError("❌ Не удалось получить архив Zapret.");
            result.Ok = false;
        }

        return result;
    }

    private static async Task<bool> UnpackZapretAsync(
        string? archivePath,
        string tempDir,
        string installDir,
        bool zapretWasRunning,
        bool preserveLists,
        Action<string> onLog,
        Action<double> onProgress,
        Action<string> onError)
    {
        if (string.IsNullOrEmpty(archivePath) || !File.Exists(archivePath))
        {
            onError("❌ Архив Zapret не найден.");
            return false;
        }

        if (zapretWasRunning)
        {
            onLog("⚠️ Zapret запущен — останавливаю перед заменой файлов...");
            ZapretConfigService.KillWinwsProcesses();
            await ProcessRunner.RunAsync("sc", "stop zapret", 8000);
            await Task.Delay(800);
            onLog("✅ Zapret остановлен");
        }

        onLog("✅ Zapret успешно скопирован/скачан");
        onLog("Распаковываю Zapret в TEMP папку...");

        await ExtractArchiveAsync(archivePath, tempDir);
        onProgress(0.50);

        var preservedFiles = PreserveUserLists(installDir, preserveLists, onLog);

        onLog($"Копирую файлы в {installDir} (с заменой существующих)...");
        if (!MoveDirectoryContents(tempDir, installDir))
        {
            onError($"❌ Не все файлы скопировались в {installDir}. Установка прервана, чтобы не оставить смесь старых и новых бинарников.");
            return false;
        }

        RestoreUserLists(preservedFiles, onLog);

        if (!preserveLists)
            DropDefaultUserLists(installDir, onLog);

        return true;
    }

    private static async Task<TgWsFetch> FetchTgWsAsync(
        ExistingInstall existing,
        bool forceReserve,
        bool forceReplace,
        Action<string> onLog,
        Action<double> onProgress,
        Action<string> onError)
    {
        var result = new TgWsFetch();
        bool useLocal = forceReserve;

        if (!forceReplace && existing.HasTgWs && File.Exists(existing.TgWsExe))
        {
            var installedVer = ComponentVersionService.GetInstalledTgWsProxyVersion(existing.TgWsExe!);
            if (await CanKeepCurrentAsync(installedVer, TgWsProxyRepo, forceReserve))
            {
                result.Skipped = true;
                result.ExePath = existing.TgWsExe;
                result.Info = new ReleaseInfo { Version = installedVer ?? "установлен", DownloadUrl = "local://tgwsproxy" };
                onLog($"✅ TgWsProxy уже на месте{(string.IsNullOrEmpty(installedVer) ? "" : $" ({installedVer})")} — не скачиваю заново");
                onProgress(0.95);
                return result;
            }
        }

        if (!useLocal)
        {
            try
            {
                onLog("Получаю информацию о последней версии TgWsProxy...");
                result.Info = await GetLatestReleaseInfoAsync(TgWsProxyRepo);
                if (result.Info != null)
                {
                    onProgress(0.65);
                    onLog($"✅ Найдена версия TgWsProxy: {result.Info.Version}");
                    onLog("Скачиваю TgWsProxy...");

                    string tempExe = Path.Combine(Path.GetTempPath(), "NetFix_TgWsProxy.exe");
                    result.ExePath = await DownloadFileAsync(
                        result.Info.DownloadUrl, tempExe, p => onProgress(0.65 + p * 0.30));

                    if (result.ExePath == null)
                    {
                        onLog("⚠️ Не удалось скачать новую версию TgWsProxy с GitHub.");
                        useLocal = true;
                    }
                    else
                    {
                        onLog($"✅ TgWsProxy успешно скачан: {result.ExePath}");
                        onProgress(0.95);
                    }
                }
                else
                {
                    onLog("⚠️ Не удалось получить информацию о TgWsProxy с GitHub.");
                    useLocal = true;
                }
            }
            catch (Exception ex)
            {
                onLog($"⚠️ Ошибка работы с GitHub для TgWsProxy: {ex.Message}");
                useLocal = true;
            }
        }

        if (useLocal && existing.HasTgWs && !forceReplace)
        {
            var manifest = ReserveComponentProvider.GetManifest();
            string? installedVer = ComponentVersionService.GetInstalledTgWsProxyVersion(existing.TgWsExe!);
            if (manifest != null && !string.IsNullOrEmpty(installedVer) &&
                (installedVer == manifest.TgWsProxy.Version ||
                 ComponentVersionService.IsNewerVersion(installedVer, manifest.TgWsProxy.Version)))
            {
                onLog($"⚠️ Связь с GitHub отсутствует. Установленная версия TgWsProxy ({installedVer}) новее или равна резервной ({manifest.TgWsProxy.Version}), оставляю текущий файл без изменений.");
                result.Skipped = true;
                result.ExePath = existing.TgWsExe;
                result.Info = new ReleaseInfo { Version = installedVer, DownloadUrl = "local://tgwsproxy" };
                return result;
            }
        }

        if (useLocal)
        {
            onLog("ℹ️ Переключаюсь на встроенный файл TgWsProxy...");
            var manifest = ReserveComponentProvider.GetManifest();
            if (manifest is null)
            {
                onError("❌ Не удалось загрузить манифест встроенных резервных копий.");
                result.Ok = false;
                return result;
            }

            result.Info = new ReleaseInfo { Version = manifest.TgWsProxy.Version, DownloadUrl = "embedded://tgwsproxy" };
            onLog($"   • TgWsProxy: Flowseal (лицензия MIT, версия: {manifest.TgWsProxy.Version} от {manifest.TgWsProxy.ReleaseDate})");
            onLog("spacer");
            onLog($"Копирую встроенный файл TgWsProxy (версия: {result.Info.Version})...");

            string tempExe = Path.Combine(Path.GetTempPath(), "NetFix_TgWsProxy.exe");
            using (var srcStream = ReserveComponentProvider.GetTgWsProxyStream())
            {
                if (srcStream is null)
                {
                    onError("❌ Встроенный ресурс TgWsProxy не найден.");
                    result.Ok = false;
                    return result;
                }

                using var destStream = new FileStream(tempExe, FileMode.Create, FileAccess.Write, FileShare.None);
                await srcStream.CopyToAsync(destStream);
            }

            onLog("Проверяю контрольную сумму файла TgWsProxy...");
            if (!await ReserveComponentProvider.VerifyFileHashAsync(tempExe, manifest.TgWsProxy.Sha256))
            {
                onError("❌ Ошибка проверки целостности резервной копии TgWsProxy (хэш не совпадает).\n\nВозможные причины:\n• Файл резервной копии поврежден в процессе сборки\n• Исполняемый файл был модифицирован сторонней программой\n\nРекомендуется выполнить ручную установку или перекачать NetFix.");
                result.Ok = false;
                return result;
            }

            result.ExePath = tempExe;
            onProgress(0.95);
        }

        return result;
    }

    private static async Task<bool> PlaceTgWsAsync(
        TgWsFetch tgWs,
        string installDir,
        bool wasRunning,
        Action<string> onLog,
        Action<string> onError)
    {
        if (wasRunning)
        {
            onLog("⚠️ TgWsProxy запущен — останавливаю перед заменой файла...");
            ZapretConfigService.KillTgWsProcesses();
            await Task.Delay(800);
            onLog("✅ TgWsProxy остановлен");
        }

        string dest = Path.Combine(installDir, "TgWsProxy.exe");
        if (string.IsNullOrEmpty(tgWs.ExePath) || !File.Exists(tgWs.ExePath))
        {
            onError("❌ Не удалось подготовить файл TgWsProxy.");
            return false;
        }

        if (!string.Equals(tgWs.ExePath, dest, StringComparison.OrdinalIgnoreCase))
        {
            Directory.CreateDirectory(installDir);
            File.Copy(tgWs.ExePath, dest, true);
            TryDeleteTempFile(tgWs.ExePath);
        }

        tgWs.ExePath = dest;
        return true;
    }

    private static void SaveInstalledPaths(
        string? serviceBat,
        string? tgWsExe,
        ReleaseInfo? zapretInfo,
        ReleaseInfo? tgWsInfo,
        Action<string> onLog)
    {
        onLog("Сохраняю настройки в приложении...");
        var settings = SettingsService.Load();
        if (!string.IsNullOrEmpty(serviceBat))
            settings.ZapretPath = serviceBat;
        if (!string.IsNullOrEmpty(tgWsExe))
            settings.TgWsProxyPath = tgWsExe;
        SettingsService.Save(settings);

        try
        {
            WriteVersionFile(serviceBat, "version.txt", zapretInfo, "Zapret", onLog);
            WriteVersionFile(tgWsExe, "tgwsproxy_version.txt", tgWsInfo, "TgWsProxy", onLog);
        }
        catch (Exception ex)
        {
            onLog($"⚠️ Не удалось сохранить версии: {ex.Message}");
        }
    }

    private static void WriteVersionFile(
        string? componentPath,
        string fileName,
        ReleaseInfo? info,
        string title,
        Action<string> onLog)
    {
        if (info == null || !ComponentVersionService.LooksLikeVersion(info.Version) || string.IsNullOrEmpty(componentPath))
            return;

        var dir = Path.GetDirectoryName(componentPath);
        if (string.IsNullOrEmpty(dir))
            return;

        File.WriteAllText(Path.Combine(dir, fileName), info.Version);
        onLog($"✓ Сохранена версия {title}: {info.Version}");
    }

    private static async Task RestartAfterInstallAsync(
        bool zapretWasRunning,
        bool tgWsWasRunning,
        bool zapretSkipped,
        bool tgWsSkipped,
        string? tgWsExe,
        Action<string> onLog)
    {
        onLog("");
        onLog("Проверяю необходимость перезапуска процессов...");

        if (zapretWasRunning && zapretSkipped)
        {
            onLog("ℹ️ Zapret оставляю запущенным");
        }
        else if (zapretWasRunning)
        {
            await RestartZapretAsync(onLog);
        }

        if (tgWsWasRunning && tgWsSkipped)
        {
            onLog("ℹ️ TgWsProxy оставляю запущенным");
        }
        else if (tgWsWasRunning && !string.IsNullOrEmpty(tgWsExe))
        {
            await RestartTgWsAsync(tgWsExe, onLog);
        }

        if (zapretSkipped && tgWsSkipped)
            onLog("ℹ️ Оба компонента уже на месте, скачивать нечего");
        else if (!zapretWasRunning && !tgWsWasRunning)
            onLog("ℹ️ Процессы не были запущены, перезапуск не требуется");
    }

    private static async Task RestartZapretAsync(Action<string> onLog)
    {
        onLog("Перезапускаю Zapret...");
        try
        {
            var settings = SettingsService.Load();
            var cache = ZapretConfigService.LoadCache();
            var zapretPath = !string.IsNullOrEmpty(settings.ZapretPath) && File.Exists(settings.ZapretPath)
                ? settings.ZapretPath
                : Path.Combine(InstallDir, "service.bat");

            if (!string.IsNullOrEmpty(cache?.CurrentConfig) && File.Exists(zapretPath))
            {
                bool ok = await ZapretConfigService.ApplyConfigAsync(zapretPath, cache.CurrentConfig);
                onLog(ok ? "✅ Zapret перезапущен" : "⚠️ Zapret не поднялся — запусти из панели сервисов");
            }
            else
            {
                onLog("ℹ️ Нет сохранённого конфига — запусти Zapret из панели сервисов");
            }
        }
        catch (Exception ex)
        {
            onLog($"⚠️ Не удалось перезапустить Zapret: {ex.Message}");
        }
    }

    private static async Task RestartTgWsAsync(string tgWsExe, Action<string> onLog)
    {
        onLog("Перезапускаю TgWsProxy...");
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(tgWsExe)
            {
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(tgWsExe)
            });
            await Task.Delay(1200);
            onLog(HasTgWsProcess()
                ? "✅ TgWsProxy перезапущен"
                : "⚠️ TgWsProxy не поднялся — запусти вручную");
        }
        catch (Exception ex)
        {
            onLog($"⚠️ Не удалось перезапустить TgWsProxy: {ex.Message}");
        }
    }

    private static async Task<bool> CanKeepCurrentAsync(string? installedVer, string repo, bool forceReserve)
    {
        string? latestVer = null;
        if (!forceReserve)
        {
            try { latestVer = (await GetLatestReleaseInfoAsync(repo))?.Version; }
            catch { }
        }

        bool outdated = ComponentVersionService.LooksLikeVersion(installedVer)
            && !string.IsNullOrEmpty(latestVer)
            && ComponentVersionService.IsNewerVersion(latestVer!, installedVer!);

        return !outdated;
    }

    private static List<(string Source, string Backup)> PreserveUserLists(
        string installDir, bool preserveLists, Action<string> onLog)
    {
        var preserved = new List<(string Source, string Backup)>();
        if (!preserveLists)
            return preserved;

        string listsDir = Path.Combine(installDir, "lists");
        if (!Directory.Exists(listsDir))
            return preserved;

        onLog("📋 Сохраняю пользовательские файлы lists...");
        foreach (var fileName in ProtectedListFiles)
        {
            var src = Path.Combine(listsDir, fileName);
            if (!File.Exists(src))
                continue;

            var backup = Path.Combine(Path.GetTempPath(), $"NetFix_Preserve_{Guid.NewGuid()}_{fileName}");
            File.Copy(src, backup, true);
            preserved.Add((src, backup));
            onLog($"  → {fileName} сохранён");
        }

        onLog(preserved.Count > 0
            ? $"✅ Сохранено {preserved.Count} файлов"
            : "⚠️ Ни один из защищаемых файлов не найден");
        return preserved;
    }

    private static void RestoreUserLists(List<(string Source, string Backup)> preserved, Action<string> onLog)
    {
        if (preserved.Count == 0)
            return;

        onLog("📋 Восстанавливаю пользовательские файлы...");
        foreach (var (source, backup) in preserved)
        {
            try
            {
                var dir = Path.GetDirectoryName(source);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.Copy(backup, source, true);
                File.Delete(backup);
                onLog($"  → {Path.GetFileName(source)} восстановлен");
            }
            catch (Exception ex)
            {
                onLog($"  ⚠️ {Path.GetFileName(source)}: {ex.Message}");
            }
        }
        onLog("✅ Пользовательские файлы восстановлены");
    }

    private static void DropDefaultUserLists(string installDir, Action<string> onLog)
    {
        string listsDir = Path.Combine(installDir, "lists");
        if (!Directory.Exists(listsDir))
            return;

        foreach (var fileName in ProtectedListFiles)
        {
            var filePath = Path.Combine(listsDir, fileName);
            try
            {
                if (File.Exists(filePath))
                {
                    File.Delete(filePath);
                    onLog($"  → {fileName} удалён (будут использованы стандартные)");
                }
            }
            catch (Exception ex)
            {
                onLog($"  ⚠️ {fileName}: {ex.Message}");
            }
        }
    }

    private static void CleanupTemp(string tempInstallDir, string zapretZipPath)
    {
        if (Directory.Exists(tempInstallDir))
        {
            try { Directory.Delete(tempInstallDir, true); }
            catch { }
        }

        TryDeleteTempFile(zapretZipPath);
        TryDeleteTempFile(Path.Combine(Path.GetTempPath(), "NetFix_TgWsProxy.exe"));
    }

    private static void TryDeleteTempFile(string path)
    {
        try
        {
            if (File.Exists(path) && path.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase))
                File.Delete(path);
        }
        catch { }
    }

    private static bool MoveDirectoryContents(string sourceDir, string targetDir)
    {
        Directory.CreateDirectory(targetDir);
        bool allOk = true;

        foreach (var filePath in Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            var relativePath = Path.GetRelativePath(sourceDir, filePath);
            var targetFilePath = Path.Combine(targetDir, relativePath);

            var targetDirPath = Path.GetDirectoryName(targetFilePath);
            if (!string.IsNullOrEmpty(targetDirPath))
                Directory.CreateDirectory(targetDirPath);

            try
            {
                File.Copy(filePath, targetFilePath, true);
            }
            catch
            {
                allOk = false;
            }
        }

        return allOk;
    }

    private static bool IsInstallationSuccessful(string targetDir)
    {
        var serviceBat = FindFile(targetDir, "service.bat");
        var winws = FindFile(targetDir, "winws.exe");
        return !string.IsNullOrEmpty(serviceBat) && !string.IsNullOrEmpty(winws);
    }

    private static async Task<ReleaseInfo?> GetLatestReleaseInfoAsync(string repo)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("NetFix/1.0");

            var json = await http.GetStringAsync($"https://api.github.com/repos/{repo}/releases/latest");
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var version = root.GetProperty("tag_name").GetString() ?? "unknown";

            if (!root.TryGetProperty("assets", out var assets))
                return null;

            if (repo.Contains("zapret"))
            {
                return FindAsset(assets, version, name => name.Contains("zapret-discord-youtube") && name.EndsWith(".zip"))
                    ?? FindAsset(assets, version, name => name.Contains("zapret-discord-youtube") && name.EndsWith(".rar"));
            }

            if (repo.Contains("tg-ws-proxy"))
            {
                return FindAsset(assets, version, name => name.Contains("tgwsproxy") && name.Contains("windows") && name.EndsWith(".exe"))
                    ?? FindAsset(assets, version, name => name.Contains("tgwsproxy") && name.EndsWith(".exe"));
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    private static ReleaseInfo? FindAsset(JsonElement assets, string version, Func<string, bool> match)
    {
        foreach (var asset in assets.EnumerateArray())
        {
            var name = asset.GetProperty("name").GetString()?.ToLower() ?? "";
            var downloadUrl = asset.GetProperty("browser_download_url").GetString() ?? "";
            if (match(name))
                return new ReleaseInfo { Version = version, DownloadUrl = downloadUrl };
        }

        return null;
    }

    private static async Task<string?> DownloadFileAsync(
        string url,
        string destinationPath,
        Action<double> onProgress)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("NetFix/1.0");

            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();

            var totalBytes = response.Content.Headers.ContentLength ?? -1L;
            using var stream = await response.Content.ReadAsStreamAsync();
            using var fileStream = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None);

            var buffer = new byte[8192];
            long downloaded = 0;
            int bytesRead;

            while ((bytesRead = await stream.ReadAsync(buffer, 0, buffer.Length)) > 0)
            {
                await fileStream.WriteAsync(buffer, 0, bytesRead);
                downloaded += bytesRead;

                if (totalBytes > 0)
                    onProgress((double)downloaded / totalBytes);
            }

            return destinationPath;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<string> ExtractArchiveAsync(string archivePath, string destinationDir)
    {
        try
        {
            await Task.Run(() =>
            {
                if (archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    ZipFile.ExtractToDirectory(archivePath, destinationDir, overwriteFiles: true);
                }
                else
                {
                    throw new NotSupportedException(
                        "RAR архивы не поддерживаются автоматической установкой.\n" +
                        "Пожалуйста, скачайте ZIP версию Zapret с GitHub или установите вручную.");
                }

                var serviceBatPath = FindFile(destinationDir, "service.bat");
                if (string.IsNullOrEmpty(serviceBatPath))
                    throw new FileNotFoundException("Файл service.bat не найден в распакованном архиве.");

                var batDir = Path.GetDirectoryName(serviceBatPath);
                if (string.IsNullOrEmpty(batDir) || batDir.Equals(destinationDir, StringComparison.OrdinalIgnoreCase))
                    return;

                foreach (var dir in Directory.GetDirectories(batDir))
                {
                    var destDir = Path.Combine(destinationDir, Path.GetFileName(dir));
                    if (Directory.Exists(destDir))
                        Directory.Delete(destDir, true);
                    Directory.Move(dir, destDir);
                }

                foreach (var file in Directory.GetFiles(batDir))
                {
                    var destFile = Path.Combine(destinationDir, Path.GetFileName(file));
                    File.Move(file, destFile, overwrite: true);
                }

                string relative = Path.GetRelativePath(destinationDir, batDir);
                string firstSegment = relative.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
                if (!string.IsNullOrEmpty(firstSegment))
                {
                    string topLevelDirToDelete = Path.Combine(destinationDir, firstSegment);
                    if (Directory.Exists(topLevelDirToDelete))
                        Directory.Delete(topLevelDirToDelete, true);
                }
            });
        }
        catch (NotSupportedException)
        {
            throw;
        }
        catch (FileNotFoundException ex)
        {
            throw new Exception(ex.Message);
        }
        catch (Exception ex) when (ex.Message.Contains("Central Directory") || ex.Message.Contains("ZIP") || ex.Message.Contains("archive"))
        {
            throw new NotSupportedException(
                "RAR архивы не поддерживаются автоматической установкой.\n" +
                "Пожалуйста, скачайте ZIP версию Zapret с GitHub или установите вручную.");
        }
        catch (Exception ex)
        {
            throw new Exception($"Ошибка распаковки архива: {ex.Message}");
        }

        return destinationDir;
    }

    private static bool HasTgWsProcess()
        => ProcessRunner.AnyByName("TgWsProxy", "tg-ws-proxy", "tgwsproxy");

    private static string? FindFile(string directory, string fileName)
    {
        try
        {
            var files = Directory.GetFiles(directory, fileName, SearchOption.AllDirectories);
            return files.FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    private static string ResolveInstallDir(AppSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.ZapretPath))
        {
            if (File.Exists(settings.ZapretPath))
            {
                var dir = Path.GetDirectoryName(settings.ZapretPath);
                if (!string.IsNullOrEmpty(dir))
                    return dir;
            }

            if (Directory.Exists(settings.ZapretPath))
                return settings.ZapretPath;
        }

        return InstallDir;
    }

    private static string? FindExistingTgWs(string installDir, string? settingsPath)
    {
        if (!string.IsNullOrWhiteSpace(settingsPath) && File.Exists(settingsPath))
            return settingsPath;

        foreach (var name in TgWsExeNames)
        {
            var found = FindFile(installDir, name);
            if (!string.IsNullOrEmpty(found))
                return found;
        }

        return null;
    }

    private class ExistingInstall
    {
        public string? ServiceBat { get; set; }
        public string? TgWsExe { get; set; }
        public bool HasZapret => !string.IsNullOrEmpty(ServiceBat);
        public bool HasTgWs => !string.IsNullOrEmpty(TgWsExe);
    }

    private class ZapretFetch
    {
        public bool Ok { get; set; } = true;
        public bool Skipped { get; set; }
        public string? ArchivePath { get; set; }
        public ReleaseInfo? Info { get; set; }
    }

    private class TgWsFetch
    {
        public bool Ok { get; set; } = true;
        public bool Skipped { get; set; }
        public string? ExePath { get; set; }
        public ReleaseInfo? Info { get; set; }
    }

    private class ReleaseInfo
    {
        public string Version { get; set; } = "";
        public string DownloadUrl { get; set; } = "";
    }
}
