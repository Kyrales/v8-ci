use super::AppExitCode;
use serde::{Deserialize, Serialize};

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
#[serde(tag = "state", rename_all = "kebab-case")]
pub enum StepState {
    Pending,
    Ready,
    Running,
    Succeeded,
    TestFailed,
    InfraFailed,
    Cancelled { reason: StateReason },
    Skipped { reason: StateReason },
}

impl StepState {
    pub const fn is_terminal(&self) -> bool {
        !matches!(self, Self::Pending | Self::Ready | Self::Running)
    }
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
pub struct StateReason {
    pub code: ReasonCode,
    pub message: String,
}

impl StateReason {
    pub fn new(code: ReasonCode, message: impl Into<String>) -> Self {
        Self {
            code,
            message: message.into(),
        }
    }
}

#[derive(Clone, Copy, Debug, Eq, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "kebab-case")]
pub enum ReasonCode {
    Cancelled,
    Dependency,
    Gateway,
    Policy,
    Other,
}

pub fn aggregate_exit(cancelled: bool, states: &[StepState]) -> AppExitCode {
    if cancelled
        || states
            .iter()
            .any(|state| matches!(state, StepState::Cancelled { .. }))
    {
        AppExitCode::Cancelled
    } else if states.iter().any(|state| {
        matches!(
            state,
            StepState::Pending | StepState::Ready | StepState::Running | StepState::InfraFailed
        )
    }) {
        AppExitCode::Infra
    } else if states
        .iter()
        .any(|state| matches!(state, StepState::TestFailed))
    {
        AppExitCode::Test
    } else {
        AppExitCode::Success
    }
}

pub fn continuation_allows(step: &str, states: impl IntoIterator<Item = StepState>) -> bool {
    let ambiguous = states
        .into_iter()
        .any(|state| matches!(state, StepState::InfraFailed | StepState::Cancelled { .. }));
    !ambiguous || matches!(step, "notify.send" | "v8.cleanup")
}
