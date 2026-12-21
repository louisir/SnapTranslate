using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Data;
using SnapTranslate.Configuration;
using SnapTranslate.Services;
using SnapTranslate.Runtime;
using WpfComboBox = System.Windows.Controls.ComboBox;
using WpfMessageBox = System.Windows.MessageBox;
using WpfTextBox = System.Windows.Controls.TextBox;

namespace SnapTranslate.UI;

public partial class SettingsWindow : Window
{
    private static readonly LanguageOption[] CommonLanguageOptions =
    {
        new("zh-Hans", "中文（简体）"),
        new("zh-Hant", "中文（繁体）"),
        new("en", "英语"),
        new("ja", "日语"),
        new("ko", "韩语"),
        new("fr", "法语"),
        new("de", "德语"),
        new("es", "西班牙语"),
        new("ru", "俄语"),
        new("pt", "葡萄牙语"),
        new("it", "意大利语"),
        new("ar", "阿拉伯语"),
        new("vi", "越南语"),
        new("th", "泰语"),
        new("id", "印尼语"),
        new("ms", "马来语"),
        new("hi", "印地语"),
        new("tr", "土耳其语"),
        new("pl", "波兰语"),
        new("nl", "荷兰语")
    };

    private static readonly LanguageOption[] SourceLanguageOptions =
        new[] { new LanguageOption("auto", "自动检测") }.Concat(CommonLanguageOptions).ToArray();

    private static readonly LanguageOption[] TargetLanguageOptions = CommonLanguageOptions;

