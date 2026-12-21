using System.Runtime.InteropServices;
using SnapTranslate.Services;

// Exercises the production STA queue with synthetic readers and sequence
// numbers only. None of the delegates touches the Windows clipboard.
internal static class ClipboardTests
{
    public static async Task RunAsync(Action<bool, string> check)
    {
        uint sequence = 12;
        uint Current() => Volatile.Read(ref sequence);
        static uint Own() => 11;
        foreach (string marker in new[]
        {
            "ExcludeClipboardContentFromMonitorProcessing", "CanIncludeInClipboardHistory", "CanUploadToCloudClipboard"
        })
        {
            check(ClipboardText.IsProtected(true, format => format == marker),
                $"automatic clipboard skips {marker}");
        }
        check(!ClipboardText.IsProtected(false, _ => throw new Exception("unexpected metadata read")),
            "explicit clipboard read stays independent of automatic filters");

        int caller = Environment.CurrentManagedThreadId;
        int staThread = 0;
        string? text = await ClipboardText.ReadAsync(12, Current, Own, automatic =>
        {
            staThread = Environment.CurrentManagedThreadId;
            return automatic && Thread.CurrentThread.IsBackground &&
                Thread.CurrentThread.GetApartmentState() == ApartmentState.STA ? "text" : null;
        });
        check(staThread != caller && text == "text", "clipboard provider runs on a separate STA background thread");
        check(await ClipboardText.ReadAsync(11, Current, Own, _ => throw new Exception("stale")) is null,
            "old clipboard notification never opens data");
        check(await ClipboardText.ReadAsync(11, Own, Own, _ => throw new Exception("self")) is null,
            "app copy cannot recursively start a read");

        int attempts = 0;
        text = await ClipboardText.ReadAsync(12, Current, Own, _ =>
            ++attempts < 3 ? throw new ExternalException() : "available");
        check(attempts == 3 && text == "available", "briefly locked clipboard retries on the worker");
        attempts = 0;
        try
        {
            await ClipboardText.ReadAsync(12, Current, Own, _ =>
            {
                attempts++;
                throw new ExternalException("provider details");
            });
            throw new Exception("busy clipboard unexpectedly succeeded");
        }
        catch (InvalidOperationException error) when (error.InnerException is ExternalException)
        {
            check(attempts == 4 && !error.Message.Contains("provider details"),
                "persistent lock stops after four attempts without displaying provider details");
        }
        attempts = 0;
        text = await ClipboardText.ReadAsync(12, Current, Own, _ =>
        {
            attempts++;
            Volatile.Write(ref sequence, 13);
            throw new ExternalException();
        });
        check(attempts == 1 && text is null, "retry cannot cross into a newer clipboard item");
        text = await ClipboardText.ReadAsync(null, Current, Own, automatic =>
        {
            Volatile.Write(ref sequence, 14);
            return automatic ? null : "stale";
        });
        check(text is null, "manual read also discards an item changed during rendering");

        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        int unexpected = 0;
        string? MustNotRun(bool automatic)
        {
            Interlocked.Increment(ref unexpected);
            return "unexpected";
        }
        try
        {
            var blocked = ClipboardText.ReadAsync(14, Current, Own, _ =>
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(5));
                return "late";
            }, timeoutMs: 200);
            check(entered.Wait(TimeSpan.FromSeconds(1)), "synthetic delayed renderer started");
            try
            {
                await blocked.WaitAsync(TimeSpan.FromSeconds(2));
                throw new Exception("blocked read returned text");
            }
            catch (TimeoutException) when (blocked.IsFaulted)
            {
                check(true, "bounded wait stops even when the STA worker is blocked");
            }

            var pending = Enumerable.Range(0, 256)
                .Select(_ => ClipboardText.ReadAsync(14, Current, Own, MustNotRun))
                .ToArray();
            var replacement = ClipboardText.ReadAsync(14, Current, Own, MustNotRun, timeoutMs: 100);
            check((await Task.WhenAll(pending)).All(value => value is null) && unexpected == 0,
                "only the newest of 257 items can wait behind a blocked read");
            try
            {
                await replacement;
                throw new Exception("background capacity exceeded");
            }
            catch (TimeoutException)
            {
                check(unexpected == 0, "timeout cannot spawn additional STA readers");
            }
        }
        finally
        {
            release.Set();
        }

        text = await ClipboardText.ReadAsync(null, Current, Own, automatic =>
            !automatic && Environment.CurrentManagedThreadId == staThread ? "fresh" : null);
        check(text == "fresh" && unexpected == 0, "same STA worker recovers without reading expired requests");
    }
}
