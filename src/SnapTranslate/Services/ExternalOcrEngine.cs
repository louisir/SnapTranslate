using System.Diagnostics;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SnapTranslate.Services;

// Shared lifetime for the optional local runners. The built-in engine never
// enters this path. Runtime discovery, PNG encoding and startup run off the UI.
internal static class ExternalOcrEngine
{
    internal static Task<OcrResult> RunAsync(
        CaptureRegion capture, string name, TimeSpan timeout, CancellationToken cancellationToken,
        bool useStdin, bool configured, Func<string, ProcessStartInfo?> resolve, Func<string, OcrResult> parse)
        => Task.Run(async () =>
        {
            string? tempFile = null;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                string input = useStdin ? "stdin" : Path.Combine(Path.GetTempPath(), $"snaptranslate-{Guid.NewGuid():N}.png");
                ProcessStartInfo? info = resolve(input);
                if (info is null)
                {
                    return new OcrResult([], configured ? $"未找到指定的 {name} 运行程序，请检查 OCR 设置。" : null);
                }

                cancellationToken.ThrowIfCancellationRequested();
                using MemoryStream? png = useStdin ? new MemoryStream() : null;
                if (png is not null)
                {
                    capture.Bitmap.Save(png, ImageFormat.Png);
                    png.Position = 0;
                }
                else
                {
                    // Paddle's --image contract requires a path. Create an
                    // exclusive file and never delete an existing file on a collision.
                    using FileStream file = CreatePrivatePng(input);
                    tempFile = input;
                    capture.Bitmap.Save(file, ImageFormat.Png);
                }

                cancellationToken.ThrowIfCancellationRequested();
                string? output = await ExecuteAsync(info, png, timeout, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                return output is null ? new OcrResult([], $"{name} 执行失败，请检查 OCR 设置。") : parse(output);
            }
            catch (OperationCanceledException)
            {
                return new OcrResult([], cancellationToken.IsCancellationRequested ? null : $"{name} 识别超时。");
            }
            catch (Exception ex)
            {
                // stderr, malformed output and exception messages can include
                // user data, screenshot text and private paths.
                SelectionCaptureDiagnostics.Write($"ocr.external failed={ex.GetType().Name}");
                return new OcrResult([], $"{name} 执行失败，请检查 OCR 设置。");
            }
            finally
            {
                if (tempFile is not null)
                {
                    await DeleteImageAsync(tempFile).ConfigureAwait(false);
                }
            }
        });

    private static FileStream CreatePrivatePng(string path)
    {
        // Set the ACL at creation. A redirected TEMP directory may be shared
        // with other accounts, even if the default TEMP normally isn't.
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(identity.User ?? throw new UnauthorizedAccessException(),
            FileSystemRights.FullControl, AccessControlType.Allow));
        return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.None,
            4096, FileOptions.None, security);
    }

    private static async Task<string?> ExecuteAsync(ProcessStartInfo info, MemoryStream? png,
        TimeSpan timeout, CancellationToken cancellationToken)
    {
        info.UseShellExecute = false;
        info.CreateNoWindow = true;
        info.RedirectStandardOutput = true;
        info.RedirectStandardError = true;
        info.RedirectStandardInput = true;
        info.StandardInputEncoding = new UTF8Encoding(false);
        info.StandardOutputEncoding = Encoding.UTF8;

        // OCR needs pixels and model settings only. Keep both providers'
        // credentials and private endpoints out of the child environment.
        foreach (string key in info.Environment.Keys.Where(key =>
                     key.StartsWith("SNAPTRANSLATE_MICROSOFT_TRANSLATOR_", StringComparison.OrdinalIgnoreCase) ||
                     key.StartsWith("SNAPTRANSLATE_LIBRETRANSLATE_", StringComparison.OrdinalIgnoreCase)).ToArray())
        {
            info.Environment.Remove(key);
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        var token = deadline.Token;
        token.ThrowIfCancellationRequested();
        using Process process = Process.Start(info) ?? throw new InvalidOperationException();
        using var job = ProcessJob.Attach(process);
        Task? work = null;
        try
        {
            // Drain both pipes concurrently. A grandchild can keep a pipe open
            // after the runner exits. Never rely on ReadAsync cancellation alone.
            Task<string?> output = ReadOutputAsync(process.StandardOutput, token);
            work = Task.WhenAll(output,
                process.StandardError.BaseStream.CopyToAsync(Stream.Null, token),
                SendInputAsync(process.StandardInput.BaseStream, png, token),
                process.WaitForExitAsync(token));
            await work.WaitAsync(token).ConfigureAwait(false);
            return process.ExitCode == 0 ? await output.ConfigureAwait(false) : null;
        }
        catch
        {
            job?.Dispose();
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                SelectionCaptureDiagnostics.Write($"ocr.stop failed={ex.GetType().Name}");
            }

            if (work is not null)
            {
                // A cancelled WaitAsync can finish before pipe teardown.
                _ = work.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            }
            token.ThrowIfCancellationRequested();
            throw;
        }
    }

    private static async Task SendInputAsync(Stream stdin, MemoryStream? png, CancellationToken token)
    {
        using (stdin)
        {
            if (png is not null)
            {
                await png.CopyToAsync(stdin, token).ConfigureAwait(false);
            }
        }
    }

    private static async Task<string?> ReadOutputAsync(StreamReader stdout, CancellationToken token)
    {
        const int maxCharacters = 4 * 1024 * 1024;
        var buffer = new char[8192];
        StringBuilder result = new();
        int count;
        while ((count = await stdout.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
        {
            if (count > maxCharacters - result.Length)
            {
                await stdout.BaseStream.CopyToAsync(Stream.Null, token).ConfigureAwait(false);
                return null;
            }
            result.Append(buffer, 0, count);
        }
        return result.ToString();
    }

    private static async Task DeleteImageAsync(string path)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                File.Delete(path);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= 3)
                {
                    SelectionCaptureDiagnostics.Write($"ocr.cleanup failed={ex.GetType().Name}");
                    return;
                }
                await Task.Delay(50).ConfigureAwait(false);
            }
        }
    }

    // On Windows, a job closes orphaned descendants and also covers shutdown
    // before our cancellation continuation can run. In a restrictive parent
    // job, fall back to Process.Kill(entireProcessTree: true) on cancellation.
    private static class ProcessJob
    {
        internal static SafeFileHandle? Attach(Process process)
        {
            const int jobObjectExtendedLimitInformation = 9;
            const uint killOnClose = 0x2000;
            var job = CreateJobObjectW(IntPtr.Zero, null);
            var limits = new ExtendedLimits { LimitFlags = killOnClose };
            if (!job.IsInvalid &&
                SetInformationJobObject(job, jobObjectExtendedLimitInformation, ref limits, Marshal.SizeOf<ExtendedLimits>()) &&
                AssignProcessToJobObject(job, process.SafeHandle))
            {
                return job;
            }
            job.Dispose();
            return null;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ExtendedLimits
        {
            public long PerProcessTime, PerJobTime;
            public uint LimitFlags;
            public nuint MinWorkingSet, MaxWorkingSet;
            public uint ActiveProcessLimit;
            public nuint Affinity;
            public uint PriorityClass, SchedulingClass;
            public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
            public nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern SafeFileHandle CreateJobObjectW(IntPtr attributes, string? name);

        [DllImport("kernel32.dll")]
        private static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass,
            ref ExtendedLimits info, int size);

        [DllImport("kernel32.dll")]
        private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);
    }
}
