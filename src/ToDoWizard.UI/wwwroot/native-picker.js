export function register(board) {
    const onClick = event => {
        const input = event.target;
        if (!(input instanceof HTMLInputElement) || !input.matches('input[data-native-picker]') ||
            input.disabled || input.readOnly || typeof input.showPicker !== 'function') return;

        try {
            input.focus({ preventScroll: true });
            input.showPicker();
            event.preventDefault();
        } catch {
            // Browsers without a permitted picker retain their native input behavior.
        }
    };
    const sidebar = board.querySelector('.board-sidebar');
    const main = board.querySelector('.board-main');
    const breakpoint = window.matchMedia('(max-width: 720px)');
    let trapped = false;
    let returnFocus = null;

    const updateNavigation = () => {
        const shouldTrap = breakpoint.matches && sidebar.classList.contains('mobile-open');
        if (shouldTrap === trapped) return;
        trapped = shouldTrap;
        if (trapped) {
            returnFocus = document.activeElement;
            main.inert = true;
            sidebar.querySelector('.mobile-nav-close')?.focus();
        } else {
            const wasInside = sidebar.contains(document.activeElement) || document.activeElement === document.body;
            main.inert = false;
            if (wasInside && returnFocus?.isConnected && returnFocus.getClientRects().length) returnFocus.focus();
            returnFocus = null;
        }
    };
    const onKeyDown = event => {
        if (!trapped) return;
        if (event.key === 'Escape') {
            event.preventDefault();
            sidebar.querySelector('.mobile-nav-close')?.click();
        } else if (event.key === 'Tab') {
            const controls = [...sidebar.querySelectorAll('button:not(:disabled), input:not(:disabled), select:not(:disabled), a[href], [tabindex]:not([tabindex="-1"])')]
                .filter(element => element.getClientRects().length);
            if (!controls.length) return;
            const first = controls[0], last = controls[controls.length - 1];
            if (event.shiftKey && document.activeElement === first) { event.preventDefault(); last.focus(); }
            else if (!event.shiftKey && document.activeElement === last) { event.preventDefault(); first.focus(); }
        }
    };
    const observer = new MutationObserver(updateNavigation);
    observer.observe(sidebar, { attributes: true, attributeFilter: ['class'] });
    breakpoint.addEventListener('change', updateNavigation);
    board.addEventListener('keydown', onKeyDown, true);
    board.addEventListener('click', onClick);
    updateNavigation();
    return { syncNavigation: updateNavigation, dispose() {
        observer.disconnect();
        breakpoint.removeEventListener('change', updateNavigation);
        board.removeEventListener('keydown', onKeyDown, true);
        board.removeEventListener('click', onClick);
        main.inert = false;
    } };
}
