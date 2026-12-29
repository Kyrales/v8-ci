use super::{GatewayBranch, GatewayPlan, ArtifactKind, DependencyOrigin, StepId, StepOrdinal, StepPayload};
use crate::config::{
    ExecSpec, PipelineExecutionMode, PublishMode, SecretRef, SecretString, StepKind,
    VaStepSelection,
};
use serde::ser::{Serialize, SerializeStruct, Serializer};
use serde::{Deserialize, Serialize as DeriveSerialize};
use std::collections::{BTreeMap, BTreeSet};
use std::path::PathBuf;
use std::time::Duration;

#[derive(Clone, Debug, Deserialize, Eq, Ord, PartialEq, PartialOrd, DeriveSerialize)]
#[serde(rename_all = "kebab-case")]
pub enum Dependency {
    Gateway {
        controller: StepId,
        branch: GatewayBranch,
        #[serde(default, skip_serializing_if = "Vec::is_empty")]
        via: Vec<StepId>,
    },
    Artifact {
        producer: StepId,
        artifact: ArtifactKind,
    },
    AllSelectedTestsTerminal {
        tests: Vec<StepId>,
    },
    AllSelectedTestsSucceeded {
        tests: Vec<StepId>,
    },
    PipelineTerminal {
        nodes: Vec<StepId>,
    },
}

impl Dependency {
    pub(crate) fn gateway_admits_with(
        &self,
        decision: Option<GatewayBranch>,
        mut excluded: impl FnMut(&StepId) -> bool,
    ) -> bool {
        match self {
            Self::Gateway { branch, via, .. } =>
                decision.is_some_and(|actual| actual == *branch || via.iter().any(|id| !excluded(id))),
            _ => true,
        }
    }

    pub(crate) fn gateway_join_inputs(
        kind: Option<StepKind>,
        edges: &[super::SelectionEdge],
        reachable: &BTreeSet<StepId>,
    ) -> Vec<StepId> {
        let inputs = edges.iter().filter(|edge| {
            edge.origin == DependencyOrigin::ExplicitNeeds ||
                (kind == Some(StepKind::ReportPublish) &&
                    matches!(edge.dependency, Self::AllSelectedTestsTerminal { .. }))
        }).flat_map(|edge| edge.dependency.referenced_ids());
        inputs.filter(|id| reachable.contains(*id)).cloned()
            .collect::<BTreeSet<_>>().into_iter().collect()
    }

    pub(crate) fn gateway_branch_reachable(
        roots: &[StepId],
        explicit_needs: &BTreeMap<StepId, Vec<StepId>>,
        controllers: &BTreeMap<&StepId, &StepId>,
    ) -> BTreeSet<StepId> {
        let mut children = BTreeMap::<&StepId, Vec<&StepId>>::new();
        for (child, parents) in explicit_needs {
            if !controllers.contains_key(child) {
                for parent in parents {
                    children.entry(parent).or_default().push(child);
                }
            }
        }
        for (&child, &controller) in controllers {
            children.entry(controller).or_default().push(child);
        }
        let mut reachable = BTreeSet::new();
        let mut pending = roots.iter().collect::<Vec<_>>();
        while let Some(node) = pending.pop() {
            if reachable.insert(node.clone()) && let Some(next) = children.get(node) {
                pending.extend(next.iter().copied());
            }
        }
        reachable
    }

    pub fn artifact(producer: StepId, artifact: ArtifactKind) -> Self {
        Self::Artifact { producer, artifact }
    }

    pub fn all_selected_tests_terminal(tests: Vec<StepId>) -> Self {
        Self::AllSelectedTestsTerminal { tests }
    }

    pub fn all_selected_tests_succeeded(tests: Vec<StepId>) -> Self {
        Self::AllSelectedTestsSucceeded { tests }
    }

    pub fn pipeline_terminal(nodes: Vec<StepId>) -> Self {
        Self::PipelineTerminal { nodes }
    }

    pub(crate) fn referenced_ids(&self) -> &[StepId] {
        match self {
            Self::Artifact { producer, .. } => std::slice::from_ref(producer),
            Self::Gateway { controller, .. } => std::slice::from_ref(controller),
            Self::AllSelectedTestsTerminal { tests }
            | Self::AllSelectedTestsSucceeded { tests } => tests,
            Self::PipelineTerminal { nodes } => nodes,
        }
    }
}

#[derive(Clone, Debug, Eq, Ord, PartialEq, PartialOrd)]
pub enum Completion {
    ArtifactSucceeded(StepId),
    Succeeded(StepId),
    Terminal(StepId),
    /// The stage is terminal because a gateway excluded it from the route.
    GatewaySkipped(StepId),
}

impl Completion {
    pub fn artifact_succeeded(id: StepId) -> Self {
        Self::ArtifactSucceeded(id)
    }

    pub fn terminal(id: StepId) -> Self {
        Self::Terminal(id)
    }

    pub fn succeeded(id: StepId) -> Self {
        Self::Succeeded(id)
    }

    fn id(&self) -> &StepId {
        match self {
            Self::ArtifactSucceeded(id) | Self::Succeeded(id) | Self::Terminal(id) | Self::GatewaySkipped(id) => id,
        }
    }
}

#[derive(Clone, Debug, DeriveSerialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct VaGroup {
    pub index: usize,
    pub selection: Option<VaStepSelection>,
    pub database: Option<String>,
}

#[derive(Clone, Debug)]
pub struct PlanNode {
    id: StepId,
    ordinal: StepOrdinal,
    payload: StepPayload,
    publish_mode: Option<PublishMode>,
    pipeline_ordinal: Option<StepOrdinal>,
    va_group: Option<VaGroup>,
    extensions: Option<Vec<String>>,
    database_reference: Option<String>,
    dependencies: Vec<Dependency>,
    dependency_origins: Vec<DependencyOrigin>,
}

impl PlanNode {
    pub(crate) fn new(
        id: StepId,
        ordinal: StepOrdinal,
        payload: StepPayload,
        dependencies: Vec<Dependency>,
    ) -> Self {
        let dependency_origins = dependencies
            .iter()
            .map(|dependency| match dependency {
                Dependency::Artifact { .. } => DependencyOrigin::Artifact,
                _ => DependencyOrigin::AggregateWait,
            })
            .collect();
        Self {
            id,
            ordinal,
            payload,
            publish_mode: None,
            pipeline_ordinal: None,
            va_group: None,
            extensions: None,
            database_reference: None,
            dependencies,
            dependency_origins,
        }
    }

    pub(crate) fn with_publish_mode(mut self, publish_mode: Option<PublishMode>) -> Self {
        self.publish_mode = publish_mode;
        self
    }

    pub(crate) fn with_group_metadata(
        mut self,
        pipeline_ordinal: Option<StepOrdinal>,
        va_group: Option<VaGroup>,
    ) -> Self {
        self.pipeline_ordinal = pipeline_ordinal;
        self.va_group = va_group;
        self
    }

    pub(crate) fn with_database_reference(mut self, reference: Option<String>) -> Self {
        self.database_reference = reference;
        self
    }

    pub fn database_reference(&self) -> Option<&str> {
        self.database_reference.as_deref()
    }

    pub fn va_group(&self) -> Option<&VaGroup> {
        self.va_group.as_ref()
    }

    pub(crate) fn with_extensions(mut self, extensions: Option<Vec<String>>) -> Self {
        self.extensions = extensions;
        self
    }

    pub fn extensions(&self) -> Option<&[String]> {
        self.extensions.as_deref()
    }

    pub(crate) fn pipeline_ordinal(&self) -> Option<StepOrdinal> {
        self.pipeline_ordinal
    }

    pub fn id(&self) -> &StepId {
        &self.id
    }

    pub const fn ordinal(&self) -> StepOrdinal {
        self.ordinal
    }

    pub fn payload(&self) -> &StepPayload {
        &self.payload
    }

    pub fn dependencies(&self) -> &[Dependency] {
        &self.dependencies
    }

    pub(crate) fn with_dependency_origins(mut self, origins: Vec<DependencyOrigin>) -> Self {
        self.dependency_origins = origins;
        self
    }

    pub(crate) fn dependency_origins(&self) -> &[DependencyOrigin] {
        &self.dependency_origins
    }
}

impl Serialize for PlanNode {
    fn serialize<S>(&self, serializer: S) -> Result<S::Ok, S::Error>
    where
        S: Serializer,
    {
        let mut node = serializer.serialize_struct(
            "PlanNode",
            4 + usize::from(self.pipeline_ordinal.is_some())
                + usize::from(self.va_group.is_some())
                + usize::from(self.extensions.is_some())
                + usize::from(self.database_reference.is_some()),
        )?;
        if let Some(ordinal) = self.pipeline_ordinal {
            node.serialize_field("pipeline_ordinal", &ordinal)?;
        }
        if let Some(group) = &self.va_group {
            node.serialize_field("va_group", group)?;
        }
        if let Some(extensions) = &self.extensions {
            node.serialize_field("extensions", extensions)?;
        }
        if let Some(reference) = &self.database_reference {
            node.serialize_field("database_reference", reference)?;
        }
        node.serialize_field("id", &self.id)?;
        node.serialize_field("ordinal", &self.ordinal)?;
        node.serialize_field(
            "step",
            &StablePayload::from((&self.payload, self.publish_mode)),
        )?;
        node.serialize_field("dependencies", &self.dependencies)?;
        node.end()
    }
}

