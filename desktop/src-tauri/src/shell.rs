use std::sync::{Arc, Mutex, atomic::{AtomicBool, Ordering}};
use std::{io, path::{Path, PathBuf}};
use tauri::{AppHandle, Manager, WebviewWindow, WindowEvent,
    menu::{Menu, MenuItem}, tray::{TrayIconBuilder, TrayIconEvent, MouseButton, MouseButtonState}};
use tauri_plugin_dialog::{DialogExt, MessageDialogButtons};

pub fn show(app: &AppHandle) {
    if let Some(window) = app.get_webview_window("main") {
        let _ = window.show();
        let _ = window.unminimize();
        let _ = window.set_focus();
    }
}

pub fn install(window: &WebviewWindow, closing: Arc<AtomicBool>,
               owner: Arc<Mutex<Option<crate::host::Host>>>) -> tauri::Result<()> {
    let app = window.app_handle();
    let open = MenuItem::with_id(app, "show", "显示窗口", true, None::<&str>)?;
    let quit = MenuItem::with_id(app, "quit", "彻底退出", true, None::<&str>)?;
    let menu = Menu::with_items(app, &[&open, &quit])?;
    let quitting = closing.clone();
    TrayIconBuilder::new()
        .icon(app.default_window_icon().expect("bundled app icon").clone())
        .tooltip("FF 工作台")
        .menu(&menu)
        .show_menu_on_left_click(false)
        .on_menu_event(move |app, event| match event.id.as_ref() {
            "show" => show(app),
            "quit" if !quitting.swap(true, Ordering::AcqRel) => {
                shutdown(app, &quit, owner.clone());
            }
            _ => {}
        })
        .on_tray_icon_event(|tray, event| {
            if let TrayIconEvent::Click { button: MouseButton::Left, button_state: MouseButtonState::Up, .. } = event {
                show(tray.app_handle());
            }
        })
        .build(app)?;
    #[cfg(windows)]
    caption(window, window.theme()?);
    let main = window.clone();
    window.on_window_event(move |event| match event {
        WindowEvent::CloseRequested { api, .. } => {
            if closing.load(Ordering::Acquire) || main.hide().is_ok() { api.prevent_close(); }
        }
        #[cfg(windows)]
        WindowEvent::ThemeChanged(theme) => caption(&main, *theme),
        _ => {}
    });
    Ok(())
}

fn shutdown(app: &AppHandle, quit: &MenuItem<tauri::Wry>, owner: Arc<Mutex<Option<crate::host::Host>>>) {
    let _ = quit.set_enabled(false);
    let _ = quit.set_text("正在关闭…");
    show(app);
    if let Some(main) = app.get_webview_window("main") {
        let _ = main.set_title("FF 工作台 · 正在关闭…");
        let _ = main.eval(include_str!("closing.js"));
    }
    let app = app.clone();
    std::thread::spawn(move || {
        let host = owner.lock().unwrap().take();
        drop(host);
        app.exit(0);
    });
}

// Keep native hit testing, snap layouts and window controls. Older DWM keeps system defaults.
#[cfg(windows)]
fn caption(window: &WebviewWindow, theme: tauri::Theme) {
    #[link(name="dwmapi")]
    extern "system" {
        fn DwmSetWindowAttribute(hwnd: *mut std::ffi::c_void, attr: u32, value: *const u32, len: u32) -> i32;
    }
    let Ok(hwnd) = window.hwnd() else { return; };
    let (background, text) = if theme == tauri::Theme::Dark {
        (0x241c18, 0xf9f5f1)
    } else {
        (0xf9f5f1, 0x241c18)
    };
    let dark = u32::from(theme == tauri::Theme::Dark);
    for (attr, color) in [(20,dark),(34,background),(35,background),(36,text)] {
        unsafe { DwmSetWindowAttribute(hwnd.0, attr, &color, 4); }
    }
}

// Only prompt on a fresh profile. Existing selections are committed after the host owns the DB lock.
pub fn data_dir(app: &AppHandle, root: &Path) -> io::Result<PathBuf> {
    let data = root.join("data");
    if root.join("desktop-location.json").exists() || data.join("workbench.sqlite").is_file() {
        return Ok(data);
    }
    if !app.dialog().message("是否沿用已有工作台缓存？请先退出使用该目录的工作台，再选择含 workbench.sqlite 的目录。")
        .title("FF 工作台").buttons(MessageDialogButtons::OkCancelCustom("选择已有缓存".into(), "新建工作台".into()))
        .blocking_show() { return Ok(data); }
    let folder = app.dialog().file().blocking_pick_folder()
        .and_then(|file| file.into_path().ok())
        .ok_or_else(|| io::Error::other("已取消选择缓存目录"))?;
    if !folder.join("workbench.sqlite").is_file() {
        return Err(io::Error::other("请选择含 workbench.sqlite 的缓存目录"));
    }
    Ok(folder)
}
