using System.Runtime.InteropServices;
using System.Threading.Channels;
using Clipboard = System.Windows.Clipboard;
using DataFormats = System.Windows.DataFormats;

namespace SnapTranslate.Services;

internal static class ClipboardText
{
    private static uint _ownSequence;
    private static readonly Lazy<ChannelWriter<ReadRequest>> Reader = new(StartReader);

    private sealed record ReadRequest(Func<string?> Read)
    {
        public TaskCompletionSource<(string? Text, Exception? Error)> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    public static uint Sequence => GetClipboardSequenceNumber();

    internal static bool ShouldRead(uint? notification, uint current, uint own) =>
        notification is null || (notification != 0 && notification == current && notification != own);

    public static bool Copy(string text)
    {
        try
        {
            Clipboard.SetText(text);
            Volatile.Write(ref _ownSequence, Sequence);
            return true;
        }
        catch (ExternalException)
        {
            return false;
        }
    }

    public static Task<string?> ReadAsync(uint? notification) =>
        ReadAsync(notification, () => Sequence, () => Volatile.Read(ref _ownSequence), ReadText);

    // Delayed rendering can block inside OLE indefinitely. Only the worker
    // touches IDataObject. A timed-out call never creates a second worker.
    private static ChannelWriter<ReadRequest> StartReader()
    {
        var queue = Channel.CreateBounded<ReadRequest>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropOldest
        }, dropped => dropped.Completion.TrySetResult(default));
        var thread = new Thread(() =>
        {
            while (true)
            {
                var request = queue.Reader.ReadAsync().AsTask().GetAwaiter().GetResult();
                try
                {
                    request.Completion.TrySetResult((request.Read(), null));
                }
                catch (Exception error)
                {
                    // A late failure must not fault an abandoned Task.
                    request.Completion.TrySetResult((null, error));
                }
            }
        })
        {
            IsBackground = true,
            Name = "SnapTranslate Clipboard"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.UnsafeStart();
        return queue.Writer;
    }

    internal static async Task<string?> ReadAsync(uint? notification, Func<uint> sequence, Func<uint> ownSequence,
        Func<bool, string?> read, int timeoutMs = 800)
    {
        // Pin even a manual request to the item present at click time.
        uint expected = notification ?? sequence();
        bool Current() => sequence() == expected && ShouldRead(notification, expected, ownSequence());
        if (!Current()) return null;

        using var deadline = new CancellationTokenSource(timeoutMs);
        CancellationToken token = deadline.Token;
        var request = new ReadRequest(() =>
        {
            for (int attempt = 0; ; attempt++)
            {
                if (token.IsCancellationRequested || !Current()) return null;
                try
                {
                    return read(notification.HasValue);
                }
                catch (ExternalException) when (attempt < 3)
                {
                    Thread.Sleep(50);
                }
            }
        });
        // Only the newest pending item matters during rapid copy operations.
        Reader.Value.TryWrite(request);
        try
        {
            var (text, error) = await request.Completion.Task.WaitAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (!Current()) return null;
            if (error is not null)
                throw new InvalidOperationException("剪贴板暂时不可用，请稍后重试。", error);
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw new TimeoutException("剪贴板响应超时，请稍后重试。");
        }
    }

    private static string? ReadText(bool automatic)
    {
        System.Windows.IDataObject? data = Clipboard.GetDataObject();
        if (data is null || IsProtected(automatic, format => data.GetDataPresent(format, false)))
        {
            return null;
        }

        return data.GetData(DataFormats.UnicodeText) as string;
    }

    internal static bool IsProtected(bool automatic, Func<string, bool> hasFormat) =>
        automatic && (hasFormat("ExcludeClipboardContentFromMonitorProcessing") ||
                      hasFormat("CanIncludeInClipboardHistory") ||
                      hasFormat("CanUploadToCloudClipboard"));
}
