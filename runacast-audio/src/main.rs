use std::env;
use std::io::{self, BufWriter, Read, Write};
use std::mem::size_of;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::Arc;
use std::thread;

use windows::core::{implement, Error, Interface, Result, HRESULT, PROPVARIANT};
use windows::Win32::Foundation::{
    CloseHandle, E_FAIL, HANDLE, HWND, WAIT_EVENT, WAIT_OBJECT_0, WAIT_TIMEOUT,
};
use windows::Win32::Media::Audio::{
    ActivateAudioInterfaceAsync, IActivateAudioInterfaceAsyncOperation,
    IActivateAudioInterfaceCompletionHandler, IActivateAudioInterfaceCompletionHandler_Impl,
    IAudioCaptureClient, IAudioClient, AUDCLNT_BUFFERFLAGS_SILENT, AUDCLNT_SHAREMODE_SHARED,
    AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM, AUDCLNT_STREAMFLAGS_EVENTCALLBACK,
    AUDCLNT_STREAMFLAGS_LOOPBACK, AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY,
    AUDIOCLIENT_ACTIVATION_PARAMS, AUDIOCLIENT_ACTIVATION_PARAMS_0,
    AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK, AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS,
    PROCESS_LOOPBACK_MODE_EXCLUDE_TARGET_PROCESS_TREE,
    PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE, VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK,
    WAVEFORMATEX, WAVE_FORMAT_PCM,
};
use windows::Win32::System::Com::{
    CoInitializeEx, CoUninitialize, IAgileObject, IAgileObject_Impl, BLOB, COINIT_MULTITHREADED,
};
use windows::Win32::System::Threading::{
    CreateEventW, GetCurrentThread, SetEvent, SetThreadPriority, WaitForMultipleObjects,
    THREAD_PRIORITY_ABOVE_NORMAL,
};
use windows::Win32::System::Variant::VT_BLOB;
use windows::Win32::UI::WindowsAndMessaging::GetWindowThreadProcessId;

struct OwnedHandle(HANDLE);

// SAFETY: Win32 event HANDLEs are thread-safe kernel objects that can be signaled and waited on across threads.
unsafe impl Send for OwnedHandle {}
unsafe impl Sync for OwnedHandle {}

impl OwnedHandle {
    fn create_event(manual_reset: bool) -> Result<Self> {
        let handle = unsafe { CreateEventW(None, manual_reset, false, None)? };
        Ok(Self(handle))
    }

    fn raw(&self) -> HANDLE {
        self.0
    }

    fn signal(&self) {
        if !self.0.is_invalid() {
            unsafe {
                let _ = SetEvent(self.0);
            }
        }
    }
}

impl Drop for OwnedHandle {
    fn drop(&mut self) {
        if !self.0.is_invalid() {
            unsafe {
                let _ = CloseHandle(self.0);
            }
        }
    }
}

#[repr(C)]
struct RawBlobPropVariant {
    vt: u16,
    w_reserved1: u16,
    w_reserved2: u16,
    w_reserved3: u16,
    blob: BLOB,
}

#[implement(IActivateAudioInterfaceCompletionHandler, IAgileObject)]
struct ActivationHandler {
    // Arc<OwnedHandle> keeps the Win32 event valid even if activation times out before COM drops the handler.
    event: Arc<OwnedHandle>,
}

impl IAgileObject_Impl for ActivationHandler_Impl {}

impl IActivateAudioInterfaceCompletionHandler_Impl for ActivationHandler_Impl {
    fn ActivateCompleted(
        &self,
        _operation: Option<&IActivateAudioInterfaceAsyncOperation>,
    ) -> Result<()> {
        self.event.signal();
        Ok(())
    }
}

enum CaptureMode {
    ExcludePid(u32),
    IncludePid(u32),
}

