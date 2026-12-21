using System.Drawing;
using System.Text.Json;
using SnapTranslate.Runtime;
using Bridge = SnapTranslate.Runtime.BrowserSelectionServer;

// Pure bridge checks. No listener is started and no requests leave the process.
internal static class BrowserBridgeTests
{
    public static void Run(Action<bool, string> check)
    {
        const string id = "abcdefghijklmnopabcdefghijklmnop";
        const string origin = "chrome-extension://" + id;
        check(Bridge.IsAllowedRequest(origin, id, false) && Bridge.IsAllowedRequest(origin, null, true) &&
              Bridge.IsAllowedRequest(origin, null, false) && Bridge.IsAllowedRequest(null, id, false),
            "accept matching bridge identity, preflight and older extension origins");
        check(!Bridge.IsAllowedRequest(null, null, false) && !Bridge.IsAllowedRequest(null, id, true) &&
              !Bridge.IsAllowedRequest(origin, new string('b', 32), false),
            "reject anonymous and conflicting bridge identities");
        check(new[] { "null", "file://", "https://localhost", origin + "/x", origin + ":80",
                origin + ".com", "chrome-extension://x@" + id, "chrome-extension://" + new string('z', 32),
                "moz-extension://fake" }.All(value => !Bridge.IsAllowedRequest(value, id, false) &&
                                                    !Bridge.IsAllowedOrigin(value)),
            "normal sites and malformed extension origins cannot submit selections");

        static BrowserSelectionReceivedEventArgs? Parse(string text, bool tooLong = false) =>
            Bridge.ParseSelection(JsonSerializer.SerializeToUtf8Bytes(new
            {
                text, tooLong, capturedAt = 10000, screenX = -100, screenY = 80,
                rectLeft = -10, rectRight = -110, rectTop = 80, rectBottom = 60
            }));
        var selection = Parse(" 𠮷\u00a0next\n中文，\u200B")!;
        check(selection.Text == "𠮷 next" + Environment.NewLine + "中文，" &&
              selection.ScreenPoint == new Point(-100, 80) && selection.SelectionBounds == new Rectangle(-110, 60, 100, 20),
            "preserve multiline text, reverse selection and negative monitor coordinates");
        check(Parse("𠮷")?.Text == "𠮷" && Parse("...\u200b") is null, "bridge handles supplementary Han and empty selections");
        string exact = new string('x', 11998) + "𠮷";
        check(Parse(exact)?.Text == exact && Parse("x" + exact) is { TooLong: true, Text: "" } &&
              Parse("", true) is { TooLong: true, Text: "" }, "bridge never splits a surrogate pair at 12000 units");
        check(Parse(new string('x', 11998) + "\ny") is { TooLong: true, Text: "" },
            "bridge accounts for CRLF expansion at the size limit");
        check(Bridge.ParseSelection("{"u8) is null && Bridge.ParseSelection(new byte[81921]) is null &&
              Bridge.ParseSelection("""{"capturedAt":1,"screenX":1,"screenY":1,"text":"a","text":"b"}"""u8) is null &&
              Bridge.ParseSelection("""{"capturedAt":1,"screenX":1,"screenY":1,"text":"a\uD800"}"""u8) is null,
            "malformed, ambiguous, ill-formed Unicode and oversized payloads are rejected");
        check(Bridge.ParseSelection("""{"screenX":1,"screenY":1,"text":"a"}"""u8) is null &&
              Bridge.ParseSelection("""{"capturedAt":1,"screenX":1,"text":"a"}"""u8) is null &&
              Bridge.ParseSelection("""{"capturedAt":1,"screenX":1,"screenY":2147483647,"text":"a"}"""u8) is null,
            "missing timestamps, missing coordinates and extreme coordinates are rejected");
        check(Bridge.ParseSelection("""{"capturedAt":1,"screenX":1,"screenY":1,"text":"a","rectLeft":-2147483648,"rectRight":2147483647,"rectTop":0,"rectBottom":1}"""u8)
                is { Text: "a", SelectionBounds: null }, "unusable optional geometry does not overflow");
        check(selection.IsNewer(10010, 9999) && !selection.IsNewer(10010, 10000) &&
              !selection.IsNewer(10010, 10005), "duplicate or out-of-order delivery cannot replace the latest selection");
        check(!selection.IsNewer(11001, 0) && !selection.IsNewer(9899, 0) &&
              selection.IsNewer(10010, 20000), "expire delayed messages and recover from clock changes");
    }
}
