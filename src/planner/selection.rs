use super::{Layout, LayoutNode, Planner, ShapePayload};
use crate::domain::{
    Plan, SelectionCatalog, SelectionEdge, SelectionError, StageSelection, StepPayload,
};

impl Planner {
    pub(crate) fn validate_catalog(
        catalog: &SelectionCatalog,
        execution: &crate::domain::PlanExecution,
    ) -> Result<(), super::PlannerError> {
        use crate::config::{PipelineConfig, StepKind, StepSpec};
        use crate::domain::{Dependency, DependencyOrigin, StageDescriptor, StepId};
        let mut steps = Vec::new();
        let mut databases = Vec::new();
        for node in catalog.nodes.iter().filter(|node| node.selectable) {
            match node.step {
                StageDescriptor::BuiltIn { kind } => {
                    let needs = node
                        .edges
                        .iter()
                        .filter(|edge| edge.origin == DependencyOrigin::ExplicitNeeds)
                        .flat_map(|edge| edge.dependency.referenced_ids())
                        .map(|id| {
                            if id.as_str() == "v8.test.va.barrier" {
                                StepId::new("v8.test.va")
                            } else {
                                id.clone()
                            }
                        })
                        .collect::<Vec<_>>();
                    steps.push(StepSpec::BuiltIn {
                        step: kind,
                        needs: (!needs.is_empty()).then_some(needs),
                        va_selection: node
                            .va_group
                            .as_ref()
                            .and_then(|group| group.selection.clone()),
                        extensions: None,
                        timeout: None,
                        retry: 0,
                    });
                    if let Some(database) = node
                        .va_group
                        .as_ref()
                        .and_then(|group| group.database.clone())
                    {
                        databases.push(database);
                    }
                }
                StageDescriptor::Exec => steps.push(StepSpec::Exec(())),
                StageDescriptor::VaBarrier => return Err(super::PlannerError::InvalidVaGroup),
            }
        }
        let version = if steps.iter().any(|step| {
            matches!(
                step,
                StepSpec::BuiltIn {
                    step: StepKind::MakeCfe,
                    ..
                }
            )
        }) || (execution.mode == crate::config::PipelineExecutionMode::Legacy
            && catalog.nodes.iter().any(|node| {
                matches!(
                    node.step,
                    StageDescriptor::BuiltIn {
                        kind: StepKind::MakeCf
                    }
                ) && node
                    .edges
                    .iter()
                    .any(|edge| matches!(edge.dependency, Dependency::Artifact { .. }))
            })) {
            2
        } else {
            1
        };
        let layout = Self::build_layout(
            version,
            execution.max_parallel,
            &PipelineConfig {
                execution_mode: execution.mode,
                steps,
            },
            (!databases.is_empty()).then_some(databases.as_slice()),
        )?;
        let expected = layout.catalog(&[]);
        if serde_json::to_value(&expected.nodes).ok() != serde_json::to_value(&catalog.nodes).ok() {
            return Err(super::PlannerError::InvalidExecution);
        }
        Ok(())
    }
    pub fn build_selected(
        config: &crate::config::ResolvedConfig,
        structure: &crate::config::PipelineStructure,
        selected: &StageSelection,
    ) -> Result<Plan, SelectionError> {
        let catalog = Self::catalog(structure).map_err(SelectionError::InvalidPlan)?;
        let scope = config
            .execution_scope
            .as_ref()
            .ok_or(SelectionError::InvalidPlan(
                super::PlannerError::InvalidExecution,
            ))?;
        if scope.catalog.fingerprint != catalog.fingerprint || &scope.selection != selected {
            return Err(SelectionError::InvalidPlan(
                super::PlannerError::InvalidExecution,
            ));
        }
        Self::build_scoped(config, &catalog, selected)
    }

