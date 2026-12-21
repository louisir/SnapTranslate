using SelectionMode = SnapTranslate.Configuration.SelectionMode;
using System.Drawing;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using SnapTranslate.Configuration;
using SnapTranslate.Services;
using SnapTranslate.UI;

namespace SnapTranslate.Runtime;

public sealed class HoverCaptureController : IDisposable
{
    private const int DragSelectionThreshold = 4;
    private const int AutomaticMaxLength = 4000;

    private readonly AppOptions _options;
    private readonly SelectedTextCaptureService _selectedTextCaptureService;
    private readonly IPointTextCaptureEngine _pointTextCaptureEngine;
    private readonly IOcrEngine _regionOcr;
    private readonly ITranslationService _translationService;
    private readonly BubbleWindow _bubbleWindow;
    private readonly DispatcherTimer _timer;
    private readonly GlobalMouseHook _mouseHook = new();
    private readonly CaptureLifetime _capture = new();
    private bool _mouseHookStarted;
    private bool _disposed;
    private bool _paused;
    private bool _picking;
    private Point? _mouseDown;
    private Point _lastClickPosition;
    private long? _lastClickAt;
    private Point _lastPosition;
    private long _lastMovementAt;
    private bool _hoverTriggered;
    private SelectionSession? _selection;
    private bool _persistent;
    private long _protectedUntil;
    private string? _lastRequestedText;
    private bool _movedSinceResult;
    private long _lastInteraction;
    private IntPtr _requestWindow;
    private CaptureKind? _visibleKind;

    public HoverCaptureController(
        AppOptions options,
        SelectedTextCaptureService selectedTextCaptureService,
        IPointTextCaptureEngine pointTextCaptureEngine,
        ITranslationService translationService,
        BubbleWindow bubbleWindow)
    {
        _options = options;
        _selectedTextCaptureService = selectedTextCaptureService;
        _pointTextCaptureEngine = pointTextCaptureEngine;
        _regionOcr = CapturePipelineFactory.CreateOcrEngine(options);
        _translationService = translationService;
        _bubbleWindow = bubbleWindow;
        _timer = new DispatcherTimer { Interval = options.PollInterval };
        _timer.Tick += OnTimerTick;
        _mouseHook.MouseAction += OnGlobalMouseAction;
        _bubbleWindow.SelectionRequested += OnSelectionRequested;
        _bubbleWindow.DismissRequested += OnDismissRequested;
        ResetPointer();
    }

    private bool Suspended => _paused || _picking || _disposed;
    private bool AutomaticInputBlocked => Suspended || _bubbleWindow.IsPinned;

    public void Start()
    {
        _timer.Start();
        try
        {
            _mouseHook.Start();
            _mouseHookStarted = true;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // Poll button transitions if a global mouse hook is unavailable.
        }
    }

    public void Pause(bool paused)
    {
        _paused = paused;
        Dismiss();
        ResetPointer();
    }

    public void Dispose()
    {
        _disposed = true;
        _timer.Stop();
        _timer.Tick -= OnTimerTick;
        _mouseHook.MouseAction -= OnGlobalMouseAction;
        _mouseHook.Dispose();
        _bubbleWindow.SelectionRequested -= OnSelectionRequested;
        _bubbleWindow.DismissRequested -= OnDismissRequested;
        Dismiss();
        (_pointTextCaptureEngine as IDisposable)?.Dispose();
        (_regionOcr as IDisposable)?.Dispose();
    }

    public void ReceiveBrowserSelection(BrowserSelectionReceivedEventArgs e)
    {
        if (AutomaticInputBlocked || _options.SelectionTrigger == SelectionMode.Disabled || _persistent ||
            _mouseDown.HasValue || !e.IsCurrent(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), _lastInteraction) ||
            !IsBrowserWindow(GetForegroundWindow()) ||
            IsSameSelection(_lastRequestedText, e.Text) || IsSameSelection(_selection?.Content?.Text, e.Text))
        {
            return;
        }

