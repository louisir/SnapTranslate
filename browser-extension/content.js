const MAX_SELECTION_LENGTH = 12000;
const POINTER_SETTLE_MS = 32;
const KEYBOARD_SETTLE_MS = 85;

let pendingTimer = 0;
let pointerDown = null;
let selectionKey = null;

function resetGesture() {
  pointerDown = null;
  selectionKey = null;
  window.clearTimeout(pendingTimer);
  pendingTimer = 0;
}

window.addEventListener("blur", resetGesture);
window.addEventListener("pagehide", resetGesture);
document.addEventListener("visibilitychange", resetGesture, true);
document.addEventListener("pointercancel", resetGesture, true);
document.addEventListener("dragstart", resetGesture, true);

// A script can change the selection even in a focused tab. Neither "select"
// nor "selectionchange" is proof of a user gesture, even with isTrusted.
document.addEventListener("pointerdown", (event) => {
  resetGesture();
  if (event.isTrusted && event.button === 0 && event.isPrimary !== false &&
      !isProtectedInput(eventTarget(event))) {
    pointerDown = {
      id: event.pointerId, x: event.clientX, y: event.clientY,
      control: getSelectionControl(eventTarget(event))
    };
  }
}, true);

document.addEventListener("pointerup", (event) => {
  const start = pointerDown;
  pointerDown = null;
  if (!event.isTrusted || event.button !== 0 || !start || start.id !== event.pointerId) {
    return;
  }
  if (event.shiftKey || Math.hypot(event.clientX - start.x, event.clientY - start.y) >= 3) {
    queueSelection(event, POINTER_SETTLE_MS, start.control);
  }
}, true);

document.addEventListener("dblclick", (event) => {
  if (event.isTrusted && event.button === 0) {
    queueSelection(event, POINTER_SETTLE_MS);
  }
}, true);

document.addEventListener("keydown", (event) => {
  if (!event.isTrusted || ["Shift", "Control", "Meta"].includes(event.key)) {
    return;
  }
  resetGesture();
  const selectAll = (event.ctrlKey || event.metaKey) && !event.altKey && !event.shiftKey &&
    event.key.toLowerCase() === "a";
  const extend = event.shiftKey && /^(Arrow(Left|Right|Up|Down)|Home|End|PageUp|PageDown)$/.test(event.key);
  if (!event.isComposing && (selectAll || extend) && !isProtectedInput(eventTarget(event))) {
    selectionKey = { key: event.key.toLowerCase(), target: eventTarget(event) };
  }
}, true);

document.addEventListener("keyup", (event) => {
  if (event.isTrusted && selectionKey?.key === event.key.toLowerCase()) {
    const { target } = selectionKey;
    selectionKey = null;
    if (!event.isComposing && target === eventTarget(event)) {
      queueSelection(event, KEYBOARD_SETTLE_MS);
    }
  }
}, true);

function eventTarget(event) {
  return event.composedPath?.()[0] ?? event.target;
}

function queueSelection(event, delayMs, startControl = getSelectionControl(eventTarget(event))) {
  resetGesture();
  const capturedAt = Date.now();
  const target = eventTarget(event);
  const focused = getFocusedElement();
  if (!focused || isProtectedInput(target) || getSelectionControl(focused) !== startControl) {
    return;
  }

  // Take the snapshot during the trusted gesture. A page replacing the
  // selection during the debounce must never substitute its text.
  const snapshot = getSelectionSnapshot(event, target, focused);
  if (!snapshot) {
    return;
  }
  const text = snapshot.tooLong ? "" : normalizeText(snapshot.text);
  if (!snapshot.tooLong && (!isUsefulText(text) || /[\ud800-\udfff]/u.test(text))) {
    return;
  }

  const point = getScreenPoint(event, snapshot.rect);
  const screenRect = getScreenRect(event, snapshot.rect);
  // The desktop app normalizes line breaks to CRLF on Windows.
  const tooLong = snapshot.tooLong || text.replace(/\n/g, "\r\n").length > MAX_SELECTION_LENGTH;
  const message = {
    type: "snaptranslate.selection",
    text: tooLong ? "" : text,
    tooLong,
    capturedAt,
    screenX: point.screenX,
    screenY: point.screenY,
    rectLeft: screenRect?.left ?? null,
    rectTop: screenRect?.top ?? null,
    rectRight: screenRect?.right ?? null,
    rectBottom: screenRect?.bottom ?? null
  };
  pendingTimer = window.setTimeout(async () => {
    pendingTimer = 0;
    if (Date.now() - capturedAt > 1000 || focused !== getFocusedElement() ||
        isProtectedInput(target) || !snapshot.isCurrent()) {
      return;
    }
    try {
      await chrome.runtime.sendMessage(message);
    } catch {
      // The extension may have been disabled or reloaded in this tab.
    }
  }, delayMs);
}

function getFocusedElement() {
  if (document.hidden || !document.hasFocus()) {
    return null;
  }
  // An input selection can also surface through window.getSelection().
  // Reject protected controls before reading either source.
  let active = document.activeElement;
  while (active?.shadowRoot?.activeElement) {
    if (isProtectedInput(active)) {
      return null;
    }
    active = active.shadowRoot.activeElement;
  }
  return isProtectedInput(active) || active?.tagName === "IFRAME" ? null : active;
}

