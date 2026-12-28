use std::ffi::{CStr, CString};
use std::os::raw::{c_char, c_void};
use std::panic::{catch_unwind, AssertUnwindSafe};
use std::ptr;
use std::sync::Arc;

use teleport_core::{PullHandle, TeleportEngine};
use teleport_protocol::{CoreCommand, CoreEvent, EngineConfig};
use tokio::runtime::Runtime;

pub type EventCallback = extern "C" fn(*const c_char, *mut c_void);

struct CallbackCtx {
    cb: EventCallback,
    user_data: usize,
}

unsafe impl Send for CallbackCtx {}
unsafe impl Sync for CallbackCtx {}

pub struct EngineHandle {
    runtime: Runtime,
    engine: Arc<TeleportEngine>,
    _cb_ctx: Arc<CallbackCtx>,
}

pub struct PullStreamHandle {
    runtime: *const Runtime,
    handle: PullHandle,
}

fn to_c_string(s: &str) -> *mut c_char {
    CString::new(s.replace('\0', ""))
        .unwrap_or_else(|_| CString::new("string conversion error").unwrap())
        .into_raw()
}

unsafe fn set_error(out_error: *mut *mut c_char, msg: &str) {
    if !out_error.is_null() {
        *out_error = to_c_string(msg);
    }
}

unsafe fn read_c_str<'a>(ptr: *const c_char, name: &str) -> Result<&'a str, String> {
    if ptr.is_null() {
        return Err(format!("null pointer for {name}"));
    }
    CStr::from_ptr(ptr)
        .to_str()
        .map_err(|e| format!("invalid UTF-8 for {name}: {e}"))
}

#[no_mangle]
pub extern "C" fn teleport_core_version() -> *mut c_char {
    match catch_unwind(|| to_c_string(env!("CARGO_PKG_VERSION"))) {
        Ok(p) => p,
        Err(_) => ptr::null_mut(),
    }
}

#[no_mangle]
pub extern "C" fn teleport_free_string(ptr: *mut c_char) {
    if !ptr.is_null() {
        unsafe {
            let _ = CString::from_raw(ptr);
        }
    }
}

#[no_mangle]
pub extern "C" fn teleport_engine_start(
    config_json: *const c_char,
    callback: Option<EventCallback>,
    user_data: *mut c_void,
    out_error: *mut *mut c_char,
) -> *mut EngineHandle {
    let result = catch_unwind(AssertUnwindSafe(|| -> Result<*mut EngineHandle, String> {
        let cfg_str = unsafe { read_c_str(config_json, "config_json")? };
        let config: EngineConfig =
            serde_json::from_str(cfg_str).map_err(|e| format!("invalid EngineConfig JSON: {e}"))?;

        init_file_logger(&config.data_dir);

        let runtime = tokio::runtime::Builder::new_multi_thread()
            .enable_all()
            .thread_name("teleport-core")
            .build()
            .map_err(|e| format!("failed to build tokio runtime: {e}"))?;

        let cb_ctx = Arc::new(CallbackCtx {
            cb: callback.unwrap_or(noop_callback),
            user_data: user_data as usize,
        });
        let cb_clone = cb_ctx.clone();
        let event_cb = Arc::new(move |ev: CoreEvent| {
            if let Ok(json) = serde_json::to_string(&ev) {
                if let Ok(cstr) = CString::new(json) {
                    (cb_clone.cb)(cstr.as_ptr(), cb_clone.user_data as *mut c_void);
                }
            }
        });

        let engine = runtime
            .block_on(TeleportEngine::start(config, event_cb))
            .map_err(|e| format!("{e:#}"))?;

        Ok(Box::into_raw(Box::new(EngineHandle {
            runtime,
            engine,
            _cb_ctx: cb_ctx,
        })))
    }));

    match result {
        Ok(Ok(handle)) => handle,
        Ok(Err(msg)) => {
            unsafe { set_error(out_error, &msg) };
            ptr::null_mut()
        }
        Err(_) => {
            unsafe { set_error(out_error, "panic in teleport_engine_start") };
            ptr::null_mut()
        }
    }
}

extern "C" fn noop_callback(_json: *const c_char, _user_data: *mut c_void) {}

fn init_file_logger(data_dir: &str) {
    const MAX_LOG_BYTES: u64 = 5 * 1024 * 1024;
    let dir = std::path::Path::new(data_dir);
    let _ = std::fs::create_dir_all(dir);
    let log_path = dir.join("teleport.log");
    let truncate = std::fs::metadata(&log_path)
        .map(|m| m.len() > MAX_LOG_BYTES)
        .unwrap_or(false);

    let file_res = std::fs::OpenOptions::new()
        .create(true)
        .write(true)
        .append(!truncate)
        .truncate(truncate)
        .open(&log_path);

    let filter = tracing_subscriber::EnvFilter::try_from_default_env().unwrap_or_else(|_| {
        tracing_subscriber::EnvFilter::new("info,iroh::net_report=error,iroh_relay=warn,netwatch=warn")
    });

    if let Ok(file) = file_res {
        let writer = std::sync::Mutex::new(file);
        let _ = tracing_subscriber::fmt()
            .with_env_filter(filter)
            .with_ansi(false)
            .with_writer(writer)
            .try_init();
    } else {
        let _ = tracing_subscriber::fmt()
            .with_env_filter(filter)
            .try_init();
    }
}

