#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

mod host;

use std::{
    sync::{Arc, Mutex},
    thread,
    time::Duration,
};
use tauri::{webview::NewWindowResponse, Manager, RunEvent, WebviewUrl, WebviewWindowBuilder};

fn main() {
    let mut owned: Option<Arc<Mutex<Option<host::Host>>>> = None;
    let app = tauri::Builder::default()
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
            let owner = Arc::new(Mutex::new(None));
            let pending = Arc::downgrade(&owner);
            owned = Some(owner);
            let paths = (app.path().resource_dir(),app.path().app_local_data_dir());
            thread::spawn(move || {
                let result = (|| -> Result<(), Box<dyn std::error::Error>> {
                    let addresses = {
                        let Some(owner) = pending.upgrade() else { return Ok(()); };
                        let mut slot = owner.lock().unwrap();
                        if Arc::strong_count(&owner) == 1 { return Ok(()); }
                        let (host, addresses) = host::Host::start(&paths.0?, &paths.1?)?;
                        *slot = Some(host);
                        addresses
                    };
                    let mut address = addresses.recv_timeout(Duration::from_secs(60))?;
                    loop {
                        *origin.lock().unwrap() = address.port_or_known_default();
                        window.navigate(address)?;
                        address = addresses.recv()?;
                    }
                })();
                if let Err(error) = result {
                    eprintln!("Workbench: {error}");
                    let _ = window.set_title("启动失败或宿主已退出，请关闭窗口并检查预览版宿主目录");
                    if let Some(owner) = pending.upgrade() { owner.lock().unwrap().take(); }
                }
            });
        }
        RunEvent::Exit => {
            if let Some(owner) = owned.take() { owner.lock().unwrap().take(); }
        }
        _ => {}
    });
}
