using System;
using System.Drawing;
using Forms = System.Windows.Forms;
using SnapTranslate.Configuration;
using SnapTranslate.Services;
using SnapTranslate.UI;
using SelectionMode = SnapTranslate.Configuration.SelectionMode;
using WpfApplication = System.Windows.Application;
using WpfMessageBox = System.Windows.MessageBox;

namespace SnapTranslate.Runtime;

public sealed class AppController : IDisposable
{
    private readonly WpfApplication _application;
    private readonly BubbleWindow _bubbleWindow;
    private readonly BrowserSelectionServer _browserSelectionServer;
    private readonly Forms.NotifyIcon _notifyIcon;
    private readonly Forms.ToolStripMenuItem _regionItem = new("截图翻译");
    private readonly Forms.ToolStripMenuItem _hoverItem = new("悬停取词");
    private readonly Forms.ToolStripMenuItem _selectionItem = new("划词翻译");
    private readonly Forms.ToolStripMenuItem _copyItem = new("复制后自动翻译");
    private bool _settingsOpen;
    private bool _browserAvailable;
    private ScreenCommands _commands;
    private AppSettings _settings;
    private HoverCaptureController _hoverController;

    public AppController(WpfApplication application)
    {
        _application = application;
        _settings = AppSettings.Load();
        _bubbleWindow = new BubbleWindow();
        _hoverController = CreateHoverController(_settings.ToOptions());
        _commands = CreateCommands();
        _browserSelectionServer = new BrowserSelectionServer();
        _browserSelectionServer.SelectionReceived += OnBrowserSelectionReceived;
        _notifyIcon = CreateNotifyIcon();
    }

    private HoverCaptureController CreateHoverController(AppOptions options)
    {
        IPointTextCaptureEngine pointTextCaptureEngine = CapturePipelineFactory.CreatePointTextCaptureEngine(options);
        ITranslationService translationService = new CachedTranslationService(CreateTranslationService(options));

        return new HoverCaptureController(
            options,
            new SelectedTextCaptureService(),
            pointTextCaptureEngine,
            translationService,
            _bubbleWindow);
    }

    public void Start()
    {
        _notifyIcon.Visible = true;
        _hoverController.Start();
        try
        {
            _browserSelectionServer.Start();
            _browserAvailable = true;
        }
        catch
        {
            _browserAvailable = false;
        }

        AppOptions options = _settings.ToOptions();
        List<string> notes = [];
        if (_settings.LoadWarning is { } warning) notes.Add(warning);
        else if (options.InvalidServicePair) notes.Add(AppOptions.PairError);
        else if (options.MicrosoftTranslatorKey is null && options.LibreTranslateEndpoint is null)
        {
            notes.Add("双击橙色“文 A”托盘图标配置翻译服务。当前可识别和复制原文。");
        }
        if (!_commands.HotkeyRegistered && !string.IsNullOrWhiteSpace(options.RegionHotkey))
            notes.Add($"截图快捷键 {options.RegionHotkey} 不可用，可在设置中更改。");
        if (options.TranslateOnCopy && !_commands.ClipboardListening) notes.Add("无法监听剪贴板。");
        if (notes.Count > 0)
        {
            _notifyIcon.ShowBalloonTip(5000, "拾译", string.Join(Environment.NewLine, notes), Forms.ToolTipIcon.Info);
        }
    }

    public void Dispose()
    {
        _browserSelectionServer.SelectionReceived -= OnBrowserSelectionReceived;
        _browserSelectionServer.Dispose();
        _commands.Dispose();
        _hoverController.Dispose();
        _bubbleWindow.Close();
        _notifyIcon.Visible = false;
        _notifyIcon.ContextMenuStrip?.Dispose();
        _notifyIcon.Icon?.Dispose();
        _notifyIcon.Dispose();
    }