#[derive(DeriveSerialize)]
#[serde(tag = "type", rename_all = "kebab-case")]
enum StablePayload<'a> {
    Gateway(&'a GatewayPlan),
    VaBarrier,
    BuiltIn {
        kind: &'static str,
        #[serde(skip_serializing_if = "Option::is_none")]
        publish_mode: Option<PublishMode>,
        timeout_ms: Option<u128>,
        retry: u8,
    },
    Exec {
        timeout_ms: Option<u128>,
        env_names: Vec<&'a str>,
    },
}

impl<'a> From<(&'a StepPayload, Option<PublishMode>)> for StablePayload<'a> {
    fn from((payload, publish_mode): (&'a StepPayload, Option<PublishMode>)) -> Self {
        match payload {
            StepPayload::BuiltIn {
                kind,
                timeout,
                retry,
            } => Self::BuiltIn {
                kind: kind.identity(),
                publish_mode,
                timeout_ms: timeout.map(|value| value.as_millis()),
                retry: *retry,
            },
            StepPayload::VaBarrier => Self::VaBarrier,
            StepPayload::Gateway(gate) => Self::Gateway(gate),
            StepPayload::Exec(spec) => Self::Exec {
                timeout_ms: spec.timeout.map(|value| value.as_millis()),
                env_names: spec.env.keys().map(String::as_str).collect(),
            },
        }
    }
}

#[derive(Clone, Debug, DeriveSerialize)]
pub struct Plan {
    #[serde(skip_serializing_if = "PlanExecution::is_legacy")]
    execution: PlanExecution,
    nodes: Vec<PlanNode>,
    #[serde(rename = "selection_catalog", skip_serializing_if = "Option::is_none")]
    selection_source: Option<Box<super::SelectionCatalog>>,
    #[serde(skip_serializing_if = "Option::is_none")]
    selection: Option<super::SelectionMetadata>,
}

#[derive(Clone, Debug, Deserialize, DeriveSerialize)]
#[serde(deny_unknown_fields)]
pub struct PlanExecution {
    pub mode: PipelineExecutionMode,
    pub max_parallel: usize,
    #[serde(default, skip_serializing_if = "std::ops::Not::not")]
    pub expanded: bool,
}
impl Default for PlanExecution {
    fn default() -> Self {
        Self {
            mode: PipelineExecutionMode::Legacy,
            max_parallel: 1,
            expanded: false,
        }
    }
}
impl PlanExecution {
    fn is_legacy(&self) -> bool {
        self.mode == PipelineExecutionMode::Legacy
    }
}

pub struct PlanPrefix<'a> {
    pub target: &'a StepId,
    pub nodes: Vec<&'a PlanNode>,
}

#[derive(Clone, Debug, DeriveSerialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct ExecutablePlanSnapshotV1 {
    schema_version: u8,
    nodes: Vec<ExecutableNodeSnapshot>,
}

#[derive(Clone, Debug, DeriveSerialize, Deserialize)]
#[serde(deny_unknown_fields)]
struct ExecutableNodeSnapshot {
    id: StepId,
    ordinal: StepOrdinal,
    payload: ExecutablePayloadSnapshot,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    publish_mode: Option<PublishMode>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pipeline_ordinal: Option<StepOrdinal>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    va_group: Option<VaGroup>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    extensions: Option<Vec<String>>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    database_reference: Option<String>,
    dependencies: Vec<Dependency>,
}

#[derive(Clone, Debug, DeriveSerialize, Deserialize)]
#[serde(tag = "type", rename_all = "kebab-case")]
enum ExecutablePayloadSnapshot {
    Gateway(GatewayPlan),
    VaBarrier,
    BuiltIn {
        kind: StepKind,
        timeout_ms: Option<u64>,
        retry: u8,
    },
    Exec {
        command: PathBuf,
        args: Vec<String>,
        cwd: PathBuf,
        env: BTreeMap<String, String>,
        timeout_ms: Option<u64>,
    },
}

impl ExecutablePlanSnapshotV1 {
    const MAX_BYTES: usize = 4 * 1024 * 1024;
    pub(crate) const MAX_BYTES_FOR_STORE: u64 = Self::MAX_BYTES as u64;

    pub fn from_plan(plan: &Plan) -> Self {
        let nodes = plan
            .nodes
            .iter()
            .map(|node| ExecutableNodeSnapshot {
                id: node.id.clone(),
                ordinal: node.ordinal,
                payload: match &node.payload {
                    StepPayload::BuiltIn {
                        kind,
                        timeout,
                        retry,
                    } => ExecutablePayloadSnapshot::BuiltIn {
                        kind: *kind,
                        timeout_ms: timeout.map(duration_millis),
                        retry: *retry,
                    },
                    StepPayload::VaBarrier => ExecutablePayloadSnapshot::VaBarrier,
                    StepPayload::Gateway(gate) => ExecutablePayloadSnapshot::Gateway(gate.clone()),
                    StepPayload::Exec(spec) => ExecutablePayloadSnapshot::Exec {
                        command: spec.command.clone(),
                        args: spec.args.clone(),
                        cwd: spec.cwd.clone(),
                        env: spec
                            .env
                            .keys()
                            .map(|name| (name.clone(), name.clone()))
                            .collect(),
                        timeout_ms: spec.timeout.map(duration_millis),
                    },
                },
                publish_mode: node.publish_mode,
                pipeline_ordinal: node.pipeline_ordinal,
                va_group: node.va_group.clone(),
                extensions: node.extensions.clone(),
                database_reference: node.database_reference.clone(),
                dependencies: node.dependencies.clone(),
            })
            .collect();
        Self {
            schema_version: 1,
            nodes,
        }
    }

    pub fn decode_strict(bytes: &[u8]) -> Result<Self, ExecutablePlanSnapshotError> {
        if bytes.len() > Self::MAX_BYTES {
            return Err(ExecutablePlanSnapshotError::TooLarge);
        }
        let snapshot: Self =
            serde_json::from_slice(bytes).map_err(|_| ExecutablePlanSnapshotError::InvalidJson)?;
        if snapshot.schema_version != 1 {
            return Err(ExecutablePlanSnapshotError::UnsupportedVersion);
        }
        Ok(snapshot)
    }

    pub fn into_plan(self) -> Result<Plan, ExecutablePlanSnapshotError> {
        Plan::try_new(self.into_nodes()?).map_err(ExecutablePlanSnapshotError::InvalidPlan)
    }

    fn into_nodes(self) -> Result<Vec<PlanNode>, ExecutablePlanSnapshotError> {
        if self.schema_version != 1 {
            return Err(ExecutablePlanSnapshotError::UnsupportedVersion);
        }
        let nodes = self
            .nodes
            .into_iter()
            .map(|node| {
                let payload = match node.payload {
                    ExecutablePayloadSnapshot::VaBarrier => StepPayload::VaBarrier,
                    ExecutablePayloadSnapshot::Gateway(gate) => StepPayload::Gateway(gate),
                    ExecutablePayloadSnapshot::BuiltIn {
                        kind,
                        timeout_ms,
                        retry,
                    } => StepPayload::BuiltIn {
                        kind,
                        timeout: timeout_ms.map(Duration::from_millis),
                        retry,
                    },
                    ExecutablePayloadSnapshot::Exec {
                        command,
                        args,
                        cwd,
                        env,
                        timeout_ms,
                    } => {
                        let env = env
                            .into_iter()
                            .map(|(name, reference)| {
                                SecretRef::new(reference.clone())
                                    .map_err(|_| ExecutablePlanSnapshotError::InvalidSecretRef)?;
                                Ok((name, SecretString::new(format!("${{{reference}}}"))))
                            })
                            .collect::<Result<_, ExecutablePlanSnapshotError>>()?;
                        StepPayload::Exec(ExecSpec {
                            command,
                            args,
                            cwd,
                            env,
                            timeout: timeout_ms.map(Duration::from_millis),
                        })
                    }
                };
                Ok(
                    PlanNode::new(node.id, node.ordinal, payload, node.dependencies)
                        .with_publish_mode(node.publish_mode)
                        .with_extensions(node.extensions)
                        .with_database_reference(node.database_reference)
                        .with_group_metadata(node.pipeline_ordinal, node.va_group),
                )
            })
            .collect::<Result<Vec<_>, ExecutablePlanSnapshotError>>()?;
        Ok(nodes)
    }
}

fn duration_millis(duration: Duration) -> u64 {
    u64::try_from(duration.as_millis()).unwrap_or(u64::MAX)
}

