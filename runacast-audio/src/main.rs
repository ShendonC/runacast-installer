use std::collections::VecDeque;
use std::env;
use std::io::{self, BufWriter, Read, Write};
use std::mem::{align_of, size_of};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Condvar, Mutex};
use std::thread;
use std::time::{Duration, Instant};

use windows::core::{implement, w, Error, Interface, Result, HRESULT, PROPVARIANT, PWSTR};
use windows::Win32::Foundation::{
    CloseHandle, BOOL, E_FAIL, E_NOINTERFACE, HANDLE, HWND, LPARAM, WAIT_EVENT, WAIT_OBJECT_0,
    WAIT_TIMEOUT,
};
use windows::Win32::Media::Audio::{
    ActivateAudioInterfaceAsync, IActivateAudioInterfaceAsyncOperation,
    IActivateAudioInterfaceCompletionHandler, IActivateAudioInterfaceCompletionHandler_Impl,
    IAudioCaptureClient, IAudioClient, AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY,
    AUDCLNT_BUFFERFLAGS_SILENT, AUDCLNT_E_DEVICE_INVALIDATED, AUDCLNT_E_SERVICE_NOT_RUNNING,
    AUDCLNT_SHAREMODE_SHARED, AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM,
    AUDCLNT_STREAMFLAGS_EVENTCALLBACK, AUDCLNT_STREAMFLAGS_LOOPBACK,
    AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY, AUDIOCLIENT_ACTIVATION_PARAMS,
    AUDIOCLIENT_ACTIVATION_PARAMS_0, AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK,
    AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS, PROCESS_LOOPBACK_MODE_EXCLUDE_TARGET_PROCESS_TREE,
    PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE, VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK,
    WAVEFORMATEX, WAVE_FORMAT_PCM,
};
use windows::Win32::System::Com::{
    CoInitializeEx, CoUninitialize, IAgileObject, IAgileObject_Impl, BLOB, COINIT_MULTITHREADED,
};
use windows::Win32::System::Threading::{
    AvRevertMmThreadCharacteristics, AvSetMmThreadCharacteristicsW, CreateEventW,
    GetCurrentProcess, GetCurrentThread, OpenProcess, ProcessPowerThrottling,
    QueryFullProcessImageNameW, SetEvent, SetProcessInformation, SetThreadInformation,
    SetThreadPriority, ThreadPowerThrottling, WaitForMultipleObjects, PROCESS_NAME_WIN32,
    PROCESS_POWER_THROTTLING_CURRENT_VERSION, PROCESS_POWER_THROTTLING_EXECUTION_SPEED,
    PROCESS_POWER_THROTTLING_STATE, PROCESS_QUERY_LIMITED_INFORMATION,
    THREAD_POWER_THROTTLING_CURRENT_VERSION, THREAD_POWER_THROTTLING_EXECUTION_SPEED,
    THREAD_POWER_THROTTLING_STATE, THREAD_PRIORITY_ABOVE_NORMAL,
};
use windows::Win32::System::Variant::VT_BLOB;
use windows::Win32::UI::WindowsAndMessaging::{
    EnumChildWindows, GetClassNameW, GetWindowThreadProcessId,
};

const WAVE_FORMAT_IEEE_FLOAT_TAG: u16 = 0x0003;
const SAMPLE_RATE: u32 = 48_000;
const CHANNELS: u16 = 2;
const PCM_CHUNK_BYTES: usize = 3840; // 20ms of 48kHz stereo s16le (matches Node WS chunk)
const MAX_CAPTURE_FRAMES: u32 = 48_000; // 1s bound at 48kHz to prevent OOM on buggy drivers
const MAX_QUEUE_CHUNKS: usize = 12; // ~240ms bounded decoupled queue between WASAPI and stdout writer
const MAX_REINIT_ATTEMPTS: u32 = 8;

struct OwnedHandle(HANDLE);

// SAFETY: Win32 kernel HANDLEs (events, process handles) are thread-safe kernel objects.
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

struct MmcssGuard(HANDLE);

impl MmcssGuard {
    fn register_pro_audio() -> Option<Self> {
        let mut task_index: u32 = 0;
        let handle =
            unsafe { AvSetMmThreadCharacteristicsW(w!("Pro Audio"), &mut task_index) }.ok()?;
        if handle.is_invalid() {
            None
        } else {
            Some(Self(handle))
        }
    }
}