fn parse_args() -> std::result::Result<CaptureMode, String> {
    let args: Vec<String> = env::args().collect();
    let mut i = 1;
    while i < args.len() {
        match args[i].as_str() {
            "--exclude-pid" if i + 1 < args.len() => {
                let pid: u32 = args[i + 1]
                    .parse()
                    .map_err(|_| "Invalid PID for --exclude-pid".to_string())?;
                return Ok(CaptureMode::ExcludePid(pid));
            }
            "--include-pid" if i + 1 < args.len() => {
                let pid: u32 = args[i + 1]
                    .parse()
                    .map_err(|_| "Invalid PID for --include-pid".to_string())?;
                return Ok(CaptureMode::IncludePid(pid));
            }
            "--include-hwnd" if i + 1 < args.len() => {
                let hwnd_val: isize = args[i + 1]
                    .parse()
                    .map_err(|_| "Invalid HWND for --include-hwnd".to_string())?;
                let mut pid: u32 = 0;
                unsafe {
                    GetWindowThreadProcessId(
                        HWND(hwnd_val as *mut core::ffi::c_void),
                        Some(&mut pid),
                    );
                }
                if pid == 0 {
                    return Err(format!("Could not resolve PID for HWND {}", hwnd_val));
                }
                return Ok(CaptureMode::IncludePid(pid));
            }
            _ => {}
        }
        i += 1;
    }
    Err("Usage: runacast-audio --exclude-pid <PID> | --include-pid <PID> | --include-hwnd <HWND>"
        .to_string())
}

