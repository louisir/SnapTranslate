using System.Runtime.InteropServices;

namespace SnapTranslate.Services;

// Windows ships ICU on recent releases. Keep the matching run intact on older
// systems instead of requiring a second language model or a network lookup.
internal static class HanWordBoundary
{
    private static volatile bool _unavailable;

    internal static bool TryFind(string text, int index, out int start, out int end)
    {
        start = end = 0;
        if (_unavailable)
        {
            return false;
        }

        // ICU retains a pointer to UTF-16 text for the lifetime of the iterator.
        GCHandle pinned = GCHandle.Alloc(text, GCHandleType.Pinned);
        try
        {
            const int WordBreak = 1;
            int error = 0;
            IntPtr iterator = ubrk_open(WordBreak, "zh", pinned.AddrOfPinnedObject(), text.Length, ref error);
            if (iterator == IntPtr.Zero)
            {
                return false;
            }
            try
            {
                if (error > 0)
                {
                    return false;
                }
                start = ubrk_preceding(iterator, index + 1);
                end = ubrk_following(iterator, index);
                // ICU may return a standalone Chinese noun suffix after the
                // stem (e.g. 打印 + 机). Never split off an existing longer word.
                if (end - start == 1 && start > 0 && IsSuffix(text[start]))
                {
                    int stem = ubrk_preceding(iterator, start);
                    if (stem >= 0 && start - stem >= 2)
                    {
                        start = stem;
                    }
                }
                else if (start >= 0 && end - start >= 2 && end < text.Length && IsSuffix(text[end]) &&
                         ubrk_following(iterator, end) == end + 1)
                {
                    end++;
                }
                return start >= 0 && start <= index && end > index && end <= text.Length;
            }
            finally
            {
                ubrk_close(iterator);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            _unavailable = true;
            return false;
        }
        finally
        {
            pinned.Free();
        }
    }

    private static bool IsSuffix(char c) => c is '器' or '机' or '员' or '者';

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("icu.dll", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr ubrk_open(int type, [MarshalAs(UnmanagedType.LPStr)] string locale,
        IntPtr text, int length, ref int status);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("icu.dll", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int ubrk_preceding(IntPtr iterator, int index);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("icu.dll", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int ubrk_following(IntPtr iterator, int index);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("icu.dll", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern void ubrk_close(IntPtr iterator);
}
