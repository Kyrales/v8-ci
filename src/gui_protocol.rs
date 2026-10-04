//! Opt-in, versioned GUI wire protocol. Human diagnostics stay on stderr.
use serde::{Deserialize, Serialize};
use std::io::{self, Write};

pub const PROTOCOL: u8 = 1;

fn protocol_one<'de, D: serde::Deserializer<'de>>(deserializer: D) -> Result<u8, D::Error> {
    let value = u8::deserialize(deserializer)?;
    if value == PROTOCOL {
        Ok(value)
    } else {
        Err(serde::de::Error::custom("unsupported GUI protocol"))
    }
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
pub struct GuiEvent {
    #[serde(deserialize_with = "protocol_one")]
    protocol: u8,
    #[serde(flatten)]
    payload: EventPayload,
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
#[serde(tag = "event", rename_all = "kebab-case")]
enum EventPayload {
    RunStarted {
        run_id: String,
        run_root: String,
    },
    InvocationFinished {
        exit_code: u8,
        #[serde(skip_serializing_if = "Option::is_none")]
        run_id: Option<String>,
    },
}

impl GuiEvent {
    pub fn run_started(run_id: impl Into<String>, run_root: impl Into<String>) -> Self {
        Self {
            protocol: PROTOCOL,
            payload: EventPayload::RunStarted {
                run_id: run_id.into(),
                run_root: run_root.into(),
            },
        }
    }

    pub fn invocation_finished(exit_code: u8, run_id: Option<String>) -> Self {
        Self {
            protocol: PROTOCOL,
            payload: EventPayload::InvocationFinished { exit_code, run_id },
        }
    }

    pub fn run_id(&self) -> Option<&str> {
        match &self.payload {
            EventPayload::RunStarted { run_id, .. } => Some(run_id),
            EventPayload::InvocationFinished { run_id, .. } => run_id.as_deref(),
        }
    }
}

#[derive(Debug, Eq, PartialEq, Deserialize)]
pub struct GuiControl {
    #[serde(deserialize_with = "protocol_one")]
    pub protocol: u8,
    pub command: ControlCommand,
}

#[derive(Debug, Eq, PartialEq, Deserialize)]
#[serde(rename_all = "kebab-case")]
pub enum ControlCommand {
    Cancel,
}

pub fn parse_control(line: &str) -> Result<GuiControl, String> {
    // Never echo input or serde diagnostics: either may contain credentials.
    serde_json::from_str(line)
        .map_err(|_| "invalid GUI control message (protocol 1, cancel required)".to_owned())
}

pub struct GuiEventWriter<W: Write> {
    writer: W,
}

impl<W: Write> GuiEventWriter<W> {
    pub fn new(writer: W) -> Self {
        Self { writer }
    }

    pub fn emit(&mut self, event: &GuiEvent) -> io::Result<()> {
        serde_json::to_writer(&mut self.writer, event)?;
        self.writer.write_all(b"\n")?;
        self.writer.flush()
    }
}

/// Read bounded lines; oversized input is discarded through its newline.
/// The limit prevents an accidentally redirected large file exhausting memory.
pub async fn read_gui_control(
    mut reader: impl tokio::io::AsyncBufRead + Unpin,
    cancellation: tokio_util::sync::CancellationToken,
) {
    use tokio::io::AsyncBufReadExt;
    let mut line = Vec::new();
    let mut oversized = false;
    loop {
        let available = match reader.fill_buf().await {
            Ok(bytes) if !bytes.is_empty() => bytes,
            Ok(_) => {
                if !line.is_empty() && !oversized {
                    handle_control(&line, &cancellation);
                }
                break;
            }
            Err(_) => {
                eprintln!("v8-ci: GUI control channel read failed");
                break;
            }
        };
        let end = available.iter().position(|byte| *byte == b'\n');
        let count = end.map_or(available.len(), |index| index + 1);
        if line.len() + count > 4096 {
            oversized = true;
        }
        if !oversized {
            line.extend_from_slice(&available[..count]);
        }
        reader.consume(count);
        if end.is_some() {
            if oversized {
                eprintln!("v8-ci: oversized GUI control message rejected");
            } else {
                handle_control(&line, &cancellation);
            }
            line.clear();
            oversized = false;
        }
    }
}

fn handle_control(line: &[u8], cancellation: &tokio_util::sync::CancellationToken) {
    match std::str::from_utf8(line)
        .ok()
        .and_then(|line| parse_control(line).ok())
    {
        Some(GuiControl {
            command: ControlCommand::Cancel,
            ..
        }) => cancellation.cancel(),
        None => eprintln!("v8-ci: invalid GUI control message rejected"),
    }
}

/// A detached input thread avoids Tokio's uncancellable blocking stdin reader
/// holding runtime shutdown open when a GUI leaves its input pipe open.
pub fn spawn_stdin_control(cancellation: tokio_util::sync::CancellationToken) -> io::Result<()> {
    std::thread::Builder::new()
        .name("gui-control".into())
        .spawn(move || {
            use std::io::BufRead;
            let stdin = io::stdin();
            let mut reader = stdin.lock();
            let mut line = Vec::new();
            let mut oversized = false;
            loop {
                let available = match reader.fill_buf() {
                    Ok(bytes) if !bytes.is_empty() => bytes,
                    Ok(_) => {
                        if !line.is_empty() && !oversized {
                            handle_control(&line, &cancellation);
                        }
                        break;
                    }
                    Err(_) => {
                        eprintln!("v8-ci: GUI control channel read failed");
                        break;
                    }
                };
                let end = available.iter().position(|byte| *byte == b'\n');
                let count = end.map_or(available.len(), |index| index + 1);
                if line.len() + count > 4096 {
                    oversized = true;
                }
                if !oversized {
                    line.extend_from_slice(&available[..count]);
                }
                reader.consume(count);
                if end.is_some() {
                    if oversized {
                        eprintln!("v8-ci: oversized GUI control message rejected");
                    } else {
                        handle_control(&line, &cancellation);
                    }
                    line.clear();
                    oversized = false;
                }
            }
        })?;
    Ok(())
}

struct InvocationEvents {
    run_id: std::sync::Mutex<Option<String>>,
}

tokio::task_local! { static EVENTS: InvocationEvents; }

pub fn events_enabled() -> bool {
    EVENTS.try_with(|_| ()).is_ok()
}

pub fn notify_run_started(root: &std::path::Path) -> io::Result<()> {
    if !events_enabled() {
        return Ok(());
    }
    let root = std::fs::canonicalize(root)?;
    let run_id = root
        .file_name()
        .and_then(|id| id.to_str())
        .ok_or_else(|| io::Error::other("run root has no valid ID"))?
        .to_owned();
    EVENTS.with(|session| {
        let mut known = session
            .run_id
            .lock()
            .map_err(|_| io::Error::other("GUI event session unavailable"))?;
        GuiEventWriter::new(io::stdout().lock())
            .emit(&GuiEvent::run_started(&run_id, root.to_string_lossy()))?;
        *known = Some(run_id);
        Ok(())
    })
}

pub async fn invocation(
    enabled: bool,
    future: impl std::future::Future<Output = Result<crate::domain::AppExitCode, crate::AppError>>,
) -> Result<crate::domain::AppExitCode, crate::AppError> {
    if !enabled {
        return future.await;
    }
    EVENTS
        .scope(
            InvocationEvents {
                run_id: std::sync::Mutex::new(None),
            },
            async {
                let result = future.await;
                let code = result
                    .as_ref()
                    .map_or_else(|error| error.exit_code(), |code| *code);
                let exit_code = match code {
                    crate::domain::AppExitCode::Success => 0,
                    crate::domain::AppExitCode::Test => 1,
                    crate::domain::AppExitCode::Config => 2,
                    crate::domain::AppExitCode::Infra => 3,
                    crate::domain::AppExitCode::Cancelled => 130,
                };
                let run_id =
                    EVENTS.with(|session| session.run_id.lock().ok().and_then(|id| id.clone()));
                GuiEventWriter::new(io::stdout().lock())
                    .emit(&GuiEvent::invocation_finished(exit_code, run_id))
                    .map_err(|_| crate::AppError::Unavailable("GUI event output failed".into()))?;
                result
            },
        )
        .await
}
