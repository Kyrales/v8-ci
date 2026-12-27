//! Shared, non-executable topology. Both catalog and executable planning use this builder.
use crate::config::{PipelineExecutionMode, StepKind};
use crate::domain::{
    Dependency, DependencyOrigin, PlanExecution, PlannerError, SelectableStage, SelectionCatalog,
    SelectionEdge, StepId, StepOrdinal, VaGroup,
};
use serde::Serialize;
use sha2::{Digest, Sha256};
use std::collections::{BTreeMap, BTreeSet};

#[derive(Clone, Debug, Serialize)]
#[serde(tag = "type", rename_all = "kebab-case")]
pub(super) enum ShapePayload {
    BuiltIn { kind: StepKind },
    Exec,
    VaBarrier,
    Gateway(crate::domain::GatewayPlan),
}

impl ShapePayload {
    pub fn built_in_kind(&self) -> Option<StepKind> {
        match self {
            Self::BuiltIn { kind } => Some(*kind),
            _ => None,
        }
    }
}

#[derive(Clone, Debug, Serialize)]
pub(super) struct LayoutNode {
    pub id: StepId,
    pub ordinal: StepOrdinal,
    pub step: ShapePayload,
    pub pipeline_ordinal: Option<StepOrdinal>,
    pub va_group: Option<VaGroup>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub database_reference: Option<String>,
    pub edges: Vec<SelectionEdge>,
    pub source_position: Option<usize>,
}

impl LayoutNode {
    pub fn new(
        id: StepId,
        ordinal: StepOrdinal,
        step: ShapePayload,
        dependencies: Vec<Dependency>,
    ) -> Self {
        let edges = dependencies
            .into_iter()
            .map(|dependency| SelectionEdge {
                origin: match (&step, &dependency) {
                    (ShapePayload::VaBarrier, _) => DependencyOrigin::VaBarrier,
                    (_, Dependency::Artifact { .. }) => DependencyOrigin::Artifact,
                    _ => DependencyOrigin::AggregateWait,
                },
                dependency,
            })
            .collect();
        Self {
            id,
            ordinal,
            step,
            edges,
            pipeline_ordinal: None,
            va_group: None,
            database_reference: None,
            source_position: None,
        }
    }
    pub fn with_group_metadata(
        mut self,
        ordinal: Option<StepOrdinal>,
        group: Option<VaGroup>,
        source_position: Option<usize>,
    ) -> Self {
        self.pipeline_ordinal = ordinal;
        self.va_group = group;
        self.source_position = source_position;
        self
    }
    pub fn id(&self) -> &StepId {
        &self.id
    }
    pub fn ordinal(&self) -> StepOrdinal {
        self.ordinal
    }
    pub fn payload(&self) -> &ShapePayload {
        &self.step
    }
    pub fn add_dependency(&mut self, dependency: Dependency, origin: DependencyOrigin) {
        self.edges.push(SelectionEdge { dependency, origin });
    }
}

pub(super) struct Layout {
    pub nodes: Vec<LayoutNode>,
    pub execution: PlanExecution,
}

impl Layout {
    pub(super) fn bind_databases(&mut self, databases: &crate::config::DatabaseAssignments) {
        let profile = crate::config::ProfileDatabases::new(databases);
        for node in &mut self.nodes {
            let Some(kind) = node.step.built_in_kind() else { continue };
            let index = node.va_group.as_ref().map_or(0, |group| group.index);
            node.database_reference = profile.name(kind, index).map(str::to_owned);
            if !self.execution.expanded && let Some(group) = &mut node.va_group {
                group.database = node.database_reference.clone();
            }
        }
    }

