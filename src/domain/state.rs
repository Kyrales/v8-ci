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
    Cancelled { reason: String },
    Skipped { reason: String },
}

pub fn aggregate_exit(cancelled: bool, states: &[StepState]) -> AppExitCode {
    if cancelled
        || states
            .iter()
            .any(|state| matches!(state, StepState::Cancelled { .. }))
    {
        AppExitCode::Cancelled
    } else if states
        .iter()
        .any(|state| matches!(state, StepState::InfraFailed))
    {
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
