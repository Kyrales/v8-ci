use crate::domain::StepState;
use serde::{Deserialize, Serialize};

#[derive(Clone, Debug, Eq, PartialEq)]
pub struct PersistedStepMetric {
    pub step_id: String,
    pub state: StepState,
    pub duration_ms: u128,
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
pub struct MetricsDocument {
    pub steps: Vec<StepMetric>,
    pub total_duration_ms: u128,
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
pub struct StepMetric {
    pub step_id: String,
    pub state: String,
    pub duration_ms: u128,
}

impl MetricsDocument {
    pub fn from_persisted(mut persisted: Vec<PersistedStepMetric>) -> Self {
        persisted.sort_by(|left, right| left.step_id.cmp(&right.step_id));
        let steps = persisted
            .into_iter()
            .map(|entry| StepMetric {
                step_id: entry.step_id,
                state: state_name(&entry.state).into(),
                duration_ms: entry.duration_ms,
            })
            .collect::<Vec<_>>();
        let total_duration_ms = steps.iter().map(|entry| entry.duration_ms).sum();
        Self {
            steps,
            total_duration_ms,
        }
    }

    pub fn to_json(&self) -> Result<String, serde_json::Error> {
        serde_json::to_string(self)
    }
}

fn state_name(state: &StepState) -> &'static str {
    match state {
        StepState::Pending => "pending",
        StepState::Ready => "ready",
        StepState::Running => "running",
        StepState::Succeeded => "succeeded",
        StepState::TestFailed => "test-failed",
        StepState::InfraFailed => "infra-failed",
        StepState::Cancelled { .. } => "cancelled",
        StepState::Skipped { .. } => "skipped",
    }
}
