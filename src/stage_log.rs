use crate::config::RedactionSet;
use chrono::{FixedOffset, SecondsFormat, Utc};
use std::path::{Path, PathBuf};
use std::time::Duration;
use tokio::fs::File;
use tokio::io::{AsyncWriteExt, BufWriter};
use tokio::sync::{mpsc, oneshot};

const CHANNEL_CAPACITY: usize = 128;
const MOSCOW_OFFSET_SECONDS: i32 = 3 * 60 * 60;

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum StreamKind {
    Stdout,
    Stderr,
}

impl StreamKind {
    const fn label(self) -> &'static str {
        match self {
            Self::Stdout => "STDOUT",
            Self::Stderr => "STDERR",
        }
    }
}

#[derive(Clone, Debug, Eq, PartialEq)]
pub enum ProcessStatus {
    Exited(i32),
    TimedOut,
    Cancelled,
    Terminated,
}

#[derive(Debug)]
pub enum StageLogEvent {
    Message {
        category: &'static str,
        message: String,
    },
    ProcessStarted {
        process: String,
        command: String,
        timeout: Duration,
    },
    Output {
        header: Option<String>,
        bytes: Vec<u8>,
        redacted: bool,
    },
    ProcessFinished {
        process: String,
        status: ProcessStatus,
        duration: Duration,
    },
    Flush {
        acknowledged: oneshot::Sender<Result<(), String>>,
    },
    Finish {
        outcome: String,
        acknowledged: oneshot::Sender<Result<(), String>>,
    },
}

#[derive(Clone)]
pub struct StageLogHandle {
    sender: mpsc::Sender<StageLogEvent>,
}

impl StageLogHandle {
    pub async fn message(
        &self,
        category: &'static str,
        message: impl Into<String>,
    ) -> Result<(), StageLogError> {
        self.send(StageLogEvent::Message {
            category,
            message: message.into(),
        })
        .await
    }

    pub async fn process_started(
        &self,
        process: impl Into<String>,
        command: impl Into<String>,
        timeout: Duration,
    ) -> Result<(), StageLogError> {
        self.send(StageLogEvent::ProcessStarted {
            process: process.into(),
            command: command.into(),
            timeout,
        })
        .await
    }

    pub async fn output(
        &self,
        process: impl Into<String>,
        stream: StreamKind,
        bytes: &[u8],
    ) -> Result<(), StageLogError> {
        if bytes.is_empty() {
            return Ok(());
        }
        self.send(StageLogEvent::Output {
            header: Some(format!("{}: {}", stream.label(), process.into())),
            bytes: bytes.to_vec(),
            redacted: false,
        })
        .await
    }

    pub(crate) async fn output_redacted(
        &self,
        process: impl Into<String>,
        stream: StreamKind,
        bytes: &[u8],
    ) -> Result<(), StageLogError> {
        if bytes.is_empty() {
            return Ok(());
        }
        self.send(StageLogEvent::Output {
            header: Some(format!("{}: {}", stream.label(), process.into())),
            bytes: bytes.to_vec(),
            redacted: true,
        })
        .await
    }

    pub async fn log_file_content(&self, bytes: &[u8]) -> Result<(), StageLogError> {
        if bytes.is_empty() {
            return Ok(());
        }
        self.send(StageLogEvent::Output {
            header: None,
            bytes: bytes.to_vec(),
            redacted: false,
        })
        .await
    }

    pub async fn process_finished(
        &self,
        process: impl Into<String>,
        status: ProcessStatus,
        duration: Duration,
    ) -> Result<(), StageLogError> {
        self.send(StageLogEvent::ProcessFinished {
            process: process.into(),
            status,
            duration,
        })
        .await
    }

    pub async fn flush(&self) -> Result<(), StageLogError> {
        let (send, receive) = oneshot::channel();
        self.send(StageLogEvent::Flush { acknowledged: send })
            .await?;
        receive
            .await
            .map_err(|_| StageLogError::WriterClosed)?
            .map_err(StageLogError::WriterFailure)
    }

    async fn send(&self, event: StageLogEvent) -> Result<(), StageLogError> {
        self.sender
            .send(event)
            .await
            .map_err(|_| StageLogError::WriterClosed)
    }
}

pub struct StageLogWriter {
    handle: StageLogHandle,
    join: tokio::task::JoinHandle<Result<(), StageLogError>>,
    started: std::time::Instant,
}

