use std::{sync::Mutex, time::{Duration, Instant}};
use tauri::{AppHandle, Url};

pub fn local(url: &Url, port: Option<u16>) -> bool {
    port.is_some() && url.scheme() == "http" && url.host_str() == Some("127.0.0.1")
        && url.port_or_known_default() == port && url.username().is_empty() && url.password().is_none()
}

pub fn internal(url: &Url, port: Option<u16>) -> bool {
    if port.is_some() { return local(url, port); }
    url.username().is_empty() && url.password().is_none() &&
        ((url.scheme() == "tauri" && url.host_str() == Some("localhost")) ||
         (matches!(url.scheme(), "http" | "https") && url.host_str() == Some("tauri.localhost")))
}

#[derive(Default)]
pub struct Forwarder(Mutex<Option<(Url, Instant)>>);

impl Forwarder {
    pub fn accept(&self, url: &Url, port: Option<u16>) -> bool {
        if !external(url, port) { return false; }
        let mut last = self.0.lock().unwrap();
        if last.as_ref().is_some_and(|(old, at)| old == url && at.elapsed() < Duration::from_millis(600)) {
            return false;
        }
        *last = Some((url.clone(), Instant::now()));
        true
    }
}
use tauri_plugin_dialog::DialogExt;

// Never hand the bootstrap page or the managed host's private URLs to another browser.
pub fn external(url: &Url, port: Option<u16>) -> bool {
    let Some(port) = port else { return false };
    let Some(host) = url.host_str() else { return false };
    matches!(url.scheme(), "http" | "https")
        && url.username().is_empty()
        && url.password().is_none()
        && host.trim_end_matches('.') != "tauri.localhost"
        && !(matches!(host.trim_end_matches('.'), "127.0.0.1" | "localhost" | "[::1]")
            && url.port_or_known_default() == Some(port))
}

pub fn open(app: AppHandle, url: Url) {
    // Use the native API only. Do not expose an opener command to the webview.
    std::thread::spawn(move || {
        if tauri_plugin_opener::open_url(url.as_str(), None::<&str>).is_err() {
            app.dialog()
                .message("无法打开网页，请检查系统默认浏览器设置。")
                .title("FF 工作台")
                .show(|_| {});
        }
    });
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn navigation_and_popup_share_one_forwarder() {
        let forward = Forwarder::default();
        let port = Some(15186);
        let boot = Url::parse("http://tauri.localhost/index.html").unwrap();
        assert!(internal(&boot, None));
        assert!(!internal(&boot, port));
        let home = Url::parse("http://127.0.0.1:15186/").unwrap();
        assert!(internal(&home, port));
        assert!(!forward.accept(&home, port));
        let web = Url::parse("https://example.org/path").unwrap();
        assert!(!internal(&web, port));
        assert!(forward.accept(&web, port));
        assert!(!forward.accept(&web, port));
        assert!(!internal(&Url::parse("file://tauri.localhost/test").unwrap(), None));
    }

    #[test]
    fn only_forward_external_web_pages_after_startup() {
        let port = Some(15186);
        let url = Url::parse("https://developer-cn.picoxr.com/document/unreal-openxr/seethrough/").unwrap();
        assert!(!external(&url, None));
        assert!(external(&url, port));
        assert!(external(&Url::parse("http://192.168.1.5:8080/guide?a=1#install").unwrap(), port));
        for value in [
            "http://127.0.0.1:15186/api/state", "http://localhost:15186/",
            "http://[::1]:15186/", "http://tauri.localhost/", "tauri://localhost/",
            "https://name:password@host.test/", "https://name@host.test/",
            "file:///C:/app.exe", "javascript:alert(1)", "data:text/plain,hi",
            "mailto:user@example.org", "ffcp://join", "about:blank",
        ] {
            assert!(!external(&Url::parse(value).unwrap(), port), "{value}");
        }
    }
}