#[derive(Clone, Debug, DeriveSerialize)]
#[serde(untagged)]
pub enum ExecutablePlanSnapshot {
    V1(ExecutablePlanSnapshotV1),
    V2(ExecutablePlanSnapshotV2),
    V3(ExecutablePlanSnapshotV3),
}

#[derive(Clone, Debug, DeriveSerialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct ExecutablePlanSnapshotV3 {
    schema_version: u8,
    nodes: Vec<ExecutableNodeSnapshot>,
    execution: PlanExecution,
    selection_catalog: super::SelectionCatalog,
}

#[derive(Clone, Debug, DeriveSerialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct ExecutablePlanSnapshotV2 {
    schema_version: u8,
    nodes: Vec<ExecutableNodeSnapshot>,
    execution: PlanExecution,
}

impl ExecutablePlanSnapshot {
    pub(crate) const MAX_BYTES_FOR_STORE: u64 = ExecutablePlanSnapshotV1::MAX_BYTES_FOR_STORE;

    pub fn from_plan(plan: &Plan) -> Self {
        let v1 = ExecutablePlanSnapshotV1::from_plan(plan);
        if let Some(catalog) = &plan.selection_source {
            return Self::V3(ExecutablePlanSnapshotV3 {
                schema_version: 3,
                nodes: v1.nodes,
                execution: plan.execution.clone(),
                selection_catalog: (**catalog).clone(),
            });
        }
        if plan.execution.mode == PipelineExecutionMode::Legacy {
            Self::V1(v1)
        } else {
            Self::V2(ExecutablePlanSnapshotV2 {
                schema_version: 2,
                nodes: v1.nodes,
                execution: plan.execution.clone(),
            })
        }
    }

    pub fn decode_strict(bytes: &[u8]) -> Result<Self, ExecutablePlanSnapshotError> {
        if bytes.len() > ExecutablePlanSnapshotV1::MAX_BYTES {
            return Err(ExecutablePlanSnapshotError::TooLarge);
        }
        let header: serde_json::Value =
            serde_json::from_slice(bytes).map_err(|_| ExecutablePlanSnapshotError::InvalidJson)?;
        match header.get("schema_version").and_then(|v| v.as_u64()) {
            Some(1) => ExecutablePlanSnapshotV1::decode_strict(bytes).map(Self::V1),
            Some(2) => serde_json::from_slice(bytes)
                .map(Self::V2)
                .map_err(|_| ExecutablePlanSnapshotError::InvalidJson),
            Some(3) => serde_json::from_slice(bytes)
                .map(Self::V3)
                .map_err(|_| ExecutablePlanSnapshotError::InvalidJson),
            _ => Err(ExecutablePlanSnapshotError::UnsupportedVersion),
        }
    }

    pub fn into_plan(self) -> Result<Plan, ExecutablePlanSnapshotError> {
        match self {
            Self::V1(v1) => v1.into_plan(),
            Self::V2(v2) => {
                if v2.schema_version != 2 || v2.execution.mode != PipelineExecutionMode::Graph {
                    return Err(ExecutablePlanSnapshotError::UnsupportedVersion);
                }
                let mut nodes = ExecutablePlanSnapshotV1 {
                    schema_version: 1,
                    nodes: v2.nodes,
                }
                .into_nodes()?;
                if v2.execution.expanded {
                    let exec_ordinals = exec_ordinals(&nodes);
                    for node in &mut nodes {
                        let explicit = expanded_yaml_needs_range(node, &exec_ordinals);
                        for (index, dependency) in node.dependencies.iter().enumerate() {
                            node.dependency_origins[index] = match dependency {
                                Dependency::Gateway { .. } => DependencyOrigin::Gateway,
                                Dependency::PipelineTerminal { nodes } if
                                    matches!(&node.payload, StepPayload::Gateway(gate) if &gate.inputs == nodes) ||
                                    explicit.contains(&index) =>
                                        DependencyOrigin::ExplicitNeeds,
                                _ => node.dependency_origins[index],
                            };
                        }
                    }
                }
                Plan::try_new_with_execution(nodes, v2.execution)
                    .map_err(ExecutablePlanSnapshotError::InvalidPlan)
            }
            Self::V3(v3) => {
                if v3.schema_version != 3 {
                    return Err(ExecutablePlanSnapshotError::UnsupportedVersion);
                }
                crate::planner::Planner::validate_catalog(&v3.selection_catalog, &v3.execution)
                    .map_err(ExecutablePlanSnapshotError::InvalidPlan)?;
                let mut nodes = ExecutablePlanSnapshotV1 {
                    schema_version: 1,
                    nodes: v3.nodes,
                }
                .into_nodes()?;
                let included = nodes
                    .iter()
                    .map(|node| node.id.clone())
                    .collect::<BTreeSet<_>>();
                for node in &mut nodes {
                    let original = v3
                        .selection_catalog
                        .nodes
                        .iter()
                        .find(|original| original.id == node.id)
                        .ok_or(ExecutablePlanSnapshotError::InvalidJson)?;
                    let expected = original
                        .edges
                        .iter()
                        .map(|edge| project_dependency(&edge.dependency, &included))
                        .collect::<Vec<_>>();
                    if expected != node.dependencies {
                        return Err(ExecutablePlanSnapshotError::InvalidPlan(
                            PlannerError::InvalidDependencies {
                                id: node.id.clone(),
                            },
                        ));
                    }
                    node.dependency_origins =
                        original.edges.iter().map(|edge| edge.origin).collect();
                }
                Plan::from_selection(nodes, v3.execution, v3.selection_catalog)
                    .map_err(ExecutablePlanSnapshotError::InvalidPlan)
            }
        }
    }
}

#[derive(Clone, Debug, Eq, PartialEq, thiserror::Error)]
pub enum ExecutablePlanSnapshotError {
    #[error("executable plan snapshot exceeds the bounded size")]
    TooLarge,
    #[error("executable plan snapshot JSON is invalid or contains unknown fields")]
    InvalidJson,
    #[error("unsupported executable plan snapshot version")]
    UnsupportedVersion,
    #[error("invalid executable plan environment secret reference")]
    InvalidSecretRef,
    #[error("invalid executable plan: {0}")]
    InvalidPlan(PlannerError),
}

impl Plan {
    pub(crate) fn from_selection(
        nodes: Vec<PlanNode>,
        execution: PlanExecution,
        catalog: super::SelectionCatalog,
    ) -> Result<Self, PlannerError> {
        Self::validate_nodes(nodes, execution, Some(Box::new(catalog)))
    }
    pub(crate) fn try_new(nodes: Vec<PlanNode>) -> Result<Self, PlannerError> {
        Self::try_new_with_execution(nodes, PlanExecution::default())
    }

    pub(crate) fn try_new_with_execution(
        nodes: Vec<PlanNode>,
        execution: PlanExecution,
    ) -> Result<Self, PlannerError> {
        Self::validate_nodes(nodes, execution, None)
    }

    fn validate_nodes(
        mut nodes: Vec<PlanNode>,
        execution: PlanExecution,
        source: Option<Box<super::SelectionCatalog>>,
    ) -> Result<Self, PlannerError> {
        if execution.max_parallel == 0 {
            return Err(PlannerError::InvalidExecution);
        }
        nodes.sort_by_key(|node| (node.ordinal, node.id.clone()));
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
        for node in &nodes {
            for dependency in &node.dependencies {
                for referenced in dependency.referenced_ids() {
                    if !positions.contains_key(referenced) {
                        return Err(PlannerError::MissingNodeReference {
                            consumer: node.id.clone(),
                            missing: referenced.clone(),
                        });
                    }
                }
            }
        }
        if contains_cycle(&nodes, &positions) {
            return Err(PlannerError::Cycle);
        }
        if execution.expanded {
            validate_expanded_semantics(&nodes, &execution, source.as_deref())?;
        } else {
            validate_semantics(&nodes, execution.mode, source.as_deref())?;
        }
        let selection = source.as_ref().map(|catalog| super::SelectionMetadata {
            mode: super::SelectionMode::Subset,
            ids: nodes
                .iter()
                .filter(|node| !matches!(node.payload, StepPayload::VaBarrier))
                .map(|node| node.id.clone())
                .collect(),
            catalog_fingerprint: catalog.fingerprint.clone(),
        });
        Ok(Self {
            nodes,
            execution,
            selection_source: source,
            selection,
        })
    }

    /// Projects only a previously validated full plan. Strict snapshot constructors
    /// still reject sparse identities unless accompanied by this original context.
    pub(crate) fn select(
        &self,
        selected: &super::StageSelection,
    ) -> Result<Self, super::SelectionError> {
        let catalog = self
            .selection_source
            .as_deref()
            .cloned()
            .unwrap_or_else(|| crate::planner::Planner::catalog_for_plan(self));
        let included = catalog.execution_ids(selected)?;
        let mut nodes = Vec::new();
        for node in &self.nodes {
            if !included.contains(&node.id) {
                continue;
            }
            let mut projected = node.clone();
            projected.dependencies = node
                .dependencies
                .iter()
                .map(|dependency| project_dependency(dependency, &included))
                .collect();
            nodes.push(projected);
        }
        if nodes
            .iter()
            .map(|node| node.id.clone())
            .collect::<BTreeSet<_>>()
            != included
        {
            return Err(super::SelectionError::InvalidPlan(
                PlannerError::InvalidExecution,
            ));
        }
        Self::validate_nodes(nodes, self.execution.clone(), Some(Box::new(catalog)))
            .map_err(super::SelectionError::InvalidPlan)
    }