impl Drop for MmcssGuard {
    fn drop(&mut self) {
        if !self.0.is_invalid() {
            unsafe {
                let _ = AvRevertMmThreadCharacteristics(self.0);
            }
        }
    }
}

fn disable_eco_qos() {
    unsafe {
        let proc_state = PROCESS_POWER_THROTTLING_STATE {
            Version: PROCESS_POWER_THROTTLING_CURRENT_VERSION,
            ControlMask: PROCESS_POWER_THROTTLING_EXECUTION_SPEED,
            StateMask: 0, // 0 = opt out of EcoQoS power throttling
        };
        let _ = SetProcessInformation(
            GetCurrentProcess(),
            ProcessPowerThrottling,
            &proc_state as *const _ as *const core::ffi::c_void,
            size_of::<PROCESS_POWER_THROTTLING_STATE>() as u32,
        );

        let thread_state = THREAD_POWER_THROTTLING_STATE {
            Version: THREAD_POWER_THROTTLING_CURRENT_VERSION,
            ControlMask: THREAD_POWER_THROTTLING_EXECUTION_SPEED,
            StateMask: 0,
        };
        let _ = SetThreadInformation(
            GetCurrentThread(),
            ThreadPowerThrottling,
            &thread_state as *const _ as *const core::ffi::c_void,
            size_of::<THREAD_POWER_THROTTLING_STATE>() as u32,
        );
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

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum CaptureMode {
    ExcludePid(u32),
    IncludePid(u32),
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum CaptureSampleFormat {
    Float32,
    Pcm16,
}

struct AudioClientGuard<'a>(&'a IAudioClient);

impl Drop for AudioClientGuard<'_> {
    fn drop(&mut self) {
        unsafe {
            let _ = self.0.Stop();
        }
    }
}

struct QueueState {
    chunks: VecDeque<Vec<u8>>,
    closed: bool,
    dropped: u64,
}

/// Bounded drop-oldest queue decoupling the MMCSS WASAPI capture thread from blocking stdout pipe I/O.
struct BoundedAudioQueue {
    cap: usize,
    state: Mutex<QueueState>,
    cvar: Condvar,
}

impl BoundedAudioQueue {
    fn new(cap: usize) -> Self {
        Self {
            cap: cap.max(1),
            state: Mutex::new(QueueState {
                chunks: VecDeque::with_capacity(cap.max(1)),
                closed: false,
                dropped: 0,
            }),
            cvar: Condvar::new(),
        }
    }

    fn push_nonblocking(&self, chunk: Vec<u8>) -> bool {
        let mut st = match self.state.lock() {
            Ok(g) => g,
            Err(poisoned) => poisoned.into_inner(),
        };
        if st.closed {
            return false;
        }
        if st.chunks.len() >= self.cap {
            st.chunks.pop_front();
            st.dropped = st.dropped.saturating_add(1);
        }
        st.chunks.push_back(chunk);
        self.cvar.notify_one();
        true
    }

    fn pop_blocking(&self) -> Option<Vec<u8>> {
        let mut st = match self.state.lock() {
            Ok(g) => g,
            Err(poisoned) => poisoned.into_inner(),
        };
        loop {
            if let Some(chunk) = st.chunks.pop_front() {
                return Some(chunk);
            }
            if st.closed {
                return None;
            }
            st = match self.cvar.wait(st) {
                Ok(g) => g,
                Err(poisoned) => poisoned.into_inner(),
            };
        }
    }

    fn close(&self) {
        let mut st = match self.state.lock() {
            Ok(g) => g,
            Err(poisoned) => poisoned.into_inner(),
        };
        st.closed = true;
        self.cvar.notify_all();
    }

    #[cfg(test)]
    fn dropped_count(&self) -> u64 {
        let st = match self.state.lock() {
            Ok(g) => g,
            Err(poisoned) => poisoned.into_inner(),
        };
        st.dropped
    }
}

/// Smooth C1-continuous soft-limiter converting 32-bit IEEE float audio to 16-bit signed PCM.
/// Preserves linearity below |0.85| and smoothly compresses peaks above 0.85 toward +/-1.0 via tanh
/// instead of hard-clipping hot mixer output on 44.1/96/192 kHz DACs.
#[inline]
fn soft_limit_f32_to_i16(sample: f32) -> i16 {
    if !sample.is_finite() {
        return 0;
    }
    const KNEE: f32 = 0.85;
    const HEADROOM: f32 = 1.0 - KNEE;
    let abs = sample.abs();
    let limited = if abs <= KNEE {
        sample
    } else {
        sample.signum() * (KNEE + HEADROOM * ((abs - KNEE) / HEADROOM).tanh())
    };
    (limited * 32767.0_f32).round().clamp(-32768.0, 32767.0) as i16
}

fn convert_f32_stereo_to_s16le(samples: &[f32], out: &mut Vec<u8>) {
    out.reserve(samples.len() * 2);
    for &s in samples {
        let q = soft_limit_f32_to_i16(s);
        out.extend_from_slice(&q.to_le_bytes());
    }
}

fn is_application_frame_host(pid: u32) -> bool {
    let handle = unsafe { OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid) };
    let Ok(proc_handle) = handle else {
        return false;
    };
    let _guard = OwnedHandle(proc_handle);

    let mut buf = [0u16; 512];
    let mut len = buf.len() as u32;
    let ok = unsafe {
        QueryFullProcessImageNameW(
            proc_handle,
            PROCESS_NAME_WIN32,
            PWSTR(buf.as_mut_ptr()),
            &mut len,
        )
    };
    if ok.is_err() || len == 0 {
        return false;
    }
    let path = String::from_utf16_lossy(&buf[..len as usize]).to_ascii_lowercase();
    path.ends_with("\\applicationframehost.exe") || path == "applicationframehost.exe"
}

