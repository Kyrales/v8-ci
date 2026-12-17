use crate::config::{
    InfobaseConfig, PipelineConfig, PipelineExecutionMode, PublishMode, ResolvedConfig, StepKind,
    StepSpec,
};
use crate::domain::DependencyOrigin;
use crate::domain::{
    ArtifactKind, Dependency, Plan, PlanNode, StepId, StepOrdinal, StepPayload, VaGroup,
};
use std::collections::BTreeSet;
mod blocks;
mod layout;
mod selection;
use layout::{Layout, LayoutNode, ShapePayload};

pub use crate::domain::PlannerError;

pub struct Planner;

impl Planner {
    pub fn catalog(
        structure: &crate::config::PipelineStructure,
    ) -> Result<crate::domain::SelectionCatalog, PlannerError> {
        let mut layout = if let Some(expanded) = &structure.expanded {
            blocks::layout(structure.max_parallel, &structure.definition, expanded)?
        } else {
            Self::build_layout(
                structure.version,
                structure.max_parallel,
                &structure.definition,
                structure.va_databases.as_deref(),
            )?
        };
        for node in &mut layout.nodes {
            node.database_reference = structure.database_references.get(node.id.as_str()).cloned();
        }
        Ok(layout.catalog(&structure.fingerprint_source))
    }
    pub fn build(config: &ResolvedConfig, pipeline: &str) -> Result<Plan, PlannerError> {
        if let Some(scope) = &config.execution_scope {
            if scope.pipeline != pipeline {
                return Err(PlannerError::UnknownPipeline {
                    name: pipeline.to_owned(),
                });
            }
            return Self::build_scoped(config, &scope.catalog, &scope.selection).map_err(|error| {
                match error {
                    crate::domain::SelectionError::InvalidPlan(error) => error,
                    _ => PlannerError::InvalidDependencies {
                        id: StepId::new(pipeline),
                    },
                }
            });
        }
        let expanded = config.expanded_pipelines.get(pipeline);
        let pipeline = config
            .pipeline(pipeline)
            .ok_or_else(|| PlannerError::UnknownPipeline {
                name: pipeline.to_owned(),
            })?;
        Self::build_pipeline(config, pipeline, expanded)
    }

    fn build_pipeline(
        resolved: &ResolvedConfig,
        pipeline: &PipelineConfig,
        expanded: Option<&crate::config::PipelineDefinition>,
    ) -> Result<Plan, PlannerError> {
        let databases = match &resolved.infobase {
            InfobaseConfig::Server(server) => Some(
                server
                    .databases
                    .va_names()
                    .into_iter()
                    .map(str::to_owned)
                    .collect::<Vec<_>>(),
            ),
            InfobaseConfig::File(_) => None,
        };
        let references = expanded
            .map(|definition| crate::config::assignments_for_profile(
                definition, &resolved.infobase, resolved.selected_profile.as_deref()))
            .transpose()
            .map_err(|_| PlannerError::InvalidExecution)?
            .unwrap_or_default();
        let layout = if let Some(definition) = expanded {
            blocks::layout(resolved.scheduling.max_parallel, pipeline, definition)?
        } else {
            Self::build_layout(
                resolved.version,
                resolved.scheduling.max_parallel,
                pipeline,
                databases.as_deref(),
            )?
        };
        let nodes = layout
            .nodes
            .into_iter()
            .map(|node| {
                let extensions = match node
                    .source_position
                    .map(|position| &pipeline.steps[position])
                {
                    Some(StepSpec::BuiltIn { extensions, .. }) => extensions.clone(),
                    _ => None,
                };
                let payload = match node.source_position {
                    None => StepPayload::VaBarrier,
                    Some(position) => match &pipeline.steps[position] {
                        StepSpec::BuiltIn {
                            step,
                            timeout,
                            retry,
                            ..
                        } => StepPayload::BuiltIn {
                            kind: *step,
                            timeout: *timeout,
                            retry: *retry,
                        },
                        StepSpec::Exec(spec) => StepPayload::Exec(spec.clone()),
                    },
                };
                let publish_mode = payload
                    .built_in_kind()
                    .and_then(|kind| publication_mode(resolved, kind));
                let origins = node.edges.iter().map(|edge| edge.origin).collect();
                let reference = references.get(node.id.as_str()).cloned();
                PlanNode::new(
                    node.id,
                    node.ordinal,
                    payload,
                    node.edges.into_iter().map(|edge| edge.dependency).collect(),
                )
                .with_dependency_origins(origins)
                .with_publish_mode(publish_mode)
                .with_extensions(extensions)
                .with_database_reference(reference)
                .with_group_metadata(node.pipeline_ordinal, node.va_group)
            })
            .collect();
        Plan::try_new_with_execution(nodes, layout.execution)
    }

