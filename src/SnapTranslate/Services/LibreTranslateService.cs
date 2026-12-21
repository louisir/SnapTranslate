using System;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using SnapTranslate.Configuration;

namespace SnapTranslate.Services;

public sealed class LibreTranslateService : ITranslationService
{
    private readonly AppOptions _options;
    private readonly HttpClient _client;

    public LibreTranslateService(AppOptions options) : this(options, TranslationTransport.Client)
    {
    }

    internal LibreTranslateService(AppOptions options, HttpClient client)
    {
        _options = options;
        _client = client;
    }

    public async Task<TranslationResult> TranslateAsync(string text, CancellationToken cancellationToken)
    {
        if (_options.LibreTranslateEndpoint is null)
        {
            if (_options.InvalidServicePair) return new TranslationResult(text, AppOptions.PairError);
            return new TranslationResult(text, "尚未配置翻译服务。请在托盘的“设置 → 翻译”中填写微软翻译 Key 或 LibreTranslate 地址。");
        }

        Uri requestUri = TranslationTransport.Endpoint(_options.LibreTranslateEndpoint).Uri;
        string source = _options.SourceLanguage.ToLowerInvariant() is "zh-hans" or "zh-hant" ? "zh" : _options.SourceLanguage;
        LibreTranslateRequest request = new(text, source, _options.TargetLanguage, "text", _options.LibreTranslateApiKey);
        using HttpResponseMessage response = await _client.PostAsJsonAsync(requestUri, request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return TranslationTransport.Failure(text, response.StatusCode);
        }
        LibreTranslateResponse? translated = await response.Content.ReadFromJsonAsync<LibreTranslateResponse>(cancellationToken: cancellationToken);
        return string.IsNullOrWhiteSpace(translated?.TranslatedText)
            ? new TranslationResult(text, "LibreTranslate 未返回译文。")
            : new TranslationResult(translated.TranslatedText);
    }

    private sealed record LibreTranslateRequest(
        [property: JsonPropertyName("q")] string Text,
        [property: JsonPropertyName("source")] string Source,
        [property: JsonPropertyName("target")] string Target,
        [property: JsonPropertyName("format")] string Format,
        [property: JsonPropertyName("api_key")] string? ApiKey);

    private sealed record LibreTranslateResponse([property: JsonPropertyName("translatedText")] string TranslatedText);
}