impl StageLogWriter {
    pub async fn open(path: PathBuf, redactions: RedactionSet) -> Result<Self, StageLogError> {
        let file = open_nofollow_append(&path).map_err(|source| StageLogError::Io {
            operation: "open",
            path: path.clone(),
            source,
        })?;
        Self::from_std_file(path, file, redactions)
    }

    pub(crate) fn from_std_file(
        path: PathBuf,
        file: std::fs::File,
        redactions: RedactionSet,
    ) -> Result<Self, StageLogError> {
        let file = File::from_std(file);
        let (sender, receiver) = mpsc::channel(CHANNEL_CAPACITY);
        let handle = StageLogHandle { sender };
        let join = tokio::spawn(run_writer(path, file, receiver, redactions));
        Ok(Self {
            handle,
            join,
            started: std::time::Instant::now(),
        })
    }

    pub fn handle(&self) -> StageLogHandle {
        self.handle.clone()
    }

    pub async fn finish(self, outcome: &str) -> Result<(), StageLogError> {
        self.handle
            .message(
                "ЭТАП",
                format!(
                    "Длительность: {}",
                    format_human_duration(self.started.elapsed())
                ),
            )
            .await?;
        let (send, receive) = oneshot::channel();
        self.handle
            .send(StageLogEvent::Finish {
                outcome: outcome.to_owned(),
                acknowledged: send,
            })
            .await?;
        receive
            .await
            .map_err(|_| StageLogError::WriterClosed)?
            .map_err(StageLogError::WriterFailure)?;
        self.join.await.map_err(StageLogError::Join)??;
        Ok(())
    }
}

fn open_nofollow_append(path: &Path) -> std::io::Result<std::fs::File> {
    let mut options = std::fs::OpenOptions::new();
    options.create(true).append(true);
    #[cfg(unix)]
    {
        use std::os::unix::fs::OpenOptionsExt;
        options.custom_flags(libc::O_NOFOLLOW);
    }
    #[cfg(windows)]
    {
        use std::os::windows::fs::OpenOptionsExt;
        use windows_sys::Win32::Storage::FileSystem::FILE_FLAG_OPEN_REPARSE_POINT;
        options.custom_flags(FILE_FLAG_OPEN_REPARSE_POINT);
    }
    let file = options.open(path)?;
    if !file.metadata()?.is_file() || file_has_multiple_links(&file)? {
        return Err(std::io::Error::other("stage log is not a regular file"));
    }
    Ok(file)
}

#[cfg(unix)]
fn file_has_multiple_links(file: &std::fs::File) -> std::io::Result<bool> {
    use std::os::unix::fs::MetadataExt;
    Ok(file.metadata()?.nlink() > 1)
}

#[cfg(windows)]
fn file_has_multiple_links(file: &std::fs::File) -> std::io::Result<bool> {
    use std::mem::zeroed;
    use std::os::windows::io::AsRawHandle;
    use windows_sys::Win32::Foundation::HANDLE;
    use windows_sys::Win32::Storage::FileSystem::{
        BY_HANDLE_FILE_INFORMATION, GetFileInformationByHandle,
    };
    let mut information: BY_HANDLE_FILE_INFORMATION = unsafe { zeroed() };
    let success =
        unsafe { GetFileInformationByHandle(file.as_raw_handle() as HANDLE, &mut information) };
    if success == 0 {
        return Err(std::io::Error::last_os_error());
    }
    Ok(information.nNumberOfLinks > 1)
}

