using System.Text.Json;
using System.Text.Json.Serialization;
using Usb3Video.Core.Models;

namespace Usb3Video.Core.Services;

public static class AppPaths
{
    public static string Root
    {
        get
        {
            var overrideDir = Environment.GetEnvironmentVariable("USB3VIDEO_DATA_DIR");
            if (!string.IsNullOrWhiteSpace(overrideDir)) return Path.GetFullPath(overrideDir);
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Usb3VideoPlayer");
        }
    }

    public static string SettingsFile => Path.Combine(Root, "settings.json");
    public static string LogDirectory => Path.Combine(Root, "logs");
    public static string ExtensionsDirectory => Path.Combine(Root, "extensions");
    public static string StandbyDirectory => Path.Combine(Root, "standby");
    public static string StandbyFilesDirectory => Path.Combine(StandbyDirectory, "files");
    public static string StandbyThumbnailsDirectory => Path.Combine(StandbyDirectory, "thumbnails");
    public static string StandbyIndexFile => Path.Combine(StandbyDirectory, "library.json");
}

public sealed record SettingsLoadResult(AppSettings Settings, bool WasRecovered, string? Message);

public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = CreateOptions();
    private readonly string _filePath;

    public SettingsStore(string? filePath = null)
    {
        _filePath = filePath ?? AppPaths.SettingsFile;
    }

    public string FilePath => _filePath;
    public string DirectoryPath => Path.GetDirectoryName(_filePath) ?? AppPaths.Root;

    public static JsonSerializerOptions CreateOptions() => new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public SettingsLoadResult Load()
    {
        try
        {
            if (!File.Exists(_filePath))
                return new SettingsLoadResult(AppSettings.CreateDefault(), false, null);

            var json = File.ReadAllText(_filePath);
            if (string.IsNullOrWhiteSpace(json))
                return new SettingsLoadResult(AppSettings.CreateDefault(), false, "配置文件为空，已使用默认设置。");

            var settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? AppSettings.CreateDefault();
            settings.Normalize();
            return new SettingsLoadResult(settings, false, null);
        }
        catch (Exception ex)
        {
            var backup = _filePath + ".corrupt-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
            try
            {
                if (File.Exists(_filePath)) File.Copy(_filePath, backup, overwrite: true);
            }
            catch
            {
                // Best-effort backup only; defaults are still returned.
            }
            return new SettingsLoadResult(AppSettings.CreateDefault(), true, $"配置文件无法读取，已恢复默认设置：{ex.Message}");
        }
    }

    public void Save(AppSettings settings)
    {
        settings.Normalize();
        Directory.CreateDirectory(DirectoryPath);
        var json = JsonSerializer.Serialize(settings, JsonOptions);
        var tempPath = _filePath + ".tmp";
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, _filePath, overwrite: true);
    }
}
