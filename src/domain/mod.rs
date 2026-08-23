mod plan;
mod step;

pub use plan::{Completion, Dependency, Plan, PlanNode, PlannerError};
pub use step::{ArtifactKind, StepId, StepOrdinal, StepPayload};

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum AppExitCode {
    Success,
    Test,
    Config,
    Infra,
    Cancelled,
}