async fn run_writer(
    path: PathBuf,
    file: File,
    mut receiver: mpsc::Receiver<StageLogEvent>,
    redactions: RedactionSet,
) -> Result<(), StageLogError> {
    let mut writer = BufWriter::new(file);
    let mut interval = tokio::time::interval(Duration::from_secs(1));
    interval.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Delay);
    let mut output = StreamingRedactor::new(redactions.clone());
    let mut active_output: Option<Option<String>> = None;
    let mut line_open = false;
    loop {
        tokio::select! {
            _ = interval.tick() => flush(&path, &mut writer).await?,
            event = receiver.recv() => {
                let Some(event) = event else {
                    flush_output(&path, &mut writer, &mut output, &mut line_open).await?;
                    flush(&path, &mut writer).await?;
                    return Ok(());
                };
                match event {
                    StageLogEvent::Output { header, bytes, redacted } => {
                        if active_output.as_ref() != Some(&header) {
                            flush_output(&path, &mut writer, &mut output, &mut line_open).await?;
                            ensure_line_boundary(&path, &mut writer, &mut line_open).await?;
                            if let Some(label) = &header {
                                let line = format!("--- {label} ---\n");
                                write_content(&path, &mut writer, line.as_bytes(), &mut line_open).await?;
                            }
                            active_output = Some(header);
                        }
                        if redacted {
                            flush_output(&path, &mut writer, &mut output, &mut line_open).await?;
                            write_content(&path, &mut writer, &bytes, &mut line_open).await?;
                        } else {
                            let safe = output.push(&bytes);
                            write_content(&path, &mut writer, safe.as_bytes(), &mut line_open).await?;
                        }
                    }
                    StageLogEvent::Finish { outcome, acknowledged } => {
                        let result = async {
                            flush_output(&path, &mut writer, &mut output, &mut line_open).await?;
                            write_structural(&path, &mut writer, &redactions, "ЭТАП", &format!("Конец: результат={}", localized_outcome(&outcome)), &mut line_open).await?;
                            flush(&path, &mut writer).await
                        }.await;
                        let message = result.as_ref().err().map(ToString::to_string);
                        let _ = acknowledged.send(message.map_or(Ok(()), Err));
                        result?;
                        return Ok(());
                    }
                    StageLogEvent::Flush { acknowledged } => {
                        let result = async {
                            flush_output(&path, &mut writer, &mut output, &mut line_open).await?;
                            flush(&path, &mut writer).await
                        }.await;
                        let message = result.as_ref().err().map(ToString::to_string);
                        let _ = acknowledged.send(message.map_or(Ok(()), Err));
                        result?;
                    }
                    other => {
                        flush_output(&path, &mut writer, &mut output, &mut line_open).await?;
                        active_output = None;
                        match other {
                            StageLogEvent::Message { category, message } => {
                                write_structural(&path, &mut writer, &redactions, category, &message, &mut line_open).await?;
                            }
                            StageLogEvent::ProcessStarted { process, command, timeout } => {
                                let limit = if timeout == Duration::MAX { "без ограничения".to_owned() } else { format_human_duration(timeout) };
                                let message = format!("Начало: {process}; таймаут={limit}");
                                write_structural(&path, &mut writer, &redactions, "ПРОЦЕСС", &message, &mut line_open).await?;
                                write_structural(&path, &mut writer, &redactions, "КОМАНДА", &command, &mut line_open).await?;
                            }
                            StageLogEvent::ProcessFinished { process, status, duration } => {
                                let status = match status {
                                    ProcessStatus::Exited(0) => "результат=успешно; код выхода=0".to_owned(),
                                    ProcessStatus::Exited(code) => format!("результат=ошибка; код выхода={code}"),
                                    ProcessStatus::TimedOut => "результат=таймаут".to_owned(),
                                    ProcessStatus::Cancelled => "результат=отменено".to_owned(),
                                    ProcessStatus::Terminated => "результат=принудительно остановлено".to_owned(),
                                };
                                let message = format!("Конец: {process}; {status}; длительность={}", format_human_duration(duration));
                                write_structural(&path, &mut writer, &redactions, "ПРОЦЕСС", &message, &mut line_open).await?;
                            }
                            StageLogEvent::Output { .. }
                            | StageLogEvent::Finish { .. }
                            | StageLogEvent::Flush { .. } => unreachable!(),
                        }
                        flush(&path, &mut writer).await?;
                    }
                }
            }
        }
    }
}

async fn write_structural(
    path: &Path,
    writer: &mut BufWriter<File>,
    redactions: &RedactionSet,
    category: &str,
    message: &str,
    line_open: &mut bool,
) -> Result<(), StageLogError> {
    let offset = FixedOffset::east_opt(MOSCOW_OFFSET_SECONDS).expect("valid Moscow offset");
    let timestamp = Utc::now()
        .with_timezone(&offset)
        .to_rfc3339_opts(SecondsFormat::Millis, false);
    let message = redact_structured(&redactions.redact(message));
    let line = format!("{timestamp} [{category}] {message}\n");
    ensure_line_boundary(path, writer, line_open).await?;
    write_content(path, writer, line.as_bytes(), line_open).await
}