    pub fn try_new(
        nodes: Vec<LayoutNode>,
        mode: PipelineExecutionMode,
        max_parallel: usize,
    ) -> Result<Self, PlannerError> {
        if max_parallel == 0 {
            return Err(PlannerError::InvalidExecution);
        }
        let mut positions = BTreeMap::new();
        let mut ordinals = BTreeSet::new();
        for (position, node) in nodes.iter().enumerate() {
            if !ordinals.insert(node.ordinal) {
                return Err(PlannerError::DuplicateOrdinal {
                    ordinal: node.ordinal,
                });
            }
            if positions.insert(node.id.clone(), position).is_some() {
                return Err(PlannerError::DuplicateIdentity {
                    id: node.id.clone(),
                });
            }
        }
        let mut predecessors = vec![BTreeSet::new(); nodes.len()];
        for (position, node) in nodes.iter().enumerate() {
            for id in node
                .edges
                .iter()
                .flat_map(|edge| edge.dependency.referenced_ids())
            {
                let reference =
                    positions
                        .get(id)
                        .ok_or_else(|| PlannerError::MissingNodeReference {
                            consumer: node.id.clone(),
                            missing: id.clone(),
                        })?;
                predecessors[position].insert(*reference);
            }
        }
        // Iterative topological validation avoids recursion on untrusted YAML.
        let mut done = BTreeSet::new();
        loop {
            let previous = done.len();
            for (position, required) in predecessors.iter().enumerate() {
                if required.is_subset(&done) {
                    done.insert(position);
                }
            }
            if done.len() == nodes.len() {
                break;
            }
            if done.len() == previous {
                return Err(PlannerError::Cycle);
            }
        }
        Ok(Self {
            nodes,
            execution: PlanExecution { mode, max_parallel, expanded: false },
        })
    }

    pub fn catalog(&self, fingerprint_source: &[u8]) -> SelectionCatalog {
        let mut requirements = self
            .nodes
            .iter()
            .map(|node| {
                let ids = node
                    .edges
                    .iter()
                    .filter(|edge| {
                        matches!(
                            edge.origin,
                            DependencyOrigin::Artifact | DependencyOrigin::ExplicitNeeds | DependencyOrigin::Gateway
                        )
                    })
                    .flat_map(|edge| edge.dependency.referenced_ids().iter().cloned())
                    .collect::<BTreeSet<_>>();
                (node.id.clone(), ids)
            })
            .collect::<BTreeMap<_, _>>();
        // An explicit reference to a technical VA barrier means every original group.
        for node in &self.nodes {
            if matches!(node.step, ShapePayload::VaBarrier) {
                requirements.insert(
                    node.id.clone(),
                    node.edges
                        .iter()
                        .flat_map(|edge| edge.dependency.referenced_ids().iter().cloned())
                        .collect(),
                );
            }
        }
        loop {
            let previous = requirements.clone();
            for required in requirements.values_mut() {
                for id in required.clone() {
                    if let Some(transitive) = previous.get(&id) {
                        required.extend(transitive.iter().cloned());
                    }
                }
            }
            if previous == requirements {
                break;
            }
        }
        let technical = self
            .nodes
            .iter()
            .filter(|node| matches!(node.step, ShapePayload::VaBarrier))
            .map(|node| &node.id)
            .collect::<BTreeSet<_>>();
        let nodes = self
            .nodes
            .iter()
            .map(|node| SelectableStage {
                id: node.id.clone(),
                ordinal: node.ordinal,
                pipeline_ordinal: node.pipeline_ordinal,
                step: match &node.step {
                    ShapePayload::BuiltIn { kind } => {
                        crate::domain::StageDescriptor::BuiltIn { kind: *kind }
                    }
                    ShapePayload::Exec => crate::domain::StageDescriptor::Exec,
                    ShapePayload::VaBarrier => crate::domain::StageDescriptor::VaBarrier,
                    ShapePayload::Gateway(gate) => crate::domain::StageDescriptor::Gateway(gate.clone()),
                },
                required_ids: requirements[&node.id]
                    .iter()
                    .filter(|id| !technical.contains(id))
                    .cloned()
                    .collect(),
                va_group: node.va_group.clone(),
                database_reference: node.database_reference.clone(),
                selectable: !technical.contains(&node.id),
                edges: node.edges.clone(),
            })
            .collect();
        let mut hash = Sha256::new();
        hash.update(fingerprint_source);
        hash.update(
            serde_json::to_vec(&self.execution).expect("execution settings are JSON serializable"),
        );
        hash.update(serde_json::to_vec(&self.nodes).expect("topology is JSON serializable"));
        SelectionCatalog {
            nodes,
            fingerprint: format!("{:x}", hash.finalize()),
        }
    }
}
