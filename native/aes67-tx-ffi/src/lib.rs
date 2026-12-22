//! C ABI bridge used by MiruPlay's `ao_aes67.c`. No audio policy lives here:
//! the bridge only validates a flat configuration, owns `aes67_tx::Sender`,
//! and copies PCM into its bounded ring. All audio DSP stays inside mpv.

use aes67_tx::{Config, Error, EventKind, Sender, rtp::Encoding};
use std::{
    ffi::{CStr, c_char},
    net::Ipv4Addr,
    panic::{AssertUnwindSafe, catch_unwind},
    ptr,
    time::Duration,
};

pub const ABI_VERSION: u32 = 3;
pub const OK: i32 = 0;
pub const ERR_ARGUMENT: i32 = -1;
pub const ERR_CONFIG: i32 = -2;
pub const ERR_INVALID_STATE: i32 = -3;
pub const ERR_IO: i32 = -4;
pub const ERR_LOCK_TIMEOUT: i32 = -5;
pub const ERR_QUEUE_FULL: i32 = -6;
pub const ERR_WORKER_FAILED: i32 = -7;
pub const ERR_JOIN_TIMEOUT: i32 = -8;
pub const ERR_BUFFER_TOO_SMALL: i32 = -9;
pub const ERR_TIMESTAMPING_UNAVAILABLE: i32 = -10;
pub const ERR_PANIC: i32 = -11;
pub const ERR_OTHER: i32 = -12;

pub const LAYOUT_MONO: u32 = 1;
pub const LAYOUT_STEREO: u32 = 2;
pub const LAYOUT_51: u32 = 6;
pub const LAYOUT_71: u32 = 8;

#[repr(C)]
pub struct Aes67TxSender {
    inner: Sender,
}

#[repr(C)]
#[derive(Clone, Copy)]
pub struct Aes67TxConfig {
    pub struct_size: u32,
    pub abi_version: u32,
    pub name: *const c_char,
    pub layout: u32,
    pub interface_ipv4: *const c_char,
    pub destination_ipv4: *const c_char,
    pub port: u32,
    pub ttl: u32,
    pub encoding: u32,
    pub packet_time_us: u32,
    pub sap: u32,
    pub sap_interval_ms: u32,
    pub lock_timeout_ms: u32,
    pub ptp_domain: u32,
    pub payload_type: u32,
    pub channel_count: u32,
    pub channel_labels: *const *const c_char,
    pub channel_label_count: u32,
}

#[repr(C)]
#[derive(Default)]
pub struct Aes67TxCounters {
    pub struct_size: u32,
    pub locked: u32,
    pub timestamping: u32,
    pub packets: u64,
    pub silent: u64,
    pub dropped: u64,
    pub late: u64,
    pub errors: u64,
    pub bytes: u64,
    pub offset_ns: f64,
    pub rate_ppm: f64,
    pub fit_rms_ns: f64,
    pub resyncs: u64,
    pub queued_frames: u64,
    pub capacity_frames: u64,
}

struct Layout {
    inputs: usize,
    map: Option<Vec<usize>>,
    labels: Vec<String>,
}

fn layout(value: u32) -> Option<Layout> {
    let owned = |values: &[&str]| values.iter().map(|v| (*v).to_owned()).collect();
    match value {
        LAYOUT_MONO => Some(Layout { inputs: 1, map: None, labels: owned(&["M"]) }),
        LAYOUT_STEREO => Some(Layout { inputs: 2, map: None, labels: owned(&["L", "R"]) }),
        LAYOUT_51 => Some(Layout {
            inputs: 6,
            map: None,
            labels: owned(&["L", "R", "C", "LFE", "Ls", "Rs"]),
        }),
        // mpv's native 7.1 order is FL,FR,FC,LFE,BL,BR,SL,SR. aes67-tx's
        // standard 7.1 order is L,R,C,LFE,Ls,Rs,Lrs,Rrs. Feed mpv's side
        // pair as Ls/Rs and its back pair as Lrs/Rrs so the SDP describes
        // the actual speaker positions instead of relying on channel count.
        LAYOUT_71 => Some(Layout {
            inputs: 8,
            map: Some(vec![0, 1, 2, 3, 6, 7, 4, 5]),
            labels: owned(&["L", "R", "C", "LFE", "Ls", "Rs", "Lrs", "Rrs"]),
        }),
        _ => None,
    }
}

