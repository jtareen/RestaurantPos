// Puts the cursor in the hold note each time the dialog opens, on a keyboard device, so the note
// can be typed and Enter holds without touching the mouse.
//
// The same race as the kitchen list's search, and the same answer: the dialog renders through
// MudBlazor's provider after this component, then moves focus into itself. So this waits for the
// field and focuses it, and again if the dialog takes focus back while it is opening.

// About a third of a second covers the open animation.
const maxFrames = 20;

// Focus has stayed put this many frames in a row, so the dialog has stopped moving it.
const settledFrames = 3;

export function focusNote(hostId) {
    // A touch screen would pop its on-screen keyboard for a note that is optional.
    if (!window.matchMedia('(pointer: fine)').matches) return;

    let frame = 0;
    let held = 0;

    const tick = () => {
        const input = document.getElementById(hostId)?.querySelector('input');

        if (input && document.activeElement === input) {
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
