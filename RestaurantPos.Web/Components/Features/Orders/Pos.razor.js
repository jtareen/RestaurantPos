// Keyboard shortcuts for the counter POS. Attached while the POS page is on screen, and nowhere
// else.
//
// The decision to swallow a key has to be made here, synchronously: by the time .NET hears about
// it, the browser has already acted on F3 or typed the + into the code box. So this script picks
// the keys and the page decides what they do.
//
// Capture phase on window, so this runs before Blazor's own handlers and can keep Enter in the
// clear confirmation from also reaching whichever button has focus.

let dotnet = null;

// Always kept from the browser on this page, even when the page has nothing for them to do, so
// a press at the wrong moment never opens find, help or the address bar instead.
const functionKeys = ['F2', 'F3', 'F4', 'F7', 'F8', 'F9'];

export function attach(reference) {
    dotnet = reference;
    window.addEventListener('keydown', onKeyDown, true);
}

export function detach() {
    window.removeEventListener('keydown', onKeyDown, true);
    dotnet = null;
}

// Keeps the line the keyboard is acting on in view when the cart is longer than its panel.
export function revealSelected() {
    document.querySelector('.cart-row.is-selected')?.scrollIntoView({ block: 'nearest' });
}

function send(key) {
    dotnet?.invokeMethodAsync('OnShortcutAsync', key).catch(() => { });
}

function onKeyDown(event) {
    // Ctrl and Alt combinations belong to the browser and the operating system: Ctrl+- zooms,
    // Alt+F4 closes the window.
    if (event.ctrlKey || event.altKey || event.metaKey) return;

    // Shift+Insert pastes on Windows. Any other Shift combination is still a key of its own here:
    // Shift+= is how a main-row + is typed.
    if (event.shiftKey && event.key === 'Insert') return;

    // Insert flips dine-in and take-away in counter mode. Browsers give it no job of their own,
    // but it is kept from them anyway, like the function keys, whatever the page does with it.
    const isFunctionKey = functionKeys.includes(event.key) || event.key === 'Insert';

    if (isFunctionKey) event.preventDefault();

    // A dialog owns the keyboard while it is open. The exception is a confirmation carrying the
    // marker, where Enter accepts; Esc already cancels every dialog. A confirmation inside a
    // dialog that must stay open (a remove armed in the Held list) says so with data-esc-cancels,
    // and then Esc backs out of it instead of closing the whole dialog.
    if (document.querySelector('.mud-dialog')) {
        const marker = document.querySelector('.pos-enter-confirms');

        if (marker && !event.repeat) {
            // A confirmation can ask for Enter in its boxes to be left alone: in the payment,
            // Enter after typing a discount must not take the money without it. A ticked checkbox
            // is not typing, so Enter still confirms after "Print receipt" is clicked.
            const inField = document.activeElement?.matches(
                'input:not([type="checkbox"]):not([type="radio"]), textarea, select');

            if (event.key === 'Enter' && inField && marker.dataset.enterSkipsFields === 'true') return;

            if (event.key === 'Enter') {
                event.preventDefault();
                event.stopPropagation();
                dotnet?.invokeMethodAsync('OnConfirmKeyAsync').catch(() => { });
            } else if (event.key === 'Escape' && marker.dataset.escCancels === 'true') {
                event.preventDefault();
                event.stopPropagation();
                dotnet?.invokeMethodAsync('OnCancelKeyAsync').catch(() => { });
            }
        }

        return;
    }

    const active = document.activeElement;
    const codeBox = document.querySelector('.pos-code input');
    const inCodeBox = codeBox !== null && active === codeBox;

    // Typing in the menu search, a note or any other field is never a shortcut.
    if (!inCodeBox && active?.matches('input, textarea, select, [contenteditable="true"]')) return;

    if (isFunctionKey) {
        // A held key repeats. One press is one action, so a held F9 cannot send an order and
        // then move it on a stage.
        if (!event.repeat) send(event.key);
        return;
    }

    let key = null;

    switch (event.key) {
        case 'ArrowUp':
        case 'ArrowDown':
            key = event.key;
            break;

        // The main-row and numpad keys both arrive as these. = is the unshifted key under the
        // main-row +, so the counter can add one without reaching for Shift.
        case '+':
        case '=':
            key = 'Plus';
            break;

        case '-':
            key = 'Minus';
            break;

        // Brackets hold the cart and open the Held list. Never part of a code, which is letters,
        // digits and *, so in the code box they are always a shortcut; in any other field they
        // were already left alone above, so a note can still contain one.
        case '[':
            if (event.repeat) return;
            key = 'Hold';
            break;

        case ']':
            if (event.repeat) return;
            key = 'HeldList';
            break;

        case 'Delete':
            // With text in the box, Delete is editing that text.
            if (inCodeBox && codeBox.value.length > 0) return;
            if (event.repeat) return;
            key = 'Delete';
            break;
    }

    if (key === null) return;

    event.preventDefault();
    send(key);
}