/// Resolves the channel list for ABI 3. `channel_count == 0` keeps the legacy
/// preset selection through `layout`. A nonzero count is authoritative: it may
/// reuse a standard preset when no explicit labels are given, otherwise it
/// carries its own SDP labels (the renderer's speaker layout, up to 64).
fn resolve_layout(raw: &Aes67TxConfig) -> Result<Layout, String> {
    let count = raw.channel_count;
    if count == 0 {
        return layout(raw.layout).ok_or_else(|| format!("unsupported channel layout {}", raw.layout));
    }
    if !(1..=64).contains(&count) {
        return Err(format!("channel_count must be in 1..=64, got {count}"));
    }
    if raw.channel_label_count == 0 {
        if let Some(preset) = layout(count) {
            return Ok(preset);
        }
        return Ok(Layout {
            inputs: count as usize,
            map: None,
            labels: (1..=count).map(|index| format!("CH{index}")).collect(),
        });
    }
    if raw.channel_label_count != count {
        return Err(format!(
            "channel_label_count {} does not match channel_count {count}",
            raw.channel_label_count
        ));
    }
    if raw.channel_labels.is_null() {
        return Err("channel_labels is NULL".to_owned());
    }
    let pointers = unsafe { std::slice::from_raw_parts(raw.channel_labels, count as usize) };
    let mut labels = Vec::with_capacity(count as usize);
    for pointer in pointers {
        if pointer.is_null() {
            return Err("channel_labels contains NULL".to_owned());
        }
        let bytes = unsafe { CStr::from_ptr(*pointer) }.to_bytes();
        if bytes.is_empty() || bytes.len() > 47 {
            return Err("channel label must be 1..=47 bytes".to_owned());
        }
        let label = std::str::from_utf8(bytes).map_err(|_| "channel label is not UTF-8".to_owned())?;
        if label.chars().any(|c| c == ',' || c.is_control()) {
            return Err("channel label must not contain commas or control characters".to_owned());
        }
        labels.push(label.to_owned());
    }
    Ok(Layout { inputs: count as usize, map: None, labels })
}

fn error_code(error: &Error) -> i32 {
    match error {
        Error::Config(_) => ERR_CONFIG,
        Error::InvalidState => ERR_INVALID_STATE,
        Error::InvalidArgument => ERR_ARGUMENT,
        Error::Io => ERR_IO,
        Error::TimestampingUnavailable => ERR_TIMESTAMPING_UNAVAILABLE,
        Error::LockTimeout => ERR_LOCK_TIMEOUT,
        Error::JoinTimeout => ERR_JOIN_TIMEOUT,
        Error::QueueFull => ERR_QUEUE_FULL,
        Error::WorkerFailed => ERR_WORKER_FAILED,
        Error::BufferTooSmall => ERR_BUFFER_TOO_SMALL,
        Error::Other(_) => ERR_OTHER,
    }
}

unsafe fn write_error(buffer: *mut c_char, capacity: usize, message: &str) {
    if buffer.is_null() || capacity == 0 {
        return;
    }
    let bytes = message.as_bytes();
    let mut length = bytes.len().min(capacity - 1);
    while !message.is_char_boundary(length) {
        length -= 1;
    }
    unsafe {
        ptr::copy_nonoverlapping(bytes.as_ptr(), buffer.cast::<u8>(), length);
        ptr::write(buffer.add(length), 0);
    }
}

unsafe fn read_string<'a>(value: *const c_char) -> Result<&'a str, String> {
    if value.is_null() {
        return Err("required string is NULL".to_owned());
    }
    unsafe { CStr::from_ptr(value) }
        .to_str()
        .map_err(|_| "string is not valid UTF-8".to_owned())
}

fn parse_ipv4(value: &str, field: &str) -> Result<Ipv4Addr, String> {
    value
        .parse::<Ipv4Addr>()
        .map_err(|_| format!("{field} must be an IPv4 address, got {value:?}"))
}

