window.downloadFile = (name, mime, base64) => {
    const link = document.createElement('a');
    link.download = name;
    link.href = `data:${mime};base64,${base64}`;
    link.click();
};