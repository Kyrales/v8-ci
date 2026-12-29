mod gateway;
mod plan;
mod selection;
mod state;
mod step;
pub(crate) use plan::project_dependency;

pub use gateway::{GatewayBranch, GatewayDecision, GatewayInputState, GatewayPlan};
pub use plan::{
    Completion, Dependency, ExecutablePlanSnapshot, ExecutablePlanSnapshotError,
    ExecutablePlanSnapshotV1, Plan, PlanExecution, PlanNode, PlanPrefix, PlannerError, VaGroup,
};
pub use selection::{
    DependencyOrigin, SelectableStage, SelectionCatalog, SelectionEdge, SelectionError,
    SelectionMetadata, SelectionMode, StageDescriptor, StageSelection,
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
