// The sizer between the menu and the page. Drag it, or focus it and use the arrow keys
// (Shift for bigger steps, Home and End for the limits); double-click resets it. The width is
// remembered in this browser. Loaded in <head> so a saved width applies before the first paint,
// and the listeners are on the document so they survive Blazor re-rendering the layout.
(() => {
    const key = 'deployify.sideWidth';
    const min = 140;
    const max = 360;
    const initial = 180;
    const root = document.documentElement;

    const clamp = width => Math.min(max, Math.max(min, Math.round(width)));
    const current = () => parseInt(getComputedStyle(root).getPropertyValue('--side-width'), 10) || initial;

    function describe(handle) {
        handle.setAttribute('aria-valuemin', String(min));
        handle.setAttribute('aria-valuemax', String(max));
        handle.setAttribute('aria-valuenow', String(current()));
    }

    function apply(width, remember) {
        root.style.setProperty('--side-width', clamp(width) + 'px');
        document.querySelectorAll('.resizer').forEach(describe);
        if (remember) {
            try { localStorage.setItem(key, String(clamp(width))); } catch { /* storage can be off */ }
        }
    }

    try {
        const saved = parseInt(localStorage.getItem(key) ?? '', 10);
        if (saved) {
            apply(saved, false);
        }
    } catch { /* storage can be off */ }

    document.addEventListener('pointerdown', e => {
        const handle = e.target instanceof Element ? e.target.closest('.resizer') : null;
        if (!handle || e.button !== 0) {
            return;
        }

        e.preventDefault();
        handle.focus();
        const left = handle.previousElementSibling?.getBoundingClientRect().left ?? 0;
        handle.setPointerCapture(e.pointerId);
        document.body.classList.add('resizing');

        const move = ev => apply(ev.clientX - left, false);
        const end = ev => {
            if (handle.hasPointerCapture(ev.pointerId)) {
                handle.releasePointerCapture(ev.pointerId);
            }

            handle.removeEventListener('pointermove', move);
            handle.removeEventListener('pointerup', end);
            handle.removeEventListener('pointercancel', end);
            document.body.classList.remove('resizing');
            apply(current(), true);
        };
        handle.addEventListener('pointermove', move);
        handle.addEventListener('pointerup', end);
        handle.addEventListener('pointercancel', end);
    });

    document.addEventListener('keydown', e => {
        if (!(e.target instanceof Element) || !e.target.classList.contains('resizer')) {
            return;
        }

        const step = e.shiftKey ? 40 : 10;
        const next = { ArrowLeft: current() - step, ArrowRight: current() + step, Home: min, End: max }[e.key];
        if (next !== undefined) {
            e.preventDefault();
            apply(next, true);
        }
    });

    document.addEventListener('dblclick', e => {
        if (e.target instanceof Element && e.target.closest('.resizer')) {
            apply(initial, true);
        }
    });

    document.addEventListener('focusin', e => {
        if (e.target instanceof Element && e.target.classList.contains('resizer')) {
            describe(e.target);
        }
    });
})();
