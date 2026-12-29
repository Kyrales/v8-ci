use super::{Dependency, PlanNode, ReasonCode, StepId, StepState};
use crate::config::GatewayPhase;
use serde::{Deserialize, Serialize};

#[derive(Clone, Copy, Debug, Deserialize, Eq, Ord, PartialEq, PartialOrd, Serialize)]
#[serde(rename_all = "lowercase")]
pub enum GatewayBranch {
    Yes,
    No,
}

impl GatewayBranch {
    pub(crate) fn opposite(self) -> Self {
        match self {
            Self::Yes => Self::No,
            Self::No => Self::Yes,
        }
    }
}

#[derive(Clone, Debug, Deserialize, Eq, PartialEq, Serialize)]
#[serde(deny_unknown_fields)]
pub struct GatewayPlan {
    pub phase: GatewayPhase,
    pub name: Option<String>,
    pub inputs: Vec<StepId>,
    pub checked: Vec<StepId>,
    pub yes: Vec<StepId>,
    pub no: Vec<StepId>,
}

impl GatewayPlan {
    pub fn targets(&self, branch: GatewayBranch) -> &[StepId] {
        match branch {
            GatewayBranch::Yes => &self.yes,
            GatewayBranch::No => &self.no,
        }
    }
}

impl PlanNode {
    pub(crate) fn excluded_by_gateway(
        &self,
        mut terminal: impl FnMut(&StepId) -> bool,
        mut route: impl FnMut(&StepId) -> Option<GatewayBranch>,
        mut excluded: impl FnMut(&StepId) -> bool,
    ) -> bool {
        self.dependencies().iter().any(|dependency| {
            matches!(dependency, Dependency::Gateway { controller, .. }
                if terminal(controller) && !dependency.gateway_admits_with(route(controller), &mut excluded))
        })
    }
}

impl StepState {
    pub(crate) fn skipped_by_gateway(&self) -> bool {
        matches!(self, Self::Skipped { reason } if reason.code == ReasonCode::Gateway)
    }
}

#[derive(Clone, Debug, Deserialize, Eq, PartialEq, Serialize)]
#[serde(deny_unknown_fields)]
pub struct GatewayDecision {
    pub branch: GatewayBranch,
    pub inputs: std::collections::BTreeMap<StepId, GatewayInputState>,
    pub targets: Vec<StepId>,
}

#[derive(Clone, Copy, Debug, Deserialize, Eq, PartialEq, Serialize)]
#[serde(rename_all = "kebab-case")]
pub enum GatewayInputState {
    Succeeded,
    TestFailed,
    InfraFailed,
    Skipped,
    Cancelled,
}

impl GatewayDecision {
    pub fn evaluate(
        gate: &GatewayPlan,
        states: &std::collections::BTreeMap<StepId, super::StepState>,
    ) -> Option<Self> {
        use super::StepState;
        let inputs = gate
            .inputs
            .iter()
            .map(|id| {
                let value = match states.get(id)? {
                    StepState::Succeeded => GatewayInputState::Succeeded,
                    StepState::TestFailed => GatewayInputState::TestFailed,
                    StepState::InfraFailed => GatewayInputState::InfraFailed,
                    StepState::Skipped { .. } => GatewayInputState::Skipped,
                    StepState::Cancelled { .. } => return None,
                    StepState::Pending | StepState::Ready | StepState::Running => return None,
                };
                Some((id.clone(), value))
            })
            .collect::<Option<std::collections::BTreeMap<_, _>>>()?;
        let branch = if gate
            .checked
            .iter()
            .all(|id| inputs.get(id) == Some(&GatewayInputState::Succeeded))
        {
            GatewayBranch::Yes
        } else {
            GatewayBranch::No
        };
        Some(Self {
            branch,
            inputs,
            targets: gate.targets(branch).to_vec(),
        })
    }
}