fn build_config(raw: &Aes67TxConfig) -> Result<Config, String> {
    if raw.abi_version != ABI_VERSION {
        return Err(format!("unsupported ABI version {}", raw.abi_version));
    }
    if raw.struct_size as usize != std::mem::size_of::<Aes67TxConfig>() {
        return Err(format!("unexpected config size {}", raw.struct_size));
    }
    let layout = resolve_layout(raw)?;
    let name = if raw.name.is_null() {
        "MiruPlay".to_owned()
    } else {
        unsafe { read_string(raw.name) }?.to_owned()
    };
    let interface = parse_ipv4(unsafe { read_string(raw.interface_ipv4) }?, "interface")?;
    let destination = parse_ipv4(unsafe { read_string(raw.destination_ipv4) }?, "destination")?;
    if interface.is_unspecified() || interface.is_multicast() || interface.is_broadcast() {
        return Err("interface must be a local unicast IPv4 address".to_owned());
    }
    if destination.is_unspecified() || destination.is_broadcast() {
        return Err("destination must not be unspecified or broadcast".to_owned());
    }
    let port = u16::try_from(raw.port).map_err(|_| "RTP port must be even and in 1024..=65534".to_owned())?;
    if !(1024..=65534).contains(&port) || !port.is_multiple_of(2) {
        return Err("RTP port must be even and in 1024..=65534".to_owned());
    }
    let ttl = u8::try_from(raw.ttl).map_err(|_| "TTL must be in 1..=255".to_owned())?;
    if ttl == 0 {
        return Err("TTL must be in 1..=255".to_owned());
    }
    let encoding = match raw.encoding {
        0 => Encoding::L24,
        1 => Encoding::L16,
        other => return Err(format!("unsupported encoding {other}")),
    };
    let sap_interval_ms = raw.sap_interval_ms;
    if !(1_000..=300_000).contains(&sap_interval_ms) {
        return Err("SAP interval must be in 1000..=300000 ms".to_owned());
    }
    let lock_timeout_ms = raw.lock_timeout_ms;
    if !(100..=120_000).contains(&lock_timeout_ms) {
        return Err("PTP lock timeout must be in 100..=120000 ms".to_owned());
    }
    if raw.packet_time_us != 1_000 && raw.packet_time_us != 4_000 {
        return Err("packet time must be 1000 or 4000 us".to_owned());
    }
    // AES67-2023 Annex A Table A.1 limits PTP domains to 0..=127, even
    // though the IEEE 1588 wire field is eight bits wide.
    let ptp_domain = u8::try_from(raw.ptp_domain)
        .ok()
        .filter(|domain| *domain <= 127)
        .ok_or_else(|| "PTP domain must be in 0..=127".to_owned())?;
    let payload_type = u8::try_from(raw.payload_type).map_err(|_| "RTP payload type must be in 96..=127".to_owned())?;
    if !(96..=127).contains(&payload_type) {
        return Err("RTP payload type must be in 96..=127".to_owned());
    }
    let mut config = Config::new(layout.inputs);
    config.name = name;
    config.inputs = Some(layout.inputs);
    config.channel_map = layout.map;
    config.labels = Some(layout.labels);
    config.interface = interface;
    config.destination = destination;
    config.port = port;
    config.ttl = ttl;
    config.encoding = encoding;
    config.packet_time_us = raw.packet_time_us;
    // Dynamic RTP payload type is a caller policy, not a bridge constant.
    // MiruPlay defaults it to 97 because OpenAES67 rx expects that value;
    // SDP and RTP headers both use this same field.
    config.payload_type = payload_type;
    config.sap = raw.sap != 0;
    config.sap_interval_ms = sap_interval_ms;
    config.lock_timeout_ms = lock_timeout_ms;
    config.ptp.domain = ptp_domain;
    Ok(config)
}

#[unsafe(no_mangle)]
pub extern "C" fn aes67_tx_abi_version() -> u32 {
    ABI_VERSION
}