async fn flush_output(
    path: &Path,
    writer: &mut BufWriter<File>,
    redactor: &mut StreamingRedactor,
    line_open: &mut bool,
) -> Result<(), StageLogError> {
    let safe = redactor.finish();
    write_content(path, writer, safe.as_bytes(), line_open).await
}

async fn ensure_line_boundary(
    path: &Path,
    writer: &mut BufWriter<File>,
    line_open: &mut bool,
) -> Result<(), StageLogError> {
    if *line_open {
        write_content(path, writer, b"\n", line_open).await?;
    }
    Ok(())
}

async fn write_content(
    path: &Path,
    writer: &mut BufWriter<File>,
    bytes: &[u8],
    line_open: &mut bool,
) -> Result<(), StageLogError> {
    write_all(path, writer, bytes).await?;
    if let Some(last) = bytes.last() {
        *line_open = *last != b'\n';
    }
    Ok(())
}

async fn write_all(
    path: &Path,
    writer: &mut BufWriter<File>,
    bytes: &[u8],
) -> Result<(), StageLogError> {
    writer
        .write_all(bytes)
        .await
        .map_err(|source| StageLogError::Io {
            operation: "write",
            path: path.to_path_buf(),
            source,
        })
}

async fn flush(path: &Path, writer: &mut BufWriter<File>) -> Result<(), StageLogError> {
    writer.flush().await.map_err(|source| StageLogError::Io {
        operation: "flush",
        path: path.to_path_buf(),
        source,
    })
}

pub(crate) fn format_human_duration(duration: Duration) -> String {
    let millis = duration.as_millis();
    if millis < 1000 {
        return format!("{millis} мс");
    }
    let hours = millis / 3_600_000;
    let minutes = millis / 60_000 % 60;
    let seconds = millis / 1000 % 60;
    let fraction = millis % 1000;
    let seconds = if fraction == 0 {
        format!("{seconds} с")
    } else {
        format!("{seconds},{fraction:03} с")
    };
    match (hours, minutes, seconds.as_str()) {
        (0, 0, seconds) => seconds.to_owned(),
        (0, minutes, "0 с") => format!("{minutes} мин"),
        (0, minutes, seconds) => format!("{minutes} мин {seconds}"),
        (hours, 0, "0 с") => format!("{hours} ч"),
        (hours, minutes, "0 с") => format!("{hours} ч {minutes} мин"),
        (hours, 0, seconds) => format!("{hours} ч {seconds}"),
        (hours, minutes, seconds) => format!("{hours} ч {minutes} мин {seconds}"),
    }
}

pub(crate) fn localized_outcome(outcome: &str) -> &str {
    match outcome {
        "succeeded" => "успешно",
        "test-failed" => "тесты не пройдены",
        "infra-failed" => "ошибка инфраструктуры",
        "cancelled" => "отменено",
        "skipped" => "пропущено",
        other => other,
    }
}

pub(crate) struct StreamingRedactor {
    redactions: RedactionSet,
    pending: Vec<u8>,
    retain: usize,
    registered_retain: usize,
    structured: StructuredStreamState,
}

#[derive(Default)]
struct StructuredStreamState {
    sensitive_value: bool,
}

impl StreamingRedactor {
    pub(crate) fn new(redactions: RedactionSet) -> Self {
        // Structured credentials are not necessarily present in RedactionSet. Keep a
        // bounded look-behind so keys such as `token=` and URL userinfo survive an OS
        // pipe chunk boundary. Complete lines can still be emitted immediately below.
        let registered_retain = redactions.longest_secret_bytes().saturating_sub(1);
        let retain = registered_retain.max(4096);
        Self {
            redactions,
            pending: Vec::new(),
            retain,
            registered_retain,
            structured: StructuredStreamState::default(),
        }
    }

    pub(crate) fn push(&mut self, bytes: &[u8]) -> String {
        self.pending.extend_from_slice(bytes);
        let complete_line = (self.registered_retain == 0)
            .then(|| self.pending.iter().rposition(|byte| *byte == b'\n'))
            .flatten()
            .map(|index| index + 1);
        if self.pending.len() <= self.retain && complete_line.is_none() {
            return String::new();
        }
        let proposed = complete_line.unwrap_or_else(|| self.pending.len() - self.retain);
        let proposed = adjust_structured_split(&self.pending, proposed);
        let mut split = self.redactions.safe_stream_split(&self.pending, proposed);
        if let Err(error) = std::str::from_utf8(&self.pending[..split])
            && error.error_len().is_none()
        {
            split = error.valid_up_to();
        }
        if split == 0 {
            return String::new();
        }
        let prefix = self.pending.drain(..split).collect::<Vec<_>>();
        redact_structured_stream(
            &self.redactions.redact(&String::from_utf8_lossy(&prefix)),
            &mut self.structured,
        )
    }

