mod plan;
mod state;
mod step;

pub use plan::{
    Completion, Dependency, ExecutablePlanSnapshot, ExecutablePlanSnapshotError,
    ExecutablePlanSnapshotV1, Plan, PlanExecution, PlanNode, PlanPrefix, PlannerError, VaGroup,
};
pub use state::{ReasonCode, StateReason, StepState, aggregate_exit, continuation_allows};
pub use step::{ArtifactKind, StepId, StepOrdinal, StepPayload};

#[derive(Clone, Copy, Debug, Eq, PartialEq, serde::Deserialize, serde::Serialize)]
#[serde(rename_all = "kebab-case")]
pub enum AppExitCode {
    Success,
    Test,
    Config,
    Infra,
    Cancelled,
}
