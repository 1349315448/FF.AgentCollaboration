// Ask the native picker before the first request. WebView2 can block a second
// automatic download after a cancelled DownloadStarting event.
if (window === window.top && location.hostname === "127.0.0.1") {
  document.addEventListener("click", event => {
    const link = event.target.closest?.("a[download]");
    if (!link || event.defaultPrevented || link.dataset.ffPicked) return;
    event.preventDefault();
    const target = new URL("http://tauri.localhost/choose-download");
    target.hash = new URLSearchParams({href:link.href, name:link.download}).toString();
    location.assign(target.href);
  }, true);
}
