(() => {
    const mobile = window.matchMedia('(max-width: 767px)');
    let updateScheduled = false;
    let nextId = 0;

    function sync() {
        updateScheduled = false;
        for (const root of document.querySelectorAll('.mobile-search-collapse')) {
            const toggle = root.querySelector(':scope > .content-card-header');
            const content = root.querySelector(':scope > .content-card-body, :scope > .mobile-search-filter-body');
            if (!toggle || !content) continue;

            if (!content.id) content.id = `mobile-search-content-${++nextId}`;
            if (mobile.matches) {
                toggle.setAttribute('role', 'button');
                toggle.tabIndex = 0;
                toggle.setAttribute('aria-controls', content.id);
                toggle.setAttribute('aria-expanded', root.dataset.mobileSearchOpen === 'true' ? 'true' : 'false');
            } else {
                toggle.removeAttribute('role');
                toggle.removeAttribute('tabindex');
                toggle.removeAttribute('aria-controls');
                toggle.removeAttribute('aria-expanded');
            }
        }
    }

    function scheduleSync() {
        if (updateScheduled) return;
        updateScheduled = true;
        requestAnimationFrame(sync);
    }

    function toggleSearch(target) {
        if (!mobile.matches || !(target instanceof Element)) return false;
        const header = target.closest('.mobile-search-collapse > .content-card-header');
        if (!header) return false;
        const root = header.parentElement;
        root.dataset.mobileSearchOpen = root.dataset.mobileSearchOpen === 'true' ? 'false' : 'true';
        header.setAttribute('aria-expanded', root.dataset.mobileSearchOpen);
        return true;
    }

    document.addEventListener('click', event => {
        if (!(event.target instanceof Element)) return;
        if (event.target.closest('button, a, input, select, textarea, summary')) return;
        toggleSearch(event.target);
    });

    document.addEventListener('keydown', event => {
        if (event.key !== 'Enter' && event.key !== ' ') return;
        if (event.target instanceof Element && event.target.matches('.mobile-search-collapse > .content-card-header')) {
            if (toggleSearch(event.target)) event.preventDefault();
        }
    });

    new MutationObserver(scheduleSync).observe(document.body, { childList: true, subtree: true, characterData: true });
    mobile.addEventListener('change', scheduleSync);
    scheduleSync();
})();