function getSelectionSnapshot(event, target, focused) {
  // The event can refer to an input that lost focus during the debounce.
  // Empty selections in controls must not expose an unrelated page selection.
  const control = getSelectionControl(focused);
  if (control) {
    return getControlSelectionSnapshot(control);
  }
  if (getSelectionControl(target)) {
    return null;
  }

  const selection = window.getSelection();
  if (!selection || selection.isCollapsed || isProtectedInput(selection.anchorNode) ||
      isProtectedInput(selection.focusNode)) {
    return null;
  }

  const { anchorNode, anchorOffset, focusNode, focusOffset } = selection;
  const text = selection.toString();
  const tooLong = text.length > MAX_SELECTION_LENGTH;
  return {
    tooLong,
    text: tooLong ? "" : text,
    rect: tooLong ? null : getSelectionRect(selection, event),
    isCurrent: () => !selection.isCollapsed && selection.anchorNode === anchorNode &&
      selection.anchorOffset === anchorOffset && selection.focusNode === focusNode &&
      selection.focusOffset === focusOffset
  };
}

function isProtectedInput(element) {
  if (!element) {
    return false;
  }
  if (element instanceof HTMLInputElement || element instanceof HTMLTextAreaElement) {
    const autocomplete = element.getAttribute?.("autocomplete") ?? element.autocomplete;
    if (element.type === "password" ||
        /(?:^|\s)(?:current-password|new-password|one-time-code|cc-number|cc-csc)(?:\s|$)/i.test(autocomplete)) {
      return true;
    }
  }
  const field = element.nodeType === Node.ELEMENT_NODE ? element : element.parentElement;
  const mask = field && window.getComputedStyle?.(field).webkitTextSecurity;
  return !!mask && mask !== "none";
}

function getControlSelectionSnapshot(element) {
  const start = element.selectionStart;
  const end = element.selectionEnd;
  if (!Number.isInteger(start) || !Number.isInteger(end) || start === end) {
    return null;
  }

  const tooLong = Math.abs(end - start) > MAX_SELECTION_LENGTH;
  return {
    tooLong,
    text: tooLong ? "" : element.value.slice(Math.min(start, end), Math.max(start, end)),
    rect: element.getBoundingClientRect(),
    isCurrent: () => element.selectionStart === start && element.selectionEnd === end
  };
}

function getSelectionControl(element) {
  // Unsupported types expose null offsets. Never fall back to stale DOM text.
  return element instanceof HTMLInputElement || element instanceof HTMLTextAreaElement ? element : null;
}

function normalizeText(value) {
  return value
    .replace(/\r\n?|[\u0085\u2028\u2029]/g, "\n")
    .replace(/\u00a0/g, " ")
    .replace(/[\u0000-\u0008\u000b\u000c\u000e-\u001f\u200b\ufeff]/g, "")
    .trim();
}

function isUsefulText(value) {
  return /[\p{L}\p{Nd}]/u.test(value);
}

function getScreenPoint(event, selectionRect) {
  if (Number.isFinite(event?.screenX) && Number.isFinite(event?.screenY)) {
    return {
      screenX: Math.round(event.screenX),
      screenY: Math.round(event.screenY)
    };
  }

  const screenRect = getScreenRect(event, selectionRect);
  if (screenRect) {
    return {
      screenX: Math.round(screenRect.right),
      screenY: Math.round(screenRect.bottom)
    };
  }

  return {
    screenX: Math.round(window.screenX),
    screenY: Math.round(window.screenY)
  };
}

function getScreenRect(event, rect) {
  if (!rect) {
    return null;
  }

  const hasMouseCoordinates =
    Number.isFinite(event?.screenX) &&
    Number.isFinite(event?.screenY) &&
    Number.isFinite(event?.clientX) &&
    Number.isFinite(event?.clientY);
  const offsetX = hasMouseCoordinates ? event.screenX - event.clientX : window.screenX;
  const offsetY = hasMouseCoordinates ? event.screenY - event.clientY : window.screenY;

  return {
    left: Math.round(offsetX + rect.left),
    top: Math.round(offsetY + rect.top),
    right: Math.round(offsetX + rect.right),
    bottom: Math.round(offsetY + rect.bottom)
  };
}

function getSelectionRect(selection, event) {
  let firstRect = null;
  let lastRect = null;
  for (let index = 0; index < selection.rangeCount; index += 1) {
    const range = selection.getRangeAt(index);
    const rects = range.getClientRects();
    for (let i = 0; !firstRect && i < rects.length; i++) {
      if (rects[i].width > 0 && rects[i].height > 0) {
        firstRect = rects[i];
      }
    }
    for (let i = rects.length - 1; i >= 0; i--) {
      if (rects[i].width > 0 && rects[i].height > 0) {
        lastRect = rects[i];
        break;
      }
    }
  }

  if (firstRect && lastRect && Number.isFinite(event?.clientY)) {
    // With a backwards drag the release is at the start of the DOM range.
    const distance = rect => Math.max(0, rect.top - event.clientY, event.clientY - rect.bottom);
    if (distance(firstRect) < distance(lastRect)) {
      return firstRect;
    }
  }
  return lastRect ?? firstRect;
}
