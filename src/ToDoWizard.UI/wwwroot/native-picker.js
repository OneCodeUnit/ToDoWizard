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
    board.addEventListener('click', onClick);
    return { dispose() { board.removeEventListener('click', onClick); } };
}