struct UwpChildSearch {
    host_pid: u32,
    core_window_pid: Option<u32>,
    fallback_pid: Option<u32>,
}

unsafe extern "system" fn enum_uwp_child_proc(hwnd: HWND, lparam: LPARAM) -> BOOL {
    let state = &mut *(lparam.0 as *mut UwpChildSearch);
    let mut child_pid: u32 = 0;
    let tid = GetWindowThreadProcessId(hwnd, Some(&mut child_pid));
    if tid != 0 && child_pid != 0 && child_pid != state.host_pid {
        let mut class_buf = [0u16; 128];
        let class_len = GetClassNameW(hwnd, &mut class_buf);
        if class_len > 0 {
            let class_name = String::from_utf16_lossy(&class_buf[..class_len as usize]);
            if class_name == "Windows.UI.Core.CoreWindow" {
                state.core_window_pid = Some(child_pid);
                return BOOL(0); // stop enumeration
            }
        }
        if state.fallback_pid.is_none() {
            state.fallback_pid = Some(child_pid);
        }
    }
    BOOL(1)
}

fn resolve_uwp_child_pid(top_hwnd: HWND, host_pid: u32) -> Option<u32> {
    let mut search = UwpChildSearch {
        host_pid,
        core_window_pid: None,
        fallback_pid: None,
    };
    unsafe {
        let _ = EnumChildWindows(
            top_hwnd,
            Some(enum_uwp_child_proc),
            LPARAM(&mut search as *mut UwpChildSearch as isize),
        );
    }
    search.core_window_pid.or(search.fallback_pid)
}

fn parse_args_from(args: &[String]) -> std::result::Result<CaptureMode, String> {
    const USAGE: &str =
        "Usage: runacast-audio --exclude-pid <PID> | --include-pid <PID> | --include-hwnd <HWND>";
    if args.len() < 2 {
        return Err(USAGE.to_string());
    }
    if args.len() > 3 {
        return Err(format!("Unexpected extra argument '{}'. {}", args[3], USAGE));
    }
    match args[1].as_str() {
        "--exclude-pid" => {
            let val = args
                .get(2)
                .ok_or_else(|| "Missing PID for --exclude-pid".to_string())?;
            let pid: u32 = val
                .parse()
                .map_err(|_| "Invalid PID for --exclude-pid".to_string())?;
            if pid == 0 {
                return Err("PID must be greater than 0 for --exclude-pid".to_string());
            }
            Ok(CaptureMode::ExcludePid(pid))
        }
        "--include-pid" => {
            let val = args
                .get(2)
                .ok_or_else(|| "Missing PID for --include-pid".to_string())?;
            let pid: u32 = val
                .parse()
                .map_err(|_| "Invalid PID for --include-pid".to_string())?;
            if pid == 0 {
                return Err("PID must be greater than 0 for --include-pid".to_string());
            }
            Ok(CaptureMode::IncludePid(pid))
        }
        "--include-hwnd" => {
            let val = args
                .get(2)
                .ok_or_else(|| "Missing HWND for --include-hwnd".to_string())?;
            let hwnd_val: isize = val
                .parse()
                .map_err(|_| "Invalid HWND for --include-hwnd".to_string())?;
            let hwnd = HWND(hwnd_val as *mut core::ffi::c_void);
            let mut pid: u32 = 0;
            let tid = unsafe { GetWindowThreadProcessId(hwnd, Some(&mut pid)) };
            if tid == 0 || pid == 0 {
                return Err(format!("Could not resolve PID for HWND {}", hwnd_val));
            }
            if is_application_frame_host(pid) {
                if let Some(child_pid) = resolve_uwp_child_pid(hwnd, pid) {
                    eprintln!(
                        "STATUS: RESOLVED_UWP_CHILD host_pid={} child_pid={}",
                        pid, child_pid
                    );
                    pid = child_pid;
                }
            }
            Ok(CaptureMode::IncludePid(pid))
        }
        flag => Err(format!("Unknown flag '{}'. {}", flag, USAGE)),
    }
}