    pub fn execution(&self) -> &PlanExecution {
        &self.execution
    }

    pub fn selection(&self) -> Option<&super::SelectionMetadata> {
        self.selection.as_ref()
    }

    pub fn selection_catalog(&self) -> Option<&super::SelectionCatalog> {
        self.selection_source.as_deref()
    }

    pub fn nodes(&self) -> &[PlanNode] {
        &self.nodes
    }

    pub(crate) fn has_wave_over_parallel_limit(&self) -> bool {
        if self.execution.mode == PipelineExecutionMode::Legacy {
            return false;
        }
        let mut finished = BTreeSet::new();
        while finished.len() < self.nodes.len() {
            let ready = self.nodes.iter().filter(|node| {
                !finished.contains(node.id()) && node.dependencies().iter()
                    .flat_map(Dependency::referenced_ids)
                    .all(|id| finished.contains(id))
            }).collect::<Vec<_>>();
            if ready.iter().filter(|node| !matches!(node.payload(), StepPayload::VaBarrier | StepPayload::Gateway(_))).count()
                > self.execution.max_parallel
            {
                return true;
            }
            if ready.is_empty() {
                break;
            }
            finished.extend(ready.into_iter().map(PlanNode::id));
        }
        false
    }

    pub fn node(&self, id: &StepId) -> Option<&PlanNode> {
        self.nodes.iter().find(|node| &node.id == id)
    }

    pub fn dependencies(&self, id: &StepId) -> Option<&[Dependency]> {
        self.node(id).map(PlanNode::dependencies)
    }

    pub fn exec(&self, id: &StepId) -> Option<&crate::config::ExecSpec> {
        match self.node(id)?.payload() {
            StepPayload::Exec(spec) => Some(spec),
            StepPayload::BuiltIn { .. } | StepPayload::VaBarrier | StepPayload::Gateway(_) => None,
        }
    }

    fn resolve_boundary(&self, target: &StepId, include_legacy_va_barrier: bool) -> Option<&PlanNode> {
        if let Some(node) = self.node(target) {
            return node.va_group.is_none().then_some(node);
        }
        if !self.execution.expanded {
            return (include_legacy_va_barrier && target.as_str() == "v8.test.va")
                .then(|| self.node(&StepId::new("v8.test.va.barrier")))
                .flatten();
        }
        let block = StepId::new(format!("v8.test.va.barrier.{}", target.as_str()));
        if let Some(node) = self.node(&block) {
            return Some(node);
        }
        let kind = StepKind::from_identity(target.as_str())?;
        let mut candidates = self.nodes.iter().filter(|node| {
            if kind == StepKind::Va {
                matches!(node.payload, StepPayload::VaBarrier)
            } else {
                node.payload.built_in_kind() == Some(kind)
            }
        });
        let result = candidates.next()?;
        candidates.next().is_none().then_some(result)
    }

    pub fn prefix_before(&self, target: &StepId) -> Result<PlanPrefix<'_>, PlannerError> {
        let boundary = self
            .resolve_boundary(target, false)
            .ok_or_else(|| PlannerError::UnknownTarget {
                target: target.clone(),
            })?;
        let boundary = if self.execution.expanded && matches!(boundary.payload(), StepPayload::VaBarrier) {
            boundary.dependencies().iter()
                .flat_map(Dependency::referenced_ids)
                .filter_map(|id| self.node(id))
                .min_by_key(|node| node.ordinal())
                .unwrap_or(boundary)
        } else {
            boundary
        };
        let nodes = self
            .nodes
            .iter()
            .filter(|node| node.ordinal < boundary.ordinal)
            .collect::<Vec<_>>();
        let frontier = *nodes.last().ok_or_else(|| PlannerError::UnknownTarget {
            target: target.clone(),
        })?;
        let ids = nodes.iter().map(|node| node.id()).collect::<BTreeSet<_>>();
        for node in nodes.iter().copied().chain(std::iter::once(boundary)) {
            if node.dependencies.iter().any(|dependency| {
                dependency
                    .referenced_ids()
                    .iter()
                    .any(|id| !ids.contains(id))
            }) {
                return Err(PlannerError::ForwardDependency {
                    id: node.id.clone(),
                });
            }
        }
        Ok(PlanPrefix {
            target: frontier.id(),
            nodes,
        })
    }

    pub fn prefix_through(&self, target: &StepId) -> Result<PlanPrefix<'_>, PlannerError> {
        let target_node = self.resolve_boundary(target, true).ok_or_else(|| PlannerError::UnknownTarget {
            target: target.clone(),
        })?;
        let mut closure = BTreeSet::from([target_node.id.clone()]);
        if self.execution.mode == PipelineExecutionMode::Graph {
            loop {
                let before = closure.len();
                for node in &self.nodes {
                    if closure.contains(&node.id) {
                        for dependency in &node.dependencies {
                            closure.extend(dependency.referenced_ids().iter().cloned());
                        }
                    }
                }
                if before == closure.len() {
                    break;
                }
            }
        }
        let nodes = self
            .nodes
            .iter()
            .filter(|node| {
                if self.execution.mode == PipelineExecutionMode::Graph {
                    closure.contains(&node.id)
                } else {
                    node.ordinal <= target_node.ordinal
                }
            })
            .collect::<Vec<_>>();
        let prefix_ids = nodes.iter().map(|node| &node.id).collect::<BTreeSet<_>>();
        for node in &nodes {
            for dependency in &node.dependencies {
                if dependency
                    .referenced_ids()
                    .iter()
                    .any(|id| !prefix_ids.contains(id))
                {
                    return Err(PlannerError::ForwardDependency {
                        id: node.id.clone(),
                    });
                }
            }
        }
        Ok(PlanPrefix {
            target: &target_node.id,
            nodes,
        })
    }

    pub fn validate_continuation_delta(
        &self,
        prefix: &PlanPrefix<'_>,
        persisted_completions: &[Completion],
    ) -> Result<(), PlannerError> {
        let terminal = persisted_completions
            .iter()
            .map(Completion::id)
            .collect::<BTreeSet<_>>();
        for node in &prefix.nodes {
            if terminal.contains(&node.id) {
                continue;
            }
            let project_bound = match node.payload() {
                StepPayload::Exec(_) => true,
                StepPayload::VaBarrier | StepPayload::Gateway(_) => false,
                StepPayload::BuiltIn { kind, .. } => {
                    matches!(kind, StepKind::Prepare | StepKind::Yaxunit | StepKind::Va)
                        || (*kind == StepKind::MakeCfe
                            && !node.dependencies.iter().any(|dependency| {
                                matches!(
                                    dependency,
                                    Dependency::Artifact {
                                        artifact: ArtifactKind::PreparedInfobase,
                                        ..
                                    }
                                )
                            }))
                }
            };
            if project_bound {
                return Err(PlannerError::ProjectBoundContinuation {
                    id: node.id.clone(),
                });
            }
        }
        Ok(())
    }

    pub fn ready_after(&self, completions: &[Completion]) -> Vec<StepId> {
        self.ready_after_with_routes(completions, &BTreeMap::new())
    }

    /// Use `Completion::GatewaySkipped` for stages excluded by a gateway.
    /// Other terminal outcomes can still satisfy an alternate route's wait.
    pub fn ready_after_with_routes(&self, completions: &[Completion], routes: &BTreeMap<StepId, GatewayBranch>) -> Vec<StepId> {
        let artifact_success = completions
            .iter()
            .filter_map(|completion| match completion {
                Completion::ArtifactSucceeded(id) => Some(id),
                _ => None,
            })
            .collect::<BTreeSet<_>>();
        let successful = completions
            .iter()
            .filter_map(|completion| match completion {
                Completion::ArtifactSucceeded(id) | Completion::Succeeded(id) => Some(id),
                _ => None,
            })
            .collect::<BTreeSet<_>>();
        let terminal = completions
            .iter()
            .map(Completion::id)
            .collect::<BTreeSet<_>>();
        let excluded = completions
            .iter()
            .filter_map(|completion| match completion {
                Completion::GatewaySkipped(id) => Some(id),
                _ => None,
            })
            .collect::<BTreeSet<_>>();
        self.nodes
            .iter()
            .filter(|node| !terminal.contains(&node.id))
            .filter(|node| {
                node.dependencies.iter().all(|dependency| match dependency {
                    Dependency::Gateway { controller, .. } =>
                        successful.contains(controller)
                            && dependency.gateway_admits_with(routes.get(controller).copied(), |id| excluded.contains(id)),
                    Dependency::Artifact { producer, .. } => artifact_success.contains(producer),
                    Dependency::AllSelectedTestsTerminal { tests } => {
                        tests.iter().all(|id| terminal.contains(id))
                    }
                    Dependency::AllSelectedTestsSucceeded { tests } => {
                        tests.iter().all(|id| successful.contains(id))
                    }
                    Dependency::PipelineTerminal { nodes } => {
                        nodes.iter().all(|id| terminal.contains(id))
                    }
                })
            })
            .map(|node| node.id.clone())
            .collect()
    }
}

