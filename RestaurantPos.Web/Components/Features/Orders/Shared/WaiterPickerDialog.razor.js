// Puts the cursor in the waiter picker's search box every time it opens.
//
// AutoFocus, or FocusAsync from Blazor, loses a race here: the dialog's content renders through
// MudBlazor's dialog provider after this component has rendered, and the dialog then moves focus
// into itself. So this waits for the field to exist and focuses it, and does so again if the
// dialog takes focus back while it is opening.

// How long to keep checking. About a third of a second covers the open animation.
const maxFrames = 20;

// Focus has stayed put this many frames in a row, so the dialog has stopped moving it.
const settledFrames = 3;

export function focusSearch(hostId) {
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

// Keeps the highlighted row in view once the arrows have moved past the list's visible rows.
export function revealHighlighted() {
    document.querySelector('.wp-row.is-on')?.scrollIntoView({ block: 'nearest' });
}
