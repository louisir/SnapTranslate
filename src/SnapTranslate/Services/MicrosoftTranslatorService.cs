using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using SnapTranslate.Configuration;

namespace SnapTranslate.Services;

public sealed class MicrosoftTranslatorService : ITranslationService
{
    private readonly AppOptions _options;
    private readonly HttpClient _client;

    public MicrosoftTranslatorService(AppOptions options) : this(options, TranslationTransport.Client)
    {
    }

    internal MicrosoftTranslatorService(AppOptions options, HttpClient client)
    {
        _options = options;
        _client = client;
    }

    public async Task<TranslationResult> TranslateAsync(string text, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_options.MicrosoftTranslatorKey))
        {
            return new TranslationResult(text, "未配置微软翻译。设置 SNAPTRANSLATE_MICROSOFT_TRANSLATOR_KEY 后可调用 Azure AI Translator。");
        }

        if (_options.MicrosoftTranslatorEndpoint is null ||
            _options.MicrosoftTranslatorKey.Any(char.IsControl) ||
            _options.MicrosoftTranslatorRegion?.Any(char.IsControl) == true)
        {
            if (_options.InvalidServicePair) return new TranslationResult(text, AppOptions.PairError);
            return new TranslationResult(text, "微软翻译配置无效，请检查 HTTPS 地址、密钥和区域。");
        }
        Uri requestUri = BuildRequestUri(_options.MicrosoftTranslatorEndpoint);
        using HttpRequestMessage request = new(HttpMethod.Post, requestUri);
        request.Headers.Add("Ocp-Apim-Subscription-Key", _options.MicrosoftTranslatorKey);
        request.Headers.Add("X-ClientTraceId", Guid.NewGuid().ToString());

        if (!string.IsNullOrWhiteSpace(_options.MicrosoftTranslatorRegion))
        {
            request.Headers.Add("Ocp-Apim-Subscription-Region", _options.MicrosoftTranslatorRegion);
        }

        request.Content = JsonContent.Create(new[] { new MicrosoftTranslatorRequest(text) });

        using HttpResponseMessage response = await _client.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return TranslationTransport.Failure(text, response.StatusCode);
        }

        string responseText = await response.Content.ReadAsStringAsync(cancellationToken);
        MicrosoftTranslatorResponse[]? result =
            System.Text.Json.JsonSerializer.Deserialize<MicrosoftTranslatorResponse[]>(responseText);
        string? translatedText = result?.FirstOrDefault()?.Translations?.FirstOrDefault()?.Text;

        return string.IsNullOrWhiteSpace(translatedText)
            ? new TranslationResult(text, "微软翻译未返回译文。")
            : new TranslationResult(translatedText);
    }

    private Uri BuildRequestUri(Uri endpoint)
    {
        List<string> queryParts = new()
        {
            "api-version=3.0",
            $"to={Uri.EscapeDataString(_options.MicrosoftTranslatorTargetLanguage)}"
        };

        if (!_options.SourceLanguage.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            queryParts.Add($"from={Uri.EscapeDataString(_options.SourceLanguage)}");
        }

        UriBuilder builder = TranslationTransport.Endpoint(endpoint);
        builder.Query = string.Join('&', queryParts);

        return builder.Uri;
    }

    private sealed record MicrosoftTranslatorRequest(
        [property: JsonPropertyName("Text")] string Text);

    private sealed record MicrosoftTranslatorResponse(
        [property: JsonPropertyName("translations")] MicrosoftTranslation[]? Translations);

    private sealed record MicrosoftTranslation(
        [property: JsonPropertyName("text")] string Text,
        [property: JsonPropertyName("to")] string To);
}