/// Starts a sender, blocking until PTP lock or timeout.
///
/// # Safety
/// `raw` must point to a readable initialized `Aes67TxConfig` or be NULL. `out`
/// must be writable; `error_buffer` must be writable for `error_capacity` bytes
/// (or NULL with zero capacity).
#[unsafe(no_mangle)]
pub unsafe extern "C" fn aes67_tx_sender_create(
    raw: *const Aes67TxConfig,
    out: *mut *mut Aes67TxSender,
    error_buffer: *mut c_char,
    error_capacity: usize,
) -> i32 {
    let result = catch_unwind(AssertUnwindSafe(|| {
        if out.is_null() {
            return ERR_ARGUMENT;
        }
        unsafe { *out = ptr::null_mut() };
        if raw.is_null() {
            unsafe { write_error(error_buffer, error_capacity, "config is NULL") };
            return ERR_ARGUMENT;
        }
        let raw = unsafe { &*raw };
        let config = match build_config(raw) {
            Ok(config) => config,
            Err(message) => {
                unsafe { write_error(error_buffer, error_capacity, &message) };
                return ERR_CONFIG;
            }
        };
        if let Err(error) = config.validate() {
            unsafe { write_error(error_buffer, error_capacity, &format!("invalid configuration: {error}")) };
            return ERR_CONFIG;
        }
        match Sender::new(config) {
            Ok(sender) => {
                unsafe { *out = Box::into_raw(Box::new(Aes67TxSender { inner: sender })) };
                OK
            }
            Err(error) => {
                unsafe { write_error(error_buffer, error_capacity, &error.to_string()) };
                error_code(&error)
            }
        }
    }));
    result.unwrap_or_else(|_| {
        unsafe { write_error(error_buffer, error_capacity, "panic in aes67-tx bridge") };
        ERR_PANIC
    })
}

/// Submits a block on the continuous host frame timeline.
///
/// # Safety
/// `sender` must be a live handle from `aes67_tx_sender_create`. `pcm` must
/// point to at least `frames * input_channels` readable floats.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn aes67_tx_sender_submit(
    sender: *mut Aes67TxSender,
    first_frame: u64,
    pcm: *const f32,
    frames: usize,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if sender.is_null() || pcm.is_null() || frames == 0 {
            return ERR_ARGUMENT;
        }
        let sender = unsafe { &*sender };
        let Some(samples) = frames.checked_mul(sender.inner.input_channels()) else {
            return ERR_ARGUMENT;
        };
        if samples > isize::MAX as usize {
            return ERR_ARGUMENT;
        }
        let pcm = unsafe { std::slice::from_raw_parts(pcm, samples) };
        match sender.inner.submit(first_frame, pcm) {
            Ok(()) => OK,
            Err(error) => error_code(&error),
        }
    }))
    .unwrap_or(ERR_PANIC)
}

/// Pops a lifecycle event.
///
/// # Safety
/// `sender` must be a live handle and `kind`, `code`, `detail` must be writable.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn aes67_tx_sender_poll_event(
    sender: *mut Aes67TxSender,
    kind: *mut u32,
    code: *mut i32,
    detail: *mut i32,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if sender.is_null() || kind.is_null() || code.is_null() || detail.is_null() {
            return ERR_ARGUMENT;
        }
        let sender = unsafe { &*sender };
        let Some(event) = sender.inner.poll_event() else {
            return 0;
        };
        let kind_value = match event.kind {
            EventKind::Started => 1,
            EventKind::SenderExited => 2,
            EventKind::StopComplete => 3,
            EventKind::PtpLost => 4,
        };
        unsafe {
            *kind = kind_value;
            *code = event.code;
            *detail = event.detail;
        }
        1
    }))
    .unwrap_or(ERR_PANIC)
}

/// Copies the current SDP into the caller's buffer.
///
/// # Safety
/// `sender` must be live, `length` writable. If `buffer` is non-NULL it must be
/// writable for the capacity stored in `*length` bytes.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn aes67_tx_sender_sdp(
    sender: *mut Aes67TxSender,
    flow: u32,
    buffer: *mut c_char,
    length: *mut usize,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if sender.is_null() || length.is_null() {
            return ERR_ARGUMENT;
        }
        let sender = unsafe { &*sender };
        let Some(text) = sender.inner.sdp(flow as usize) else {
            return ERR_INVALID_STATE;
        };
        let Some(required) = text.len().checked_add(1) else {
            return ERR_OTHER;
        };
        let capacity = unsafe { *length };
        unsafe { *length = required };
        if buffer.is_null() || capacity < required {
            return ERR_BUFFER_TOO_SMALL;
        }
        unsafe {
            ptr::copy_nonoverlapping(text.as_ptr(), buffer.cast::<u8>(), text.len());
            ptr::write(buffer.add(text.len()), 0);
            *length = text.len();
        }
        OK
    }))
    .unwrap_or(ERR_PANIC)
}

