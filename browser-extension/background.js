const ENDPOINT = "http://127.0.0.1:49387/selection";
const MAX_SELECTION_LENGTH = 12000;
let latestStamp = 0;
let inFlight;

function isCoordinate(n) {
  return Number.isSafeInteger(n) && Math.abs(n) <= 1_000_000;
}

chrome.runtime.onMessage.addListener((message, sender, sendResponse) => {
  if (sender.id !== chrome.runtime.id || sender.frameId !== 0 || !sender.tab?.active ||
      (sender.documentLifecycle && sender.documentLifecycle !== "active") ||
      message?.type !== "snaptranslate.selection") {
    return false;
  }

  const now = Date.now();
  const { capturedAt, tooLong, text, screenX, screenY } = message;
  if (!Number.isSafeInteger(capturedAt) || capturedAt < now - 1000 || capturedAt > now + 100 ||
      (latestStamp <= now + 100 && capturedAt <= latestStamp) ||
      !isCoordinate(screenX) || !isCoordinate(screenY) ||
      [message.rectLeft, message.rectRight, message.rectTop, message.rectBottom]
        .some(n => n != null && !isCoordinate(n)) ||
      typeof text !== "string" || typeof tooLong !== "boolean" ||
      (tooLong ? text !== "" : !text || text.length > MAX_SELECTION_LENGTH || /[\ud800-\udfff]/u.test(text))) {
    return false;
  }

  latestStamp = capturedAt;
  inFlight?.abort();
  const controller = new AbortController();
  inFlight = controller;
  const timeout = setTimeout(() => controller.abort(), 1000);
  fetch(ENDPOINT, {
    method: "POST",
    signal: controller.signal,
    credentials: "omit",
    redirect: "error",
    cache: "no-store",
    referrer: "",
    headers: {
      "Content-Type": "application/json",
      "X-SnapTranslate-Extension": chrome.runtime.id
    },
    body: JSON.stringify({
      text, tooLong, capturedAt, screenX, screenY,
      rectLeft: message.rectLeft,
      rectTop: message.rectTop,
      rectRight: message.rectRight,
      rectBottom: message.rectBottom
    })
  })
    .then(response => sendResponse({ ok: response.ok }), () => sendResponse({ ok: false }))
    .catch(() => { /* Tab closed before the response arrived. */ })
    .finally(() => {
      clearTimeout(timeout);
      if (inFlight === controller) {
        inFlight = undefined;
      }
    });

  return true;
});
