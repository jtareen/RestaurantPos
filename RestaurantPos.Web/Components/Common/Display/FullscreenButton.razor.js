// The Fullscreen API, and nothing else. No class on <body>, no app chrome touched — the page
// renders exactly as it did, with the browser's frame out of the way.

let dotnet = null;

export function attach(reference) {
    dotnet = reference;
    document.addEventListener("fullscreenchange", onChange);

    return isOn();
}

export function detach() {
    document.removeEventListener("fullscreenchange", onChange);
    dotnet = null;

    // Deliberately does not exit. This button lives in the layout, which is disposed on a full
    // reconnect — dropping out of full screen every time the circuit blipped would be worse
    // than leaving it where the user put it.
}

export async function toggle() {
    if (isOn()) {
        await document.exitFullscreen().catch(() => { });
        return false;
    }

    try {
        await document.documentElement.requestFullscreen();
        lockEscape();
        return true;
    } catch {
        // Browsers refuse this outside a user gesture, and some lock it down entirely. Nothing
        // to recover from: the page is untouched either way.
        return false;
    }
}

function isOn() {
    return document.fullscreenElement !== null;
}

function onChange() {
    // Every way out of full screen lands here — the button, a held Esc, F11 — so this is the one
    // place the lock is released.
    if (!isOn()) unlockKeys();

    dotnet?.invokeMethodAsync("OnChangedAsync", isOn()).catch(() => { });
}

// Without this, Esc in full screen belongs to the browser and leaves it, so it never reaches the
// app: the waiter picker stays open and the code box keeps its text. Locked, a short Esc goes to
// the page and a held Esc still exits — the browser enforces that, not us.
//
// Chromium only, and only in a secure context (localhost or HTTPS). Anywhere else the API is
// missing and full screen behaves exactly as it did before.
function lockEscape() {
    if (!navigator.keyboard?.lock) return;

    navigator.keyboard.lock(["Escape"]).catch(() => { });
}

function unlockKeys() {
    navigator.keyboard?.unlock?.();
}