    internal static ITranslationService CreateTranslationService(AppOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.MicrosoftTranslatorKey))
        {
            return new MicrosoftTranslatorService(options);
        }

        return new LibreTranslateService(options);
    }

    private ScreenCommands CreateCommands()
    {
        HoverCaptureController controller = _hoverController;
        return new ScreenCommands(_settings.ToOptions(), controller.PickRegion,
            sequence => controller.TranslateClipboard(sequence));
    }

    private Forms.NotifyIcon CreateNotifyIcon()
    {
        Forms.ContextMenuStrip menu = new();
        menu.Opening += (_, e) =>
        {
            if (_settingsOpen)
            {
                e.Cancel = true;
                return;
            }
            _hoverController.Pause(true);
            _hoverItem.Checked = _settings.HoverEnabled;
            _copyItem.Checked = _commands.ClipboardListening;
            _copyItem.Text = _settings.TranslateOnCopy && !_commands.ClipboardListening
                ? "复制后自动翻译（监听失败）" : "复制后自动翻译";
            _regionItem.ShortcutKeyDisplayString = _commands.HotkeyRegistered ? _settings.RegionHotkey :
                string.IsNullOrWhiteSpace(_settings.RegionHotkey) ? "" : "快捷键不可用";
            SelectionMode trigger = AppOptions.ParseSelectionMode(_settings.SelectionTrigger);
            foreach (Forms.ToolStripMenuItem option in _selectionItem.DropDownItems)
            {
                option.Checked = Equals(option.Tag, trigger);
            }
            _selectionItem.Checked = trigger != SelectionMode.Disabled;
            _selectionItem.Text = _browserAvailable ? "划词翻译" : "划词翻译（扩展连接不可用）";
        };
        menu.Closed += (_, _) => _hoverController.Pause(false);

        _regionItem.Click += (_, _) => Dispatch(() => _hoverController.PickRegion());
        menu.Items.Add(_regionItem);
        menu.Items.Add("翻译剪贴板文字", null, (_, _) => Dispatch(() => _hoverController.TranslateClipboard()));
        menu.Items.Add(new Forms.ToolStripSeparator());

        _hoverItem.Click += (_, _) => ChangeMode(s => s.HoverEnabled = !s.HoverEnabled);
        menu.Items.Add(_hoverItem);
        void AddSelectionOption(string label, SelectionMode mode)
        {
            Forms.ToolStripMenuItem item = new(label) { Tag = mode };
            item.Click += (_, _) => ChangeMode(s => s.SelectionTrigger = mode.ToString());
            _selectionItem.DropDownItems.Add(item);
        }
        AddSelectionOption("选中后自动翻译", SelectionMode.Automatic);
        AddSelectionOption("点击“文 A”图标", SelectionMode.Icon);
        AddSelectionOption("双击 Ctrl", SelectionMode.DoubleCtrl);
        AddSelectionOption("关闭划词", SelectionMode.Disabled);
        menu.Items.Add(_selectionItem);
        _copyItem.Click += (_, _) => Dispatch(() =>
        {
            if (!_settings.TranslateOnCopy && WpfMessageBox.Show(
                "其他应用新复制的文字也可能发送到配置的翻译服务，包括敏感内容。确定开启自动翻译吗？",
                "复制后自动翻译", System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Warning, System.Windows.MessageBoxResult.No) != System.Windows.MessageBoxResult.Yes)
            {
                return;
            }
            ChangeMode(s => s.TranslateOnCopy = !s.TranslateOnCopy);
        });
        menu.Items.Add(_copyItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("设置…", null, (_, _) => Dispatch(ShowSettingsWindow));
        menu.Items.Add("退出", null, (_, _) => Dispatch(_application.Shutdown));

        var notifyIcon = new Forms.NotifyIcon
        {
            Text = "SnapTranslate（拾译）",
            Icon = CreateTrayIcon(),
            ContextMenuStrip = menu
        };
        notifyIcon.MouseDoubleClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left) Dispatch(ShowSettingsWindow);
        };
        notifyIcon.BalloonTipClicked += (_, _) => Dispatch(ShowSettingsWindow);
        return notifyIcon;
    }

    private void Dispatch(Action action) => _application.Dispatcher.BeginInvoke(action);

    private void OnBrowserSelectionReceived(object? sender, BrowserSelectionReceivedEventArgs e)
    {
        HoverCaptureController controller = _hoverController;
        Dispatch(() => controller.ReceiveBrowserSelection(e));
    }

    private void ShowSettingsWindow()
    {
        if (_settingsOpen)
        {
            return;
        }

        _settingsOpen = true;
        _hoverController.Pause(true);
        try
        {
            SettingsWindow window = new(_settings.Copy());
            window.SettingsSaved += (_, settings) => ReloadRuntime(settings);
            window.ShowDialog();
        }
        finally
        {
            _settingsOpen = false;
            _hoverController.Pause(false);
        }
    }

    private void ChangeMode(Action<AppSettings> update)
    {
        if (_settings.LoadWarning is not null)
        {
            Dispatch(ShowSettingsWindow);
            return;
        }
        AppSettings settings = _settings.Copy();
        update(settings);
        try
        {
            settings.Save();
            ReloadRuntime(settings);
        }
        catch (Exception ex)
        {
            WpfMessageBox.Show(ex.Message, "切换翻译方式失败", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
        }
    }

    private void ReloadRuntime(AppSettings settings)
    {
        _commands.Dispose();
        _hoverController.Dispose();
        _settings = settings;
        _hoverController = CreateHoverController(settings.ToOptions());
        _commands = CreateCommands();
        _hoverController.Pause(_settingsOpen);
        _hoverController.Start();

        List<string> warnings = [];
        if (!_commands.HotkeyRegistered && !string.IsNullOrWhiteSpace(settings.RegionHotkey))
        {
            warnings.Add($"无法注册 {settings.RegionHotkey}。可改用其他快捷键或从托盘启动截图翻译。");
        }
        if (settings.TranslateOnCopy && !_commands.ClipboardListening)
        {
            warnings.Add("无法监听剪贴板。仍可从托盘手动翻译。");
        }
        if (warnings.Count != 0)
        {
            WpfMessageBox.Show(string.Join(Environment.NewLine, warnings), "部分屏幕翻译方式不可用",
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
        }
    }

    private static Icon CreateTrayIcon()
    {
        using var stream = AppIcon.Open();
        return new Icon(stream, Forms.SystemInformation.SmallIconSize);
    }
}