/// Copies a diagnostic counter snapshot.
///
/// # Safety
/// `sender` must be live and `out` must be writable for `Aes67TxCounters`.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn aes67_tx_sender_counters(
    sender: *mut Aes67TxSender,
    out: *mut Aes67TxCounters,
) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if sender.is_null() || out.is_null() {
            return ERR_ARGUMENT;
        }
        let sender = unsafe { &*sender };
        let counters = sender.inner.counters();
        let ring = sender.inner.ring_stats();
        let value = Aes67TxCounters {
            struct_size: std::mem::size_of::<Aes67TxCounters>() as u32,
            locked: counters.locked,
            timestamping: counters.timestamping,
            packets: counters.packets,
            silent: counters.silent,
            dropped: counters.dropped,
            late: counters.late,
            errors: counters.errors,
            bytes: counters.bytes,
            offset_ns: counters.offset_ns,
            rate_ppm: counters.rate_ppm,
            fit_rms_ns: counters.fit_rms_ns,
            resyncs: ring.map_or(0, |r| r.resyncs),
            queued_frames: ring.map_or(0, |r| r.queued_frames),
            capacity_frames: ring.map_or(0, |r| r.capacity_frames),
        };
        unsafe { ptr::write(out, value) };
        OK
    }))
    .unwrap_or(ERR_PANIC)
}

/// Stops the sender worker.
///
/// # Safety
/// `sender` must be live and not concurrently accessed as mutable; stop
/// feeding it before this call. A JOIN_TIMEOUT result leaves the handle live.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn aes67_tx_sender_stop(sender: *mut Aes67TxSender, timeout_ms: u32) -> i32 {
    catch_unwind(AssertUnwindSafe(|| {
        if sender.is_null() {
            return ERR_ARGUMENT;
        }
        let sender = unsafe { &mut *sender };
        match sender.inner.stop(Duration::from_millis(u64::from(timeout_ms))) {
            Ok(()) => OK,
            Err(error) => error_code(&error),
        }
    }))
    .unwrap_or(ERR_PANIC)
}