    private static readonly LanguageOption[] AllLanguageOptions =
        SourceLanguageOptions
            .Concat(TargetLanguageOptions)
            .GroupBy(option => option.Code, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToArray();

    private readonly AppSettings _settings;
    private string _initialLanguage = "";
    private readonly bool _initiallyLibre;
    private bool _isRefreshingLanguageFilter;
    private readonly CancellationTokenSource _closing = new();

    public SettingsWindow(AppSettings settings)
    {
        InitializeComponent();
        _settings = settings;
        Closed += (_, _) => { _closing.Cancel(); _closing.Dispose(); };
        AppOptions effective = settings.ToOptions();
        _initiallyLibre = effective.MicrosoftTranslatorKey is null && effective.LibreTranslateEndpoint is not null;
        if (settings.LoadWarning is not null || effective.HasServiceOverride)
        {
            string provider = effective.MicrosoftTranslatorKey is null ? "LibreTranslate" : "微软翻译";
            string? host = (effective.MicrosoftTranslatorKey is null
                ? effective.LibreTranslateEndpoint : effective.MicrosoftTranslatorEndpoint)?.Host;
            ProfileWarning.Text = settings.LoadWarning ?? (effective.InvalidServicePair ? AppOptions.PairError :
                $"环境变量覆盖了服务地址或密钥。当前服务为{provider}（{host ?? "地址未配置"}），测试也使用此配置。");
            ProfileWarning.Visibility = Visibility.Visible;
        }
        InitializeLanguageCombo(SourceLanguageBox, SourceLanguageOptions);
        InitializeLanguageCombo(TargetLanguageBox, TargetLanguageOptions);
        LoadSettings();
    }

    public event EventHandler<AppSettings>? SettingsSaved;

    private void LoadSettings()
    {
        LoadCaptureSettings(_settings);

        SetLanguageCombo(SourceLanguageBox, _settings.SourceLanguage, SourceLanguageOptions);
        SetLanguageCombo(TargetLanguageBox, GetConfiguredTargetLanguage(_settings), TargetLanguageOptions);
        _initialLanguage = GetLanguageCode(TargetLanguageBox, "zh-Hans");

        MicrosoftEndpointBox.Text = _settings.MicrosoftTranslatorEndpoint;
        MicrosoftKeyBox.Password = _settings.MicrosoftTranslatorKey;
        MicrosoftRegionBox.Text = _settings.MicrosoftTranslatorRegion;

        LibreUrlBox.Text = _settings.LibreTranslateUrl;
        LibreKeyBox.Password = _settings.LibreTranslateApiKey;

        PythonPathBox.Text = _settings.PythonPath;
        PaddleRunnerBox.Text = _settings.PaddleOcrRunnerPath;
        PaddleLanguageBox.Text = _settings.PaddleOcrLanguage;

        OcrLanguageBox.Text = _settings.OcrLanguage;
        TesseractPathBox.Text = _settings.TesseractPath;
        TessDataBox.Text = _settings.TessDataDirectory;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!RegionShortcut.TryParse(RegionHotkeyBox.Text, out RegionShortcut? shortcut))
        {
            WpfMessageBox.Show(this, "请输入 Ctrl+Alt+S、Ctrl+Shift+T 等组合键，或留空关闭快捷键。",
                "截图快捷键无效", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!TryParsePositiveInt(HoverDelayBox.Text, "悬停延迟", AppOptions.MaxHoverDelayMs, out int hoverDelay) ||
            !TryParsePositiveInt(CaptureWidthBox.Text, "截图宽度", AppOptions.MaxCaptureDimension, out int captureWidth) ||
            !TryParsePositiveInt(CaptureHeightBox.Text, "截图高度", AppOptions.MaxCaptureDimension, out int captureHeight) ||
            !ReadTranslationSettings(_settings))
        {
            return;
        }

        _settings.HoverEnabled = HoverEnabledBox.IsChecked == true;
        _settings.SelectionTrigger = AppOptions.ParseSelectionMode(SelectionModeBox.SelectedValue?.ToString()).ToString();
        _settings.TranslateOnCopy = TranslateOnCopyBox.IsChecked == true;
        _settings.RegionHotkey = shortcut?.ToString() ?? string.Empty;
        _settings.HoverDelayMs = hoverDelay;
        _settings.CaptureWidth = captureWidth;
        _settings.CaptureHeight = captureHeight;

        _settings.HoverModifierKey = NormalizeHoverModifierKey(HoverModifierBox.SelectedValue?.ToString());

        _settings.PythonPath = NormalizeText(PythonPathBox.Text, "python");
        _settings.PaddleOcrRunnerPath = PaddleRunnerBox.Text.Trim();
        _settings.PaddleOcrLanguage = NormalizeText(PaddleLanguageBox.Text, "ch");

        _settings.OcrLanguage = NormalizeText(OcrLanguageBox.Text, "eng+chi_sim");
        _settings.TesseractPath = TesseractPathBox.Text.Trim();
        _settings.TessDataDirectory = TessDataBox.Text.Trim();

        try
        {
            _settings.Save();
            SettingsSaved?.Invoke(this, _settings);
            DialogResult = true;
        }
        catch (Exception ex)
        {
            WpfMessageBox.Show(this, ex.Message, "保存设置失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private bool ReadTranslationSettings(AppSettings target)
    {
        target.SourceLanguage = GetLanguageCode(SourceLanguageBox, "auto");
        string language = GetLanguageCode(TargetLanguageBox, "zh-Hans");
        bool usingLibre = string.IsNullOrWhiteSpace(MicrosoftKeyBox.Password) && !string.IsNullOrWhiteSpace(LibreUrlBox.Text);
        if (!language.Equals(_initialLanguage, StringComparison.OrdinalIgnoreCase) || usingLibre != _initiallyLibre)
        {
            target.TargetLanguage = NormalizeLibreTranslateTargetLanguage(language);
            target.MicrosoftTranslatorTo = NormalizeMicrosoftTargetLanguage(language);
        }
        target.MicrosoftTranslatorEndpoint = NormalizeText(MicrosoftEndpointBox.Text, AppSettings.DefaultMicrosoftEndpoint);
        target.MicrosoftTranslatorKey = MicrosoftKeyBox.Password.Trim();
        target.MicrosoftTranslatorRegion = MicrosoftRegionBox.Text.Trim();
        target.LibreTranslateUrl = LibreUrlBox.Text.Trim();
        target.LibreTranslateApiKey = LibreKeyBox.Password.Trim();
        string? invalid = ValidateTranslation(target);
        if (invalid is null) return true;
        WpfMessageBox.Show(this, invalid, "翻译设置无效", MessageBoxButton.OK, MessageBoxImage.Warning);
        return false;
    }

    internal static string? ValidateTranslation(AppSettings settings)
    {
        static bool ValidCode(string code) => code.Length is >= 2 and <= 35 &&
            code.Split('-').All(part => part.Length > 0 && part.All(char.IsAsciiLetterOrDigit));
        string target = string.IsNullOrWhiteSpace(settings.MicrosoftTranslatorKey) && !string.IsNullOrWhiteSpace(settings.LibreTranslateUrl)
            ? settings.TargetLanguage : NormalizeMicrosoftTargetLanguage(settings.MicrosoftTranslatorTo);
        if (!ValidCode(settings.SourceLanguage) || !ValidCode(target) ||
            target.Equals("auto", StringComparison.OrdinalIgnoreCase))
            return "请选择语言或填写有效的语言代码，目标语言不能为自动检测。";
        if (AppOptions.ParseServiceUri(settings.MicrosoftTranslatorEndpoint, true) is null)
            return "请输入有效的微软 HTTPS 服务地址，不要包含参数、密码或密钥。";
        if (settings.LibreTranslateUrl.Length > 0 && AppOptions.ParseServiceUri(settings.LibreTranslateUrl, false) is null)
            return "请输入有效的 LibreTranslate HTTP 或 HTTPS 地址，不要包含参数、密码或密钥。";
        if (settings.LibreTranslateApiKey.Length > 0 && settings.LibreTranslateUrl.Length == 0)
            return "填写 LibreTranslate 密钥时还需填写服务地址。";
        return null;
    }

    private async void TestTranslation_Click(object sender, RoutedEventArgs e)
    {
        AppSettings draft = _settings.Copy();
        if (!ReadTranslationSettings(draft)) return;
        CancellationToken token = _closing.Token;
        TestButton.IsEnabled = false;
        TestResult.Text = "正在测试…";
        try
        {
            AppOptions options = draft.ToOptions();
            var service = new CachedTranslationService(AppController.CreateTranslationService(options));
            TranslationResult result = await service.TranslateAsync("Hello", token);
            if (!token.IsCancellationRequested)
            {
                string name = options.MicrosoftTranslatorKey is null ? "LibreTranslate" : "微软翻译";
                TestResult.Text = result.StatusMessage ?? $"{name} 连接成功。示例译文为 {result.TranslatedText}";
            }
        }
        catch (Exception)
        {
            if (!token.IsCancellationRequested) TestResult.Text = "测试失败，请检查服务地址和密钥。";
        }
        finally
        {
            if (!token.IsCancellationRequested) TestButton.IsEnabled = true;
        }
    }

    private void ResetCaptureSettings_Click(object sender, RoutedEventArgs e)
    {
        LoadCaptureSettings(new AppSettings());
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }

    private void OpenConfigDirectory_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(AppSettings.SettingsDirectory);
            Process.Start(new ProcessStartInfo { FileName = AppSettings.SettingsDirectory, UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            WpfMessageBox.Show(this, "无法打开配置目录，请检查文件夹权限。", "拾译");
        }
    }

    private bool TryParsePositiveInt(string value, string fieldName, int maximum, out int parsed)
    {
        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed) &&
            parsed > 0 && parsed <= maximum)
        {
            return true;
        }

        WpfMessageBox.Show(this, $"{fieldName} 必须是 1 到 {maximum} 之间的整数。", "设置无效", MessageBoxButton.OK, MessageBoxImage.Warning);
        return false;
    }

    private void LoadCaptureSettings(AppSettings settings)
    {
        HoverEnabledBox.IsChecked = settings.HoverEnabled;
        SelectionModeBox.SelectedValue = AppOptions.ParseSelectionMode(settings.SelectionTrigger).ToString();
        TranslateOnCopyBox.IsChecked = settings.TranslateOnCopy;
        RegionHotkeyBox.Text = settings.RegionHotkey;
        HoverDelayBox.Text = settings.HoverDelayMs.ToString(CultureInfo.InvariantCulture);
        HoverModifierBox.SelectedValue = NormalizeHoverModifierKey(settings.HoverModifierKey);
        CaptureWidthBox.Text = settings.CaptureWidth.ToString(CultureInfo.InvariantCulture);
        CaptureHeightBox.Text = settings.CaptureHeight.ToString(CultureInfo.InvariantCulture);
    }

    private void InitializeLanguageCombo(WpfComboBox comboBox, IEnumerable<LanguageOption> options)
    {
        comboBox.ItemsSource = options.ToArray();
        comboBox.Loaded += (_, _) =>
        {
            if (comboBox.Template.FindName("PART_EditableTextBox", comboBox) is WpfTextBox textBox)
            {
                textBox.TextChanged += (_, _) => RefreshLanguageFilter(comboBox);
            }
        };
    }

    private void RefreshLanguageFilter(WpfComboBox comboBox)
    {
        if (_isRefreshingLanguageFilter)
        {
            return;
        }

        _isRefreshingLanguageFilter = true;
        try
        {
            string filterText = comboBox.Text.Trim();
            ICollectionView view = CollectionViewSource.GetDefaultView(comboBox.ItemsSource);
            view.Filter = item => item is LanguageOption option && option.Matches(filterText);
            view.Refresh();

            if (comboBox.IsKeyboardFocusWithin && !string.IsNullOrWhiteSpace(filterText))
            {
                comboBox.IsDropDownOpen = comboBox.HasItems;
            }
        }
        finally
        {
            _isRefreshingLanguageFilter = false;
        }
    }

    private static void SetLanguageCombo(WpfComboBox comboBox, string languageCode, IEnumerable<LanguageOption> options)
    {
        LanguageOption? option = FindLanguageOption(languageCode, options);
        comboBox.SelectedItem = option;
        comboBox.Text = option?.ToString() ?? languageCode;
    }

    private static string GetLanguageCode(WpfComboBox comboBox, string fallback)
    {
        string text = comboBox.Text.Trim();
        if (comboBox.SelectedItem is LanguageOption option)
        {
            if (text.Equals(option.Code, StringComparison.OrdinalIgnoreCase) ||
                text.Equals(option.Name, StringComparison.OrdinalIgnoreCase) ||
                text.Equals(option.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                return option.Code;
            }
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return fallback;
        }

        LanguageOption? knownOption = FindLanguageOption(text, AllLanguageOptions);
        if (knownOption is not null)
        {
            return knownOption.Code;
        }

        int openParenthesis = text.LastIndexOf('(');
        int closeParenthesis = text.LastIndexOf(')');
        if (openParenthesis >= 0 && closeParenthesis > openParenthesis)
        {
            string code = text[(openParenthesis + 1)..closeParenthesis].Trim();
            return string.IsNullOrWhiteSpace(code) ? fallback : code;
        }

        return text;
    }

    private static LanguageOption? FindLanguageOption(string value, IEnumerable<LanguageOption> options)
    {
        string trimmed = value.Trim();
        return options.FirstOrDefault(option =>
            option.Code.Equals(trimmed, StringComparison.OrdinalIgnoreCase) ||
            option.Name.Equals(trimmed, StringComparison.OrdinalIgnoreCase) ||
            option.ToString().Equals(trimmed, StringComparison.OrdinalIgnoreCase));
    }

    internal static string GetConfiguredTargetLanguage(AppSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.MicrosoftTranslatorKey) &&
            !string.IsNullOrWhiteSpace(settings.LibreTranslateUrl))
        {
            return NormalizeMicrosoftTargetLanguage(settings.TargetLanguage);
        }
        if (!string.IsNullOrWhiteSpace(settings.MicrosoftTranslatorTo))
        {
            return settings.MicrosoftTranslatorTo;
        }

        return NormalizeMicrosoftTargetLanguage(settings.TargetLanguage);
    }

    private static string NormalizeMicrosoftTargetLanguage(string language)
    {
        string trimmed = NormalizeText(language, "zh-Hans");
        return trimmed.ToLowerInvariant() switch
        {
            "zh" or "zh-cn" or "zh-hans" => "zh-Hans",
            "zh-tw" or "zh-hk" or "zh-hant" => "zh-Hant",
            _ => trimmed
        };
    }

    private static string NormalizeLibreTranslateTargetLanguage(string language)
    {
        string trimmed = NormalizeText(language, "zh");
        return trimmed.ToLowerInvariant() switch
        {
            "zh-hans" or "zh-hant" or "zh-cn" or "zh-tw" or "zh-hk" => "zh",
            _ => trimmed
        };
    }

    private static string NormalizeHoverModifierKey(string? value)
    {
        return Enum.TryParse(value, ignoreCase: true, out HoverModifierKey modifierKey)
            ? modifierKey.ToString()
            : HoverModifierKey.None.ToString();
    }

    private static string NormalizeText(string value, string fallback)
    {
        string trimmed = value.Trim();
        return string.IsNullOrWhiteSpace(trimmed) ? fallback : trimmed;
    }

    private sealed record LanguageOption(string Code, string Name)
    {
        public bool Matches(string filterText)
        {
            if (string.IsNullOrWhiteSpace(filterText))
            {
                return true;
            }

            string[] terms = filterText.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return terms.All(term =>
                Code.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                Name.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                ToString().Contains(term, StringComparison.OrdinalIgnoreCase));
        }

        public override string ToString()
        {
            return $"{Name} ({Code})";
        }
    }
}
