using System.Runtime.InteropServices;
using System.Windows.Interop;
using SnapTranslate.Configuration;
using SnapTranslate.Services;

namespace SnapTranslate.Runtime;

// A message-only window receives system notifications without activating the app.
internal sealed class ScreenCommands : IDisposable
{
    private const int HotkeyId = 1;
    private const int WmHotkey = 0x0312;
    private const int WmClipboardUpdate = 0x031D;
    private const uint ModAlt = 1, ModControl = 2, ModShift = 4, ModNoRepeat = 0x4000;
    private readonly HwndSource _window;
    private readonly Action _pickRegion;
    private readonly Action<uint> _onCopy;
    private readonly bool _listening;
    private readonly bool _registered;
    private bool _disposed;
    private uint _lastSequence;

    public ScreenCommands(AppOptions options, Action pickRegion, Action<uint> onCopy)
    {
        _pickRegion = pickRegion;
        _onCopy = onCopy;
        _window = new HwndSource(new HwndSourceParameters("SnapTranslate.Commands")
        {
            ParentWindow = new IntPtr(-3),
            WindowStyle = 0
        });
        _window.AddHook(HandleMessage);
        if (options.TranslateOnCopy)
        {
            _lastSequence = ClipboardText.Sequence;
            _listening = AddClipboardFormatListener(_window.Handle);
        }

        if (RegionShortcut.TryParse(options.RegionHotkey, out RegionShortcut? hotkey) && hotkey is not null)
        {
            uint modifiers = ModControl | ModNoRepeat | (hotkey.UseShift ? ModShift : ModAlt);
            _registered = RegisterHotKey(_window.Handle, HotkeyId, modifiers, hotkey.Key);
        }
    }

    public bool ClipboardListening => _listening;
    public bool HotkeyRegistered => _registered;

    public void Dispose()
    {
        _disposed = true;
        if (_registered)
        {
            UnregisterHotKey(_window.Handle, HotkeyId);
        }
        if (_listening)
        {
            RemoveClipboardFormatListener(_window.Handle);
        }
        _window.RemoveHook(HandleMessage);
        _window.Dispose();
    }

    private IntPtr HandleMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // Defer modal UI and OLE clipboard operations until outside the native callback.
        if (message == WmHotkey && wParam.ToInt32() == HotkeyId && _registered)
        {
            _window.Dispatcher.BeginInvoke(() =>
            {
                if (!_disposed)
                {
                    _pickRegion();
                }
            });
            handled = true;
        }
        else if (message == WmClipboardUpdate && _listening)
        {
            uint sequence = ClipboardText.Sequence;
            if (sequence != _lastSequence)
            {
                _lastSequence = sequence;
                _window.Dispatcher.BeginInvoke(() =>
                {
                    if (!_disposed && sequence == _lastSequence)
                    {
                        _onCopy(sequence);
                    }
                });
            }
            handled = true;
        }
        return IntPtr.Zero;
    }

    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint key);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hwnd, int id);

    [DllImport("user32.dll")]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
}