/// Destroys a sender handle. NULL is ignored.
///
/// # Safety
/// `sender` must have been returned by `aes67_tx_sender_create` and not already
/// destroyed; no other reference may be in use.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn aes67_tx_sender_destroy(sender: *mut Aes67TxSender) {
    if sender.is_null() {
        return;
    }
    let _ = catch_unwind(AssertUnwindSafe(|| unsafe { drop(Box::from_raw(sender)) }));
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::ffi::CString;

    fn raw(name: *const c_char, interface: *const c_char, destination: *const c_char) -> Aes67TxConfig {
        Aes67TxConfig {
            struct_size: std::mem::size_of::<Aes67TxConfig>() as u32,
            abi_version: ABI_VERSION,
            name,
            layout: LAYOUT_71,
            interface_ipv4: interface,
            destination_ipv4: destination,
            port: 5004,
            ttl: 32,
            encoding: 0,
            packet_time_us: 1000,
            sap: 0,
            sap_interval_ms: 30_000,
            lock_timeout_ms: 8000,
            ptp_domain: 0,
            payload_type: 97,
            channel_count: 0,
            channel_labels: std::ptr::null(),
            channel_label_count: 0,
        }
    }

    #[test]
    fn abi_version_is_stable() {
        assert_eq!(aes67_tx_abi_version(), 3);
    }

    #[test]
    fn standard_layouts_have_explicit_speaker_labels() {
        assert_eq!(layout(LAYOUT_MONO).unwrap().labels, ["M"]);
        assert_eq!(layout(LAYOUT_STEREO).unwrap().labels, ["L", "R"]);
        assert_eq!(layout(LAYOUT_51).unwrap().labels, ["L", "R", "C", "LFE", "Ls", "Rs"]);
        let surround = layout(LAYOUT_71).unwrap();
        assert_eq!(surround.labels, ["L", "R", "C", "LFE", "Ls", "Rs", "Lrs", "Rrs"]);
        assert_eq!(surround.map, Some(vec![0, 1, 2, 3, 6, 7, 4, 5]));
        assert!(layout(4).is_none());
    }

    #[test]
    fn config_keeps_sender_policy_and_reorders_71() {
        let name = CString::new("MiruPlay Test").unwrap();
        let interface = CString::new("192.168.10.20").unwrap();
        let destination = CString::new("239.69.0.1").unwrap();
        let config = build_config(&raw(name.as_ptr(), interface.as_ptr(), destination.as_ptr())).unwrap();
        assert_eq!(config.name, "MiruPlay Test");
        assert_eq!(config.channels, 8);
        assert_eq!(config.inputs, Some(8));
        assert_eq!(config.channel_map, Some(vec![0, 1, 2, 3, 6, 7, 4, 5]));
        assert_eq!(config.interface, Ipv4Addr::new(192, 168, 10, 20));
        assert_eq!(config.destination, Ipv4Addr::new(239, 69, 0, 1));
        assert_eq!(config.port, 5004);
        assert_eq!(config.packet_time_us, 1000);
        assert_eq!(config.payload_type, 97);
        assert!(!config.sap);
        assert_eq!(config.encoding, Encoding::L24);
        assert!(config.validate().is_ok());
    }

    #[test]
    fn payload_type_is_configurable_within_dynamic_range() {
        let name = CString::new("test").unwrap();
        let interface = CString::new("192.168.10.20").unwrap();
        let destination = CString::new("239.69.0.1").unwrap();
        let mut input = raw(name.as_ptr(), interface.as_ptr(), destination.as_ptr());
        input.payload_type = 96;
        assert_eq!(build_config(&input).unwrap().payload_type, 96);
        input.payload_type = 127;
        assert_eq!(build_config(&input).unwrap().payload_type, 127);
        input.payload_type = 95;
        assert!(build_config(&input).is_err());
        input.payload_type = 128;
        assert!(build_config(&input).is_err());
    }

    #[test]
    fn ptp_domain_matches_aes67_range() {
        let name = CString::new("test").unwrap();
        let interface = CString::new("192.168.10.20").unwrap();
        let destination = CString::new("239.69.0.1").unwrap();
        let mut input = raw(name.as_ptr(), interface.as_ptr(), destination.as_ptr());
        input.ptp_domain = 127;
        assert_eq!(build_config(&input).unwrap().ptp.domain, 127);
        input.ptp_domain = 128;
        assert!(build_config(&input).is_err());
        input.ptp_domain = 255;
        assert!(build_config(&input).is_err());
    }

    #[test]
    fn transport_ranges_match_aes67_tx_validation() {
        let name = CString::new("test").unwrap();
        let interface = CString::new("192.168.10.20").unwrap();
        let destination = CString::new("239.69.0.1").unwrap();
        let base = raw(name.as_ptr(), interface.as_ptr(), destination.as_ptr());
        let mut input = Aes67TxConfig { ..base };
        input.port = 5067;
        assert!(build_config(&input).is_err());
        input.port = 65535;
        assert!(build_config(&input).is_err());
        input = Aes67TxConfig { ..base };
        input.ttl = 0;
        assert!(build_config(&input).is_err());
        input.ttl = 256;
        assert!(build_config(&input).is_err());
        input = Aes67TxConfig { ..base };
        input.sap_interval_ms = 999;
        assert!(build_config(&input).is_err());
        input.sap_interval_ms = 300_001;
        assert!(build_config(&input).is_err());
        input.sap_interval_ms = 300_000;
        assert_eq!(build_config(&input).unwrap().sap_interval_ms, 300_000);
        input = Aes67TxConfig { ..base };
        input.lock_timeout_ms = 99;
        assert!(build_config(&input).is_err());
        input.lock_timeout_ms = 120_001;
        assert!(build_config(&input).is_err());
        input.lock_timeout_ms = 120_000;
        assert_eq!(build_config(&input).unwrap().lock_timeout_ms, 120_000);
        input = Aes67TxConfig { ..base };
        input.packet_time_us = 2_000;
        assert!(build_config(&input).is_err());
        input.packet_time_us = 4_000;
        let four_ms = build_config(&input).unwrap();
        assert_eq!(four_ms.packet_time_us, 4_000);
        assert!(four_ms.validate().is_ok(), "7.1 L24 at 4 ms is valid via automatic multi-flow planning");
    }

    #[test]
    fn unspecified_interface_is_rejected() {
        let name = CString::new("test").unwrap();
        let interface = CString::new("0.0.0.0").unwrap();
        let destination = CString::new("239.69.0.1").unwrap();
        assert!(build_config(&raw(name.as_ptr(), interface.as_ptr(), destination.as_ptr())).is_err());
    }

    #[test]
    fn arbitrary_channel_counts_up_to_64_use_generated_labels() {
        let name = CString::new("test").unwrap();
        let interface = CString::new("192.168.10.20").unwrap();
        let destination = CString::new("239.69.0.1").unwrap();
        let base = raw(name.as_ptr(), interface.as_ptr(), destination.as_ptr());
        let mut input = Aes67TxConfig { ..base };
        input.channel_count = 16;
        let config = build_config(&input).unwrap();
        assert_eq!(config.channels, 16);
        assert_eq!(config.inputs, Some(16));
        assert_eq!(config.channel_map, None);
        assert_eq!(config.labels.as_ref().unwrap().len(), 16);
        assert_eq!(config.labels.as_ref().unwrap()[0], "CH1");
        assert_eq!(config.labels.as_ref().unwrap()[15], "CH16");
        assert!(config.validate().is_ok());

        input.channel_count = 64;
        let wide = build_config(&input).unwrap();
        assert_eq!(wide.channels, 64);
        assert!(wide.validate().is_ok(), "64ch L24 at 1 ms fits the eight-flow ceiling");

        input.channel_count = 65;
        assert!(build_config(&input).is_err());
        input.channel_count = 0;
        assert!(build_config(&input).is_ok(), "zero keeps the legacy layout selector");
    }

    #[test]
    fn explicit_channel_labels_are_validated() {
        let name = CString::new("test").unwrap();
        let interface = CString::new("192.168.10.20").unwrap();
        let destination = CString::new("239.69.0.1").unwrap();
        let base = raw(name.as_ptr(), interface.as_ptr(), destination.as_ptr());
        let owned: Vec<CString> = (1..=16).map(|i| CString::new(format!("S{i}")).unwrap()).collect();
        let pointers: Vec<*const c_char> = owned.iter().map(|label| label.as_ptr()).collect();
        let mut input = Aes67TxConfig { ..base };
        input.channel_count = 16;
        input.channel_labels = pointers.as_ptr();
        input.channel_label_count = 16;
        let config = build_config(&input).unwrap();
        assert_eq!(config.labels.as_ref().unwrap()[15], "S16");
        assert!(config.validate().is_ok());

        input.channel_label_count = 15;
        assert!(build_config(&input).is_err());
        input.channel_label_count = 16;
        input.channel_labels = std::ptr::null();
        assert!(build_config(&input).is_err());

        let comma = CString::new("L,R").unwrap();
        let bad_pointers = vec![comma.as_ptr(); 16];
        input.channel_labels = bad_pointers.as_ptr();
        assert!(build_config(&input).is_err());

        let mut wide = Aes67TxConfig { ..base };
        wide.channel_count = 17;
        wide.packet_time_us = 4_000;
        let wide = build_config(&wide).unwrap();
        assert!(wide.validate().is_err(), "17ch L24 at 4 ms needs nine flows");
    }

    #[test]
    fn null_pointers_are_rejected_without_dereference() {
        let mut out = std::ptr::NonNull::<Aes67TxSender>::dangling().as_ptr();
        let code = unsafe { aes67_tx_sender_create(ptr::null(), &mut out, ptr::null_mut(), 0) };
        assert_eq!(code, ERR_ARGUMENT);
        assert!(out.is_null());
        assert_eq!(unsafe { aes67_tx_sender_submit(ptr::null_mut(), 0, ptr::null(), 480) }, ERR_ARGUMENT);
        assert_eq!(unsafe { aes67_tx_sender_sdp(ptr::null_mut(), 0, ptr::null_mut(), ptr::null_mut()) }, ERR_ARGUMENT);
    }
}
