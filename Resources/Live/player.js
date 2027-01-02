// Fit the complete CCTV player, including the site's controls and availability notices.
// Keep the site's own playback, ads and access decisions intact.
(() => {
    const box = document.getElementById('player');
    if (!box || location.origin !== 'https://tv.cctv.com' || window !== window.top) return;
    const style = document.createElement('style');
    style.textContent = 'html,body{background:black!important;overflow:hidden!important;margin:0!important}' +
        'body{visibility:hidden!important}' +
        '#player{visibility:visible!important;position:fixed!important;top:0!important;left:0!important;' +
        'margin:0!important;z-index:2147483647!important;transform-origin:top left!important;}';
    document.head.appendChild(style);
    function fit() {
        if (!box.offsetWidth || !box.offsetHeight) return;
        // Android WebView can include the desktop page's overflow in innerWidth.
        const viewport = document.documentElement;
        const scale = Math.min(viewport.clientWidth / box.offsetWidth, viewport.clientHeight / box.offsetHeight);
        const x = (viewport.clientWidth - box.offsetWidth * scale) / 2;
        const y = (viewport.clientHeight - box.offsetHeight * scale) / 2;
        box.style.transform = 'translate(' + x + 'px,' + y + 'px) scale(' + scale + ')';
    }
    addEventListener('resize', fit);
    if (window.ResizeObserver) new ResizeObserver(fit).observe(box);
    fit();
})();
