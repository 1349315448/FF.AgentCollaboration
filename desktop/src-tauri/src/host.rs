use std::{
    fs,
    io::{self, BufRead, BufReader, Write},
    net::TcpListener,
    path::Path,
    process::{Child, Command, Stdio},
    sync::mpsc::{self, Receiver},
    thread,
    time::{Duration, Instant},
};
use tauri::Url;

const EXE: &str = if cfg!(windows) { "FF.AgentCollaboration.exe" } else { "FF.AgentCollaboration" };

fn copy_seed(source: &Path, target: &Path) -> io::Result<()> {
    for entry in fs::read_dir(source)? {
        let entry = entry?;
        let path = target.join(entry.file_name());
        let kind = entry.file_type()?;
        if kind.is_dir() {
            fs::create_dir(&path)?;
            copy_seed(&entry.path(), &path)?;
        } else if kind.is_file() {
            fs::copy(entry.path(), path)?;
        } else {
            return Err(io::Error::other("宿主资源包含非常规文件"));
        }
    }
    Ok(())
}

fn address(line: &str) -> Option<Url> {
    let port: u16 = line.strip_prefix("FF_WORKBENCH http://127.0.0.1:")?.parse().ok()?;
    if port == 0 || port == 5186 { return None; }
    Url::parse(&format!("http://127.0.0.1:{port}/")).ok()
}

#[cfg(windows)]
use std::os::windows::io::{AsRawHandle, FromRawHandle, OwnedHandle};

pub struct Host(Child, #[cfg(windows)] OwnedHandle);

#[cfg(windows)]
fn own_process(mut child: Child) -> io::Result<Host> {
    use windows_sys::Win32::System::JobObjects::*;
    // Attach only our launcher. Do not enumerate or terminate unrelated workbenches.
    let result = (|| unsafe {
        let raw = CreateJobObjectW(std::ptr::null(), std::ptr::null());
        if raw.is_null() { return Err(io::Error::last_os_error()); }
        let job = OwnedHandle::from_raw_handle(raw);
        let mut limits = JOBOBJECT_EXTENDED_LIMIT_INFORMATION::default();
        limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        if SetInformationJobObject(raw, JobObjectExtendedLimitInformation,
            (&limits as *const JOBOBJECT_EXTENDED_LIMIT_INFORMATION).cast(),
            std::mem::size_of_val(&limits) as u32)==0 ||
            AssignProcessToJobObject(raw,child.as_raw_handle())==0 {
            return Err(io::Error::last_os_error());
        }
        Ok(job)
    })();
    match result {
        Ok(job) => Ok(Host(child,job)),
        Err(error) => {
            let _ = child.kill();
            let _ = child.wait();
            Err(error)
        }
    }
}

pub enum Event {
    Ready(Url),
    Notice(&'static str),
}

fn event(line: &str) -> Option<Event> {
    match line {
        "FF_DESKTOP Approval" => Some(Event::Notice("有待审批的操作")),
        "FF_DESKTOP Interrupted" => Some(Event::Notice("Agent 异常停工，请查看工作台")),
        "FF_DESKTOP Completed" => Some(Event::Notice("任务已完成")),
        _ => address(line).map(Event::Ready),
    }
}

fn available_port(port: u16) -> u16 {
    if port != 5186 && TcpListener::bind(("127.0.0.1",port)).is_ok() { port } else { 0 }
}

impl Host {
    pub fn start(resources: &Path, root: &Path, data: &Path) -> io::Result<(Self, Receiver<Event>)> {
        fs::create_dir_all(root)?;
        // Keep the M0 preview seed intact. M1 and its signed updates share this stable home.
        let home = root.join("managed-host");
        if !home.exists() {
            let staging = root.join(format!("seed-{}", std::process::id()));
            fs::create_dir(&staging)?;
            copy_seed(&resources.join("host"), &staging)?;
            #[cfg(unix)]
            for name in [EXE, "FF.AgentCollaboration.Pty", "plugins/webrtc/FF.AgentCollaboration.WebRtc"] {
                use std::os::unix::fs::PermissionsExt;
                fs::set_permissions(staging.join(name), fs::Permissions::from_mode(0o700))?;
            }
            fs::rename(staging, &home)?;
        }
        let mut cmd = Command::new(home.join(EXE));
        let port = available_port(15186);
        cmd.current_dir(root).arg("workbench-managed").arg(data)
            .args(["--loopback-only", "--port"]).arg(port.to_string())
            .env_remove("FF_UPDATE_BOOT").env_remove("FF_UPDATE_ROOT")
            .env("FF_LOCATION_CONFIG", root.join("desktop-location.json"))
            .env("FF_DESKTOP_MANAGED", "1")
            .env("FF_WORKBENCH_HOME", &home)
            .stdin(Stdio::piped()).stdout(Stdio::piped());
        #[cfg(windows)]
        std::os::windows::process::CommandExt::creation_flags(&mut cmd, 0x08000000);
        #[cfg(unix)]
        std::os::unix::process::CommandExt::process_group(&mut cmd, 0);
        #[cfg(windows)]
        let mut host = own_process(cmd.spawn()?)?;
        #[cfg(unix)]
        let mut host = Host(cmd.spawn()?);
        let stdout = host.0.stdout.take().expect("piped stdout");
        let (tx, rx) = mpsc::channel();
        thread::spawn(move || {
            for line in BufReader::new(stdout).lines().map_while(Result::ok) {
                if let Some(url) = event(&line) {
                    if tx.send(url).is_err() { break; }
                }
            }
        });
        Ok((host,rx))
    }
}

impl Drop for Host {
    fn drop(&mut self) {
        if !matches!(self.0.try_wait(), Ok(None)) { return; }
        if let Some(mut pipe) = self.0.stdin.take() {
            let _ = writeln!(pipe, "FF_DESKTOP_STOP");
        }
        let deadline = Instant::now() + Duration::from_secs(8);
        while Instant::now() < deadline {
            if matches!(self.0.try_wait(), Ok(Some(_))) { break; }
            thread::sleep(Duration::from_millis(80));
        }
        #[cfg(windows)]
        unsafe { windows_sys::Win32::System::JobObjects::TerminateJobObject(self.1.as_raw_handle(), 1); }
        #[cfg(unix)]
        // The launcher is the leader of the private group created above.
        unsafe { libc::kill(-(self.0.id() as i32), libc::SIGTERM); }
        let _ = self.0.kill();
        let _ = self.0.wait();
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn conflict_and_notice_contract() {
        let busy = TcpListener::bind(("127.0.0.1",0)).unwrap();
        assert_eq!(available_port(busy.local_addr().unwrap().port()), 0);
        assert_eq!(available_port(5186), 0);
        for name in ["Approval", "Interrupted", "Completed"] {
            assert!(matches!(event(&format!("FF_DESKTOP {name}")), Some(Event::Notice(_))));
        }
        assert!(event("FF_DESKTOP Completed untrusted payload").is_none());
    }
    #[test]
    fn only_accept_local_ready_lines() {
        assert_eq!(address("FF_WORKBENCH http://127.0.0.1:49322").unwrap().port(),Some(49322));
        for line in ["http://127.0.0.1:1234","FF_WORKBENCH http://127.0.0.1:5186",
            "FF_WORKBENCH http://127.0.0.1:0","FF_WORKBENCH http://127.0.0.1:80@evil.test",
            "FF_WORKBENCH http://example.org:1234"] {
            assert!(address(line).is_none());
        }
    }
}
