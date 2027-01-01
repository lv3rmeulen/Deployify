// Opens a <dialog> as a modal one: only script can, and it's what keeps the keyboard inside it.
window.deployifyOpenDialog = dialog => {
    if (!dialog.open) {
        dialog.showModal();
    }
};
