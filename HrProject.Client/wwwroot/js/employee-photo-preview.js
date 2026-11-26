export function showPhotoPreview(dialog) {
    if (dialog?.isConnected && !dialog.open) {
        dialog.showModal();
    }
}
