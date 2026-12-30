export async function fit(sheet, print = false) {
    if (!sheet)
        return;

    await document.fonts.ready;
    delete sheet.dataset.density;

    const pageHeight = sheet.getBoundingClientRect().width * 297 / 210;
    for (const density of ["compact", "small", "dense"]) {
        if (sheet.getBoundingClientRect().height <= pageHeight + 0.1)
            break;
        sheet.dataset.density = density;
    }

    if (print)
        window.print();
}
