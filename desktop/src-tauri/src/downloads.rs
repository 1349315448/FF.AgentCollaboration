use crate::links;
use std::{path::{Component, Path, PathBuf}, sync::{Arc, Mutex}, time::Instant};
use tauri::{webview::DownloadEvent, Url, Webview};
use tauri_plugin_dialog::DialogExt;

fn trusted(url: &Url, port: Option<u16>) -> bool {
    links::local(url, port) || (url.scheme() == "blob" &&
        Url::parse(url.path()).is_ok_and(|inner| links::local(&inner, port)))
}

fn safe_name(name: &str) -> bool {
    if name.is_empty() || name.starts_with('.') || name.ends_with([' ', '.']) ||
        name.contains(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) ||
        name.chars().any(|c| c.is_control() || matches!(c, '\u{202a}'..='\u{202e}' | '\u{2066}'..='\u{2069}')) {
        return false;
    }
    let lower = name.to_ascii_lowercase();
    let stem = lower.split('.').next().unwrap().trim_end();
    !matches!(stem, "con"|"aux"|"prn"|"nul"|"conin$"|"conout$") &&
    !(stem.len()==4 && (stem.starts_with("com") || stem.starts_with("lpt")) && stem.as_bytes()[3].is_ascii_digit()) &&
    !matches!(lower.rsplit('.').next().unwrap(),
        "exe"|"msi"|"msp"|"msix"|"appx"|"bat"|"cmd"|"com"|"scr"|"dll"|"cpl"|"hta"|"hlp"|"chm"|
        "ps1"|"psm1"|"vbs"|"vbe"|"js"|"jse"|"wsf"|"wsh"|"reg"|"lnk"|"url"|"scf"|"pif"|"inf"|
        "application"|"gadget"|"jar"|"sh"|"command"|"desktop"|"app"|"pkg"|"dmg"|"appimage")
}

fn safe_path(path: &Path) -> bool {
    path.is_absolute() && !path.components().any(|c| c == Component::ParentDir) &&
        path.file_name().and_then(|s| s.to_str()).is_some_and(safe_name) &&
        !path.is_symlink() && !path.is_dir()
}

#[derive(Default)]
enum State {
    #[default]
    Idle,
    Choosing,
    Ready(Url, PathBuf, Instant),
    Saving(Url),
}

#[derive(Clone, Default)]
pub struct Downloads(Arc<Mutex<State>>);

fn warn(view: &Webview, message: &str) {
    view.dialog().message(message).title("FF 工作台").show(|_| {});
}

impl Downloads {
    pub fn preflight(&self, app: &tauri::AppHandle, port: Option<u16>, target: &Url) {
        use tauri::Manager;
        let mut data = target.clone();
        data.set_query(target.fragment());
        let mut pairs = data.query_pairs();
        let (Some((_, href)), Some((_, name))) = (pairs.next(), pairs.next()) else { return; };
        let Ok(url) = Url::parse(&href) else { return; };
        if !trusted(&url, port) { return; }
        if let Some(window) = app.get_webview_window("main") {
            let view: Webview = window.as_ref().clone();
            if safe_name(&name) { self.choose(view, url, &name); }
            else { warn(&view, "文件名或类型不安全，已取消下载。"); }
        }
    }

    fn choose(&self, view: Webview, url: Url, name: &str) {
        let mut state = self.0.lock().unwrap();
        if matches!(*state, State::Choosing | State::Saving(_)) { return; }
        *state = State::Choosing;
        drop(state);
        let pending = self.0.clone();
        view.dialog().file().set_file_name(name).save_file(move |choice| {
            let Some(path) = choice.and_then(|file| file.into_path().ok()) else {
                *pending.lock().unwrap() = State::Idle;
                return;
            };
            if !safe_path(&path) {
                *pending.lock().unwrap() = State::Idle;
                warn(&view, "请选择安全的文件名与保存位置。");
                return;
            }
            let href = serde_json::json!(url.as_str());
            let filename = serde_json::json!(path.file_name().unwrap().to_string_lossy());
            *pending.lock().unwrap() = State::Ready(url, path, Instant::now());
            if view.eval(format!(r#"(()=>{{const a=document.createElement('a');a.dataset.ffPicked="1";a.href={href};a.download={filename};document.body.appendChild(a);a.click();a.remove()}})()"#)).is_err() {
                *pending.lock().unwrap() = State::Idle;
                warn(&view, "无法开始下载，请重新导出。");
            }
        });
    }

    pub fn handle(&self, view: Webview, port: Option<u16>, event: DownloadEvent<'_>) -> bool {
        match event {
            DownloadEvent::Requested { url, destination } => {
                if !trusted(&url, port) { return false; }
                let mut state = self.0.lock().unwrap();
                match &*state {
                    State::Ready(expected, path, at) if at.elapsed().as_secs() < 10 => {
                        if expected != &url || !safe_path(path) { return false; }
                        *destination = path.clone();
                        *state = State::Saving(url);
                        return true;
                    }
                    State::Choosing | State::Saving(_) => return false,
                    _ => {}
                }
                let Some(name) = destination.file_name().and_then(|s| s.to_str()).filter(|s| safe_name(s)) else {
                    drop(state);
                    warn(&view, "文件名或类型不安全，已取消下载。");
                    return false;
                };
                drop(state);
                self.choose(view, url, name);
                false
            }
            DownloadEvent::Finished { url, success, .. } => {
                let mut state = self.0.lock().unwrap();
                if matches!(&*state, State::Saving(expected) if expected == &url) {
                    *state = State::Idle;
                    drop(state);
                    if !success { warn(&view, "下载失败，请检查保存位置后重试。"); }
                }
                true
            }
            _ => false,
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn only_managed_downloads() {
        for s in ["blob:http://127.0.0.1:15186/uuid", "http://127.0.0.1:15186/api/file"] {
            let url = Url::parse(s).unwrap();
            assert!(trusted(&url, Some(15186)));
            assert!(!trusted(&url, None));
            assert!(!trusted(&url, Some(15187)));
        }
        for s in ["blob:null/id","blob:https://example.org/id","file:///tmp/a","http://user@127.0.0.1:15186/x","data:,hi"] {
            assert!(!trusted(&Url::parse(s).unwrap(), Some(15186)));
        }
    }

    #[test]
    fn filenames() {
        for s in ["workbench.ffkey","报价 2.xlsx","图.png"] { assert!(safe_name(s)); }
        for s in ["../a","..\\x","con .txt","a.txt:run","1.EXE","1.cmd.","a.lnk","a\u{202e}txt"] { assert!(!safe_name(s)); }
        assert!(!safe_path(Path::new("../a.txt")));
    }
}