    pub(super) fn build_scoped(
        config: &crate::config::ResolvedConfig,
        catalog: &SelectionCatalog,
        selected: &StageSelection,
    ) -> Result<Plan, SelectionError> {
        catalog.validate(selected)?;
        let scope = config
            .execution_scope
            .as_ref()
            .ok_or(SelectionError::InvalidPlan(
                super::PlannerError::InvalidExecution,
            ))?;
        let pipeline = config.pipeline(&scope.pipeline).ok_or_else(|| {
            SelectionError::InvalidPlan(super::PlannerError::UnknownPipeline {
                name: scope.pipeline.clone(),
            })
        })?;
        let mut payloads = pipeline.steps.iter();
        let mut nodes = Vec::new();
        let mut included = selected.ids.clone();
        if catalog
            .nodes
            .iter()
            .any(|node| node.va_group.is_some() && selected.ids.contains(&node.id))
        {
            included.insert(crate::domain::StepId::new("v8.test.va.barrier"));
        }
        for shape in &catalog.nodes {
            if !included.contains(&shape.id) {
                continue;
            }
            let (payload, extensions) = if shape.selectable {
                match payloads.next().ok_or_else(|| SelectionError::Unknown {
                    id: shape.id.clone(),
                })? {
                    crate::config::StepSpec::BuiltIn {
                        step,
                        timeout,
                        retry,
                        extensions,
                        ..
                    } => (
                        StepPayload::BuiltIn {
                            kind: *step,
                            timeout: *timeout,
                            retry: *retry,
                        },
                        extensions.clone(),
                    ),
                    crate::config::StepSpec::Exec(spec) => (StepPayload::Exec(spec.clone()), None),
                }
            } else {
                (StepPayload::VaBarrier, None)
            };
            let mode = payload
                .built_in_kind()
                .and_then(|kind| super::publication_mode(config, kind));
            let edges = shape
                .edges
                .iter()
                .map(|edge| crate::domain::project_dependency(&edge.dependency, &included))
                .collect();
            nodes.push(
                crate::domain::PlanNode::new(shape.id.clone(), shape.ordinal, payload, edges)
                    .with_dependency_origins(shape.edges.iter().map(|edge| edge.origin).collect())
                    .with_publish_mode(mode)
                    .with_extensions(extensions)
                    .with_database_reference(shape.database_reference.clone())
                    .with_group_metadata(shape.pipeline_ordinal, shape.va_group.clone()),
            );
        }
        Plan::from_selection(
            nodes,
            crate::domain::PlanExecution {
                mode: pipeline.execution_mode,
                max_parallel: config.scheduling.max_parallel,
            },
            catalog.clone(),
        )
        .map_err(SelectionError::InvalidPlan)
    }
    pub fn catalog_for_plan(plan: &Plan) -> SelectionCatalog {
        let nodes = plan
            .nodes()
            .iter()
            .map(|node| {
                let mut shape = LayoutNode::new(
                    node.id().clone(),
                    node.ordinal(),
                    match node.payload() {
                        StepPayload::BuiltIn { kind, .. } => ShapePayload::BuiltIn { kind: *kind },
                        StepPayload::Exec(_) => ShapePayload::Exec,
                        StepPayload::VaBarrier => ShapePayload::VaBarrier,
                    },
                    Vec::new(),
                );
                shape.va_group = node.va_group().cloned();
                shape.database_reference = node.database_reference().map(str::to_owned);
                shape.pipeline_ordinal = node.pipeline_ordinal();
                shape.edges = node
                    .dependencies()
                    .iter()
                    .zip(node.dependency_origins())
                    .map(|(dependency, origin)| SelectionEdge {
                        dependency: dependency.clone(),
                        origin: *origin,
                    })
                    .collect();
                shape
            })
            .collect();
        Layout {
            nodes,
            execution: plan.execution().clone(),
        }
        .catalog(&[])
    }

    pub fn select(plan: &Plan, selected: &StageSelection) -> Result<Plan, SelectionError> {
        plan.select(selected)
    }
}
