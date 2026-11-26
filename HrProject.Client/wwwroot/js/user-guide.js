const bindings = new WeakMap();
export function initialize(root) {
    dispose(root);
    const dialog = root.querySelector('.guide-lightbox');
    let returnFocus;
    const click = event => {
        const target = event.target instanceof Element ? event.target : null;
        const button = target?.closest('.zoom-image');
        if (button && root.contains(button)) {
            const image = button.querySelector('img');
            if (!image) return;
            returnFocus = button;
            const fullImage = dialog.querySelector('img');
            fullImage.src = image.currentSrc || image.src;
            fullImage.alt = image.alt;
            dialog.querySelector('p').textContent = button.closest('figure')?.querySelector('figcaption')?.textContent || image.alt;
            if (!dialog.open) dialog.showModal();
        } else if (target?.closest('[data-guide-close]') || target === dialog) dialog.close();
    };
    const close = () => { returnFocus?.focus({ preventScroll: true }); returnFocus = undefined; };
    root.addEventListener('click', click);
    dialog.addEventListener('close', close);
    bindings.set(root, () => {
        root.removeEventListener('click', click);
        dialog.removeEventListener('close', close);
        if (dialog.open) dialog.close();
    });
}
export function scrollToChapter(id) {
    const chapter = document.getElementById(id);
    if (!chapter) return;
    chapter.open = true;
    chapter.scrollIntoView({ behavior: matchMedia('(prefers-reduced-motion: reduce)').matches ? 'instant' : 'smooth', block: 'start' });
    chapter.querySelector('summary')?.focus({ preventScroll: true });
}
export function dispose(root) { bindings.get(root)?.(); bindings.delete(root); }
export function expandAll(root) { root.querySelectorAll('details').forEach(section => section.open = true); }
