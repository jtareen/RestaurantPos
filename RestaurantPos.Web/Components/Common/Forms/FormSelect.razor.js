// Replaces a native <select>'s popup with a panel we can style.
//
// The <select> itself is untouched — it keeps the value, the EditContext binding, the
// validation classes and its own closed-field styling. Only the popup is ours, because a
// native option list is drawn by the operating system outside the page and no stylesheet
// can reach it.
//
// Options are read off the live <select> every time the panel opens, so anything Blazor
// re-renders into it is picked up without this script knowing the component exists.

const attached = new WeakMap();

let open = null;

export function attach(host) {
    const select = host?.querySelector('select');
    if (!select || attached.has(host)) return;

    const onPointerDown = event => {
        if (select.disabled) return;

        // Stops the OS popup. Focus still has to be moved by hand because the default
        // action that would have done it has been cancelled.
        event.preventDefault();
        select.focus();

        openPanel(select);
    };

    const onKeyDown = event => {
        if (select.disabled) return;

        if (['Enter', ' ', 'ArrowDown', 'ArrowUp'].includes(event.key)) {
            event.preventDefault();
            openPanel(select);
        }
    };

    select.addEventListener('pointerdown', onPointerDown);
    select.addEventListener('keydown', onKeyDown);

    attached.set(host, { select, onPointerDown, onKeyDown });
}

export function detach(host) {
    const entry = attached.get(host);
    if (!entry) return;

    if (open && open.select === entry.select) closePanel();

    entry.select.removeEventListener('pointerdown', entry.onPointerDown);
    entry.select.removeEventListener('keydown', entry.onKeyDown);

    attached.delete(host);
}

// ---- panel ----

function openPanel(select) {
    if (open && open.select === select) {
        closePanel();
        return;
    }

    closePanel();

    const panel = document.createElement('div');
    panel.className = 'fs-popover';
    panel.setAttribute('role', 'listbox');

    const options = Array.from(select.options);
    const rows = [];

    options.forEach((option, index) => {
        // The placeholder is shown so the panel matches the closed field, but it is not a
        // value anyone should be able to pick.
        const row = document.createElement('div');
        row.className = 'fs-option';
        row.textContent = option.textContent;
        row.setAttribute('role', 'option');

        if (option.disabled) row.classList.add('is-disabled');
        if (index === select.selectedIndex && !option.disabled) {
            row.classList.add('is-selected');
            row.setAttribute('aria-selected', 'true');
        }

        if (!option.disabled) {
            row.addEventListener('pointerdown', event => {
                event.preventDefault();
                choose(select, index);
            });

            row.addEventListener('pointerenter', () => highlight(rows.indexOf(row)));
        }

        rows.push(row);
        panel.appendChild(row);
    });

    document.body.appendChild(panel);

    open = {
        select,
        panel,
        rows,
        index: rows.findIndex(r => r.classList.contains('is-selected'))
    };

    position();

    // Scroll a long list to whatever is already chosen, rather than making someone hunt
    // for it from the top.
    if (open.index >= 0) rows[open.index].scrollIntoView({ block: 'nearest' });

    window.addEventListener('pointerdown', onOutside, true);
    window.addEventListener('keydown', onPanelKey, true);
    window.addEventListener('resize', position);
    // Capture, because the scroll that matters is usually an inner container's, not the
    // window's, and those do not bubble.
    window.addEventListener('scroll', position, true);
}

function closePanel() {
    if (!open) return;

    open.panel.remove();
    open = null;

    window.removeEventListener('pointerdown', onOutside, true);
    window.removeEventListener('keydown', onPanelKey, true);
    window.removeEventListener('resize', position);
    window.removeEventListener('scroll', position, true);
}

function choose(select, index) {
    select.selectedIndex = index;

    // What actually tells Blazor. InputSelect binds to onchange, and setting the property
    // in script fires nothing on its own.
    select.dispatchEvent(new Event('change', { bubbles: true }));

    closePanel();
    select.focus();
}

function highlight(index) {
    if (!open || index < 0) return;

    open.rows.forEach(row => row.classList.remove('is-active'));
    open.rows[index].classList.add('is-active');
    open.index = index;
}

function step(direction) {
    if (!open) return;

    const { rows } = open;
    let next = open.index;

    do {
        next += direction;
    } while (rows[next] && rows[next].classList.contains('is-disabled'));

    if (rows[next]) {
        highlight(next);
        rows[next].scrollIntoView({ block: 'nearest' });
    }
}

function onPanelKey(event) {
    if (!open) return;

    switch (event.key) {
        case 'Escape':
            event.preventDefault();
            closePanel();
            open?.select?.focus();
            break;

        case 'ArrowDown':
            event.preventDefault();
            step(1);
            break;

        case 'ArrowUp':
            event.preventDefault();
            step(-1);
            break;

        case 'Enter':
        case ' ':
            event.preventDefault();
            if (open.index >= 0) choose(open.select, open.index);
            break;

        case 'Tab':
            closePanel();
            break;
    }
}

function onOutside(event) {
    if (!open) return;
    if (open.panel.contains(event.target) || event.target === open.select) return;

    closePanel();
}

function position() {
    if (!open) return;

    const box = open.select.getBoundingClientRect();
    const panel = open.panel;

    panel.style.minWidth = `${box.width}px`;
    panel.style.left = `${box.left}px`;

    // Flip above when there is not room below — near the bottom of a page the panel would
    // otherwise open off-screen and look like nothing happened.
    const below = window.innerHeight - box.bottom;
    const height = panel.offsetHeight;

    if (below < height + 8 && box.top > below) {
        panel.style.top = `${box.top - height - 4}px`;
    } else {
        panel.style.top = `${box.bottom + 4}px`;
    }
}