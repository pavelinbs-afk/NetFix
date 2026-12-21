using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using NetFix.Models;

namespace NetFix.Services;

public static class SettingsService
{
    private static readonly string AppDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "NetFix");
    private static readonly string SettingsFile = Path.Combine(AppDir, "settings.json");
    private static readonly string OnboardFile = Path.Combine(AppDir, ".onboarded");

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    private static bool _migrated;

    private static void EnsureMigrated()
    {
        if (_migrated) return;
        _migrated = true;

        try
        {
            var oldDir = AppContext.BaseDirectory;
            var oldSettings = Path.Combine(oldDir, "settings.json");
            var oldOnboard = Path.Combine(oldDir, ".onboarded");

            Directory.CreateDirectory(AppDir);

            if (!File.Exists(SettingsFile) && File.Exists(oldSettings))
                File.Copy(oldSettings, SettingsFile);

            if (!File.Exists(OnboardFile) && File.Exists(oldOnboard))
                File.Copy(oldOnboard, OnboardFile);
        }
        catch { }
    }

    public static AppSettings Load()
    {
        EnsureMigrated();

        AppSettings settings;
        try
        {
            if (!File.Exists(SettingsFile))
                settings = new();
            else
            {
                var json = File.ReadAllText(SettingsFile);
                settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOpts) ?? new();
            }
        }
        catch
        {
            settings = new();
        }

        // после переустановки NetFix пути часто пустые, а C:\Zapret уже на месте
        if (ComponentVersionService.BindExistingComponentPaths(settings))
            Save(settings);

        return settings;
    }

    public static bool Save(AppSettings s)
    {
        try
        {
            Directory.CreateDirectory(AppDir);
            File.WriteAllText(SettingsFile, JsonSerializer.Serialize(s, JsonOpts));
            return true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Не сохранил настройки: {ex.Message}");
            return false;
        }
    }

    public static bool IsOnboarded => File.Exists(OnboardFile);

    public static void MarkOnboarded()
    {
        try { File.WriteAllText(OnboardFile, "1"); }
        catch { }
    }

    public static void ResetOnboarding()
    {
        try { if (File.Exists(OnboardFile)) File.Delete(OnboardFile); }
        catch { }
    }


    public static bool ExportSettings(string filePath)
    {
        try
        {
            var settings = Load();
            var json = JsonSerializer.Serialize(settings, JsonOpts);
            File.WriteAllText(filePath, json);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool ImportSettings(string filePath)
    {
        try
        {
            if (!File.Exists(filePath)) return false;

            var json = File.ReadAllText(filePath);
            var settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOpts);

            if (settings == null) return false;

            return Save(settings);
        }
        catch
        {
            return false;
        }
    }
}
