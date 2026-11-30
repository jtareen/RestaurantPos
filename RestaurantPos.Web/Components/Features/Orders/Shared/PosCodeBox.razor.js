// Focus and selection for the POS code box.
//
// Focus is retried over a few frames for the same reason as the waiter picker's search: when a
// dialog closes, MudBlazor hands focus back to whatever opened it, after Blazor has already
// rendered. A single focus() call loses that race.

// About half a second, which also covers a dialog's close animation.
const maxFrames = 30;
const settledFrames = 3;

// A touch screen has no keyboard to type a code with, and focusing a field there pops the
// on-screen one over the menu.
const keyboardDevice = () => window.matchMedia('(pointer: fine)').matches;

const inputOf = hostId => document.getElementById(hostId)?.querySelector('input');

export function focusCode(hostId) {
    if (!keyboardDevice()) return;

    let frame = 0;
    let held = 0;

    const tick = () => {
        const input = inputOf(hostId);

        // An open dialog owns the keyboard; pulling focus out of it would break it. One that is
        // still closing is waited out rather than given up on.
        if (document.querySelector('.mud-dialog')) {
            held = 0;
        } else if (input && document.activeElement === input) {
            held++;
        } else {
            held = 0;
            input?.focus();
        }

        if (held < settledFrames && ++frame < maxFrames) {
            requestAnimationFrame(tick);
        }
    };

    requestAnimationFrame(tick);
}

// After a miss: the whole text selected, so typing the right code replaces the wrong one.
export function selectCode(hostId) {
    const input = inputOf(hostId);
    if (!input) return;

    if (document.activeElement !== input && keyboardDevice()) input.focus();

    input.select();
}
