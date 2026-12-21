using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using SnapTranslate.Configuration;
using SnapTranslate.Runtime;
using SnapTranslate.Services;
using SnapTranslate.UI;

internal static class DeliveryTests
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        // Keep deterministic tests independent of personal translation settings.
        foreach (string name in Environment.GetEnvironmentVariables().Keys.Cast<string>()
            .Where(s => s.StartsWith("SNAPTRANSLATE_", StringComparison.OrdinalIgnoreCase)))
        {
            Environment.SetEnvironmentVariable(name, null, EnvironmentVariableTarget.Process);
        }

        var temp = Directory.CreateTempSubdirectory("拾译 settings ");
        string path = Path.Combine(temp.FullName, "settings.json");
        try
        {
            var defaults = AppSettings.LoadFrom(path);
            var clean = defaults.ToOptions();
            check(clean.MicrosoftTranslatorKey is null && clean.LibreTranslateApiKey is null &&
                clean.LibreTranslateEndpoint is null && defaults.LoadWarning is null,
                "clean profile has no inherited credentials or LibreTranslate host");
            var offline = await AppController.CreateTranslationService(clean).TranslateAsync("Local sample", default);
            check(offline.TranslatedText == "Local sample" && offline.StatusMessage?.Contains("未配置") == true,
                "without a provider the original is available and setup is explained");

            string secret = Guid.NewGuid().ToString("N"), second = Guid.NewGuid().ToString("N");
            File.WriteAllText(path, JsonSerializer.Serialize(new {
                MicrosoftTranslatorKey = secret, LibreTranslateApiKey = second, HoverDelayMs = 130
            }));
            string before = File.ReadAllText(path);
            AppSettings profile = AppSettings.LoadFrom(path);
            check(profile.MicrosoftTranslatorKey == secret && profile.LibreTranslateApiKey == second &&
                profile.HoverDelayMs == 130 && File.ReadAllText(path) == before,
                "legacy profile loads without writing back or changing dwell time");
            profile.SaveTo(path);
            string protectedJson = File.ReadAllText(path);
            check(!protectedJson.Contains(secret) && !protectedJson.Contains(second) &&
                protectedJson.Contains("MicrosoftTranslatorKeyProtected") && protectedJson.Contains("LibreTranslateApiKeyProtected"),
                "neither saved API key appears in clear text");
            AppSettings reloaded = AppSettings.LoadFrom(path);
            check(reloaded.MicrosoftTranslatorKey == secret && reloaded.LibreTranslateApiKey == second,
                "both keys survive protected save and reload");
            reloaded.MicrosoftTranslatorKey = reloaded.LibreTranslateApiKey = "";
            reloaded.SaveTo(path);
            check(!File.ReadAllText(path).Contains("KeyProtected") &&
                AppSettings.LoadFrom(path).MicrosoftTranslatorKey == "", "clearing keys removes protected values");

            string intact = File.ReadAllText(path);
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                try { profile.SaveTo(path); throw new Exception("Unexpected replace of locked profile"); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            check(File.ReadAllText(path) == intact && !temp.EnumerateFiles("*.tmp").Any(),
                "interrupted replacement leaves previous profile intact and no temporary file");
            foreach (string corrupt in new[] { "{", "null", """{"SourceLanguage":null}""",
                """{"MicrosoftTranslatorKeyProtected":"invalid","LibreTranslateUrl":"https://unused.invalid"}""",
                """{"TranslateOnCopy":false,"TranslateOnCopy":true}""" })
            {
                File.WriteAllText(path, corrupt);
                var safe = AppSettings.LoadFrom(path);
                check(safe.LoadWarning is not null && !safe.HoverEnabled && !safe.TranslateOnCopy &&
                    safe.ToOptions().SelectionTrigger == SelectionMode.Disabled && safe.LibreTranslateUrl == "" &&
                    File.ReadAllText(path) == corrupt, "broken profile disables automatic reads and is preserved");
            }
            AppSettings.LoadFrom(path).SaveTo(path);
            check(temp.GetFiles("*.bak").Length == 1 && AppSettings.LoadFrom(path).LoadWarning is null,
                "explicit save after profile damage preserves a recovery copy");
        }
        finally
        {
            foreach (var file in temp.GetFiles()) file.Delete();
            temp.Delete();
        }

        var cfg = new AppSettings { MicrosoftTranslatorKey = "test", MicrosoftTranslatorEndpoint = "bad endpoint" };
        check(AppOptions.ResolveService("https://one.invalid", "mock", "https://two.invalid", null, true).Endpoint is null &&
            AppOptions.ResolveService("https://one.invalid", "", null, "mock", false).Endpoint is null,
            "settings and environment cannot mix a saved key with a new destination in either direction");
        check(AppOptions.ResolveService(AppSettings.DefaultMicrosoftEndpoint, "", null, "mock", true).Endpoint is not null &&
            AppOptions.ResolveService("", "", "https://mock.invalid", "mock", false).Endpoint?.Host == "mock.invalid",
            "paired overrides and a key for the public Azure default work");
        check(SettingsWindow.GetConfiguredTargetLanguage(new AppSettings { TargetLanguage = "fr",
            LibreTranslateUrl = "http://localhost:5000" }) == "fr", "saved Libre target takes precedence over the unused Azure default");
        var neverSend = new RequestProbe(HttpStatusCode.OK);
        using var local = new HttpClient(neverSend);
        var failed = await new MicrosoftTranslatorService(cfg.ToOptions(), local).TranslateAsync("x", default);
        check(neverSend.Calls == 0 && !string.IsNullOrEmpty(failed.StatusMessage), "invalid endpoint cannot route text to the default service");
        check(new[] { "file:///tmp/file", "http://user:pass@example.invalid", "https://example.invalid/?token=123", "http://example.invalid" }
            .All(s => AppOptions.ParseServiceUri(s, true) is null), "invalid and insecure Azure endpoints rejected");
        using var handler = TranslationTransport.CreateHandler();
        check(!handler.AllowAutoRedirect && !handler.UseCookies, "translation credentials and text are never forwarded to a redirect");
        cfg.MicrosoftTranslatorEndpoint = "https://mock.invalid/base/translate/";
        cfg.LibreTranslateUrl = "http://localhost:8000/tenant";
        check(SettingsWindow.ValidateTranslation(cfg) is null &&
            SettingsWindow.ValidateTranslation(new AppSettings { MicrosoftTranslatorTo = "auto" }) is not null,
            "settings validate target language and accept self-hosted translation");
        var simulated = new RequestProbe(HttpStatusCode.Unauthorized);
        using var transport = new HttpClient(simulated);
        var rejected = await new MicrosoftTranslatorService(cfg.ToOptions(), transport).TranslateAsync("x", default);
        check(simulated.Path == "/base/translate" && rejected.StatusMessage?.Contains("401") == true &&
            !rejected.StatusMessage.Contains("private-response"), "Azure paths preserved without displaying raw service errors");
        cfg.SourceLanguage = "zh-Hans";
        await new LibreTranslateService(cfg.ToOptions(), transport).TranslateAsync("x", default);
        check(simulated.Path == "/tenant/translate" && simulated.Source == "zh",
            "LibreTranslate keeps reverse proxy prefix and normalizes Chinese source");
        var bad = new AppSettings { CaptureWidth = -1, CaptureHeight = int.MaxValue, HoverDelayMs = -1 }.ToOptions();
        check(bad.CaptureSize.Width > 0 && bad.CaptureSize.Height <= AppOptions.MaxCaptureDimension &&
            bad.HoverDelay > TimeSpan.Zero, "invalid capture sizes cannot create unbounded bitmaps");
    }

    private sealed class RequestProbe(HttpStatusCode code) : HttpMessageHandler
    {
        internal int Calls;
        internal string? Path, Source;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken token)
        {
            Calls++;
            Path = message.RequestUri!.AbsolutePath;
            using var body = JsonDocument.Parse(await message.Content!.ReadAsStringAsync(token));
            if (body.RootElement.ValueKind == JsonValueKind.Object) Source = body.RootElement.GetProperty("source").GetString();
            return new HttpResponseMessage(code) { Content = new StringContent("private-response") };
        }
    }
}
