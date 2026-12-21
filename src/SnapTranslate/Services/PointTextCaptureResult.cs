namespace SnapTranslate.Services;

public sealed record PointTextCaptureResult(string? Text, string? StatusMessage = null, bool SuppressFallback = false)
{
    public bool HasText => !string.IsNullOrWhiteSpace(Text);
}
