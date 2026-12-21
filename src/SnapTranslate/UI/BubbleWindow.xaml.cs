using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Input = System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SnapTranslate.Services;
using Forms = System.Windows.Forms;
using DrawingPoint = System.Drawing.Point;
using DrawingSize = System.Drawing.Size;
using Rectangle = System.Drawing.Rectangle;
using WpfSize = System.Windows.Size;

namespace SnapTranslate.UI;

public partial class BubbleWindow : Window
{
    private readonly DispatcherTimer _feedback = new() { Interval = TimeSpan.FromMilliseconds(1300) };
    private DrawingPoint _dragOffset;
    public bool IsPinned { get; private set; }

    public BubbleWindow()
    {
        InitializeComponent();
        SelectionLogo.Source = AppIcon.CreateSelectionImage();
        _feedback.Tick += (_, _) => ResetCopyLabels();
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible)
            {
                SetPinned(false);
            }
        };
    }

    public event EventHandler? SelectionRequested;
    public event EventHandler? DismissRequested;

    public bool ContainsScreenPoint(DrawingPoint point)
    {
        if (!IsVisible)
        {
            return false;
        }

        System.Windows.Point local = PointFromScreen(new System.Windows.Point(point.X, point.Y));
        return local.X >= 0 && local.Y >= 0 && local.X < ActualWidth && local.Y < ActualHeight;
    }

    public void ShowSelectionAction(DrawingPoint cursorPosition, Rectangle? selectionBounds)
    {
        Card.Visibility = Visibility.Collapsed;
        SelectionAction.Visibility = Visibility.Visible;
        ShowNear(cursorPosition, selectionBounds);
    }

    public void ShowResult(DrawingPoint cursorPosition, string sourceText, string translatedText, string? statusMessage)
    {
        ShowResult(cursorPosition, null, sourceText, translatedText, statusMessage);
    }

    public void ShowResult(
        DrawingPoint cursorPosition,
        Rectangle? selectionBounds,
        string sourceText,
        string translatedText,
        string? statusMessage,
        bool pending = false)
    {
        string status = statusMessage?.Trim() ?? string.Empty;
        string origin = string.Empty;
        if (status.StartsWith("来自", StringComparison.Ordinal))
        {
            int newline = status.IndexOf('\n');
            origin = newline < 0 ? status : status[..newline].TrimEnd();
            status = newline < 0 ? string.Empty : status[(newline + 1)..].TrimStart();
        }

        SetCard(origin, sourceText, translatedText, status, canCopy: true, canPin: !pending);
        ShowNear(cursorPosition, selectionBounds);
    }

    public void ShowMessage(DrawingPoint cursorPosition, string title, string? details)
    {
        SetCard(string.Empty, title, string.Empty, details ?? string.Empty, canCopy: false);
        ShowNear(cursorPosition, null);
    }

    private void SetCard(string origin, string source, string translation, string status, bool canCopy, bool canPin = false)
    {
        SelectionAction.Visibility = Visibility.Collapsed;
        Card.Visibility = Visibility.Visible;
        OriginText.Text = origin;
        SourceText.Text = source;
        TranslatedText.Text = translation;
        StatusText.Text = status;
        CopySource.Visibility = canCopy ? Visibility.Visible : Visibility.Collapsed;
        PinAction.Visibility = canPin ? Visibility.Visible : Visibility.Collapsed;
        DragHandle.Cursor = canPin ? Input.Cursors.SizeAll : Input.Cursors.Arrow;
        DragHandle.ToolTip = canPin ? "拖动标题可移动并固定结果" : null;
        TranslationRow.Visibility = string.IsNullOrWhiteSpace(translation) ? Visibility.Collapsed : Visibility.Visible;
        StatusViewer.Visibility = string.IsNullOrWhiteSpace(status) ? Visibility.Collapsed : Visibility.Visible;
        SourceViewer.ScrollToTop();
        TranslationViewer.ScrollToTop();
        StatusViewer.ScrollToTop();
        ResetCopyLabels();
    }

    private void SelectionAction_Click(object sender, RoutedEventArgs e) =>
        SelectionRequested?.Invoke(this, EventArgs.Empty);

    private void Dismiss_Click(object sender, RoutedEventArgs e) =>
        DismissRequested?.Invoke(this, EventArgs.Empty);

    private void Pin_Click(object sender, RoutedEventArgs e) => SetPinned(!IsPinned);

    private void SetPinned(bool pinned)
    {
        IsPinned = pinned;
        PinAction.Content = pinned ? "取消固定" : "固定";
        PinAction.ToolTip = pinned ? "恢复自动取词" : "保留此结果，暂停自动取词";
        if (!pinned && DragHandle.IsMouseCaptured)
        {
            DragHandle.ReleaseMouseCapture();
        }
    }

    private void DragHandle_Down(object sender, Input.MouseButtonEventArgs e)
    {
        if (!PinAction.IsVisible || !DragHandle.CaptureMouse())
        {
            return;
        }
        var origin = PointToScreen(new System.Windows.Point());
        DrawingPoint cursor = Forms.Cursor.Position;
        _dragOffset = new(cursor.X - (int)origin.X, cursor.Y - (int)origin.Y);
        e.Handled = true;
    }

    private void DragHandle_Move(object sender, Input.MouseEventArgs e)
    {
        if (!DragHandle.IsMouseCaptured || e.LeftButton != Input.MouseButtonState.Pressed)
        {
            return;
        }
        if (!IsPinned)
        {
            SetPinned(true);
        }
        DrawingPoint cursor = Forms.Cursor.Position;
        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        DrawingSize pixels = new((int)Math.Ceiling(ActualWidth * dpi.DpiScaleX),
            (int)Math.Ceiling(ActualHeight * dpi.DpiScaleY));
        DrawingPoint p = ClampDrag(cursor, _dragOffset, Forms.Screen.FromPoint(cursor).WorkingArea, pixels);
        const uint noSizeOrActivation = 0x0001 | 0x0010;
        _ = SetWindowPos(new WindowInteropHelper(this).Handle, new IntPtr(-1), p.X, p.Y, 0, 0, noSizeOrActivation);
    }

    private void DragHandle_Up(object sender, Input.MouseButtonEventArgs e) => DragHandle.ReleaseMouseCapture();

    internal static DrawingPoint ClampDrag(DrawingPoint cursor, DrawingPoint offset, Rectangle work, DrawingSize size)
        => new(Math.Clamp(cursor.X - offset.X, work.Left, Math.Max(work.Left, work.Right - size.Width)),
            Math.Clamp(cursor.Y - offset.Y, work.Top, Math.Max(work.Top, work.Bottom - size.Height)));

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        ResetCopyLabels();
        string text = sender == CopySource ? SourceText.Text : TranslatedText.Text;
        var button = (System.Windows.Controls.Button)sender;
        button.Content = ClipboardText.Copy(text) ? "已复制" : "复制失败";
        _feedback.Start();
    }

    private void ResetCopyLabels()
    {
        _feedback.Stop();
        CopySource.Content = "复制原文";
        CopyTranslation.Content = "复制译文";
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // ShowActivated only covers showing the window. Keep the original app's
        // selection and keyboard focus when the user clicks an action, too.
        HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(PreventMouseActivation);
    }

    private static IntPtr PreventMouseActivation(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int wmMouseActivate = 0x0021;
        const int maNoActivate = 3;
        if (msg == wmMouseActivate)
        {
            handled = true;
            return maNoActivate;
        }

        return IntPtr.Zero;
    }

    private void ShowNear(DrawingPoint cursor, Rectangle? selection)
    {
        IntPtr handle = new WindowInteropHelper(this).EnsureHandle();
        Rectangle work = Forms.Screen.FromPoint(cursor).WorkingArea;

        // Move to the target monitor first. Then fit the actual layout using
        // that monitor's WPF scale, keeping all screen coordinates in pixels.
        LayoutRoot.Measure(new WpfSize(double.PositiveInfinity, double.PositiveInfinity));
        Position(LayoutRoot.DesiredSize);
        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        Card.MaxWidth = Math.Clamp(work.Width / dpi.DpiScaleX - 16, Card.MinWidth, 380);
        double available = Math.Max(80, work.Height / dpi.DpiScaleY - 170);
        bool translated = TranslationRow.Visibility == Visibility.Visible;
        SourceViewer.MaxHeight = translated ? Math.Min(110, available * 0.45) : Math.Min(230, available);
        TranslationViewer.MaxHeight = Math.Min(132, available * 0.55);
        if (!IsVisible)
        {
            Show();
        }

        UpdateLayout();
        Position(RenderSize);

        void Position(WpfSize size)
        {
            DpiScale scale = VisualTreeHelper.GetDpi(this);
            DrawingSize pixels = new((int)Math.Ceiling(size.Width * scale.DpiScaleX),
                (int)Math.Ceiling(size.Height * scale.DpiScaleY));
            DrawingPoint p = GetPosition(cursor, selection, work, pixels, (int)Math.Round(14 * scale.DpiScaleY));
            const uint noSizeOrActivation = 0x0001 | 0x0010;
            _ = SetWindowPos(handle, new IntPtr(-1), p.X, p.Y, 0, 0, noSizeOrActivation);
        }
    }

    internal static DrawingPoint GetPosition(
        DrawingPoint cursor, Rectangle? selection, Rectangle work, DrawingSize size, int gap)
    {
        int margin = gap / 2;
        int left = work.Left + margin;
        int top = work.Top + margin;
        int right = Math.Max(left, work.Right - size.Width - margin);
        int bottom = Math.Max(top, work.Bottom - size.Height - margin);
        int x = cursor.X + gap;
        if (x > right)
        {
            x = cursor.X - size.Width - gap;
        }

        int y = cursor.Y + gap;
        if (y > bottom)
        {
            y = cursor.Y - size.Height - gap;
        }

        if (selection is { } bounds && work.IntersectsWith(bounds))
        {
            // An upward drag ends near the top of the selection. Keep the
            // action near that end when both sides have room.
            int above = bounds.Top - size.Height - gap;
            int below = bounds.Bottom + gap;
            if (above >= top && (below > bottom || cursor.Y - bounds.Top < bounds.Bottom - cursor.Y))
            {
                y = above;
            }
            else if (below <= bottom)
            {
                y = below;
            }
        }

        return new DrawingPoint(Math.Clamp(x, left, right), Math.Clamp(y, top, bottom));
    }

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr handle, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
}
