use crate::config::{ExecSpec, StepKind};
use serde::Serialize;
use std::fmt::{self, Display, Formatter};
use std::time::Duration;

#[derive(Clone, Debug, Eq, Ord, PartialEq, PartialOrd, Serialize)]
#[serde(transparent)]
pub struct StepId(String);

impl StepId {
    pub fn new(value: impl Into<String>) -> Self {
        Self(value.into())
    }

    pub fn as_str(&self) -> &str {
        &self.0
    }
}

impl Display for StepId {
    fn fmt(&self, formatter: &mut Formatter<'_>) -> fmt::Result {
        formatter.write_str(&self.0)
    }
}

#[derive(Clone, Copy, Debug, Eq, Ord, PartialEq, PartialOrd, Serialize)]
#[serde(transparent)]
pub struct StepOrdinal(u32);

impl StepOrdinal {
    pub const fn new(value: u32) -> Self {
        Self(value)
    }

    pub const fn get(self) -> u32 {
        self.0
    }
}

#[derive(Clone, Copy, Debug, Eq, Ord, PartialEq, PartialOrd, Serialize)]
#[serde(rename_all = "kebab-case")]
pub enum ArtifactKind {
    PreparedInfobase,
    CfArtifact,
}

#[derive(Clone)]
pub enum StepPayload {
    BuiltIn {
        kind: StepKind,
        timeout: Option<Duration>,
        retry: u8,
    },
    Exec(ExecSpec),
}

impl StepPayload {
    pub fn built_in_kind(&self) -> Option<StepKind> {
        match self {
            Self::BuiltIn { kind, .. } => Some(*kind),
            Self::Exec(_) => None,
        }
    }
}

impl fmt::Debug for StepPayload {
    fn fmt(&self, formatter: &mut Formatter<'_>) -> fmt::Result {
        match self {
            Self::BuiltIn {
                kind,
                timeout,
                retry,
            } => formatter
                .debug_struct("BuiltIn")
                .field("kind", kind)
                .field("timeout", timeout)
                .field("retry", retry)
                .finish(),
            Self::Exec(_) => formatter.write_str("Exec([REDACTED])"),
        }
    }
}
