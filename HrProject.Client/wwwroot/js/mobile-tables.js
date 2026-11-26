(() => {
    let updateScheduled = false;

    function labelCells() {
        updateScheduled = false;

        for (const table of document.querySelectorAll("table.mobile-card-table, table.mobile-form-table")) {
            const headers = Array.from(table.tHead?.rows[0]?.cells ?? [], header =>
                header.textContent.trim().replace(/\s+/g, " "));

            for (const row of table.tBodies[0]?.rows ?? []) {
                for (const [index, cell] of Array.from(row.cells).entries()) {
                    if (cell.colSpan !== 1) continue;

                    const header = table.tHead?.rows[0]?.cells[index];
                    const label = (table.classList.contains("mobile-form-table") && headers[index] === "#"
                        ? "รายการที่" : headers[index])
                        || (header?.classList.contains("expand-column") ? "ความคิดเห็น" : null)
                        || (cell.querySelector('input[type="checkbox"]') ? "เลือก" : null)
                        || (table.classList.contains("mobile-form-table") ? "ลบรายการ" : "ดำเนินการ");

                    if (cell.dataset.mobileLabel !== label) cell.dataset.mobileLabel = label;
                    if (table.classList.contains("mobile-form-table")) {
                        const emptyAction = !headers[index] && !cell.textContent.trim() && cell.childElementCount === 0;
                        if (emptyAction) cell.dataset.mobileEmpty = "true";
                        else delete cell.dataset.mobileEmpty;

                        const control = cell.querySelector(":scope > input, :scope > select, :scope > textarea, .employee-combobox > input");
                        if (control && !control.hasAttribute("aria-label") && !control.hasAttribute("aria-labelledby")) {
                            control.setAttribute("aria-label", label);
                        }
                    }
                }
            }
        }
    }

    function scheduleUpdate() {
        if (updateScheduled) return;
        updateScheduled = true;
        requestAnimationFrame(labelCells);
    }

    const observer = new MutationObserver(scheduleUpdate);
    observer.observe(document.body, { childList: true, subtree: true, characterData: true });
    scheduleUpdate();
})();
