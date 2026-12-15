#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

mod host;
mod shell;
use tauri_plugin_notification::NotificationExt;
use tauri_plugin_dialog::DialogExt;

use std::{
    sync::{Arc, Mutex},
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
            let window = WebviewWindowBuilder::new(app, "main", WebviewUrl::App("index.html".into()))
                .title("FF 工作台 · 技术预览")
                .inner_size(1280.0, 820.0)
                .disable_drag_drop_handler()
                .on_new_window(|_, _| NewWindowResponse::Deny);
            let origin = Arc::new(Mutex::new(None::<u16>));
            let allowed = origin.clone();
            let window = window.on_navigation(move |url| {
                match *allowed.lock().unwrap() {
                    Some(port) => url.scheme()=="http" && url.host_str()==Some("127.0.0.1")
                        && url.port_or_known_default()==Some(port) && url.username().is_empty()
                        && url.password().is_none(),
                    None => url.scheme()=="tauri" || url.host_str()==Some("tauri.localhost"),
                }
            }).build().expect("无法打开预览窗口");
            if let Err(error) = shell::install(&window) {
                eprintln!("Tray unavailable: {error}");
            }
            let owner = Arc::new(Mutex::new(None));
            let pending = Arc::downgrade(&owner);
            owned = Some(owner);
            let paths = (app.path().resource_dir(),app.path().app_local_data_dir());
            thread::spawn(move || {
                let result = (|| -> Result<(), Box<dyn std::error::Error>> {
                    let root = paths.1?;
                    let data = shell::data_dir(window.app_handle(), &root)?;
                    let events = {
                        let Some(owner) = pending.upgrade() else { return Ok(()); };
                        let mut slot = owner.lock().unwrap();
                        if Arc::strong_count(&owner) == 1 { return Ok(()); }
                        let (host, addresses) = host::Host::start(&paths.0?, &root, &data)?;
                        *slot = Some(host);
                        addresses
                    };
                    let mut ready = false;
                    let mut last_notice = None;
                    loop {
                        let event = if ready { events.recv()? } else { events.recv_timeout(Duration::from_secs(60))? };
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
                    eprintln!("Workbench: {error}");
                    if let Some(owner) = pending.upgrade() {
                        owner.lock().unwrap().take();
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
