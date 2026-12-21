namespace SnapTranslate.Configuration;

internal sealed record RegionShortcut(bool UseShift, char Key)
{
    public override string ToString() => UseShift ? $"Ctrl+Shift+{Key}" : $"Ctrl+Alt+{Key}";

    public static bool TryParse(string? value, out RegionShortcut? shortcut)
    {
        shortcut = null;
        if (string.IsNullOrWhiteSpace(value))
        {
            return true;
        }

        string[] parts = value.ToUpperInvariant().Split('+', StringSplitOptions.TrimEntries);
        if (parts is not ["CTRL", "ALT" or "SHIFT", { Length: 1 }] || parts[2][0] is < 'A' or > 'Z')
        {
            return false;
        }

        shortcut = new RegionShortcut(parts[1] == "SHIFT", parts[2][0]);
        return true;
    }
}
