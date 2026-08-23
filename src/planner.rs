use crate::config::{PipelineConfig, StepKind, StepSpec};
use crate::domain::{ArtifactKind, Dependency, Plan, PlanNode, StepId, StepOrdinal, StepPayload};
use std::collections::BTreeSet;

pub use crate::domain::PlannerError;

pub struct Planner;

impl Planner {
    pub fn build(config: &PipelineConfig) -> Result<Plan, PlannerError> {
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
            .map(|kind| StepId::new(canonical_id(*kind)))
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
                    let id = StepId::new(canonical_id(*step));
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

fn reject_duplicate_built_ins(config: &PipelineConfig) -> Result<(), PlannerError> {
    let mut identities = BTreeSet::new();
    for kind in config.steps.iter().filter_map(|step| match step {
        StepSpec::BuiltIn { step, .. } => Some(*step),
        StepSpec::Exec(_) => None,
    }) {
        let id = StepId::new(canonical_id(kind));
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
            StepId::new(canonical_id(StepKind::Prepare)),
            ArtifactKind::PreparedInfobase,
        )]),
        StepKind::ReportPublish if tests.is_empty() => Err(PlannerError::ReportWithoutTests),
        StepKind::ReportPublish => Ok(vec![Dependency::all_selected_tests_terminal(
            tests.to_vec(),
        )]),
        StepKind::ReleasePublish if !has_make_cf => Err(PlannerError::ReleaseWithoutArtifact),
        StepKind::ReleasePublish => Ok(vec![Dependency::artifact(
            StepId::new(canonical_id(StepKind::MakeCf)),
            ArtifactKind::CfArtifact,
        )]),
        StepKind::NotifySend => Ok(vec![Dependency::pipeline_terminal(
            preceding.iter().map(|node| node.id().clone()).collect(),
        )]),
        StepKind::Prepare | StepKind::MakeCf => Ok(Vec::new()),
    }
}

fn canonical_id(kind: StepKind) -> &'static str {
    match kind {
        StepKind::Prepare => "v8.prepare",
        StepKind::Yaxunit => "v8.test.yaxunit",
        StepKind::Va => "v8.test.va",
        StepKind::ReportPublish => "report.publish",
        StepKind::MakeCf => "v8.make.cf",
        StepKind::ReleasePublish => "release.publish",
        StepKind::NotifySend => "notify.send",
    }
}
