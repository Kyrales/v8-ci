use crate::config::RedactionSet;
use crate::stage_log::StageLogHandle;
use async_trait::async_trait;
use std::collections::BTreeMap;
use std::ffi::OsString;
use std::fmt::{self, Debug, Formatter};
use std::io::ErrorKind;
use std::path::PathBuf;
use std::time::Duration;
use thiserror::Error;
use tokio_util::sync::CancellationToken;

#[derive(Clone)]
pub enum ProcessSensitivity {
    Normal(RedactionSet),
    Sensitive(RedactionSet),
}

impl ProcessSensitivity {
    pub fn normal(redactions: RedactionSet) -> Self {
        Self::Normal(redactions)
    }

    pub fn sensitive(redactions: RedactionSet) -> Self {
        Self::Sensitive(redactions)
    }

    pub(crate) fn redactions(&self) -> &RedactionSet {
        match self {
            Self::Normal(redactions) | Self::Sensitive(redactions) => redactions,
        }
    }

    fn is_sensitive(&self) -> bool {
        matches!(self, Self::Sensitive(_))
    }
}

impl Debug for ProcessSensitivity {
    fn fmt(&self, formatter: &mut Formatter<'_>) -> fmt::Result {
        match self {
            Self::Normal(redactions) => formatter.debug_tuple("Normal").field(redactions).finish(),
            Self::Sensitive(redactions) => formatter
                .debug_tuple("Sensitive")
                .field(redactions)
                .finish(),
        }
    }
}

#[derive(Clone)]
pub struct ProcessRequest {
    pub executable: PathBuf,
    pub args: Vec<OsString>,
    pub cwd: PathBuf,
    pub env: BTreeMap<OsString, OsString>,
    /// Duration::MAX defers cancellation until an already started critical process exits.
    pub timeout: Duration,
    pub sensitivity: ProcessSensitivity,
    pub log: Option<ProcessLogContext>,
}

#[derive(Clone)]
pub struct ProcessLogContext {
    pub stage_id: String,
    pub process_id: String,
    pub command: String,
    pub stage: StageLogHandle,
    pub redactions: RedactionSet,
}

impl Debug for ProcessRequest {
    fn fmt(&self, formatter: &mut Formatter<'_>) -> fmt::Result {
        let mut debug = formatter.debug_struct("ProcessRequest");
        if self.sensitivity.is_sensitive() {
            debug
                .field("executable", &"[REDACTED]")
                .field("args", &"[REDACTED]")
                .field("cwd", &"[REDACTED]")
                .field("env", &"[REDACTED]");
        } else {
            debug
                .field("executable", &self.executable)
                .field("arg_count", &self.args.len())
                .field("cwd", &self.cwd)
                .field("env_keys", &self.env.keys().collect::<Vec<_>>());
        }
        debug
            .field("timeout", &self.timeout)
            .field("sensitivity", &self.sensitivity)
            .field("stage_log", &self.log.is_some())
            .finish()
    }
}

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum ProcessStatus {
    Exited(i32),
    Signaled(i32),
    Unknown,
}

#[derive(Clone, Debug, Default, Eq, PartialEq)]
pub struct CapturedOutput {
    pub text: String,
    pub truncated: bool,
}

#[derive(Clone, Debug, Eq, PartialEq)]
pub struct ProcessOutput {
    pub status: ProcessStatus,
    pub stdout: CapturedOutput,
    pub stderr: CapturedOutput,
    pub duration: Duration,
}

impl ProcessOutput {
    pub fn exited(code: i32) -> Self {
        Self {
            status: ProcessStatus::Exited(code),
            stdout: CapturedOutput::default(),
            stderr: CapturedOutput::default(),
            duration: Duration::ZERO,
        }
    }
}

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum ProcessStream {
    Stdout,
    Stderr,
    Lifecycle,
}

#[derive(Clone, Debug, Error, Eq, PartialEq)]
pub enum ProcessError {
    #[error("process execution was cancelled")]
    Cancelled,
    #[error("process execution timed out")]
    Timeout,
    #[error("process executable must be an absolute normalized path")]
    InvalidExecutable,
    #[error("process working directory must be an existing absolute directory")]
    InvalidWorkingDirectory,
    #[error("process could not be spawned ({kind:?})")]
    Spawn { kind: ErrorKind },
    #[error("process {stream:?} I/O failed ({kind:?})")]
    Io {
        stream: ProcessStream,
        kind: ErrorKind,
    },
    #[error("process tree shutdown could not be confirmed ({kind:?})")]
    Shutdown { kind: ErrorKind },
}

#[async_trait]
pub trait ProcessPort: Send + Sync {
    async fn run(
        &self,
        request: ProcessRequest,
        cancellation: CancellationToken,
    ) -> Result<ProcessOutput, ProcessError>;
}
