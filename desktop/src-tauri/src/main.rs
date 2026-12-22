#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

mod downloads;
mod host;
mod links;
mod shell;
use tauri_plugin_notification::NotificationExt;
use tauri_plugin_dialog::DialogExt;

use std::{
    sync::{Arc, Mutex, atomic::{AtomicBool, Ordering}},
    thread,
    time::Duration,
};
use tauri::{webview::NewWindowResponse, Manager, RunEvent, WebviewUrl, WebviewWindowBuilder};

fn main() {
    let mut owned: Option<Arc<Mutex<Option<host::Host>>>> = None;
    let app = tauri::Builder::default()
        .plugin(tauri_plugin_single_instance::init(|app, _, _| shell::show(app)))
        .plugin(tauri_plugin_dialog::init())
        .plugin(tauri_plugin_notification::init())
        .build(tauri::generate_context!())
        .expect("无法初始化桌面应用");
    app.run(move |app, event| match event {
        RunEvent::Ready => {
            let origin = Arc::new(Mutex::new(None::<u16>));
            let external = origin.clone();
            let browser = app.clone();
            let forward = Arc::new(links::Forwarder::default());
            let popup = forward.clone();
            let downloads = downloads::Downloads::default();
            let picker = downloads.clone();
            let source = origin.clone();
            let window = WebviewWindowBuilder::new(app, "main", WebviewUrl::App("index.html".into()))
                .title("FF 工作台 · 技术预览")
                .inner_size(1280.0, 820.0)
                .disable_drag_drop_handler()
                .initialization_script(include_str!("download.js"))
                .on_download(move |view, event| {
                    let port = *source.lock().unwrap();
                    downloads.handle(view, port, event)
                })
                .on_new_window(move |url, _| {
                    let port = *external.lock().unwrap();
                    if popup.accept(&url, port) {
                        links::open(browser.clone(), url);
                    }
                    NewWindowResponse::Deny
                });
            let allowed = origin.clone();
            let browser = app.clone();
            let window = window.on_navigation(move |url| {
                let port = *allowed.lock().unwrap();
                if url.as_str().starts_with("http://tauri.localhost/choose-download#") {
                    picker.preflight(&browser, port, url);
                    return false;
                }
                if links::internal(url, port) { return true; }
                if forward.accept(url, port) {
                    links::open(browser.clone(), url.clone());
                }
                false
            }).build().expect("无法打开预览窗口");
            let owner = Arc::new(Mutex::new(None));
            let closing = Arc::new(AtomicBool::new(false));
            if let Err(error) = shell::install(&window, closing.clone(), owner.clone()) {
                eprintln!("Tray unavailable: {error}");
            }
            let pending = Arc::downgrade(&owner);
            owned = Some(owner);
            let paths = (app.path().resource_dir(),app.path().app_local_data_dir());
            thread::spawn(move || {
                let result = (|| -> Result<(), Box<dyn std::error::Error>> {
                    if closing.load(Ordering::Acquire) { return Ok(()); }
                    let root = paths.1?;
                    let data = shell::data_dir(window.app_handle(), &root)?;
                    let events = {
                        let Some(owner) = pending.upgrade() else { return Ok(()); };
                        let mut slot = owner.lock().unwrap();
                        if closing.load(Ordering::Acquire) { return Ok(()); }
                        let (host, addresses) = host::Host::start(&paths.0?, &root, &data)?;
                        *slot = Some(host);
                        addresses
                    };
                    let mut ready = false;
                    let mut last_notice = None;
                    loop {
                        let event = if ready { events.recv()? } else { events.recv_timeout(Duration::from_secs(60))? };
                        if closing.load(Ordering::Acquire) { return Ok(()); }
                        match event {
                            host::Event::Ready(address) => {
                                ready = true;
                                *origin.lock().unwrap() = address.port_or_known_default();
                                window.navigate(address)?;
                            }
                            host::Event::Notice(body) => {
                                let now = std::time::Instant::now();
                                if last_notice.is_some_and(|(msg, time)| body==msg && now.duration_since(time)<Duration::from_secs(2)) { continue; }
                                last_notice = Some((body,now));
                                if let Err(e) = window.app_handle().notification().builder().title("FF 工作台").body(body).show() {
                                    eprintln!("Desktop notification: {e}");
                                }
                            }
                        }
                    }
                })();
                if let Err(error) = result {
                    if closing.load(Ordering::Acquire) { return; }
                    eprintln!("Workbench: {error}");
                    if let Some(owner) = pending.upgrade() {
                        owner.lock().unwrap().take();
                        if closing.load(Ordering::Acquire) { return; }
                        let _ = window.set_title("工作台未启动，请从托盘彻底退出后重试");
                        let app = window.app_handle().clone();
                        window.app_handle().dialog().message(format!("工作台未能启动或已退出。请确认缓存目录未被其他实例使用。\n{error}"))
                            .title("FF 工作台").show(move |_| app.exit(1));
                    }
                }
            });
        }
        #[cfg(target_os="macos")]
        RunEvent::Reopen { .. } => shell::show(app),
        RunEvent::Exit => {
            if let Some(owner) = owned.take() { owner.lock().unwrap().take(); }
        }
        _ => {}
    });
}
