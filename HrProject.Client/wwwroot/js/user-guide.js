const bindings = new WeakMap();
export function initialize(root) {
    dispose(root);
    const dialog = root.querySelector('.guide-lightbox');
    const fullImage = dialog.querySelector('img');
    const viewportId = 'guide-image-viewport';
    const viewer = window.hrImageViewer;
    const load = () => {
        if (dialog.open) viewer.initialize(viewportId, fullImage.id, 'guide-image-scale');
    };
    let returnFocus;
    const click = event => {
        const target = event.target instanceof Element ? event.target : null;
        const button = target?.closest('.zoom-image');
        if (button && root.contains(button)) {
            const image = button.querySelector('img');
            if (!image) return;
            returnFocus = button;
            fullImage.src = image.currentSrc || image.src;
            fullImage.alt = image.alt;
            dialog.querySelector('p').textContent = image.alt;
            if (!dialog.open) dialog.showModal();
            if (fullImage.complete && fullImage.naturalWidth) load();
        } else if (target?.closest('[data-guide-close]') || target === dialog) dialog.close();
        else if (target?.closest('[data-guide-zoom]')) viewer.zoom(viewportId, Number(target.closest('[data-guide-zoom]').dataset.guideZoom));
        else if (target?.closest('[data-guide-fit]')) viewer.fit(viewportId);
        else if (target?.closest('[data-guide-actual]')) viewer.actualSize(viewportId);
    };
    const close = () => {
        viewer.destroy(viewportId);
        returnFocus?.focus({ preventScroll: true });
        returnFocus = undefined;
    };
    root.addEventListener('click', click);
    fullImage.addEventListener('load', load);
    dialog.addEventListener('close', close);
    bindings.set(root, () => {
        root.removeEventListener('click', click);
        fullImage.removeEventListener('load', load);
        dialog.removeEventListener('close', close);
        viewer.destroy(viewportId);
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