fn parse_args() -> std::result::Result<CaptureMode, String> {
    let args: Vec<String> = env::args().collect();
    parse_args_from(&args)
}

fn is_recoverable_device_error(err: &Error) -> bool {
    let code = err.code();
    code == AUDCLNT_E_DEVICE_INVALIDATED || code == AUDCLNT_E_SERVICE_NOT_RUNNING
}

fn activate_and_initialize_client(
    target_pid: u32,
    loopback_mode: windows::Win32::Media::Audio::PROCESS_LOOPBACK_MODE,
    stop_event: &OwnedHandle,
) -> Result<Option<(IAudioClient, OwnedHandle, CaptureSampleFormat)>> {
    let mut activation_params = AUDIOCLIENT_ACTIVATION_PARAMS {
        ActivationType: AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK,
        Anonymous: AUDIOCLIENT_ACTIVATION_PARAMS_0 {
            ProcessLoopbackParams: AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS {
                TargetProcessId: target_pid,
                ProcessLoopbackMode: loopback_mode,
            },
        },
    };

    const _: () = {
        assert!(size_of::<RawBlobPropVariant>() == size_of::<PROPVARIANT>());
        assert!(align_of::<RawBlobPropVariant>() == align_of::<PROPVARIANT>());
    };
    let raw_prop = RawBlobPropVariant {
        vt: VT_BLOB.0,
        w_reserved1: 0,
        w_reserved2: 0,
        w_reserved3: 0,
        blob: BLOB {
            cbSize: size_of::<AUDIOCLIENT_ACTIVATION_PARAMS>() as u32,
            pBlobData: (&mut activation_params as *mut AUDIOCLIENT_ACTIVATION_PARAMS) as *mut u8,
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
        return Ok(None);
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
        .ok_or_else(|| {
            Error::new(
                E_NOINTERFACE,
                "GetActivateResult returned no audio interface",
            )
        })?
        .cast()?;

    let wfx_float = WAVEFORMATEX {
        wFormatTag: WAVE_FORMAT_IEEE_FLOAT_TAG,
        nChannels: CHANNELS,
        nSamplesPerSec: SAMPLE_RATE,
        nAvgBytesPerSec: SAMPLE_RATE * 8,
        nBlockAlign: 8,
        wBitsPerSample: 32,
        cbSize: 0,
    };
    let wfx_pcm16 = WAVEFORMATEX {
        wFormatTag: WAVE_FORMAT_PCM as u16,
        nChannels: CHANNELS,
        nSamplesPerSec: SAMPLE_RATE,
        nAvgBytesPerSec: SAMPLE_RATE * 4,
        nBlockAlign: 4,
        wBitsPerSample: 16,
        cbSize: 0,
    };

    let hq_flags = AUDCLNT_STREAMFLAGS_LOOPBACK
        | AUDCLNT_STREAMFLAGS_EVENTCALLBACK
        | AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM;
    let fallback_flags = hq_flags | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;

    let sample_format = if unsafe {
        audio_client.Initialize(
            AUDCLNT_SHAREMODE_SHARED,
            hq_flags,
            1_000_000, // 100ms ring buffer headroom (zero added latency under EVENTCALLBACK)
            0,
            &wfx_float,
            None,
        )
    }
    .is_ok()
    {
        CaptureSampleFormat::Float32
    } else if unsafe {
        audio_client.Initialize(
            AUDCLNT_SHAREMODE_SHARED,
            fallback_flags,
            1_000_000,
            0,
            &wfx_float,
            None,
        )
    }
    .is_ok()
    {
        CaptureSampleFormat::Float32
    } else {
        unsafe {
            audio_client.Initialize(
                AUDCLNT_SHAREMODE_SHARED,
                fallback_flags,
                1_000_000,
                0,
                &wfx_pcm16,
                None,
            )?;
        }
        CaptureSampleFormat::Pcm16
    };

    let capture_event = OwnedHandle::create_event(false)?;
    unsafe {
        audio_client.SetEventHandle(capture_event.raw())?;
    }

    Ok(Some((audio_client, capture_event, sample_format)))
}

fn push_framed_bytes(queue: &BoundedAudioQueue, accum: &mut Vec<u8>, stop: &AtomicBool) -> bool {
    let mut offset = 0usize;
    while accum.len() - offset >= PCM_CHUNK_BYTES {
        let chunk = accum[offset..offset + PCM_CHUNK_BYTES].to_vec();
        offset += PCM_CHUNK_BYTES;
        if !queue.push_nonblocking(chunk) {
            stop.store(true, Ordering::Release);
            return false;
        }
    }
    if offset > 0 {
        accum.drain(..offset);
    }
    true
}

fn run_capture(
    mode: CaptureMode,
    stop: Arc<AtomicBool>,
    stop_event: Arc<OwnedHandle>,
) -> Result<()> {
    disable_eco_qos();
    let _mmcss_guard = MmcssGuard::register_pro_audio();
    unsafe {
        if _mmcss_guard.is_none() {
            let _ = SetThreadPriority(GetCurrentThread(), THREAD_PRIORITY_ABOVE_NORMAL);
        }
        CoInitializeEx(None, COINIT_MULTITHREADED).ok()?;
    }

    let queue = Arc::new(BoundedAudioQueue::new(MAX_QUEUE_CHUNKS));
    let writer_queue = Arc::clone(&queue);
    let writer_stop = Arc::clone(&stop);
    let writer_stop_event = Arc::clone(&stop_event);

    let writer_handle = thread::spawn(move || {
        let stdout = io::stdout();
        let mut out = BufWriter::with_capacity(16384, stdout.lock());
        while let Some(chunk) = writer_queue.pop_blocking() {
            if out.write_all(&chunk).is_err() || out.flush().is_err() {
                writer_stop.store(true, Ordering::Release);
                writer_stop_event.signal();
                writer_queue.close();
                break;
            }
        }
        let _ = out.flush();
    });

    let result = (|| -> Result<()> {
        let (target_pid, loopback_mode) = match mode {
            CaptureMode::ExcludePid(pid) => {
                (pid, PROCESS_LOOPBACK_MODE_EXCLUDE_TARGET_PROCESS_TREE)
            }
            CaptureMode::IncludePid(pid) => {
                (pid, PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE)
            }
        };

        let mut ready_emitted = false;
        let mut consecutive_reinits: u32 = 0;
        let mut pcm_accum: Vec<u8> = Vec::with_capacity(PCM_CHUNK_BYTES * 4);
        let silence_chunk = vec![0u8; PCM_CHUNK_BYTES];

        while !stop.load(Ordering::Acquire) {
            let activated =
                match activate_and_initialize_client(target_pid, loopback_mode, &stop_event) {
                    Ok(Some(v)) => v,
                    Ok(None) => break, // stop_event signaled
                    Err(err) if ready_emitted && is_recoverable_device_error(&err) => {
                        consecutive_reinits += 1;
                        if consecutive_reinits > MAX_REINIT_ATTEMPTS {
                            return Err(Error::new(
                                AUDCLNT_E_DEVICE_INVALIDATED,
                                "WASAPI device invalidated (max reinit attempts reached)",
                            ));
                        }
                        eprintln!(
                            "STATUS: DEVICE_INVALIDATED reinit={}/{}",
                            consecutive_reinits, MAX_REINIT_ATTEMPTS
                        );
                        let wait_handles = [stop_event.raw()];
                        let w = unsafe { WaitForMultipleObjects(&wait_handles, false, 250) };
                        if w == WAIT_OBJECT_0 {
                            break;
                        }
                        continue;
                    }
                    Err(err) => return Err(err),
                };

            let (audio_client, capture_event, sample_format) = activated;
            let capture_client: IAudioCaptureClient = unsafe { audio_client.GetService()? };
            unsafe {
                audio_client.Start()?;
            }
            let _stop_guard = AudioClientGuard(&audio_client);

            if !ready_emitted {
                ready_emitted = true;
                let fmt_label = match sample_format {
                    CaptureSampleFormat::Float32 => "f32->s16le",
                    CaptureSampleFormat::Pcm16 => "s16le",
                };
                eprintln!(
                    "READY {} {} s16le pid={} src={}",
                    SAMPLE_RATE, CHANNELS, target_pid, fmt_label
                );
            } else {
                eprintln!("STATUS: REINIT_OK pid={}", target_pid);
            }

            let session_started = Instant::now();
            let mut last_audio_emit = Instant::now();
            let mut last_discontinuity_log: Option<Instant> = None;
            let loop_handles = [capture_event.raw(), stop_event.raw()];
            let mut needs_reinit = false;

            while !stop.load(Ordering::Acquire) {
                if consecutive_reinits > 0
                    && session_started.elapsed() >= Duration::from_secs(10)
                {
                    consecutive_reinits = 0;
                }

                let wait_res = unsafe { WaitForMultipleObjects(&loop_handles, false, 20) };
                if wait_res == WAIT_EVENT(WAIT_OBJECT_0.0 + 1) {
                    break;
                }
                if wait_res != WAIT_OBJECT_0 {
                    // Emit paced 20ms silence frames during app silence so renderer ring buffer stays primed
                    if last_audio_emit.elapsed() >= Duration::from_millis(20) {
                        if !queue.push_nonblocking(silence_chunk.clone()) {
                            stop.store(true, Ordering::Release);
                            break;
                        }
                        last_audio_emit = Instant::now();
                    }
                    continue;
                }

                loop {
                    let next_len = match unsafe { capture_client.GetNextPacketSize() } {
                        Ok(n) => n,
                        Err(err) if is_recoverable_device_error(&err) => {
                            needs_reinit = true;
                            break;
                        }
                        Err(err) => return Err(err),
                    };
                    if next_len == 0 {
                        break;
                    }

                    let mut data_ptr = std::ptr::null_mut();
                    let mut num_frames = 0u32;
                    let mut flags = 0u32;

                    if let Err(err) = unsafe {
                        capture_client.GetBuffer(
                            &mut data_ptr,
                            &mut num_frames,
                            &mut flags,
                            None,
                            None,
                        )
                    } {
                        if is_recoverable_device_error(&err) {
                            needs_reinit = true;
                            break;
                        }
                        return Err(err);
                    }

                    if num_frames > MAX_CAPTURE_FRAMES {
                        unsafe {
                            let _ = capture_client.ReleaseBuffer(num_frames);
                        }
                        return Err(Error::new(
                            E_FAIL,
                            "WASAPI returned unexpected frame count exceeding 1s buffer bound",
                        ));
                    }

                    if (flags & (AUDCLNT_BUFFERFLAGS_DATA_DISCONTINUITY.0 as u32)) != 0 {
                        let should_log = last_discontinuity_log
                            .map(|t| t.elapsed() >= Duration::from_secs(5))
                            .unwrap_or(true);
                        if should_log {
                            last_discontinuity_log = Some(Instant::now());
                            eprintln!("STATUS: DATA_DISCONTINUITY");
                        }
                    }

                    let frames = num_frames as usize;
                    if frames > 0 {
                        let silent = (flags & (AUDCLNT_BUFFERFLAGS_SILENT.0 as u32)) != 0
                            || data_ptr.is_null();
                        if silent {
                            pcm_accum.resize(pcm_accum.len() + frames * 4, 0);
                        } else {
                            match sample_format {
                                CaptureSampleFormat::Float32 => {
                                    let sample_count = frames * (CHANNELS as usize);
                                    let f32_slice = unsafe {
                                        std::slice::from_raw_parts(
                                            data_ptr as *const f32,
                                            sample_count,
                                        )
                                    };
                                    convert_f32_stereo_to_s16le(f32_slice, &mut pcm_accum);
                                }
                                CaptureSampleFormat::Pcm16 => {
                                    let byte_len = frames * 4;
                                    let slice =
                                        unsafe { std::slice::from_raw_parts(data_ptr, byte_len) };
                                    pcm_accum.extend_from_slice(slice);
                                }
                            }
                        }
                    }

                    unsafe {
                        let _ = capture_client.ReleaseBuffer(num_frames);
                    }

                    if !push_framed_bytes(&queue, &mut pcm_accum, &stop) {
                        break;
                    }
                    last_audio_emit = Instant::now();
                }

                if needs_reinit {
                    consecutive_reinits += 1;
                    if consecutive_reinits > MAX_REINIT_ATTEMPTS {
                        return Err(Error::new(
                            AUDCLNT_E_DEVICE_INVALIDATED,
                            "WASAPI device invalidated (max reinit attempts reached)",
                        ));
                    }
                    eprintln!(
                        "STATUS: DEVICE_INVALIDATED reinit={}/{}",
                        consecutive_reinits, MAX_REINIT_ATTEMPTS
                    );
                    pcm_accum.clear();
                    break;
                }
            }

            if !needs_reinit {
                break;
            }

            // Brief cancellable pause before re-activating WASAPI on the new default device
            let wait_handles = [stop_event.raw()];
            let w = unsafe { WaitForMultipleObjects(&wait_handles, false, 250) };
            if w == WAIT_OBJECT_0 {
                break;
            }
        }

        Ok(())
    })();

    queue.close();
    let _ = writer_handle.join();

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

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn soft_limiter_is_linear_below_knee_and_smooth_above() {
        assert_eq!(soft_limit_f32_to_i16(0.0), 0);
        assert_eq!(soft_limit_f32_to_i16(0.5), 16384);
        assert_eq!(soft_limit_f32_to_i16(-0.5), -16384);
        assert_eq!(soft_limit_f32_to_i16(f32::NAN), 0);
        assert_eq!(soft_limit_f32_to_i16(f32::INFINITY), 0);
        assert_eq!(soft_limit_f32_to_i16(f32::NEG_INFINITY), 0);

        let a = soft_limit_f32_to_i16(0.9);
        let b = soft_limit_f32_to_i16(1.2);
        let c = soft_limit_f32_to_i16(5.0);
        assert!(a < b && b <= c && c > 32000);
        assert_eq!(soft_limit_f32_to_i16(-1.2), -b);
    }

    #[test]
    fn convert_f32_to_s16le_produces_expected_bytes() {
        let mut out = Vec::new();
        convert_f32_stereo_to_s16le(&[0.0, 0.5, -0.5, 0.0], &mut out);
        assert_eq!(out.len(), 8);
        assert_eq!(i16::from_le_bytes([out[0], out[1]]), 0);
        assert_eq!(i16::from_le_bytes([out[2], out[3]]), 16384);
        assert_eq!(i16::from_le_bytes([out[4], out[5]]), -16384);
        assert_eq!(i16::from_le_bytes([out[6], out[7]]), 0);
    }

    #[test]
    fn bounded_audio_queue_drops_oldest_on_overflow() {
        let q = BoundedAudioQueue::new(2);
        assert!(q.push_nonblocking(vec![1]));
        assert!(q.push_nonblocking(vec![2]));
        assert!(q.push_nonblocking(vec![3]));
        assert_eq!(q.dropped_count(), 1);
        assert_eq!(q.pop_blocking(), Some(vec![2]));
        assert_eq!(q.pop_blocking(), Some(vec![3]));
        q.close();
        assert_eq!(q.pop_blocking(), None);
        assert!(!q.push_nonblocking(vec![4]));
    }

    #[test]
    fn parse_args_validates_flags_and_pid() {
        let ok_ex = parse_args_from(&[
            "runacast-audio".into(),
            "--exclude-pid".into(),
            "1234".into(),
        ]);
        assert_eq!(ok_ex, Ok(CaptureMode::ExcludePid(1234)));

        let ok_in = parse_args_from(&[
            "runacast-audio".into(),
            "--include-pid".into(),
            "5678".into(),
        ]);
        assert_eq!(ok_in, Ok(CaptureMode::IncludePid(5678)));

        assert!(parse_args_from(&["runacast-audio".into(), "--exclude-pid".into(), "0".into()]).is_err());
        assert!(parse_args_from(&["runacast-audio".into(), "--bogus".into(), "12".into()]).is_err());
        assert!(parse_args_from(&[
            "runacast-audio".into(),
            "--exclude-pid".into(),
            "12".into(),
            "extra".into()
        ])
        .is_err());
    }
}
