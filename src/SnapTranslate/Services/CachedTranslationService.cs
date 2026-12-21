using System;
using System.Collections.Concurrent;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SnapTranslate.Services;

public sealed class CachedTranslationService : ITranslationService
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(10);
    private const int MaxEntries = 128;
    private readonly ITranslationService _inner;
    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new(StringComparer.Ordinal);

    public CachedTranslationService(ITranslationService inner)
    {
        _inner = inner;
    }

    public async Task<TranslationResult> TranslateAsync(string text, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string normalized = text.Trim();
        DateTimeOffset cutoff = DateTimeOffset.UtcNow - CacheTtl;
        foreach (var item in _cache)
        {
            if (item.Value.CreatedAt <= cutoff)
            {
                _cache.TryRemove(item);
            }
        }

        if (_cache.TryGetValue(normalized, out CacheEntry? entry))
        {
            return entry.Result;
        }

        TranslationResult result;
        try
        {
            result = await _inner.TranslateAsync(normalized, cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new TranslationResult(normalized, "翻译服务超时，请稍后重试。");
        }
        catch (HttpRequestException ex)
        {
            return new TranslationResult(normalized, ex.StatusCode is { } status
                ? $"翻译服务返回 HTTP {(int)status}，请检查服务配置。"
                : "无法连接翻译服务，请检查网络和服务地址。");
        }
        catch (JsonException)
        {
            return new TranslationResult(normalized, "无法解析翻译服务的响应。");
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException or ArgumentException)
        {
            // Header and decoder exception text can include the invalid input.
            return new TranslationResult(normalized, "翻译服务配置或响应无效，请检查设置。");
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (!string.IsNullOrEmpty(result.StatusMessage) || normalized.Length > 4000)
        {
            return result;
        }
        if (_cache.Count >= MaxEntries)
        {
            var oldest = _cache.ToArray().OrderBy(item => item.Value.CreatedAt).FirstOrDefault();
            if (oldest.Key is not null)
            {
                _cache.TryRemove(oldest);
            }
        }
        _cache[normalized] = new CacheEntry(DateTimeOffset.UtcNow, result);
        return result;
    }

    private sealed record CacheEntry(DateTimeOffset CreatedAt, TranslationResult Result);
}
