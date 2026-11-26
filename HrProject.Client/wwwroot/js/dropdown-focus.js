(() => {
    const bindings = new WeakMap();
    window.hrDropdownFocus = {
        attach(root, receiver) {
            this.detach(root);
            let popup = null;
            let pointerStartedInside = false;
            let pendingDismissal = null;
            const position = () => {
                if (!popup?.isConnected) return;
                const control = root.querySelector('[role="combobox"]');
                if (!control) return;
                const rect = control.getBoundingClientRect();
                const viewport = window.visualViewport;
                const left = viewport?.offsetLeft ?? 0;
                const top = viewport?.offsetTop ?? 0;
                const width = viewport?.width ?? window.innerWidth;
                const height = viewport?.height ?? window.innerHeight;
                const below = Math.max(0, top + height - rect.bottom - 12);
                const above = Math.max(0, rect.top - top - 12);
                const upward = below < Math.min(272, popup.scrollHeight) && above > below;
                const available = upward ? above : below;
                const popupWidth = Math.min(rect.width, Math.max(0, width - 16));
                Object.assign(popup.style, {
                    position: "fixed", margin: "0", right: "auto", bottom: "auto",
                    width: popupWidth + "px", boxSizing: "border-box",
                    maxHeight: Math.min(272, available) + "px",
                    left: Math.max(left + 8, Math.min(rect.left, left + width - popupWidth - 8)) + "px",
                    zIndex: "2300"
                });
                const popupHeight = popup.getBoundingClientRect().height;
                popup.style.top = (upward ? rect.top - popupHeight - 5 : rect.bottom + 5) + "px";
            };
            const refresh = () => {
                const next = root.querySelector('[role="listbox"]');
                if (next !== popup) {
                    popup = next;
                    if (popup && typeof popup.showPopover === "function") {
                        // The top layer escapes clipping and stacking contexts while
                        // keeping the element inside the Blazor component's DOM.
                        popup.setAttribute("popover", "manual");
                        popup.showPopover();
                    }
                }
                position();
            };
            const leave = () => {
                const openPopup = root.querySelector('[role="listbox"]');
                if (!openPopup || pendingDismissal === openPopup) return;
                pendingDismissal = openPopup;
                // Removing an option can emit focusout during a Blazor render.
                queueMicrotask(() => {
                    if (pendingDismissal === openPopup) pendingDismissal = null;
                    if (!root.isConnected || root.querySelector('[role="listbox"]') !== openPopup) return;
                    receiver.invokeMethodAsync("Leave").catch(error => console.error(error));
                });
            };
            const focusout = event => {
                if (event.relatedTarget === null && pointerStartedInside) return;
                if (!root.contains(event.relatedTarget)) leave();
            };
            const pointerdown = event => {
                pointerStartedInside = event.composedPath().includes(root);
                if (!pointerStartedInside) leave();
            };
            const resetPointer = () => { pointerStartedInside = false; };
            const focusin = event => {
                if (!event.composedPath().includes(root)) leave();
            };
            root.addEventListener("focusout", focusout);
            document.addEventListener("pointerdown", pointerdown, true);
            document.addEventListener("pointerup", resetPointer, true);
            document.addEventListener("pointercancel", resetPointer, true);
            document.addEventListener("focusin", focusin, true);
            const observer = new MutationObserver(records => {
                refresh();
                if (!popup || !records.some(record => record.attributeName === "aria-activedescendant")) return;
                const activeId = root.querySelector('[role="combobox"]')?.getAttribute("aria-activedescendant");
                const active = activeId ? document.getElementById(activeId) : null;
                if (!active || !popup.contains(active)) return;
                const optionRect = active.getBoundingClientRect();
                const popupRect = popup.getBoundingClientRect();
                if (optionRect.top < popupRect.top) popup.scrollTop += optionRect.top - popupRect.top;
                if (optionRect.bottom > popupRect.bottom) popup.scrollTop += optionRect.bottom - popupRect.bottom;
            });
            observer.observe(root, { childList: true, subtree: true, attributes: true,
                attributeFilter: ["aria-expanded", "aria-activedescendant"] });
            const resize = new ResizeObserver(position);
            const control = root.querySelector('[role="combobox"]');
            if (control) resize.observe(control);
            document.addEventListener("scroll", position, true);
            window.addEventListener("resize", position);
            window.visualViewport?.addEventListener("resize", position);
            window.visualViewport?.addEventListener("scroll", position);
            bindings.set(root, { focusout, focusin, pointerdown, resetPointer, observer, resize, position, popup: () => popup });
            refresh();
        },
        detach(root) {
            const binding = bindings.get(root);
            if (!binding) return;
            root.removeEventListener("focusout", binding.focusout);
            document.removeEventListener("pointerdown", binding.pointerdown, true);
            document.removeEventListener("pointerup", binding.resetPointer, true);
            document.removeEventListener("pointercancel", binding.resetPointer, true);
            document.removeEventListener("focusin", binding.focusin, true);
            binding.observer.disconnect();
            binding.resize.disconnect();
            document.removeEventListener("scroll", binding.position, true);
            window.removeEventListener("resize", binding.position);
            window.visualViewport?.removeEventListener("resize", binding.position);
            window.visualViewport?.removeEventListener("scroll", binding.position);
            const popup = binding.popup();
            if (popup?.matches(":popover-open")) popup.hidePopover();
            bindings.delete(root);
        }
    };
})();