fn validate_group_metadata(nodes: &[PlanNode]) -> Result<(), PlannerError> {
    let groups = nodes
        .iter()
        .filter(|node| node.va_group.is_some())
        .collect::<Vec<_>>();
    let barriers = nodes
        .iter()
        .filter(|node| matches!(node.payload, StepPayload::VaBarrier))
        .collect::<Vec<_>>();
    if groups.is_empty() {
        if !barriers.is_empty() || nodes.iter().any(|node| node.pipeline_ordinal.is_some()) {
            return Err(PlannerError::InvalidVaGroup);
        }
        return Ok(());
    }
    if barriers.len() != 1 {
        return Err(PlannerError::InvalidVaGroup);
    }
    let first = groups[0].ordinal.get();
    let mut databases = BTreeSet::new();
    let assigned = groups[0]
        .va_group
        .as_ref()
        .is_some_and(|group| group.database.is_some());
    for (index, node) in groups.iter().enumerate() {
        let group = node.va_group.as_ref().ok_or(PlannerError::InvalidVaGroup)?;
        if node.payload.built_in_kind() != Some(StepKind::Va)
            || group.index != index
            || node.ordinal.get() != first + index as u32
            || group.database.is_some() != assigned
        {
            return Err(PlannerError::InvalidVaGroup);
        }
        if let Some(name) = &group.database
            && (name.trim().is_empty()
                || name.contains(',')
                || !databases.insert(name.to_lowercase()))
        {
            return Err(PlannerError::InvalidVaGroup);
        }
    }
    if barriers[0].ordinal.get() != first + groups.len() as u32
        || barriers[0].pipeline_ordinal.is_some()
    {
        return Err(PlannerError::InvalidVaGroup);
    }
    for (position, node) in nodes
        .iter()
        .filter(|node| !matches!(node.payload, StepPayload::VaBarrier))
        .enumerate()
    {
        if node.pipeline_ordinal != Some(StepOrdinal::new(position as u32))
            || (node.payload.built_in_kind() == Some(StepKind::Va) && node.va_group.is_none())
        {
            return Err(PlannerError::InvalidVaGroup);
        }
    }
    Ok(())
}

fn exec_ordinals(nodes: &[PlanNode]) -> Vec<StepOrdinal> {
    let mut ordinals = nodes.iter().filter(|node| matches!(node.payload, StepPayload::Exec(_)))
        .map(|node| node.ordinal).collect::<Vec<_>>();
    ordinals.sort_unstable();
    ordinals
}

fn expanded_yaml_needs_range(node: &PlanNode, exec_ordinals: &[StepOrdinal]) -> std::ops::Range<usize> {
    let generated_first = usize::from(matches!(
        node.payload.built_in_kind(), Some(StepKind::NotifySend | StepKind::Cleanup)
    ));
    let generated_last = match node.payload {
        StepPayload::Exec(_) => 1,
        StepPayload::VaBarrier => 0,
        _ => exec_ordinals.partition_point(|ordinal| *ordinal < node.ordinal),
    };
    generated_first..node.dependencies.len().saturating_sub(generated_last)
}