    fn build_layout<E>(
        version: u8,
        max_parallel: usize,
        pipeline: &PipelineConfig<E>,
        va_databases: Option<&[String]>,
    ) -> Result<Layout, PlannerError> {
        validate_payloads(pipeline)?;
        if version == 2 {
            validate_v2_pipeline(pipeline, true)?;
        } else if pipeline.steps.iter().any(|step| {
            matches!(
                step,
                StepSpec::BuiltIn {
                    step: StepKind::MakeCfe,
                    ..
                }
            )
        }) {
            return Err(PlannerError::MakeCfeRequiresV2);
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
                StepSpec::BuiltIn { step, .. } => {
                    let id = instance_id(position, *step);
                    let dependencies = dependencies_for(
                        version,
                        pipeline.execution_mode == PipelineExecutionMode::Graph,
                        *step,
                        &id,
                        has_prepare,
                        has_make_cf,
                        &tests,
                        &nodes,
                    )?;
                    (id, ShapePayload::BuiltIn { kind: *step }, dependencies)
                }
                StepSpec::Exec(_) => (
                    StepId::new(format!("exec.{position}")),
                    ShapePayload::Exec,
                    Vec::new(),
                ),
            };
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
                        let database = va_databases
                            .map(|names| {
                                names
                                    .get(index)
                                    .cloned()
                                    .ok_or(PlannerError::VaDatabaseCount)
                            })
                            .transpose()?;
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
                LayoutNode::new(id, ordinal, payload, dependencies).with_group_metadata(
                    pipeline_ordinal,
                    group,
                    Some(position),
                ),
            );
            if grouped && va_positions.last() == Some(&position) {
                let ordinal = StepOrdinal::new(
                    u32::try_from(nodes.len()).map_err(|_| PlannerError::TooManySteps)?,
                );
                nodes.push(LayoutNode::new(
                    barrier_id.clone(),
                    ordinal,
                    ShapePayload::VaBarrier,
                    vec![Dependency::all_selected_tests_terminal(va_ids.clone())],
                ));
            }
        }
        if pipeline.execution_mode == PipelineExecutionMode::Legacy {
            return Layout::try_new(nodes, pipeline.execution_mode, max_parallel);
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
                        .add_dependency(
                            Dependency::pipeline_terminal(resolved_needs),
                            DependencyOrigin::ExplicitNeeds,
                        );
                }
            }
        }
        add_exec_barriers(&mut nodes);
        Layout::try_new(nodes, pipeline.execution_mode, max_parallel)
    }
}

fn add_exec_barriers(nodes: &mut [LayoutNode]) {
    let execs = nodes
        .iter()
        .filter(|node| matches!(node.payload(), ShapePayload::Exec))
        .map(|node| (node.ordinal(), node.id().clone()))
        .collect::<Vec<_>>();
    for index in 0..nodes.len() {
        if matches!(nodes[index].payload(), ShapePayload::Exec) {
            let preceding = nodes[..index]
                .iter()
                .map(|node| node.id().clone())
                .collect();
            nodes[index].add_dependency(
                Dependency::pipeline_terminal(preceding),
                DependencyOrigin::ExecBarrier,
            );
        } else if !matches!(nodes[index].payload(), ShapePayload::VaBarrier) {
            for (ordinal, id) in &execs {
                if *ordinal < nodes[index].ordinal() {
                    nodes[index].add_dependency(
                        Dependency::pipeline_terminal(vec![id.clone()]),
                        DependencyOrigin::ExecBarrier,
                    );
                }
            }
        }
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
        | StepKind::MakeCfe
        | StepKind::Cleanup
        | StepKind::SonarScan => None,
    }
}

