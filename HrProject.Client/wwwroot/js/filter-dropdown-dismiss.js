document.addEventListener("pointerdown", event => {
    for (const dropdown of document.querySelectorAll(
        ".criteria-multi-select details[open], details.status-multiselect[open]")) {
        if (!dropdown.contains(event.target)) dropdown.open = false;
    }
});
