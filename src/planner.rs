use crate::config::{PipelineConfig, ResolvedConfig, StepKind, StepSpec};
use crate::domain::{ArtifactKind, Dependency, Plan, PlanNode, StepId, StepOrdinal, StepPayload};
use std::collections::BTreeSet;

pub use crate::domain::PlannerError;

pub struct Planner;

impl Planner {
    pub fn build(config: &ResolvedConfig, pipeline: &str) -> Result<Plan, PlannerError> {
        let pipeline = config
            .pipeline(pipeline)
            .ok_or_else(|| PlannerError::UnknownPipeline {
                name: pipeline.to_owned(),
            })?;
        Self::build_pipeline(pipeline)
    }

    fn build_pipeline(config: &PipelineConfig) -> Result<Plan, PlannerError> {
        validate_payloads(config)?;
        reject_duplicate_built_ins(config)?;
        let built_ins = config
            .steps
            .iter()
            .filter_map(|step| match step {
                StepSpec::BuiltIn { step, .. } => Some(*step),
                StepSpec::Exec(_) => None,
            })
            .collect::<Vec<_>>();
        let tests = built_ins
            .iter()
            .filter(|kind| kind.is_test())
            .map(|kind| StepId::new(kind.identity()))
            .collect::<Vec<_>>();
        let has_prepare = built_ins.contains(&StepKind::Prepare);
        let has_make_cf = built_ins.contains(&StepKind::MakeCf);
        let mut nodes = Vec::with_capacity(config.steps.len());

        for (position, step) in config.steps.iter().enumerate() {
            let ordinal =
                StepOrdinal::new(u32::try_from(position).map_err(|_| PlannerError::TooManySteps)?);
            let (id, payload, dependencies) = match step {
                StepSpec::BuiltIn {
                    step,
                    timeout,
                    retry,
                } => {
                    let id = StepId::new(step.identity());
                    let dependencies =
                        dependencies_for(*step, &id, has_prepare, has_make_cf, &tests, &nodes)?;
                    (
                        id,
                        StepPayload::BuiltIn {
                            kind: *step,
                            timeout: *timeout,
                            retry: *retry,
                        },
                        dependencies,
                    )
                }
                StepSpec::Exec(spec) => (
                    StepId::new(format!("exec.{position}")),
                    StepPayload::Exec(spec.clone()),
                    Vec::new(),
                ),
            };
            nodes.push(PlanNode::new(id, ordinal, payload, dependencies));
        }
        Plan::try_new(nodes)
    }
}

fn validate_payloads(config: &PipelineConfig) -> Result<(), PlannerError> {
    for spec in &config.steps {
        match spec {
            StepSpec::BuiltIn { step, retry, .. } if *retry > 0 && !step.is_test() => {
                return Err(PlannerError::InvalidRetry {
                    step: StepId::new(step.identity()),
                });
            }
            StepSpec::BuiltIn { .. } | StepSpec::Exec(_) => {}
        }
    }
    Ok(())
}

fn reject_duplicate_built_ins(config: &PipelineConfig) -> Result<(), PlannerError> {
    let mut identities = BTreeSet::new();
    for kind in config.steps.iter().filter_map(|step| match step {
        StepSpec::BuiltIn { step, .. } => Some(*step),
        StepSpec::Exec(_) => None,
    }) {
        let id = StepId::new(kind.identity());
        if !identities.insert(id.clone()) {
            return Err(PlannerError::DuplicateIdentity { id });
        }
    }
    Ok(())
}

fn dependencies_for(
    kind: StepKind,
    id: &StepId,
    has_prepare: bool,
    has_make_cf: bool,
    tests: &[StepId],
    preceding: &[PlanNode],
) -> Result<Vec<Dependency>, PlannerError> {
    match kind {
        StepKind::Yaxunit | StepKind::Va if !has_prepare => {
            Err(PlannerError::MissingArtifactProducer {
                consumer: id.clone(),
                artifact: ArtifactKind::PreparedInfobase,
            })
        }
        StepKind::Yaxunit | StepKind::Va => Ok(vec![Dependency::artifact(
            StepId::new(StepKind::Prepare.identity()),
            ArtifactKind::PreparedInfobase,
        )]),
        StepKind::ReportPublish if tests.is_empty() => Err(PlannerError::ReportWithoutTests),
        StepKind::ReportPublish => Ok(vec![Dependency::all_selected_tests_terminal(
            tests.to_vec(),
        )]),
        StepKind::ReleasePublish if !has_make_cf => Err(PlannerError::ReleaseWithoutArtifact),
        StepKind::ReleasePublish => Ok(vec![Dependency::artifact(
            StepId::new(StepKind::MakeCf.identity()),
            ArtifactKind::CfArtifact,
        )]),
        StepKind::NotifySend => Ok(vec![Dependency::pipeline_terminal(
            preceding.iter().map(|node| node.id().clone()).collect(),
        )]),
        StepKind::Prepare | StepKind::MakeCf => Ok(Vec::new()),
    }
}
