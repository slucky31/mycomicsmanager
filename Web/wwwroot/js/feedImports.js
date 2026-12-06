// Back on the feeds (#1386): the card left is brought back on screen.
export function scrollToCard(id) {
    document.getElementById(id)?.scrollIntoView({ block: 'center' });
}

// Copy a link: Safari allows a copy only during the click itself, so the copy is made here, in the
// browser, and .NET is told afterwards to show the toast; a round trip through the server first would be refused.
let copyLinkHandler = null;

export function watchCopyLinks(dotNet) {
    unwatchCopyLinks();
    copyLinkHandler = event => {
        const button = event.target.closest?.('[data-copy-link]');
        if (!button) {
            return;
        }

        const copy = navigator.clipboard?.writeText(button.dataset.copyLink)
            ?? Promise.reject(new Error('Clipboard unavailable'));
        copy.then(() => true, () => false)
            .then(copied => dotNet.invokeMethodAsync('OnLinkCopied', copied))
            .catch(() => { /* Page left: nothing to tell. */ });
    };
    document.addEventListener('click', copyLinkHandler);
}

export function unwatchCopyLinks() {
    if (copyLinkHandler) {
        document.removeEventListener('click', copyLinkHandler);
        copyLinkHandler = null;
    }
}
