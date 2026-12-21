using System;
using System.Drawing;
using System.Globalization;

namespace SnapTranslate.Configuration;

public sealed class AppOptions
{
    public AppOptions()
        : this(AppSettings.Load())
    {
    }

    public AppOptions(AppSettings settings)
    {
        HoverEnabled = settings.HoverEnabled;
        SelectionTrigger = ParseSelectionMode(settings.SelectionTrigger);
        TranslateOnCopy = settings.TranslateOnCopy;
        RegionHotkey = settings.RegionHotkey;
        HoverDelay = TimeSpan.FromMilliseconds(GetIntEnvironment("SNAPTRANSLATE_HOVER_DELAY_MS", settings.HoverDelayMs, MaxHoverDelayMs));
        PollInterval = TimeSpan.FromMilliseconds(25);
        HoverModifierKey = ParseHoverModifierKey(GetEnvironment("SNAPTRANSLATE_HOVER_MODIFIER_KEY", settings.HoverModifierKey));
        CaptureSize = new Size(
            GetIntEnvironment("SNAPTRANSLATE_CAPTURE_WIDTH", settings.CaptureWidth, MaxCaptureDimension),
            GetIntEnvironment("SNAPTRANSLATE_CAPTURE_HEIGHT", settings.CaptureHeight, MaxCaptureDimension));

        OcrLanguage = GetEnvironment("SNAPTRANSLATE_OCR_LANG", settings.OcrLanguage);
        TargetLanguage = GetEnvironment("SNAPTRANSLATE_TARGET_LANG", settings.TargetLanguage);
        SourceLanguage = GetEnvironment("SNAPTRANSLATE_SOURCE_LANG", settings.SourceLanguage);

        var azure = ResolveService(settings.MicrosoftTranslatorEndpoint, settings.MicrosoftTranslatorKey,
            Environment.GetEnvironmentVariable("SNAPTRANSLATE_MICROSOFT_TRANSLATOR_ENDPOINT"),
            Environment.GetEnvironmentVariable("SNAPTRANSLATE_MICROSOFT_TRANSLATOR_KEY"), true);
        MicrosoftTranslatorEndpoint = azure.Endpoint;
        MicrosoftTranslatorKey = azure.Key;
        MicrosoftTranslatorRegion = EmptyToNull(GetEnvironment("SNAPTRANSLATE_MICROSOFT_TRANSLATOR_REGION", settings.MicrosoftTranslatorRegion));
        MicrosoftTranslatorTargetLanguage = GetEnvironment(
            "SNAPTRANSLATE_MICROSOFT_TRANSLATOR_TO",
            string.IsNullOrWhiteSpace(settings.MicrosoftTranslatorTo)
                ? NormalizeMicrosoftTargetLanguage(TargetLanguage)
                : settings.MicrosoftTranslatorTo);

        var libre = ResolveService(settings.LibreTranslateUrl, settings.LibreTranslateApiKey,
            Environment.GetEnvironmentVariable("SNAPTRANSLATE_LIBRETRANSLATE_URL"),
            Environment.GetEnvironmentVariable("SNAPTRANSLATE_LIBRETRANSLATE_API_KEY"), false);
        LibreTranslateEndpoint = libre.Endpoint;
        LibreTranslateApiKey = libre.Key;
        HasServiceOverride = azure.Override || libre.Override;
        InvalidServicePair = MicrosoftTranslatorKey is not null ? azure.Mismatch : libre.Mismatch;

        TesseractPath = EmptyToNull(GetEnvironment("SNAPTRANSLATE_TESSERACT_PATH", settings.TesseractPath));
        TessDataDirectory = EmptyToNull(GetEnvironment("SNAPTRANSLATE_TESSDATA_DIR", settings.TessDataDirectory));
        PaddleOcrRunnerPath = EmptyToNull(GetEnvironment("SNAPTRANSLATE_PADDLEOCR_RUNNER", settings.PaddleOcrRunnerPath));
        PythonPath = GetEnvironment("SNAPTRANSLATE_PYTHON", settings.PythonPath);
        PaddleOcrLanguage = GetEnvironment("SNAPTRANSLATE_PADDLEOCR_LANG", settings.PaddleOcrLanguage);
        OcrProcessTimeout = TimeSpan.FromSeconds(30);
    }

