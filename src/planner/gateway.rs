use crate::config::{GatewayPhase, GatewaySpec, RawExtendedStep, StepKind};
use crate::domain::{GatewayBranch, GatewayPlan, PlannerError, StepId};
use std::collections::BTreeMap;

pub(super) fn compile(
    specs: &[&RawExtendedStep],
    gateways: impl Iterator<Item = (StepId, GatewaySpec)>,
) -> Result<
    (
        BTreeMap<StepId, GatewayPlan>,
        BTreeMap<StepId, (StepId, GatewayBranch)>,
    ),
    PlannerError,
> {
    let gateways = gateways.collect::<BTreeMap<_, _>>();
    let mut plans = BTreeMap::new();
    let mut owners = BTreeMap::new();
    for (id, gate) in &gateways {
        let expand = |names: &[String], target: bool| {
            let mut ids = Vec::new();
            for name in names {
                for step in specs.iter().filter(|step| {
                    step.block
                        .as_ref()
                        .map_or_else(|| step.id.as_ref() == Some(name), |block| block == name)
                }) {
                    let step_id =
                        StepId::new(step.id.as_deref().ok_or(PlannerError::InvalidExecution)?);
                    let step_phase =
                        gateways.get(&step_id).map(|other| other.phase).or_else(|| {
                            if step.step == "exec" {
                                Some(GatewayPhase::Result)
                            } else {
                                StepKind::from_identity(&step.step).and_then(phase)
                            }
                        });
                    if step_phase.is_some_and(|other| {
                        if target {
                            other < gate.phase
                        } else {
                            other > gate.phase
                        }
                    }) {
                        return Err(PlannerError::InvalidDependencies { id: id.clone() });
                    }
                    ids.push(step_id);
                }
            }
            Ok(ids)
        };
        let plan = GatewayPlan {
            phase: gate.phase,
            name: gate.name.clone(),
            inputs: expand(&gate.needs, false)?,
            checked: expand(gate.success_of.as_ref().unwrap_or(&gate.needs), false)?,
            yes: expand(&gate.then_ids, true)?,
            no: expand(&gate.else_ids, true)?,
        };
        for branch in [GatewayBranch::Yes, GatewayBranch::No] {
            for target in plan.targets(branch) {
                if owners
                    .insert(target.clone(), (id.clone(), branch))
                    .is_some()
                {
                    return Err(PlannerError::InvalidDependencies { id: target.clone() });
                }
            }
        }
        plans.insert(id.clone(), plan);
    }
    Ok((plans, owners))
}

pub(crate) fn phase(kind: StepKind) -> Option<GatewayPhase> {
    match kind {
        StepKind::Prepare => Some(GatewayPhase::Prepare),
        StepKind::Syntax | StepKind::Yaxunit | StepKind::Va | StepKind::SonarScan => {
            Some(GatewayPhase::Checks)
        }
        StepKind::MakeCf
        | StepKind::MakeCfe
        | StepKind::ReportPublish
        | StepKind::ReleasePublish
        | StepKind::NotifySend => Some(GatewayPhase::Result),
        StepKind::Cleanup => None,
    }
}