fn validate_expanded_semantics(
    nodes: &[PlanNode],
    execution: &PlanExecution,
    source: Option<&super::SelectionCatalog>,
) -> Result<(), PlannerError> {
    if execution.mode != PipelineExecutionMode::Graph {
        return Err(PlannerError::InvalidExecution);
    }
    let kind_id = |kind| {
        nodes.iter().find(|node| node.payload.built_in_kind() == Some(kind)).map(|node| node.id.clone())
    };
    let tests = nodes.iter().filter(|node| node.payload.built_in_kind().is_some_and(StepKind::is_test))
        .map(|node| node.id.clone()).collect::<Vec<_>>();
    let groups = nodes.iter().filter(|node| node.va_group.is_some())
        .map(|node| node.id.clone()).collect::<BTreeSet<_>>();
    let endpoints = source.map_or_else(
        || nodes.iter().map(|node| (node.id.clone(), match &node.payload {
            StepPayload::Gateway(gate) => Some(gate.clone()),
            _ => None,
        }, node.payload.built_in_kind(), matches!(node.payload, StepPayload::Exec(_)))).collect::<Vec<_>>(),
        |catalog| catalog.nodes.iter().map(|node| (node.id.clone(), match &node.step {
            super::StageDescriptor::Gateway(gate) => Some(gate.clone()),
            _ => None,
        }, match node.step {
            super::StageDescriptor::BuiltIn { kind } => Some(kind),
            _ => None,
        }, matches!(node.step, super::StageDescriptor::Exec))).collect(),
    );
    let lookup = endpoints.iter().map(|(id, gate, kind, exec)| (id, (gate, kind, exec))).collect::<BTreeMap<_, _>>();
    let mut owners = BTreeMap::new();
    for (id, gate, _, _) in &endpoints {
        let Some(gate) = gate else { continue };
        let invalid = || PlannerError::InvalidDependencies { id: id.clone() };
        let inputs = gate.inputs.iter().collect::<BTreeSet<_>>();
        let checked = gate.checked.iter().collect::<BTreeSet<_>>();
        if inputs.is_empty() || checked.is_empty() || inputs.len() != gate.inputs.len()
            || checked.len() != gate.checked.len() || !checked.is_subset(&inputs)
            || (gate.yes.is_empty() && gate.no.is_empty())
            || gate.name.as_ref().is_some_and(|name| name.trim().is_empty() || name.chars().any(char::is_control))
        {
            return Err(invalid());
        }
        let check_endpoint = |other: &StepId, target: bool| {
            let (gate_other, kind, exec) = lookup.get(other).ok_or_else(invalid)?;
            let phase = gate_other.as_ref().map(|value| value.phase).or_else(|| kind.and_then(crate::planner::gateway::phase))
                .or_else(|| (**exec).then_some(crate::config::GatewayPhase::Result));
            if other == id || *kind == &Some(StepKind::Cleanup) || other.as_str().starts_with("v8.test.va.barrier.")
                || phase.is_some_and(|phase| if target { phase < gate.phase } else { phase > gate.phase })
            {
                return Err(invalid());
            }
            Ok(())
        };
        for input in &gate.inputs {
            check_endpoint(input, false)?;
        }
        for branch in [GatewayBranch::Yes, GatewayBranch::No] {
            for target in gate.targets(branch) {
                check_endpoint(target, true)?;
                if owners.insert(target, (id, gate, branch)).is_some() {
                    return Err(invalid());
                }
            }
        }
    }
    let controllers = owners.iter().map(|(&id, &(controller, _, _))| (id, controller)).collect();
    // Expanded plans store ordinary YAML needs before generated exec barriers.
    let explicit_needs = if owners.is_empty() {
        BTreeMap::new()
    } else {
        let exec_ordinals = exec_ordinals(nodes);
        nodes
            .iter()
            .map(|node| {
                let untyped = expanded_yaml_needs_range(node, &exec_ordinals);
                let parents = node.dependencies.iter().enumerate()
                    .filter(|(index, dependency)| {
                        matches!(dependency, Dependency::PipelineTerminal { .. })
                            && (node.dependency_origins[*index] == DependencyOrigin::ExplicitNeeds
                                || (source.is_none() && untyped.contains(index)))
                    })
                    .flat_map(|(_, dependency)| dependency.referenced_ids().iter().cloned())
                    .collect();
                (node.id.clone(), parents)
            })
            .collect()
    };
    let mut finalized = BTreeSet::new();
    for (position, node) in nodes.iter().enumerate() {
        let barrier = matches!(node.payload, StepPayload::VaBarrier);
        let id = node.id.as_str();
        let name = if barrier {
            id.strip_prefix("v8.test.va.barrier.").ok_or(PlannerError::InvalidVaGroup)?
        } else {
            id
        };
        let mut bytes = name.bytes();
        if id.len() > 256 || !bytes.next().is_some_and(|byte| byte.is_ascii_alphabetic())
            || !bytes.all(|byte| byte.is_ascii_alphanumeric() || matches!(byte, b'-' | b'_'))
        {
            return Err(PlannerError::InvalidNodeIdentity { id: node.id.clone() });
        }
        let kind = node.payload.built_in_kind();
        if node.va_group.is_some() != (kind == Some(StepKind::Va)) {
            return Err(PlannerError::InvalidVaGroup);
        }
        if let Some(reference) = node.database_reference()
            && (!matches!(kind, Some(StepKind::Prepare | StepKind::Syntax | StepKind::Yaxunit | StepKind::Va))
                || reference.trim().is_empty() || reference.contains([';', ',']) || reference.chars().any(char::is_control))
        {
            return Err(PlannerError::InvalidExecution);
        }
        if barrier {
            let [Dependency::AllSelectedTestsTerminal { tests }] = node.dependencies.as_slice() else {
                return Err(PlannerError::InvalidVaGroup);
            };
            if tests.is_empty() || tests.iter().any(|id| !groups.contains(id) || !finalized.insert(id.clone())) {
                return Err(PlannerError::InvalidVaGroup);
            }
            continue;
        }
        let invalid = || PlannerError::InvalidDependencies { id: node.id.clone() };
        let mut required = match kind {
            Some(StepKind::Syntax | StepKind::Yaxunit | StepKind::Va) => vec![Dependency::artifact(
                kind_id(StepKind::Prepare).ok_or_else(invalid)?,
                ArtifactKind::PreparedInfobase,
            )],
            Some(StepKind::ReportPublish) if !tests.is_empty() =>
                vec![Dependency::all_selected_tests_terminal(tests.clone())],
            Some(StepKind::ReportPublish) => return Err(PlannerError::ReportWithoutTests),
            Some(StepKind::MakeCf | StepKind::MakeCfe) => {
                let mut dependencies = Vec::new();
                if let Some(prepare) = kind_id(StepKind::Prepare) {
                    dependencies.push(Dependency::artifact(prepare, ArtifactKind::PreparedInfobase));
                    dependencies.push(if owners.contains_key(&node.id) {
                        Dependency::all_selected_tests_terminal(tests.clone())
                    } else { Dependency::all_selected_tests_succeeded(tests.clone()) });
                } else if !tests.is_empty() {
                    dependencies.push(if owners.contains_key(&node.id) {
                        Dependency::all_selected_tests_terminal(tests.clone())
                    } else { Dependency::all_selected_tests_succeeded(tests.clone()) });
                }
                dependencies
            }
            Some(StepKind::ReleasePublish) => {
                let builders = [(StepKind::MakeCf, ArtifactKind::CfArtifact), (StepKind::MakeCfe, ArtifactKind::CfeArtifacts)];
                let dependencies = builders.into_iter().filter_map(|(kind, artifact)| {
                    kind_id(kind).map(|id| Dependency::artifact(id, artifact))
                }).collect::<Vec<_>>();
                if dependencies.is_empty() { return Err(PlannerError::ReleaseWithoutArtifact); }
                dependencies
            }
            None if matches!(node.payload, StepPayload::Gateway(_)) => {
                let StepPayload::Gateway(gate) = &node.payload else { unreachable!() };
                vec![Dependency::pipeline_terminal(gate.inputs.clone())]
            }
            Some(StepKind::Cleanup | StepKind::NotifySend) | None =>
                vec![Dependency::pipeline_terminal(nodes[..position].iter().map(|previous| previous.id.clone()).collect())],
            _ => Vec::new(),
        };
        if let Some((controller, gate, branch)) = owners.get(&node.id) {
            let (gateway_index, via) = node.dependencies.iter().enumerate().find_map(|(index, dependency)| match dependency {
                Dependency::Gateway { controller: actual, branch: output, via }
                    if actual == *controller && output == branch => Some((index, via.clone())),
                _ => None,
            }).unwrap_or_default();
            if !via.is_empty() {
                if matches!(node.payload, StepPayload::Gateway(_)) {
                    return Err(invalid());
                }
                // Expanded snapshots keep dependency order: built-in waits, YAML needs,
                // gateway control, then barriers generated for external commands.
                let reachable = Dependency::gateway_branch_reachable(
                    gate.targets(branch.opposite()), &explicit_needs, &controllers,
                );
                let expected = node.dependencies[..gateway_index].iter()
                    .skip(usize::from(kind == Some(StepKind::NotifySend)))
                    .filter(|dependency| matches!(dependency, Dependency::PipelineTerminal { .. }) ||
                        (kind == Some(StepKind::ReportPublish) && matches!(dependency, Dependency::AllSelectedTestsTerminal { .. })))
                    .flat_map(Dependency::referenced_ids)
                    .filter(|id| reachable.contains(*id))
                    .cloned().collect::<BTreeSet<_>>();
                // Older snapshots record only direct inputs. Each recorded input
                // must still prove a route, even when more routes can be inferred.
                if via.windows(2).any(|pair| pair[0] >= pair[1])
                    || via.iter().any(|id| !expected.contains(id))
                {
                    return Err(invalid());
                }
            }
            required.push(Dependency::Gateway { controller: (*controller).clone(), branch: *branch, via });
        }
        if !matches!(node.payload, StepPayload::Exec(_)) {
            required.extend(nodes[..position].iter().filter(|previous| matches!(previous.payload, StepPayload::Exec(_)))
                .map(|previous| Dependency::pipeline_terminal(vec![previous.id.clone()])));
        }
        if required.iter().any(|dependency| !node.dependencies.contains(dependency))
            || node.dependencies.iter().any(|dependency| !required.contains(dependency) && !matches!(dependency, Dependency::PipelineTerminal { .. }))
        {
            return Err(invalid());
        }
    }
    if finalized != groups {
        return Err(PlannerError::InvalidVaGroup);
    }
    if let Some(catalog) = source {
        let selected = super::StageSelection {
            ids: nodes.iter().filter(|node| !matches!(node.payload, StepPayload::VaBarrier))
                .map(|node| node.id.clone()).collect(),
        };
        let included = catalog.execution_ids(&selected).map_err(|_| PlannerError::InvalidExecution)?;
        if nodes.len() != included.len() {
            return Err(PlannerError::InvalidExecution);
        }
        for node in nodes {
            let Some(original) = catalog.nodes.iter().find(|original| original.id == node.id && included.contains(&node.id)) else {
                return Err(PlannerError::InvalidExecution);
            };
            let expected_stage = match &node.payload {
                StepPayload::BuiltIn { kind, .. } => super::StageDescriptor::BuiltIn { kind: *kind },
                StepPayload::VaBarrier => super::StageDescriptor::VaBarrier,
                StepPayload::Gateway(gate) => super::StageDescriptor::Gateway(gate.clone()),
                StepPayload::Exec(_) => super::StageDescriptor::Exec,
            };
            if original.step != expected_stage || original.ordinal != node.ordinal
                || original.database_reference.as_deref() != node.database_reference()
                || original.edges.iter().map(|edge| project_dependency(&edge.dependency, &included)).collect::<Vec<_>>() != node.dependencies
            {
                return Err(PlannerError::InvalidExecution);
            }
        }
    }
    Ok(())
}