    pub(crate) fn finish(&mut self) -> String {
        let pending = std::mem::take(&mut self.pending);
        let output = redact_structured_stream(
            &self.redactions.redact(&String::from_utf8_lossy(&pending)),
            &mut self.structured,
        );
        // `finish` is also the boundary between independent output sources.
        // Parser state from one child/file must never suppress the next source.
        self.structured = StructuredStreamState::default();
        output
    }
}

fn adjust_structured_split(bytes: &[u8], mut split: usize) -> usize {
    let proposed_split = split;
    let scan_start = proposed_split.saturating_sub(64);
    for key in [b"password".as_slice(), b"token", b"secret", b"key"] {
        for start in scan_start..proposed_split {
            let Some(key_end) = start.checked_add(key.len()) else {
                continue;
            };
            if key_end > bytes.len()
                || !bytes[start..key_end].eq_ignore_ascii_case(key)
                || (start > 0 && bytes[start - 1].is_ascii_alphanumeric())
            {
                continue;
            }
            let mut cursor = key_end;
            while bytes
                .get(cursor)
                .is_some_and(|byte| byte.is_ascii_whitespace() || matches!(byte, b'\'' | b'"'))
            {
                cursor += 1;
            }
            if !matches!(bytes.get(cursor), Some(b'=' | b':')) {
                continue;
            }
            cursor += 1;
            while bytes
                .get(cursor)
                .is_some_and(|byte| byte.is_ascii_whitespace() || matches!(byte, b'\'' | b'"'))
            {
                cursor += 1;
            }
            let value_end = bytes[cursor..]
                .iter()
                .position(|byte| {
                    byte.is_ascii_whitespace() || matches!(byte, b'&' | b',' | b';' | b'\'' | b'"')
                })
                .map_or(bytes.len(), |offset| cursor + offset);
            if value_end >= proposed_split {
                split = split.min(start);
            }
        }
    }

    // Keep the whole URL authority together when userinfo crosses the proposed
    // emission boundary; otherwise `://user:pass@` could be split before `@`.
    let url_scan_end = proposed_split.saturating_add(2).min(bytes.len());
    if let Some(start) = bytes[..url_scan_end]
        .windows(3)
        .rposition(|window| window == b"://")
    {
        let authority_start = start + 3;
        let authority_end = bytes[authority_start..]
            .iter()
            .position(|byte| byte.is_ascii_whitespace() || matches!(byte, b'/' | b'?' | b'#'))
            .map_or(bytes.len(), |offset| authority_start + offset);
        if authority_end >= proposed_split && bytes[authority_start..authority_end].contains(&b'@')
        {
            let scheme_start = bytes[..start]
                .iter()
                .rposition(|byte| {
                    !(byte.is_ascii_alphanumeric() || matches!(byte, b'+' | b'-' | b'.'))
                })
                .map_or(0, |index| index + 1);
            split = split.min(scheme_start);
        }
    }
    split
}

fn redact_structured_stream(text: &str, state: &mut StructuredStreamState) -> String {
    let mut text = text.to_owned();
    let mut prefix = String::new();
    if state.sensitive_value {
        let boundary = text.find(|character: char| {
            character.is_whitespace() || matches!(character, '&' | ',' | ';' | '\'' | '"')
        });
        let Some(boundary) = boundary else {
            return String::new();
        };
        let boundary_character = text[boundary..].chars().next().expect("boundary character");
        prefix.push(boundary_character);
        text = text[boundary + boundary_character.len_utf8()..].to_owned();
        state.sensitive_value = false;
    }
    let mut redacted = redact_url_userinfo(text);
    for key in ["password", "token", "secret", "key"] {
        redacted = redact_key_values_stream(redacted, key, state);
    }
    prefix.push_str(&redacted);
    prefix
}

