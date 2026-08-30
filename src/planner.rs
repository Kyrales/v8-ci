use crate::config::{PipelineConfig, PublishMode, ResolvedConfig, StepKind, StepSpec};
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
        Self::build_pipeline(config, pipeline)
    }

    fn build_pipeline(
        resolved: &ResolvedConfig,
        pipeline: &PipelineConfig,
    ) -> Result<Plan, PlannerError> {
        validate_payloads(pipeline)?;
        if resolved.version == 2 {
            validate_v2_pipeline(pipeline)?;
        }
        reject_duplicate_built_ins(pipeline)?;
        let built_ins = pipeline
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
        let mut nodes = Vec::with_capacity(pipeline.steps.len());

        for (position, step) in pipeline.steps.iter().enumerate() {
            let ordinal =
                StepOrdinal::new(u32::try_from(position).map_err(|_| PlannerError::TooManySteps)?);
            let (id, payload, dependencies) = match step {
                StepSpec::BuiltIn {
                    step,
                    timeout,
                    retry,
                } => {
                    let id = StepId::new(step.identity());
                    let dependencies = dependencies_for(
                        resolved.version,
                        *step,
                        &id,
                        has_prepare,
                        has_make_cf,
                        &tests,
                        &nodes,
                    )?;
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
            let publish_mode = payload
                .built_in_kind()
                .and_then(|kind| publication_mode(resolved, kind));
            nodes.push(
                PlanNode::new(id, ordinal, payload, dependencies).with_publish_mode(publish_mode),
            );
        }
        Plan::try_new(nodes)
    }
}

fn publication_mode(config: &ResolvedConfig, kind: StepKind) -> Option<PublishMode> {
    match kind {
        StepKind::ReportPublish => Some(
            config
                .allure
                .as_ref()
                .map_or(PublishMode::Disabled, |allure| allure.publish_mode),
        ),
        StepKind::ReleasePublish => Some(
            config
                .gitflic
                .as_ref()
                .map_or(PublishMode::Disabled, |gitflic| gitflic.publish_mode),
        ),
        StepKind::NotifySend => Some(
            config
                .telegram
                .as_ref()
                .map_or(PublishMode::Disabled, |telegram| telegram.publish_mode),
        ),
        StepKind::Prepare
        | StepKind::Yaxunit
        | StepKind::Va
        | StepKind::MakeCf
        | StepKind::Cleanup => None,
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

fn validate_v2_pipeline(config: &PipelineConfig) -> Result<(), PlannerError> {
    let built_ins = config
        .steps
        .iter()
        .enumerate()
        .filter_map(|(position, step)| match step {
            StepSpec::BuiltIn { step, .. } => Some((position, *step)),
            StepSpec::Exec(_) => None,
        })
        .collect::<Vec<_>>();
    let prepare = built_ins
        .iter()
        .find_map(|(position, kind)| (*kind == StepKind::Prepare).then_some(*position))
        .ok_or(PlannerError::V2MissingPrepare)?;
    let cleanup = built_ins
        .iter()
        .find_map(|(position, kind)| (*kind == StepKind::Cleanup).then_some(*position))
        .ok_or(PlannerError::V2MissingCleanup)?;
    if cleanup != config.steps.len().saturating_sub(1) || cleanup <= prepare {
        return Err(PlannerError::V2CleanupNotTerminal);
    }
    for (position, kind) in &built_ins {
        match kind {
            StepKind::MakeCf if *position <= prepare => {
                return Err(PlannerError::V2MakeBeforePrepare);
            }
            StepKind::ReleasePublish
                if !built_ins.iter().any(|(make_position, make)| {
                    *make == StepKind::MakeCf && make_position < position
                }) =>
            {
                return Err(PlannerError::V2ReleaseBeforeMake);
            }
            _ => {}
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
    version: u8,
    kind: StepKind,
    id: &StepId,
    has_prepare: bool,
    has_make_cf: bool,
    tests: &[StepId],
    preceding: &[PlanNode],
) -> Result<Vec<Dependency>, PlannerError> {
    let preceding_has = |kind| {
        preceding
            .iter()
            .any(|node| node.payload().built_in_kind() == Some(kind))
    };
    match kind {
        StepKind::Yaxunit | StepKind::Va
            if !(if version == 2 {
                preceding_has(StepKind::Prepare)
            } else {
                has_prepare
            }) =>
        {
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
        StepKind::MakeCf if version == 2 => Ok(vec![
            Dependency::artifact(
                StepId::new(StepKind::Prepare.identity()),
                ArtifactKind::PreparedInfobase,
            ),
            Dependency::all_selected_tests_succeeded(tests.to_vec()),
        ]),
        StepKind::ReleasePublish
            if !(if version == 2 {
                preceding_has(StepKind::MakeCf)
            } else {
                has_make_cf
            }) =>
        {
            Err(PlannerError::ReleaseWithoutArtifact)
        }
        StepKind::ReleasePublish => Ok(vec![Dependency::artifact(
            StepId::new(StepKind::MakeCf.identity()),
            if version == 2 {
                ArtifactKind::ReleaseArchive
            } else {
                ArtifactKind::CfArtifact
            },
        )]),
        StepKind::NotifySend => Ok(vec![Dependency::pipeline_terminal(
            preceding.iter().map(|node| node.id().clone()).collect(),
        )]),
        StepKind::Cleanup => Ok(vec![Dependency::pipeline_terminal(
            preceding.iter().map(|node| node.id().clone()).collect(),
        )]),
        StepKind::Prepare | StepKind::MakeCf => Ok(Vec::new()),
    }
}
