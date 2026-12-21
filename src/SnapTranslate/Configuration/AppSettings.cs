using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace SnapTranslate.Configuration;

public sealed class AppSettings
{
    public bool HoverEnabled { get; set; } = true;
    public string SelectionTrigger { get; set; } = nameof(SelectionMode.Automatic);
    public bool TranslateOnCopy { get; set; }
    public string RegionHotkey { get; set; } = "Ctrl+Alt+S";

    public int HoverDelayMs { get; set; } = 250;
    public int CaptureWidth { get; set; } = 360;
    public int CaptureHeight { get; set; } = 140;
    public string HoverModifierKey { get; set; } = "None";

    public string SourceLanguage { get; set; } = "auto";
    public string TargetLanguage { get; set; } = "zh";

    public const string DefaultMicrosoftEndpoint = "https://api.cognitive.microsofttranslator.com";
    public string MicrosoftTranslatorEndpoint { get; set; } = DefaultMicrosoftEndpoint;
    public string MicrosoftTranslatorKey { get; set; } = string.Empty;
    public string MicrosoftTranslatorRegion { get; set; } = string.Empty;
    public string MicrosoftTranslatorTo { get; set; } = "zh-Hans";

    public string LibreTranslateUrl { get; set; } = string.Empty;
    public string LibreTranslateApiKey { get; set; } = string.Empty;

    public string PaddleOcrRunnerPath { get; set; } = string.Empty;
    public string PythonPath { get; set; } = "python";
    public string PaddleOcrLanguage { get; set; } = "ch";

    public string OcrLanguage { get; set; } = "eng+chi_sim";
    public string TesseractPath { get; set; } = string.Empty;
    public string TessDataDirectory { get; set; } = string.Empty;

    [JsonIgnore]
    public static string SettingsDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SnapTranslate");

    [JsonIgnore]
    public static string SettingsPath => Path.Combine(SettingsDirectory, "settings.json");

    [JsonIgnore]
    public string? LoadWarning { get; private set; }

    public static AppSettings Load() => LoadFrom(SettingsPath);

    internal static AppSettings LoadFrom(string path)
    {
        try
        {
            JsonObject json = JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? throw new JsonException();
            AppSettings settings = json.Deserialize<AppSettings>(JsonOptions) ?? throw new JsonException();
            settings.MicrosoftTranslatorKey = ReadKey(json, nameof(MicrosoftTranslatorKey), settings.MicrosoftTranslatorKey);
            settings.LibreTranslateApiKey = ReadKey(json, nameof(LibreTranslateApiKey), settings.LibreTranslateApiKey);
            return settings;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new AppSettings();
        }
        catch (Exception ex) when (ex is JsonException or CryptographicException or FormatException
            or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            // A broken profile must not silently turn on automatic capture or select another provider.
            return new AppSettings
            {
                HoverEnabled = false,
                SelectionTrigger = nameof(SelectionMode.Disabled),
                LoadWarning = "配置文件损坏、无法读取或密钥不属于当前 Windows 用户。自动取词已关闭。保存新设置前会备份原文件，请重新填写密钥。"
            };
        }
    }

    public void Save() => SaveTo(SettingsPath);

    internal void SaveTo(string path)
    {
        var safe = Copy();
        safe.MicrosoftTranslatorKey = safe.LibreTranslateApiKey = string.Empty;
        JsonObject json = JsonSerializer.SerializeToNode(safe, JsonOptions)!.AsObject();
        WriteKey(json, nameof(MicrosoftTranslatorKey), MicrosoftTranslatorKey);
        WriteKey(json, nameof(LibreTranslateApiKey), LibreTranslateApiKey);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(output, json, JsonOptions);
                output.Flush(flushToDisk: true);
            }
            if (LoadWarning is not null && File.Exists(path))
            {
                File.Replace(temporary, path, path + "." + Guid.NewGuid().ToString("N") + ".bak");
            }
            else
            {
                File.Move(temporary, path, overwrite: true);
            }
            LoadWarning = null;
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    private static void WriteKey(JsonObject json, string name, string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        try
        {
            json[name + "Protected"] = Convert.ToBase64String(ProtectedData.Protect(
                bytes, Encoding.UTF8.GetBytes(name), DataProtectionScope.CurrentUser));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static string ReadKey(JsonObject json, string name, string legacy)
    {
        if (!json.TryGetPropertyValue(name + "Protected", out JsonNode? protectedValue)) return legacy;
        string encoded = protectedValue?.GetValue<string>() ?? throw new JsonException();
        byte[] bytes = ProtectedData.Unprotect(Convert.FromBase64String(encoded),
            Encoding.UTF8.GetBytes(name), DataProtectionScope.CurrentUser);
        try { return Encoding.UTF8.GetString(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public AppOptions ToOptions()
    {
        return new AppOptions(this);
    }

    public AppSettings Copy() => (AppSettings)MemberwiseClone();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false
    };
}
