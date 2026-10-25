use crate::config::{
    InfobaseConfig, PipelineConfig, PipelineExecutionMode, PublishMode, ResolvedConfig, StepKind,
    StepSpec,
};
use crate::domain::{
    ArtifactKind, Dependency, Plan, PlanNode, StepId, StepOrdinal, StepPayload, VaGroup,
};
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
        let va_positions = pipeline
            .steps
            .iter()
            .enumerate()
            .filter_map(|(position, step)| {
                matches!(
                    step,
                    StepSpec::BuiltIn {
                        step: StepKind::Va,
                        ..
                    }
                )
                .then_some(position)
            })
            .collect::<Vec<_>>();
        if let (Some(first), Some(last)) = (va_positions.first(), va_positions.last())
            && last - first + 1 != va_positions.len()
        {
            return Err(PlannerError::SplitVaBlock);
        }
        let grouped = va_positions.len() > 1
            || pipeline.steps.iter().any(|step| {
                matches!(
                    step,
                    StepSpec::BuiltIn {
                        step: StepKind::Va,
                        va_selection: Some(_),
                        ..
                    }
                )
            });
        let instance_id = |position: usize, kind: StepKind| {
            if kind == StepKind::Va && grouped {
                let group_number = va_positions
                    .iter()
                    .position(|value| *value == position)
                    .expect("VA position must belong to the VA block")
                    + 1;
                StepId::new(format!("v8.test.va.{group_number}"))
            } else {
                StepId::new(kind.identity())
            }
        };
        let tests = pipeline
            .steps
            .iter()
            .enumerate()
            .filter_map(|(position, spec)| match spec {
                StepSpec::BuiltIn { step, .. } if step.is_test() => {
                    Some(instance_id(position, *step))
                }
                _ => None,
            })
            .collect::<Vec<_>>();
        let va_ids = va_positions
            .iter()
            .map(|position| instance_id(*position, StepKind::Va))
            .collect::<Vec<_>>();
        let barrier_id = StepId::new("v8.test.va.barrier");
        let has_prepare = built_ins.contains(&StepKind::Prepare);
        let has_make_cf = built_ins.contains(&StepKind::MakeCf);
        let mut nodes = Vec::with_capacity(pipeline.steps.len());

        for (position, step) in pipeline.steps.iter().enumerate() {
            let ordinal = StepOrdinal::new(
                u32::try_from(nodes.len()).map_err(|_| PlannerError::TooManySteps)?,
            );
            let (id, payload, mut dependencies) = match step {
                StepSpec::BuiltIn {
                    step,
                    timeout,
                    retry,
                    ..
                } => {
                    let id = instance_id(position, *step);
                    let dependencies = dependencies_for(
                        resolved.version,
                        pipeline.execution_mode == PipelineExecutionMode::Graph,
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
            if pipeline.execution_mode == PipelineExecutionMode::Legacy
                && grouped
                && va_positions.last().is_some_and(|last| position > *last)
            {
                dependencies.push(Dependency::pipeline_terminal(vec![barrier_id.clone()]));
            }
            let group = if grouped {
                match step {
                    StepSpec::BuiltIn {
                        step: StepKind::Va,
                        va_selection,
                        ..
                    } => {
                        let index = va_positions
                            .iter()
                            .position(|value| *value == position)
                            .ok_or(PlannerError::TooManySteps)?;
                        let database = match &resolved.infobase {
                            InfobaseConfig::Server(server) => Some(
                                server
                                    .databases
                                    .va_names()
                                    .get(index)
                                    .ok_or(PlannerError::VaDatabaseCount)?
                                    .to_string(),
                            ),
                            InfobaseConfig::File(_) => None,
                        };
                        Some(VaGroup {
                            index,
                            selection: va_selection.clone(),
                            database,
                        })
                    }
                    _ => None,
                }
            } else {
                None
            };
            let pipeline_ordinal = grouped.then(|| StepOrdinal::new(position as u32));
            nodes.push(
                PlanNode::new(id, ordinal, payload, dependencies)
                    .with_publish_mode(publish_mode)
                    .with_group_metadata(pipeline_ordinal, group),
            );
            if grouped && va_positions.last() == Some(&position) {
                let ordinal = StepOrdinal::new(
                    u32::try_from(nodes.len()).map_err(|_| PlannerError::TooManySteps)?,
                );
                nodes.push(PlanNode::new(
                    barrier_id.clone(),
                    ordinal,
                    StepPayload::VaBarrier,
                    vec![Dependency::all_selected_tests_terminal(va_ids.clone())],
                ));
            }
        }
        if pipeline.execution_mode == PipelineExecutionMode::Legacy {
            return Plan::try_new(nodes);
        }
        let mut va_needs = None;
        for (position, spec) in pipeline.steps.iter().enumerate() {
            if let StepSpec::BuiltIn { step, needs, .. } = spec {
                if *step == StepKind::Va {
                    if let Some(previous) = va_needs {
                        if previous != needs {
                            return Err(PlannerError::VaNeedsMismatch);
                        }
                    } else {
                        va_needs = Some(needs);
                    }
                }
                let id = instance_id(position, *step);
                let mut resolved_needs = Vec::new();
                for reference in needs.iter().flatten() {
                    let target = if reference.as_str() == "v8.test.va" && grouped {
                        barrier_id.clone()
                    } else {
                        reference.clone()
                    };
                    if !StepKind::from_identity(reference.as_str())
                        .is_some_and(|kind| built_ins.contains(&kind))
                    {
                        return Err(PlannerError::MissingNodeReference {
                            consumer: id.clone(),
                            missing: reference.clone(),
                        });
                    }
                    resolved_needs.push(target);
                }
                if !resolved_needs.is_empty() {
                    nodes
                        .iter_mut()
                        .find(|node| node.id() == &id)
                        .expect("created built-in node")
                        .add_dependency(Dependency::pipeline_terminal(resolved_needs));
                }
            }
        }
        let execs = nodes
            .iter()
            .filter(|node| matches!(node.payload(), StepPayload::Exec(_)))
            .map(|node| (node.ordinal(), node.id().clone()))
            .collect::<Vec<_>>();
        for index in 0..nodes.len() {
            if matches!(nodes[index].payload(), StepPayload::Exec(_)) {
                let preceding = nodes[..index]
                    .iter()
                    .map(|node| node.id().clone())
                    .collect();
                nodes[index].add_dependency(Dependency::pipeline_terminal(preceding));
            } else {
                for (ordinal, id) in &execs {
                    if *ordinal < nodes[index].ordinal() {
                        nodes[index]
                            .add_dependency(Dependency::pipeline_terminal(vec![id.clone()]));
                    }
                }
            }
        }
        Plan::try_new_with_execution(
            nodes,
            crate::domain::PlanExecution {
                mode: pipeline.execution_mode,
                max_parallel: resolved.scheduling.max_parallel,
            },
        )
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
                .map(|provider| provider.publish_mode)
                .or_else(|| config.gitlab.as_ref().map(|provider| provider.publish_mode))
                .unwrap_or(PublishMode::Disabled),
        ),
        StepKind::NotifySend => Some(
            config
                .telegram
                .as_ref()
                .map_or(PublishMode::Disabled, |telegram| telegram.publish_mode),
        ),
        StepKind::Prepare
        | StepKind::Syntax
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
        if kind == StepKind::Va {
            continue;
        }
        let id = StepId::new(kind.identity());
        if !identities.insert(id.clone()) {
            return Err(PlannerError::DuplicateIdentity { id });
        }
    }
    Ok(())
}

#[allow(clippy::too_many_arguments)] // Dependency inputs are resolved together in one planner pass.
fn dependencies_for(
    version: u8,
    graph: bool,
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
        StepKind::Syntax | StepKind::Yaxunit | StepKind::Va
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
        StepKind::Syntax | StepKind::Yaxunit | StepKind::Va => Ok(vec![Dependency::artifact(
            StepId::new(StepKind::Prepare.identity()),
            ArtifactKind::PreparedInfobase,
        )]),
        StepKind::ReportPublish if tests.is_empty() => Err(PlannerError::ReportWithoutTests),
        StepKind::ReportPublish => Ok(vec![Dependency::all_selected_tests_terminal(
            tests.to_vec(),
        )]),
        StepKind::MakeCf if version == 2 || graph => Ok(vec![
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
            ArtifactKind::CfArtifact,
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