#[no_mangle]
pub extern "C" fn teleport_engine_command(
    handle: *mut EngineHandle,
    cmd_json: *const c_char,
    out_error: *mut *mut c_char,
) -> *mut c_char {
    let result = catch_unwind(AssertUnwindSafe(|| -> Result<String, String> {
        if handle.is_null() {
            return Err("null EngineHandle".into());
        }
        let h = unsafe { &*handle };
        let cmd_str = unsafe { read_c_str(cmd_json, "cmd_json")? };
        let cmd: CoreCommand =
            serde_json::from_str(cmd_str).map_err(|e| format!("invalid CoreCommand JSON: {e}"))?;
        let val = h
            .runtime
            .block_on(h.engine.execute_command(cmd))
            .map_err(|e| format!("{e:#}"))?;
        serde_json::to_string(&val).map_err(|e| format!("serialize response failed: {e}"))
    }));

    match result {
        Ok(Ok(json)) => to_c_string(&json),
        Ok(Err(msg)) => {
            unsafe { set_error(out_error, &msg) };
            ptr::null_mut()
        }
        Err(_) => {
            unsafe { set_error(out_error, "panic in teleport_engine_command") };
            ptr::null_mut()
        }
    }
}

#[no_mangle]
pub extern "C" fn teleport_engine_stop(handle: *mut EngineHandle) {
    let _ = catch_unwind(AssertUnwindSafe(|| {
        if !handle.is_null() {
            let boxed = unsafe { Box::from_raw(handle) };
            boxed.runtime.block_on(boxed.engine.shutdown());
            drop(boxed);
        }
    }));
}

#[no_mangle]
pub extern "C" fn teleport_pull_open(
    handle: *mut EngineHandle,
    peer_id: *const c_char,
    rel_path: *const c_char,
    offset: u64,
    out_total_size: *mut u64,
    out_error: *mut *mut c_char,
) -> *mut PullStreamHandle {
    let result = catch_unwind(AssertUnwindSafe(|| -> Result<*mut PullStreamHandle, String> {
        if handle.is_null() {
            return Err("null EngineHandle".into());
        }
        let h = unsafe { &*handle };
        let peer_s = unsafe { read_c_str(peer_id, "peer_id")? };
        let rel_s = unsafe { read_c_str(rel_path, "rel_path")? };
        let pull = h
            .runtime
            .block_on(h.engine.open_pull(peer_s, rel_s, offset))
            .map_err(|e| format!("{e:#}"))?;
        if !out_total_size.is_null() {
            unsafe { *out_total_size = pull.total_bytes };
        }
        Ok(Box::into_raw(Box::new(PullStreamHandle {
            runtime: &h.runtime as *const Runtime,
            handle: pull,
        })))
    }));

    match result {
        Ok(Ok(stream)) => stream,
        Ok(Err(msg)) => {
            unsafe { set_error(out_error, &msg) };
            ptr::null_mut()
        }
        Err(_) => {
            unsafe { set_error(out_error, "panic in teleport_pull_open") };
            ptr::null_mut()
        }
    }
}

#[no_mangle]
pub extern "C" fn teleport_pull_read(
    stream: *mut PullStreamHandle,
    buf: *mut u8,
    buf_len: usize,
    out_error: *mut *mut c_char,
) -> isize {
    let result = catch_unwind(AssertUnwindSafe(|| -> Result<usize, String> {
        if stream.is_null() || buf.is_null() {
            return Err("null stream or buffer".into());
        }
        if buf_len == 0 {
            return Ok(0);
        }
        let s = unsafe { &mut *stream };
        let rt = unsafe { &*s.runtime };
        let slice = unsafe { std::slice::from_raw_parts_mut(buf, buf_len) };
        rt.block_on(s.handle.read_chunk(slice))
            .map_err(|e| format!("{e:#}"))
    }));

    match result {
        Ok(Ok(n)) => n as isize,
        Ok(Err(msg)) => {
            unsafe { set_error(out_error, &msg) };
            -1
        }
        Err(_) => {
            unsafe { set_error(out_error, "panic in teleport_pull_read") };
            -1
        }
    }
}

#[no_mangle]
pub extern "C" fn teleport_pull_close(stream: *mut PullStreamHandle) {
    let _ = catch_unwind(AssertUnwindSafe(|| {
        if !stream.is_null() {
            unsafe {
                let _ = Box::from_raw(stream);
            }
        }
    }));
}