fn validate_payloads<E>(config: &PipelineConfig<E>) -> Result<(), PlannerError> {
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

fn validate_v2_pipeline<E>(config: &PipelineConfig<E>, require_cleanup: bool) -> Result<(), PlannerError> {
    let built_ins = config
        .steps
        .iter()
        .enumerate()
        .filter_map(|(position, step)| match step {
            StepSpec::BuiltIn { step, .. } => Some((position, *step)),
            StepSpec::Exec(_) => None,
        })
        .collect::<Vec<_>>();
    if let Some((publish, _)) = built_ins
        .iter()
        .find(|(_, kind)| *kind == StepKind::ReleasePublish)
        && (!built_ins.iter().any(|(_, kind)| kind.is_release_builder())
            || built_ins
                .iter()
                .any(|(position, kind)| kind.is_release_builder() && position >= publish))
    {
        return Err(PlannerError::V2ReleaseBeforeMake);
    }
    if built_ins.iter().any(|(_, kind)| kind.is_release_builder())
        && built_ins.len() == config.steps.len()
        && built_ins.iter().all(|(_, kind)| {
            kind.is_release_builder()
                || matches!(kind, StepKind::ReleasePublish | StepKind::Cleanup)
        })
    {
        if built_ins.iter().any(|(position, kind)| {
            *kind == StepKind::Cleanup && *position != config.steps.len().saturating_sub(1)
        }) {
            return Err(PlannerError::V2CleanupNotTerminal);
        }
        return Ok(());
    }
    if built_ins
        .iter()
        .any(|(_, kind)| *kind == StepKind::SonarScan)
        && built_ins.iter().all(|(_, kind)| {
            matches!(
                kind,
                StepKind::SonarScan | StepKind::NotifySend | StepKind::Cleanup
            )
        })
    {
        if built_ins.iter().any(|(position, kind)| {
            *kind == StepKind::Cleanup && *position != config.steps.len().saturating_sub(1)
        }) {
            return Err(PlannerError::V2CleanupNotTerminal);
        }
        return Ok(());
    }
    let prepare = built_ins
        .iter()
        .find_map(|(position, kind)| (*kind == StepKind::Prepare).then_some(*position))
        .ok_or(PlannerError::V2MissingPrepare)?;
    let cleanup = built_ins
        .iter()
        .find_map(|(position, kind)| (*kind == StepKind::Cleanup).then_some(*position));
    if require_cleanup && cleanup.is_none() {
        return Err(PlannerError::V2MissingCleanup);
    }
    if cleanup.is_some_and(|position| position != config.steps.len().saturating_sub(1) || position <= prepare) {
        return Err(PlannerError::V2CleanupNotTerminal);
    }
    for (position, kind) in &built_ins {
        match kind {
            kind if kind.is_release_builder() && *position <= prepare => {
                return Err(PlannerError::V2MakeBeforePrepare);
            }
            _ => {}
        }
    }
    Ok(())
}

fn reject_duplicate_built_ins<E>(config: &PipelineConfig<E>) -> Result<(), PlannerError> {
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
    preceding: &[LayoutNode],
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
        StepKind::MakeCf | StepKind::MakeCfe if version == 2 || graph => {
            let mut dependencies = Vec::new();
            if preceding_has(StepKind::Prepare) {
                dependencies.push(Dependency::artifact(
                    StepId::new(StepKind::Prepare.identity()),
                    ArtifactKind::PreparedInfobase,
                ));
            }
            if !tests.is_empty() || preceding_has(StepKind::Prepare) {
                dependencies.push(Dependency::all_selected_tests_succeeded(tests.to_vec()));
            }
            Ok(dependencies)
        }
        StepKind::ReleasePublish if !has_make_cf && !preceding_has(StepKind::MakeCfe) => {
            Err(PlannerError::ReleaseWithoutArtifact)
        }
        StepKind::ReleasePublish => Ok([
            (has_make_cf, StepKind::MakeCf, ArtifactKind::CfArtifact),
            (
                preceding_has(StepKind::MakeCfe),
                StepKind::MakeCfe,
                ArtifactKind::CfeArtifacts,
            ),
        ]
        .into_iter()
        .filter(|(present, _, _)| *present)
        .map(|(_, kind, artifact)| Dependency::artifact(StepId::new(kind.identity()), artifact))
        .collect()),
        StepKind::NotifySend => Ok(vec![Dependency::pipeline_terminal(
            preceding.iter().map(|node| node.id().clone()).collect(),
        )]),
        StepKind::Cleanup => Ok(vec![Dependency::pipeline_terminal(
            preceding.iter().map(|node| node.id().clone()).collect(),
        )]),
        StepKind::Prepare | StepKind::MakeCf | StepKind::MakeCfe | StepKind::SonarScan => {
            Ok(Vec::new())
        }
    }
}
