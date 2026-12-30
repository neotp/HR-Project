(() => {
    const selector = "[data-floating-preview]";
    const padding = 8;
    const savedPositions = new WeakMap();
    const clamp = (value, minimum, maximum) => Math.min(Math.max(value, minimum), Math.max(minimum, maximum));
    let gesture;

    function bringToFront(panel) {
        if (panel.hasAttribute("data-window-front")) return;
        document.querySelector(`${selector}[data-window-front]`)?.removeAttribute("data-window-front");
        panel.setAttribute("data-window-front", "");
    }

    function position(panel, left, top) {
        panel.style.left = `${left}px`;
        panel.style.top = `${top}px`;
    }

    function size(panel, width, height) {
        panel.style.width = `${width}px`;
        panel.style.height = `${height}px`;
    }

    function fitToViewport(panel) {
        if (panel.hasAttribute("data-window-expanded")) {
            position(panel, padding, padding);
            size(panel, window.innerWidth - 2 * padding, window.innerHeight - 2 * padding);
            return;
        }
        const rect = panel.getBoundingClientRect();
        const width = Math.min(rect.width, window.innerWidth - 2 * padding);
        const height = Math.min(rect.height, window.innerHeight - 2 * padding);
        if (width !== rect.width || height !== rect.height) size(panel, width, height);
        const left = clamp(rect.left, padding, window.innerWidth - width - padding);
        const top = clamp(rect.top, padding, window.innerHeight - height - padding);
        if (left !== rect.left || top !== rect.top) position(panel, left, top);
    }

    document.addEventListener("focusin", event => {
        const panel = event.target.closest(selector);
        if (panel) bringToFront(panel);
    });

    document.addEventListener("pointerdown", event => {
        const panel = event.target.closest(selector);
        if (!panel || event.button !== 0) return;
        bringToFront(panel);
        if (gesture || panel.hasAttribute("data-window-expanded")) return;
        const resizeHandle = event.target.closest("[data-window-resize]");
        const dragHandle = event.target.closest("[data-window-drag]");
        if (!resizeHandle && (!dragHandle || event.target.closest("button, a, input"))) return;

        const handle = resizeHandle ?? dragHandle;
        gesture = {
            panel, handle, resize: Boolean(resizeHandle), pointerId: event.pointerId,
            x: event.clientX, y: event.clientY, rect: panel.getBoundingClientRect()
        };
        handle.setPointerCapture(event.pointerId);
        panel.setAttribute("data-window-moving", "");
        event.preventDefault();
    });

    document.addEventListener("pointermove", event => {
        if (!gesture || event.pointerId !== gesture.pointerId) return;
        const { panel, resize, rect, x, y } = gesture;
        const deltaX = event.clientX - x;
        const deltaY = event.clientY - y;
        if (resize) {
            const availableWidth = window.innerWidth - rect.left - padding;
            const availableHeight = window.innerHeight - rect.top - padding;
            size(panel, clamp(rect.width + deltaX, Math.min(320, availableWidth), availableWidth),
                clamp(rect.height + deltaY, Math.min(220, availableHeight), availableHeight));
        } else {
            position(panel, clamp(rect.left + deltaX, padding, window.innerWidth - rect.width - padding),
                clamp(rect.top + deltaY, padding, window.innerHeight - rect.height - padding));
        }
    });

    function finishGesture(event) {
        if (!gesture || event.pointerId !== gesture.pointerId) return;
        gesture.panel.removeAttribute("data-window-moving");
        gesture = null;
    }

    document.addEventListener("pointerup", finishGesture);
    document.addEventListener("pointercancel", finishGesture);
    document.addEventListener("lostpointercapture", finishGesture, true);

    document.addEventListener("click", event => {
        const button = event.target.closest("[data-window-expand]");
        const panel = button?.closest(selector);
        if (!panel) return;
        const expanded = panel.toggleAttribute("data-window-expanded");
        if (expanded) {
            savedPositions.set(panel, {
                left: panel.style.left, top: panel.style.top,
                width: panel.style.width, height: panel.style.height
            });
        } else {
            Object.assign(panel.style, savedPositions.get(panel));
            savedPositions.delete(panel);
        }
        button.setAttribute("aria-pressed", String(expanded));
        bringToFront(panel);
        fitToViewport(panel);
    });

    window.addEventListener("resize", () => {
        document.querySelectorAll(selector).forEach(fitToViewport);
    });
})();
