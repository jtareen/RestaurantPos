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
    dotnet?.invokeMethodAsync("OnChangedAsync", isOn()).catch(() => { });
}