fn redact_key_values_stream(
    mut text: String,
    key: &str,
    state: &mut StructuredStreamState,
) -> String {
    let mut cursor = 0;
    loop {
        let lower = text.to_ascii_lowercase();
        let Some(found) = lower[cursor..].find(key) else {
            break;
        };
        let key_start = cursor + found;
        if key_start > 0 && lower.as_bytes()[key_start - 1].is_ascii_alphanumeric() {
            cursor = key_start + key.len();
            continue;
        }
        let mut value_start = key_start + key.len();
        while lower
            .as_bytes()
            .get(value_start)
            .is_some_and(|byte| byte.is_ascii_whitespace() || matches!(byte, b'\'' | b'"'))
        {
            value_start += 1;
        }
        if !matches!(lower.as_bytes().get(value_start), Some(b'=' | b':')) {
            cursor = value_start;
            continue;
        }
        value_start += 1;
        while lower
            .as_bytes()
            .get(value_start)
            .is_some_and(|byte| byte.is_ascii_whitespace() || matches!(byte, b'\'' | b'"'))
        {
            value_start += 1;
        }
        let boundary = text[value_start..].find(|character: char| {
            character.is_whitespace() || matches!(character, '&' | ',' | ';' | '\'' | '"')
        });
        let value_end = boundary.map_or(text.len(), |offset| value_start + offset);
        if value_end > value_start {
            text.replace_range(value_start..value_end, "[REDACTED]");
            cursor = value_start + "[REDACTED]".len();
            if boundary.is_none() {
                state.sensitive_value = true;
                break;
            }
        } else {
            cursor = value_start;
        }
    }
    text
}

fn redact_structured(text: &str) -> String {
    let mut redacted = redact_url_userinfo(text.to_owned());
    for key in ["password", "token", "secret", "key"] {
        redacted = redact_key_values(redacted, key);
    }
    redacted
}

fn redact_url_userinfo(mut text: String) -> String {
    let mut cursor = 0;
    while let Some(found) = text[cursor..].find("://") {
        let start = cursor + found + 3;
        let tail = &text[start..];
        let boundary = tail
            .find(|character: char| {
                character.is_whitespace() || matches!(character, '/' | '?' | '#')
            })
            .unwrap_or(tail.len());
        let Some(at) = tail[..boundary].find('@') else {
            cursor = start;
            continue;
        };
        text.replace_range(start..start + at, "[REDACTED]");
        cursor = start + "[REDACTED]@".len();
    }
    text
}

fn redact_key_values(mut text: String, key: &str) -> String {
    let mut cursor = 0;
    loop {
        let lower = text.to_ascii_lowercase();
        let Some(found) = lower[cursor..].find(key) else {
            break;
        };
        let key_start = cursor + found;
        if key_start > 0 && lower.as_bytes()[key_start - 1].is_ascii_alphanumeric() {
            cursor = key_start + key.len();
            continue;
        }
        let mut value_start = key_start + key.len();
        while lower
            .as_bytes()
            .get(value_start)
            .is_some_and(|byte| byte.is_ascii_whitespace() || matches!(byte, b'\'' | b'"'))
        {
            value_start += 1;
        }
        if !matches!(lower.as_bytes().get(value_start), Some(b'=' | b':')) {
            cursor = value_start;
            continue;
        }
        value_start += 1;
        while lower
            .as_bytes()
            .get(value_start)
            .is_some_and(|byte| byte.is_ascii_whitespace() || matches!(byte, b'\'' | b'"'))
        {
            value_start += 1;
        }
        let value_end = text[value_start..]
            .find(|character: char| {
                character.is_whitespace() || matches!(character, '&' | ',' | ';' | '\'' | '"')
            })
            .map_or(text.len(), |offset| value_start + offset);
        if value_end > value_start {
            text.replace_range(value_start..value_end, "[REDACTED]");
            cursor = value_start + "[REDACTED]".len();
        } else {
            cursor = value_start;
        }
    }
    text
}

#[derive(Debug, thiserror::Error)]
pub enum StageLogError {
    #[error("stage log writer is closed")]
    WriterClosed,
    #[error("stage log writer failed: {0}")]
    WriterFailure(String),
    #[error("stage log task failed: {0}")]
    Join(#[source] tokio::task::JoinError),
    #[error("stage log {operation} failed for {path}: {source}")]
    Io {
        operation: &'static str,
        path: PathBuf,
        #[source]
        source: std::io::Error,
    },
}
