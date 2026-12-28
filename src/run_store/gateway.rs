use super::{RunStore, RunStoreError};
use crate::domain::{GatewayBranch, GatewayDecision, Plan, StepId, StepPayload, StepState};

impl RunStore {
    pub fn gateway_branch(&self, id: &StepId) -> Option<GatewayBranch> {
        self.gateway_decision(id).map(|decision| decision.branch)
    }

    pub(crate) fn gateway_decision(&self, id: &StepId) -> Option<&GatewayDecision> {
        if self.record.states.get(id.as_str()) != Some(&StepState::Succeeded) {
            return None;
        }
        self.record.gateway_decisions.get(id.as_str())
    }

    pub(crate) fn validate_gateway_decisions(&self, plan: &Plan) -> Result<(), RunStoreError> {
        let states = self.state_snapshot();
        for (id, decision) in &self.record.gateway_decisions {
            let step = StepId::new(id);
            let Some(StepPayload::Gateway(gate)) = plan.node(&step).map(|node| node.payload())
            else {
                return Err(RunStoreError::InvalidGatewayDecision { step });
            };
            if states.get(&step) != Some(&StepState::Succeeded)
                || GatewayDecision::evaluate(gate, &states).as_ref() != Some(decision)
            {
                return Err(RunStoreError::InvalidGatewayDecision { step });
            }
        }
        for node in plan.nodes() {
            if matches!(
                states.get(node.id()),
                Some(
                    StepState::Ready
                        | StepState::Running
                        | StepState::Succeeded
                        | StepState::TestFailed
                        | StepState::InfraFailed
                )
            ) && node
                .dependencies()
                .iter()
                .any(|dependency| match dependency {
                    crate::domain::Dependency::Gateway { controller, .. } => {
                        !dependency.gateway_admits(self.gateway_branch(controller))
                    }
                    _ => false,
                })
            {
                return Err(RunStoreError::InvalidGatewayDecision {
                    step: node.id().clone(),
                });
            }
            if matches!(node.payload(), StepPayload::Gateway(_))
                && states.get(node.id()) == Some(&StepState::Succeeded)
                && self.gateway_branch(node.id()).is_none()
            {
                return Err(RunStoreError::InvalidGatewayDecision {
                    step: node.id().clone(),
                });
            }
        }
        Ok(())
    }

    pub(crate) fn prepare_gateway_terminal(
        &mut self,
        id: &StepId,
        decision: GatewayDecision,
    ) -> Result<(), RunStoreError> {
        if self.record.gateway_decisions.contains_key(id.as_str())
            || self.record.states.get(id.as_str()) != Some(&StepState::Ready)
        {
            return Err(RunStoreError::InvalidGatewayDecision { step: id.clone() });
        }
        self.start_stage_clock(id, &StepState::Running);
        self.record
            .states
            .insert(id.as_str().to_owned(), StepState::Running);
        self.prepare_terminal_state(id, StepState::Succeeded)?;
        self.record
            .gateway_decisions
            .insert(id.as_str().to_owned(), decision);
        self.persist()
    }
}