fn validate_semantics(
    nodes: &[PlanNode],
    mode: PipelineExecutionMode,
    source: Option<&super::SelectionCatalog>,
) -> Result<(), PlannerError> {
    if let Some(source) = source {
        let selected = super::StageSelection {
            ids: nodes
                .iter()
                .filter(|node| !matches!(node.payload, StepPayload::VaBarrier))
                .map(|node| node.id.clone())
                .collect(),
        };
        source
            .validate(&selected)
            .map_err(|_| PlannerError::InvalidExecution)?;
        let has_groups = nodes.iter().any(|node| node.va_group.is_some());
        let has_barrier = nodes
            .iter()
            .any(|node| matches!(node.payload, StepPayload::VaBarrier));
        if has_groups != has_barrier {
            return Err(PlannerError::InvalidExecution);
        }
        for node in nodes {
            let original = source
                .nodes
                .iter()
                .find(|original| original.id == node.id)
                .ok_or_else(|| PlannerError::InvalidNodeIdentity {
                    id: node.id.clone(),
                })?;
            if original.ordinal != node.ordinal
                || original.pipeline_ordinal != node.pipeline_ordinal
                || original.database_reference.as_deref() != node.database_reference()
                || serde_json::to_value(&original.va_group).ok()
                    != serde_json::to_value(&node.va_group).ok()
            {
                return Err(PlannerError::InvalidVaGroup);
            }
            let payload_matches = match (&original.step, &node.payload) {
                (
                    super::StageDescriptor::BuiltIn { kind },
                    StepPayload::BuiltIn { kind: actual, .. },
                ) => kind == actual,
                (super::StageDescriptor::Exec, StepPayload::Exec(_))
                | (super::StageDescriptor::VaBarrier, StepPayload::VaBarrier) => true,
                (super::StageDescriptor::Gateway(expected), StepPayload::Gateway(actual)) => expected == actual,
                _ => false,
            };
            if !payload_matches {
                return Err(PlannerError::InvalidNodeIdentity {
                    id: node.id.clone(),
                });
            }
        }
    } else {
        validate_group_metadata(nodes)?;
    }
    // Saved plans before VA-relative numbering used the pipeline position.
    let legacy_va_ids = nodes
        .iter()
        .find(|node| node.va_group.is_some())
        .is_some_and(|node| {
            node.id.as_str() != "v8.test.va.1"
                && node.id
                    == StepId::new(format!(
                        "v8.test.va.{}",
                        node.pipeline_ordinal.unwrap_or(node.ordinal).get()
                    ))
        });
    let segmented = source.map_or_else(
        || {
            nodes
                .iter()
                .any(|node| node.payload.built_in_kind() == Some(StepKind::Cleanup))
        },
        |catalog| {
            catalog.nodes.iter().any(|node| {
                matches!(
                    node.step,
                    super::StageDescriptor::BuiltIn {
                        kind: StepKind::Cleanup
                    }
                )
            })
        },
    );
    let selected_tests = nodes
        .iter()
        .filter_map(|node| match &node.payload {
            StepPayload::BuiltIn { kind, .. } if kind.is_test() => Some(node.id.clone()),
            StepPayload::BuiltIn { .. } | StepPayload::Exec(_) | StepPayload::VaBarrier | StepPayload::Gateway(_) => None,
        })
        .collect::<Vec<_>>();

    for (position, node) in nodes.iter().enumerate() {
        let expected_id = match &node.payload {
            StepPayload::BuiltIn {
                kind: StepKind::Va, ..
            } if node.va_group.is_some() => StepId::new(format!(
                "v8.test.va.{}",
                if legacy_va_ids {
                    node.pipeline_ordinal.unwrap_or(node.ordinal).get() as usize
                } else {
                    node.va_group.as_ref().expect("VA group metadata").index + 1
                }
            )),
            StepPayload::BuiltIn { kind, .. } => StepId::new(kind.identity()),
            StepPayload::Exec(_) => StepId::new(format!(
                "exec.{}",
                node.pipeline_ordinal.unwrap_or(node.ordinal).get()
            )),
            StepPayload::Gateway(_) => return Err(PlannerError::InvalidExecution),
            StepPayload::VaBarrier => StepId::new("v8.test.va.barrier"),
        };
        if node.id != expected_id {
            return Err(PlannerError::InvalidNodeIdentity {
                id: node.id.clone(),
            });
        }

        let mut expected_dependencies = match &node.payload {
            StepPayload::Gateway(_) => return Err(PlannerError::InvalidExecution),
            StepPayload::VaBarrier => vec![Dependency::all_selected_tests_terminal(
                nodes
                    .iter()
                    .filter(|node| node.va_group.is_some())
                    .map(|node| node.id.clone())
                    .collect(),
            )],
            StepPayload::BuiltIn {
                kind: StepKind::Syntax | StepKind::Yaxunit | StepKind::Va,
                ..
            } => vec![Dependency::artifact(
                StepId::new(StepKind::Prepare.identity()),
                ArtifactKind::PreparedInfobase,
            )],
            StepPayload::BuiltIn {
                kind: StepKind::ReportPublish,
                ..
            } if !selected_tests.is_empty() => vec![Dependency::all_selected_tests_terminal(
                selected_tests.clone(),
            )],
            StepPayload::BuiltIn {
                kind: StepKind::ReleasePublish,
                ..
            } => {
                let current: Vec<_> = [
                    (StepKind::MakeCf, ArtifactKind::CfArtifact),
                    (StepKind::MakeCfe, ArtifactKind::CfeArtifacts),
                ]
                .into_iter()
                .filter(|(kind, _)| {
                    nodes
                        .iter()
                        .any(|candidate| candidate.payload.built_in_kind() == Some(*kind))
                })
                .map(|(kind, artifact)| {
                    Dependency::artifact(StepId::new(kind.identity()), artifact)
                })
                .collect();
                if current.is_empty() {
                    return Err(PlannerError::ReleaseWithoutArtifact);
                }
                let legacy = vec![Dependency::artifact(
                    StepId::new(StepKind::MakeCf.identity()),
                    ArtifactKind::ReleaseArchive,
                )];
                if node.dependencies == current
                    || (current.len() == 1
                        && current[0]
                            == Dependency::artifact(
                                StepId::new(StepKind::MakeCf.identity()),
                                ArtifactKind::CfArtifact,
                            )
                        && node.dependencies == legacy)
                {
                    node.dependencies.clone()
                } else {
                    current
                }
            }
            StepPayload::BuiltIn {
                kind: StepKind::NotifySend,
                ..
            } => vec![Dependency::pipeline_terminal(
                nodes
                    .iter()
                    .take(position)
                    .map(|preceding| preceding.id.clone())
                    .collect(),
            )],
            StepPayload::BuiltIn {
                kind: StepKind::Cleanup,
                ..
            } => vec![Dependency::pipeline_terminal(
                nodes
                    .iter()
                    .take(position)
                    .map(|preceding| preceding.id.clone())
                    .collect(),
            )],
            StepPayload::BuiltIn {
                kind: StepKind::MakeCf | StepKind::MakeCfe,
                ..
            } if segmented || mode == PipelineExecutionMode::Graph => {
                let mut dependencies = Vec::new();
                if nodes
                    .iter()
                    .any(|candidate| candidate.payload.built_in_kind() == Some(StepKind::Prepare))
                {
                    dependencies.push(Dependency::artifact(
                        StepId::new(StepKind::Prepare.identity()),
                        ArtifactKind::PreparedInfobase,
                    ));
                    dependencies.push(Dependency::all_selected_tests_succeeded(
                        selected_tests.clone(),
                    ));
                }
                dependencies
            }
            StepPayload::BuiltIn {
                kind: StepKind::Prepare | StepKind::MakeCf | StepKind::MakeCfe | StepKind::SonarScan,
                ..
            }
            | StepPayload::Exec(_) => Vec::new(),
            StepPayload::BuiltIn {
                kind: StepKind::ReportPublish,
                ..
            } => return Err(PlannerError::ReportWithoutTests),
        };
        if let Some(barrier) = nodes
            .iter()
            .find(|candidate| matches!(candidate.payload, StepPayload::VaBarrier))
            && mode == PipelineExecutionMode::Legacy
            && node.ordinal > barrier.ordinal
        {
            expected_dependencies.push(Dependency::pipeline_terminal(vec![barrier.id.clone()]));
        }
        if mode == PipelineExecutionMode::Graph {
            if matches!(node.payload, StepPayload::Exec(_)) {
                expected_dependencies.push(Dependency::pipeline_terminal(
                    nodes[..position]
                        .iter()
                        .map(|node| node.id.clone())
                        .collect(),
                ));
            } else {
                for exec in nodes[..position]
                    .iter()
                    .filter(|node| matches!(node.payload, StepPayload::Exec(_)))
                {
                    expected_dependencies
                        .push(Dependency::pipeline_terminal(vec![exec.id.clone()]));
                }
            }
        }
        let valid = if mode == PipelineExecutionMode::Legacy {
            node.dependencies == expected_dependencies
        } else {
            expected_dependencies
                .iter()
                .all(|dep| node.dependencies.contains(dep))
                && node.dependencies.iter().all(|dep| {
                    expected_dependencies.contains(dep)
                        || matches!(dep, Dependency::PipelineTerminal { .. })
                })
        };
        if !valid {
            return Err(PlannerError::InvalidDependencies {
                id: node.id.clone(),
            });
        }
    }
    Ok(())
}

pub(crate) fn project_dependency(
    dependency: &Dependency,
    included: &BTreeSet<StepId>,
) -> Dependency {
    match dependency {
        Dependency::Artifact { .. } => dependency.clone(),
        Dependency::Gateway { controller, branch, via } => Dependency::Gateway {
            controller: controller.clone(),
            branch: *branch,
            via: via.iter().filter(|id| included.contains(*id)).cloned().collect(),
        },
        Dependency::AllSelectedTestsTerminal { tests } => Dependency::all_selected_tests_terminal(
            tests
                .iter()
                .filter(|id| included.contains(*id))
                .cloned()
                .collect(),
        ),
        Dependency::AllSelectedTestsSucceeded { tests } => {
            Dependency::all_selected_tests_succeeded(
                tests
                    .iter()
                    .filter(|id| included.contains(*id))
                    .cloned()
                    .collect(),
            )
        }
        Dependency::PipelineTerminal { nodes } => Dependency::pipeline_terminal(
            nodes
                .iter()
                .filter(|id| included.contains(*id))
                .cloned()
                .collect(),
        ),
    }
}

fn contains_cycle(nodes: &[PlanNode], positions: &BTreeMap<StepId, usize>) -> bool {
    let mut states = vec![0_u8; nodes.len()];
    (0..nodes.len()).any(|position| visit(position, nodes, positions, &mut states))
}

fn visit(
    position: usize,
    nodes: &[PlanNode],
    positions: &BTreeMap<StepId, usize>,
    states: &mut [u8],
) -> bool {
    if states[position] == 1 {
        return true;
    }
    if states[position] == 2 {
        return false;
    }
    states[position] = 1;
    for id in nodes[position]
        .dependencies
        .iter()
        .flat_map(Dependency::referenced_ids)
    {
        let Some(dependency_position) = positions.get(id).copied() else {
            return true;
        };
        if visit(dependency_position, nodes, positions, states) {
            return true;
        }
    }
    states[position] = 2;
    false
}

