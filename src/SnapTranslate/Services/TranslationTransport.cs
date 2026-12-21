using System.Net;
using System.Net.Http;

namespace SnapTranslate.Services;

internal static class TranslationTransport
{
    // Do not forward a key or selected text to a redirect target.
    internal static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(5),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
    };

    internal static readonly HttpClient Client = new(CreateHandler())
    {
        Timeout = TimeSpan.FromSeconds(15),
        MaxResponseContentBufferSize = 2 * 1024 * 1024
    };

    internal static UriBuilder Endpoint(Uri uri)
    {
        string path = uri.AbsolutePath.TrimEnd('/');
        return new UriBuilder(uri)
        {
            Path = path.EndsWith("/translate", StringComparison.OrdinalIgnoreCase) ? path : path + "/translate"
        };
    }

    internal static TranslationResult Failure(string text, HttpStatusCode status)
    {
        string hint = (int)status switch
        {
            401 or 403 => "请检查密钥、资源区域和访问权限。",
            404 => "请检查翻译服务地址。",
            413 => "请缩短选区或分段翻译。",
            429 => "请求过于频繁或额度已用完，请稍后重试。",
            >= 500 => "翻译服务暂时不可用，请稍后重试。",
            >= 300 and < 400 => "请直接填写最终服务地址，已阻止重定向。",
            _ => "请检查服务地址及语言设置。"
        };
        return new TranslationResult(text, $"翻译服务返回 HTTP {(int)status}。{hint}");
    }
}