    public bool HoverEnabled { get; }
    public SelectionMode SelectionTrigger { get; }
    public bool TranslateOnCopy { get; }
    public string RegionHotkey { get; }
    public TimeSpan HoverDelay { get; }
    public TimeSpan PollInterval { get; }
    public HoverModifierKey HoverModifierKey { get; }
    public Size CaptureSize { get; }
    public string OcrLanguage { get; }
    public string TargetLanguage { get; }
    public string SourceLanguage { get; }
    public Uri? MicrosoftTranslatorEndpoint { get; }
    public string? MicrosoftTranslatorKey { get; }
    public string? MicrosoftTranslatorRegion { get; }
    public string MicrosoftTranslatorTargetLanguage { get; }
    public Uri? LibreTranslateEndpoint { get; }
    public string? LibreTranslateApiKey { get; }
    internal bool HasServiceOverride { get; }
    internal bool InvalidServicePair { get; }
    internal const string PairError = "服务地址与密钥来自不同配置。请在同一处填写服务地址和密钥，或清除相应环境变量。";
    public string? TesseractPath { get; }
    public string? TessDataDirectory { get; }
    public string? PaddleOcrRunnerPath { get; }
    public string PythonPath { get; }
    public string PaddleOcrLanguage { get; }
    public TimeSpan OcrProcessTimeout { get; }

    internal const int MaxHoverDelayMs = 60_000;
    internal const int MaxCaptureDimension = 4096;

    internal static (Uri? Endpoint, string? Key, bool Override, bool Mismatch) ResolveService(
        string address, string key, string? envAddress, string? envKey, bool microsoft)
    {
        envAddress = EmptyToNull(envAddress);
        envKey = EmptyToNull(envKey);
        string? effectiveKey = envKey ?? EmptyToNull(key);
        Uri? saved = ParseServiceUri(address, microsoft);
        if (envAddress is null && envKey is null)
            return (saved, effectiveKey, false, false);

        Uri? endpoint = ParseServiceUri(envAddress ?? address, microsoft);
        // A key-only Azure override is valid for the fixed public endpoint.
        // Custom URLs must be paired explicitly, never inherited from another source.
        bool mismatch = (envKey is null && effectiveKey is not null && endpoint != saved) ||
                        (envKey is not null && envAddress is null &&
                         (!microsoft || saved != new Uri(AppSettings.DefaultMicrosoftEndpoint)));
        return (mismatch ? null : endpoint, effectiveKey, true, mismatch);
    }

    internal static Uri? ParseServiceUri(string? value, bool microsoft)
    {
        if (!Uri.TryCreate(value?.Trim(), UriKind.Absolute, out Uri? uri) ||
            uri.Scheme is not ("https" or "http") || string.IsNullOrEmpty(uri.Host) ||
            (microsoft && uri.Scheme != "https" && !uri.IsLoopback) ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
        {
            return null;
        }
        return uri;
    }

    private static string GetEnvironment(string name, string fallback)
    {
        string? value = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(value) ? fallback : value;
    }

    private static int GetIntEnvironment(string name, int fallback, int maximum)
    {
        string? value = Environment.GetEnvironmentVariable(name);
        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) &&
               parsed >= 1 && parsed <= maximum ? parsed : Math.Clamp(fallback, 1, maximum);
    }

    private static string? EmptyToNull(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static string NormalizeMicrosoftTargetLanguage(string language)
    {
        return language.Equals("zh", StringComparison.OrdinalIgnoreCase)
            ? "zh-Hans"
            : language;
    }

    public static SelectionMode ParseSelectionMode(string? value)
    {
        return Enum.TryParse(value, ignoreCase: true, out SelectionMode mode) && Enum.IsDefined(mode)
            ? mode
            : SelectionMode.Disabled;
    }

    private static HoverModifierKey ParseHoverModifierKey(string value)
    {
        return Enum.TryParse(value, ignoreCase: true, out HoverModifierKey modifierKey) && Enum.IsDefined(modifierKey)
            ? modifierKey
            : HoverModifierKey.None;
    }
}