#[derive(Clone, Debug, Eq, PartialEq, thiserror::Error)]
pub enum PlannerError {
    #[error("pipeline execution limit must be positive")]
    InvalidExecution,
    #[error("all VA groups must declare the same needs")]
    VaNeedsMismatch,
    #[error("invalid VA group metadata or block barrier")]
    InvalidVaGroup,
    #[error("all VA steps must form one contiguous block")]
    SplitVaBlock,
    #[error("server VA database list does not match the groups")]
    VaDatabaseCount,
    #[error("unknown pipeline {name}")]
    UnknownPipeline { name: String },
    #[error("retry is allowed only for test step {step}")]
    InvalidRetry { step: StepId },
    #[error("duplicate pipeline step identity {id}")]
    DuplicateIdentity { id: StepId },
    #[error("step {consumer} requires missing artifact {artifact:?}")]
    MissingArtifactProducer {
        consumer: StepId,
        artifact: ArtifactKind,
    },
    #[error("report.publish requires at least one selected test")]
    ReportWithoutTests,
    #[error("release.publish requires a selected v8.make.cf or v8.make.cfe artifact")]
    ReleaseWithoutArtifact,
    #[error("v8.make.cfe requires schema v2")]
    MakeCfeRequiresV2,
    #[error("step {consumer} references missing node {missing}")]
    MissingNodeReference { consumer: StepId, missing: StepId },
    #[error("pipeline graph contains a cycle")]
    Cycle,
    #[error("stage {stage} has multiple outgoing routes: {targets}")]
    MultipleOutgoingRoutes { stage: String, targets: String },
    #[error("pipeline contains too many steps")]
    TooManySteps,
    #[error("duplicate pipeline step ordinal {ordinal:?}")]
    DuplicateOrdinal { ordinal: StepOrdinal },
    #[error("pipeline node identity does not match its payload: {id}")]
    InvalidNodeIdentity { id: StepId },
    #[error("pipeline node has invalid typed dependencies: {id}")]
    InvalidDependencies { id: StepId },
    #[error("unknown plan prefix target {target}")]
    UnknownTarget { target: StepId },
    #[error("plan prefix contains a forward dependency from {id}")]
    ForwardDependency { id: StepId },
    #[error("schema v2 pipeline requires v8.prepare")]
    V2MissingPrepare,
    #[error("schema v2 pipeline requires v8.cleanup")]
    V2MissingCleanup,
    #[error("schema v2 cleanup must be the terminal step after prepare")]
    V2CleanupNotTerminal,
    #[error("schema v2 release builders must follow v8.prepare when present")]
    V2MakeBeforePrepare,
    #[error("schema v2 release.publish must follow all declared release builders")]
    V2ReleaseBeforeMake,
    #[error("continuation delta still consumes project-bound step {id}")]
    ProjectBoundContinuation { id: StepId },
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::config::ExecSpec;
    use std::collections::BTreeMap;
    use std::path::PathBuf;

    fn exec_node(id: &str, ordinal: u32, dependencies: Vec<Dependency>) -> PlanNode {
        PlanNode::new(
            StepId::new(id),
            StepOrdinal::new(ordinal),
            StepPayload::Exec(ExecSpec {
                command: PathBuf::from("tools/check"),
                args: Vec::new(),
                cwd: PathBuf::from("project"),
                env: BTreeMap::new(),
                timeout: None,
            }),
            dependencies,
        )
    }

    #[test]
    fn rejects_duplicate_ordinals() {
        let result = Plan::try_new(vec![
            exec_node("exec.0", 0, Vec::new()),
            exec_node("exec.1", 0, Vec::new()),
        ]);

        assert!(matches!(result, Err(PlannerError::DuplicateOrdinal { .. })));
    }

    #[test]
    fn rejects_artifacts_from_an_incompatible_producer() {
        let result = Plan::try_new(vec![
            exec_node("exec.0", 0, Vec::new()),
            PlanNode::new(
                StepId::new("v8.test.yaxunit"),
                StepOrdinal::new(1),
                StepPayload::BuiltIn {
                    kind: StepKind::Yaxunit,
                    timeout: None,
                    retry: 0,
                },
                vec![Dependency::artifact(
                    StepId::new("exec.0"),
                    ArtifactKind::PreparedInfobase,
                )],
            ),
        ]);

        assert!(matches!(
            result,
            Err(PlannerError::InvalidDependencies { .. })
        ));
    }

    #[test]
    fn rejects_incomplete_test_terminal_membership() {
        let prepare = PlanNode::new(
            StepId::new("v8.prepare"),
            StepOrdinal::new(0),
            StepPayload::BuiltIn {
                kind: StepKind::Prepare,
                timeout: None,
                retry: 0,
            },
            Vec::new(),
        );
        let test_dependency = vec![Dependency::artifact(
            StepId::new("v8.prepare"),
            ArtifactKind::PreparedInfobase,
        )];
        let yaxunit = PlanNode::new(
            StepId::new("v8.test.yaxunit"),
            StepOrdinal::new(1),
            StepPayload::BuiltIn {
                kind: StepKind::Yaxunit,
                timeout: None,
                retry: 0,
            },
            test_dependency.clone(),
        );
        let va = PlanNode::new(
            StepId::new("v8.test.va"),
            StepOrdinal::new(2),
            StepPayload::BuiltIn {
                kind: StepKind::Va,
                timeout: None,
                retry: 0,
            },
            test_dependency,
        );
        let report = PlanNode::new(
            StepId::new("report.publish"),
            StepOrdinal::new(3),
            StepPayload::BuiltIn {
                kind: StepKind::ReportPublish,
                timeout: None,
                retry: 0,
            },
            vec![Dependency::all_selected_tests_terminal(vec![StepId::new(
                "v8.test.yaxunit",
            )])],
        );

        assert!(matches!(
            Plan::try_new(vec![prepare, yaxunit, va, report]),
            Err(PlannerError::InvalidDependencies { .. })
        ));
    }

    #[test]
    fn rejects_incomplete_pipeline_terminal_membership() {
        let prepare = PlanNode::new(
            StepId::new("v8.prepare"),
            StepOrdinal::new(0),
            StepPayload::BuiltIn {
                kind: StepKind::Prepare,
                timeout: None,
                retry: 0,
            },
            Vec::new(),
        );
        let notify = PlanNode::new(
            StepId::new("notify.send"),
            StepOrdinal::new(1),
            StepPayload::BuiltIn {
                kind: StepKind::NotifySend,
                timeout: None,
                retry: 0,
            },
            vec![Dependency::pipeline_terminal(Vec::new())],
        );

        assert!(matches!(
            Plan::try_new(vec![prepare, notify]),
            Err(PlannerError::InvalidDependencies { .. })
        ));
    }

    #[test]
    fn graph_constructor_detects_cycles() {
        let prepare = PlanNode::new(
            StepId::new("v8.prepare"),
            StepOrdinal::new(0),
            StepPayload::BuiltIn {
                kind: StepKind::Prepare,
                timeout: None,
                retry: 0,
            },
            vec![Dependency::artifact(
                StepId::new("v8.test.yaxunit"),
                ArtifactKind::PreparedInfobase,
            )],
        );
        let yaxunit = PlanNode::new(
            StepId::new("v8.test.yaxunit"),
            StepOrdinal::new(1),
            StepPayload::BuiltIn {
                kind: StepKind::Yaxunit,
                timeout: None,
                retry: 0,
            },
            vec![Dependency::artifact(
                StepId::new("v8.prepare"),
                ArtifactKind::PreparedInfobase,
            )],
        );

        assert!(matches!(
            Plan::try_new(vec![prepare, yaxunit]),
            Err(PlannerError::Cycle)
        ));
    }

    #[test]
    fn graph_constructor_rejects_a_missing_node_reference() {
        let node = PlanNode::new(
            StepId::new("v8.test.yaxunit"),
            StepOrdinal::new(0),
            StepPayload::BuiltIn {
                kind: StepKind::Yaxunit,
                timeout: None,
                retry: 0,
            },
            vec![Dependency::artifact(
                StepId::new("v8.prepare"),
                ArtifactKind::PreparedInfobase,
            )],
        );

        assert!(matches!(
            Plan::try_new(vec![node]),
            Err(PlannerError::MissingNodeReference { .. })
        ));
    }
}

#[cfg(test)]
mod database_reference_tests {
    use super::*;

    #[test]
    fn database_reference_survives_plan_snapshot() {
        let node = PlanNode::new(
            StepId::new("v8.prepare"),
            StepOrdinal::new(0),
            StepPayload::BuiltIn { kind: StepKind::Prepare, timeout: None, retry: 0 },
            vec![],
        ).with_database_reference(Some("release_prepare".into()));
        let plan = Plan::try_new(vec![node]).unwrap();
        let snapshot = ExecutablePlanSnapshotV1::from_plan(&plan);
        let encoded = serde_json::to_vec(&snapshot).unwrap();
        let decoded = ExecutablePlanSnapshotV1::decode_strict(&encoded).unwrap();
        assert_eq!(decoded.into_nodes().unwrap()[0].database_reference(), Some("release_prepare"));
    }
}