        // A DOM selection can arrive while the native fallback is waiting or reading.
        _capture.Cancel();
        _requestWindow = IntPtr.Zero;
        _visibleKind = null;
        _bubbleWindow.Hide();
        long now = Environment.TickCount64;
        if (_selection is not null && !_selection.IsValid(now, GetForegroundWindow()))
        {
            Dismiss();
            return;
        }
        if (_selection is null || _selection.Content is not null)
        {
            BeginSelection(e.ScreenPoint, now);
        }
        // Browser screen coordinates may use CSS pixels, unlike the native release point.
        Point anchor = _selection!.Point;
        if (e.TooLong)
        {
            Dismiss();
            _bubbleWindow.ShowMessage(anchor, "划词范围过长", new SelectedTextCaptureService.SelectionTooLongException().Message);
            return;
        }
        bool sameScale = Math.Abs((long)anchor.X - e.ScreenPoint.X) <= 8 &&
                         Math.Abs((long)anchor.Y - e.ScreenPoint.Y) <= 8;
        AcceptSelection(new ScreenText(e.Text, anchor, sameScale ? e.SelectionBounds : null, "来自浏览器扩展"));
    }

    public void PickRegion()
    {
        if (Suspended)
        {
            return;
        }

        Dismiss();
        _picking = true;
        try
        {
            if (RegionPicker.Pick() is not { } area || _disposed)
            {
                return;
            }

            Point anchor = new(area.Left + area.Width / 2, area.Top + area.Height / 2);
            _persistent = true;
            _ = RunCaptureAsync(CaptureKind.Region, anchor, async token =>
            {
                using CaptureRegion capture = await ScreenCaptureService.CaptureRectangleAsync(area, token);
                token.ThrowIfCancellationRequested();
                _bubbleWindow.ShowMessage(anchor, "正在识别框选文字…", "点击外部可取消");
                OcrResult result = await _regionOcr.RecognizeAsync(capture, token);
                token.ThrowIfCancellationRequested();
                string text = result.GetRegionText();
                if (!TextSanitizer.IsUsefulForTranslation(text))
                {
                    _bubbleWindow.ShowMessage(anchor, "未识别到文字", result.StatusMessage ?? "请重新框选清晰的文字区域。");
                    return;
                }

                await TranslateAndShowAsync(new ScreenText(text, anchor, area,
                    CombineStatus("来自截图翻译", result.StatusMessage)), token);
            });
        }
        catch (Exception ex)
        {
            _bubbleWindow.ShowMessage(Forms.Cursor.Position, "截图失败", ex.Message);
        }
        finally
        {
            _picking = false;
            ResetPointer();
            _hoverTriggered = true;
        }
    }

    public async void TranslateClipboard(uint? notification = null)
    {
        bool automatic = notification.HasValue;
        if (Suspended || (automatic && (!_options.TranslateOnCopy || _persistent || _bubbleWindow.IsPinned)))
        {
            return;
        }

        Point anchor = Forms.Cursor.Position;
        int generation = _capture.Generation;
        uint expected = notification ?? ClipboardText.Sequence;
        try
        {
            string? raw = await ClipboardText.ReadAsync(notification);

            if (Suspended || generation != _capture.Generation || expected != ClipboardText.Sequence ||
                (automatic && (_bubbleWindow.IsPinned || raw is null || raw.Length > AutomaticMaxLength)))
            {
                return;
            }

            string text = SelectedTextCaptureService.NormalizeSelection(raw);
            if (!TextSanitizer.IsUsefulForTranslation(text))
            {
                if (!automatic)
                {
                    Dismiss();
                    _persistent = true;
                    _bubbleWindow.ShowMessage(anchor, "剪贴板里没有可翻译的文字", "请复制文字后重试。");
                }
                return;
            }

            if (automatic && IsSameSelection(_lastRequestedText, text))
            {
                return;
            }

            Dismiss();
            _persistent = !automatic;
            await RunCaptureAsync(CaptureKind.Clipboard, anchor, token =>
                TranslateAndShowAsync(new ScreenText(text, anchor, null, "来自剪贴板"), token));
        }
        catch (Exception ex)
        {
            if (!automatic && !Suspended && generation == _capture.Generation && expected == ClipboardText.Sequence)
            {
                _bubbleWindow.ShowMessage(anchor, "读取剪贴板失败", ex.Message);
            }
        }
    }

    private void OnTimerTick(object? sender, EventArgs e)
    {
        if (AutomaticInputBlocked)
        {
            return;
        }

        Point point = Forms.Cursor.Position;
        if (!_mouseHookStarted)
        {
            bool down = IsDown(Forms.Keys.LButton);
            if (down != _mouseDown.HasValue)
            {
                HandleMouseButton(point, down);
            }
        }

        if (_mouseDown.HasValue || _persistent)
        {
            return;
        }

        long now = Environment.TickCount64;
        if (_requestWindow != IntPtr.Zero && _requestWindow != GetForegroundWindow())
        {
            Dismiss();
            ResetPointer();
            return;
        }
        if (_selection is { } selection)
        {
            if (!selection.IsValid(now, GetForegroundWindow()))
            {
                Dismiss();
                return;
            }

            if (_options.SelectionTrigger == SelectionMode.DoubleCtrl)
            {
                LastInput input = new() { Size = (uint)Marshal.SizeOf<LastInput>() };
                GetLastInputInfo(ref input);
                selection.ObserveCtrl(now, IsDown(Forms.Keys.ControlKey),
                    IsDown(Forms.Keys.ShiftKey) || IsDown(Forms.Keys.Menu), input.Time);
                if (selection.Ready)
                {
                    TranslateSelection();
                    return;
                }
            }

            if (selection.TryStartNativeRead(now))
            {
                _ = RunCaptureAsync(CaptureKind.Selection, selection.Point, async token =>
                {
                    string? text = await _selectedTextCaptureService.TryCaptureAtAsync(selection.Point, token, selection.DragStart);
                    token.ThrowIfCancellationRequested();
                    if (string.IsNullOrWhiteSpace(text))
                    {
                        ClearSelection();
                        _hoverTriggered = true;
                        return;
                    }
                    int wait = selection.DomWaitRemaining(Environment.TickCount64);
                    if (wait > 0)
                    {
                        await Task.Delay(wait, token);
                    }
                    token.ThrowIfCancellationRequested();
                    AcceptSelection(new ScreenText(text, selection.Point, null, "来自划选文本"));
                });
            }
            return;
        }

        if (_capture.Active is CaptureKind.Selection or CaptureKind.Clipboard or CaptureKind.Region)
        {
            return;
        }

        if (_bubbleWindow.ContainsScreenPoint(point))
        {
            _lastPosition = point;
            _movedSinceResult = false;
            return;
        }

        if (HoverTiming.HasMoved(point, _lastPosition))
        {
            _lastPosition = point;
            _lastMovementAt = now;
            _hoverTriggered = false;
            if (!_movedSinceResult && _bubbleWindow.IsVisible)
            {
                _protectedUntil = Math.Max(_protectedUntil, now + HoverTiming.CardCrossingMs);
            }
            _movedSinceResult = true;
            if (_capture.Active == CaptureKind.Hover && !_bubbleWindow.IsVisible)
            {
                Dismiss();
                _hoverTriggered = false;
            }
        }

        if (_bubbleWindow.IsVisible)
        {
            if (!_movedSinceResult || HoverTiming.KeepResult(_visibleKind, now, _protectedUntil, _lastMovementAt))
            {
                return;
            }

            Dismiss();
            _hoverTriggered = false;
        }

        if (!_options.HoverEnabled || !IsHoverModifierPressed())
        {
            if (_capture.Active == CaptureKind.Hover)
            {
                _capture.Cancel();
            }
            _hoverTriggered = false;
            return;
        }

        if (_hoverTriggered || _capture.Active.HasValue || now - _lastMovementAt < _options.HoverDelay.TotalMilliseconds)
        {
            return;
        }

        _hoverTriggered = true;
        _ = RunCaptureAsync(CaptureKind.Hover, point, async token =>
        {
            PointTextCaptureResult result = await _pointTextCaptureEngine.CaptureAsync(point, token);
            token.ThrowIfCancellationRequested();
            if (result.HasText && StillOnHoverTarget(point))
            {
                await TranslateAndShowAsync(new ScreenText(result.Text!, point, null, result.StatusMessage), token);
            }
        });
    }

    private void OnGlobalMouseAction(object? sender, GlobalMouseEventArgs e)
    {
        if (!AutomaticInputBlocked)
        {
            // Keep the low-level hook short and never enter WPF layout from its callback.
            _timer.Dispatcher.BeginInvoke(() =>
            {
                if (!AutomaticInputBlocked)
                {
                    if (e.Action is GlobalMouseAction.Scroll or GlobalMouseAction.RightButtonDown)
                    {
                        if (!_mouseDown.HasValue && !_bubbleWindow.ContainsScreenPoint(e.Position))
                        {
                            // Scrolling changes the target even when the mouse is stationary.
                            Dismiss();
                            ResetPointer();
                            _hoverTriggered = e.Action == GlobalMouseAction.RightButtonDown;
                        }
                        return;
                    }
                    HandleMouseButton(e.Position, e.Action != GlobalMouseAction.LeftButtonUp);
                }
            });
        }
    }

    private void HandleMouseButton(Point position, bool down)
    {
        if (down)
        {
            if (_bubbleWindow.ContainsScreenPoint(position))
            {
                return;
            }

            Dismiss();
            _mouseDown = position;
            return;
        }

        if (_mouseDown is not { } start)
        {
            return;
        }
        _mouseDown = null;
        ResetPointer();
        long now = Environment.TickCount64;
        bool dragged = Math.Abs(position.X - start.X) >= DragSelectionThreshold ||
                       Math.Abs(position.Y - start.Y) >= DragSelectionThreshold;
        Size size = Forms.SystemInformation.DoubleClickSize;
        bool doubleClick = _lastClickAt is long last && now - last <= Forms.SystemInformation.DoubleClickTime &&
                           Math.Abs(position.X - _lastClickPosition.X) <= Math.Max(1, size.Width / 2) &&
                           Math.Abs(position.Y - _lastClickPosition.Y) <= Math.Max(1, size.Height / 2);

        _lastClickAt = dragged || doubleClick ? null : now;
        _lastClickPosition = position;
        if (_options.SelectionTrigger != SelectionMode.Disabled && (dragged || doubleClick))
        {
            BeginSelection(position, now, dragged ? start : null);
        }
    }

    private void BeginSelection(Point point, long now, Point? dragStart = null)
    {
        IntPtr window = GetForegroundWindow();
        _selection = new SelectionSession(_options.SelectionTrigger, point, now, window, dragStart, IsBrowserWindow(window));
        _timer.Interval = TimeSpan.FromMilliseconds(20);
    }

    private static bool IsBrowserWindow(IntPtr window)
    {
        StringBuilder className = new(80);
        _ = GetClassName(window, className, className.Capacity);
        return className.ToString() is "Chrome_WidgetWin_1" or "MozillaWindowClass";
    }

    private void AcceptSelection(ScreenText content)
    {
        if (_selection is not { } selection || !selection.IsValid(Environment.TickCount64, GetForegroundWindow()))
        {
            Dismiss();
            return;
        }

        selection.Content = content;
        if (selection.Ready)
        {
            TranslateSelection();
        }
        else if (selection.NeedsIcon)
        {
            _bubbleWindow.ShowSelectionAction(content.Anchor, content.Bounds);
        }
    }

    private void OnSelectionRequested(object? sender, EventArgs e)
    {
        if (_selection is not { } selection || !selection.IsValid(Environment.TickCount64, GetForegroundWindow()))
        {
            Dismiss();
            return;
        }
        selection.ClickIcon();
        TranslateSelection();
    }

    private void TranslateSelection()
    {
        if (_selection is not { Ready: true, Content: { } content })
        {
            return;
        }
        ClearSelection();
        _bubbleWindow.Hide();
        _ = RunCaptureAsync(CaptureKind.Selection, content.Anchor, token => TranslateAndShowAsync(content, token));
    }

    private void ClearSelection()
    {
        _selection = null;
        _timer.Interval = _options.PollInterval;
    }

    private void OnDismissRequested(object? sender, EventArgs e) => Dismiss();

    private void Dismiss()
    {
        ClearSelection();
        _mouseDown = null;
        _persistent = false;
        _visibleKind = null;
        _requestWindow = IntPtr.Zero;
        _lastInteraction = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        _lastRequestedText = null;
        _hoverTriggered = true;
        _capture.Cancel();
        _bubbleWindow.Hide();
    }

    private void ResetPointer()
    {
        _lastPosition = Forms.Cursor.Position;
        _lastMovementAt = Environment.TickCount64;
        _hoverTriggered = false;
        _movedSinceResult = false;
    }

    private async Task RunCaptureAsync(CaptureKind kind, Point point, Func<CancellationToken, Task> action)
    {
        using CancellationTokenSource request = _capture.Begin(kind);
        _requestWindow = kind is CaptureKind.Hover or CaptureKind.Selection ? GetForegroundWindow() : IntPtr.Zero;
        long started = Stopwatch.GetTimestamp();
        try
        {
            await action(request.Token);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (!request.IsCancellationRequested)
            {
                ClearSelection();
                SelectionCaptureDiagnostics.Write($"capture failed kind={kind} error={ex.GetType().Name}");
                if (ex is SelectedTextCaptureService.SelectionTooLongException)
                    _bubbleWindow.ShowMessage(point, "划词范围过长", ex.Message);
                else
                    _bubbleWindow.ShowMessage(point, "未能完成翻译", "请重试，或在设置中测试翻译服务。");
            }
        }
        finally
        {
            SelectionCaptureDiagnostics.Write($"capture kind={kind} cancelled={request.IsCancellationRequested} elapsedMs={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F1}");
            if (_capture.Complete(request))
            {
                if (_bubbleWindow.IsVisible)
                {
                    ResetPointer();
                    _hoverTriggered = true;
                    _visibleKind = kind;
                    _protectedUntil = Environment.TickCount64 + (kind == CaptureKind.Hover ? 0 : 2000);
                }
                else
                {
                    _requestWindow = IntPtr.Zero;
                }
            }
        }
    }

    private async Task TranslateAndShowAsync(ScreenText content, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        bool hover = _capture.Active == CaptureKind.Hover;
        if (!hover)
        {
            _lastRequestedText = content.Text;
        }

        long started = Stopwatch.GetTimestamp();
        Task<TranslationResult> pending = _translationService.TranslateAsync(content.Text, token);
        if (!pending.IsCompleted && hover)
        {
            await Task.WhenAny(pending, Task.Delay(120, token));
        }
        token.ThrowIfCancellationRequested();
        if (!pending.IsCompleted && (!hover || StillOnHoverTarget(content.Anchor)))
        {
            _visibleKind = _capture.Active;
            _movedSinceResult = false;
            _protectedUntil = 0;
            _bubbleWindow.ShowResult(content.Anchor, content.Bounds, content.Text, string.Empty,
                CombineStatus(content.Source, "正在翻译…"), pending: true);
        }

        TranslationResult translation = await pending;
        token.ThrowIfCancellationRequested();
        if ((_requestWindow != IntPtr.Zero && GetForegroundWindow() != _requestWindow) ||
            (hover && !StillOnHoverTarget(content.Anchor) && !_bubbleWindow.ContainsScreenPoint(Forms.Cursor.Position)))
        {
            Dismiss();
            ResetPointer();
            return;
        }
        SelectionCaptureDiagnostics.Write($"translate kind={_capture.Active} elapsedMs={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F1}");
        bool sourceOnly = translation.TranslatedText == content.Text && !string.IsNullOrWhiteSpace(translation.StatusMessage);
        _bubbleWindow.ShowResult(content.Anchor, content.Bounds, content.Text,
            sourceOnly ? string.Empty : translation.TranslatedText, CombineStatus(content.Source, translation.StatusMessage));
    }

    private bool StillOnHoverTarget(Point anchor) =>
        !HoverTiming.HasMoved(Forms.Cursor.Position, anchor) && IsHoverModifierPressed() &&
        _requestWindow == GetForegroundWindow() && !IsDown(Forms.Keys.LButton);

    internal static bool IsSameSelection(string? previous, string next) =>
        previous is not null && (previous == next ||
        TextSanitizer.NormalizeForTranslation(previous) == TextSanitizer.NormalizeForTranslation(next));

    private bool IsHoverModifierPressed()
    {
        return _options.HoverModifierKey switch
        {
            HoverModifierKey.Ctrl => IsDown(Forms.Keys.ControlKey),
            HoverModifierKey.Alt => IsDown(Forms.Keys.Menu),
            HoverModifierKey.Shift => IsDown(Forms.Keys.ShiftKey),
            _ => true
        };
    }

    private static string? CombineStatus(params string?[] statuses)
    {
        string[] parts = statuses.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!.Trim()).Distinct().ToArray();
        return parts.Length == 0 ? null : string.Join(Environment.NewLine, parts);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInput
    {
        public uint Size;
        public uint Time;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LastInput input);

    private static bool IsDown(Forms.Keys key) => (GetAsyncKeyState((int)key) & 0x8000) != 0;

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, StringBuilder className, int capacity);
}