fn run_capture(
    mode: CaptureMode,
    stop: Arc<AtomicBool>,
    stop_event: Arc<OwnedHandle>,
) -> Result<()> {
    unsafe {
        let _ = SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_ABOVE_NORMAL);
        CoInitializeEx(None, COINIT_MULTITHREADED).ok()?;
    }

    let result = (|| -> Result<()> {
        let (target_pid, loopback_mode) = match mode {
            CaptureMode::ExcludePid(pid) => {
                (pid, PROCESS_LOOPBACK_MODE_EXCLUDE_TARGET_PROCESS_TREE)
            }
            CaptureMode::IncludePid(pid) => {
                (pid, PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE)
            }
        };

        let mut activation_params = AUDIOCLIENT_ACTIVATION_PARAMS {
            ActivationType: AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK,
            Anonymous: AUDIOCLIENT_ACTIVATION_PARAMS_0 {
                ProcessLoopbackParams: AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS {
                    TargetProcessId: target_pid,
                    ProcessLoopbackMode: loopback_mode,
                },
            },
        };

        const _: () = assert!(size_of::<RawBlobPropVariant>() == size_of::<PROPVARIANT>());
        let raw_prop = RawBlobPropVariant {
            vt: VT_BLOB.0,
            w_reserved1: 0,
            w_reserved2: 0,
            w_reserved3: 0,
            blob: BLOB {
                cbSize: size_of::<AUDIOCLIENT_ACTIVATION_PARAMS>() as u32,
                pBlobData: (&mut activation_params as *mut AUDIOCLIENT_ACTIVATION_PARAMS)
                    as *mut u8,
            },
        };

        let ready_event = Arc::new(OwnedHandle::create_event(false)?);
        let handler: IActivateAudioInterfaceCompletionHandler = ActivationHandler {
            event: Arc::clone(&ready_event),
        }
        .into();

        let operation = unsafe {
            ActivateAudioInterfaceAsync(
                VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK,
                &IAudioClient::IID,
                Some(&raw_prop as *const RawBlobPropVariant as *const PROPVARIANT),
                &handler,
            )?
        };

        let activate_handles = [ready_event.raw(), stop_event.raw()];
        let wait_activate = unsafe { WaitForMultipleObjects(&activate_handles, false, 5000) };
        if wait_activate == WAIT_EVENT(WAIT_OBJECT_0.0 + 1) {
            return Ok(());
        }
        if wait_activate != WAIT_OBJECT_0 {
            let msg = if wait_activate == WAIT_TIMEOUT {
                "Timed out waiting for WASAPI process loopback activation"
            } else {
                "WaitForMultipleObjects failed during WASAPI activation"
            };
            return Err(Error::new(E_FAIL, msg));
        }

        let mut activate_hr = HRESULT(0);
        let mut activated_iface = None;
        unsafe {
            operation.GetActivateResult(&mut activate_hr, &mut activated_iface)?;
        }
        activate_hr.ok()?;

        let audio_client: IAudioClient = activated_iface
            .ok_or_else(Error::from_win32)?
            .cast()?;

        let wfx = WAVEFORMATEX {
            wFormatTag: WAVE_FORMAT_PCM as u16,
            nChannels: 2,
            nSamplesPerSec: 48000,
            nAvgBytesPerSec: 48000 * 4,
            nBlockAlign: 4,
            wBitsPerSample: 16,
            cbSize: 0,
        };

        let stream_flags = AUDCLNT_STREAMFLAGS_LOOPBACK
            | AUDCLNT_STREAMFLAGS_EVENTCALLBACK
            | AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM
            | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;

        unsafe {
            audio_client.Initialize(
                AUDCLNT_SHAREMODE_SHARED,
                stream_flags,
                1_000_000, // 100ms ring buffer headroom (zero added latency under EVENTCALLBACK)
                0,
                &wfx,
                None,
            )?;
        }

        let capture_event = OwnedHandle::create_event(false)?;
        unsafe {
            audio_client.SetEventHandle(capture_event.raw())?;
        }

        let capture_client: IAudioCaptureClient = unsafe { audio_client.GetService()? };
        unsafe {
            audio_client.Start()?;
        }

        eprintln!("READY 48000 2 s16le pid={}", target_pid);

        const FLUSH_BATCH_BYTES: usize = 3840; // 20ms of 48kHz stereo s16le (matches Node WS chunk)
        let stdout = io::stdout();
        let mut out = BufWriter::with_capacity(16384, stdout.lock());
        let mut silence_buf = vec![0u8; 48000 * 4 / 10]; // up to 100ms silence scratch
        let loop_handles = [capture_event.raw(), stop_event.raw()];
        let mut pending_flush_bytes: usize = 0;

        while !stop.load(Ordering::Acquire) {
            let wait_res = unsafe { WaitForMultipleObjects(&loop_handles, false, 50) };
            if wait_res == WAIT_EVENT(WAIT_OBJECT_0.0 + 1) {
                // stop_event signaled on parent stdin EOF -> exit immediately (<1ms)
                break;
            }
            if wait_res != WAIT_OBJECT_0 {
                // Target process is currently idle; flush any partial buffered tail before idling
                if pending_flush_bytes > 0 {
                    if out.flush().is_err() {
                        break;
                    }
                    pending_flush_bytes = 0;
                }
                continue;
            }

            loop {
                let next_len = unsafe { capture_client.GetNextPacketSize()? };
                if next_len == 0 {
                    break;
                }

                let mut data_ptr = std::ptr::null_mut();
                let mut num_frames = 0u32;
                let mut flags = 0u32;

                unsafe {
                    capture_client.GetBuffer(
                        &mut data_ptr,
                        &mut num_frames,
                        &mut flags,
                        None,
                        None,
                    )?;
                }

                let byte_len = (num_frames as usize) * 4;
                let write_res = if byte_len > 0 {
                    pending_flush_bytes += byte_len;
                    if (flags & (AUDCLNT_BUFFERFLAGS_SILENT.0 as u32)) != 0 || data_ptr.is_null() {
                        if silence_buf.len() < byte_len {
                            silence_buf.resize(byte_len, 0);
                        }
                        out.write_all(&silence_buf[..byte_len])
                    } else {
                        let slice = unsafe { std::slice::from_raw_parts(data_ptr, byte_len) };
                        out.write_all(slice)
                    }
                } else {
                    Ok(())
                };

                unsafe {
                    let _ = capture_client.ReleaseBuffer(num_frames);
                }

                if write_res.is_err() {
                    stop.store(true, Ordering::Release);
                    break;
                }
            }

            if !stop.load(Ordering::Acquire) && pending_flush_bytes >= FLUSH_BATCH_BYTES {
                if out.flush().is_err() {
                    break;
                }
                pending_flush_bytes = 0;
            }
        }

        unsafe {
            let _ = audio_client.Stop();
        }

        Ok(())
    })();

    unsafe {
        CoUninitialize();
    }

    result
}

fn main() {
    let mode = match parse_args() {
        Ok(m) => m,
        Err(msg) => {
            eprintln!("ERR: {}", msg);
            std::process::exit(2);
        }
    };

    let stop = Arc::new(AtomicBool::new(false));
    let stop_event = match OwnedHandle::create_event(true) {
        Ok(ev) => Arc::new(ev),
        Err(err) => {
            eprintln!("ERR: {:?}", err);
            std::process::exit(1);
        }
    };

    let stop_stdin = Arc::clone(&stop);
    let stop_event_stdin = Arc::clone(&stop_event);

    // Watch stdin EOF so helper exits immediately (<1ms) if parent process terminates
    thread::spawn(move || {
        let mut stdin = io::stdin();
        let mut buf = [0u8; 64];
        loop {
            match stdin.read(&mut buf) {
                Ok(0) | Err(_) => {
                    stop_stdin.store(true, Ordering::Release);
                    stop_event_stdin.signal();
                    break;
                }
                Ok(_) => {}
            }
        }
    });

    if let Err(err) = run_capture(mode, stop, stop_event) {
        eprintln!("ERR: {:?}", err);
        std::process::exit(1);
    }
}
