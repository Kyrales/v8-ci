use super::{ArtifactKind, StepId, StepOrdinal, StepPayload};
use crate::config::{PublishMode, StepKind};
use serde::Serialize as DeriveSerialize;
use serde::ser::{Serialize, SerializeStruct, Serializer};
use std::collections::{BTreeMap, BTreeSet};

#[derive(Clone, Debug, Eq, Ord, PartialEq, PartialOrd, DeriveSerialize)]
#[serde(rename_all = "kebab-case")]
pub enum Dependency {
    Artifact {
        producer: StepId,
        artifact: ArtifactKind,
    },
    AllSelectedTestsTerminal {
        tests: Vec<StepId>,
    },
    PipelineTerminal {
        nodes: Vec<StepId>,
    },
}

impl Dependency {
    pub fn artifact(producer: StepId, artifact: ArtifactKind) -> Self {
        Self::Artifact { producer, artifact }
    }

    pub fn all_selected_tests_terminal(tests: Vec<StepId>) -> Self {
        Self::AllSelectedTestsTerminal { tests }
    }

    pub fn pipeline_terminal(nodes: Vec<StepId>) -> Self {
        Self::PipelineTerminal { nodes }
    }

    fn referenced_ids(&self) -> &[StepId] {
        match self {
            Self::Artifact { producer, .. } => std::slice::from_ref(producer),
            Self::AllSelectedTestsTerminal { tests } => tests,
            Self::PipelineTerminal { nodes } => nodes,
        }
    }
}

#[derive(Clone, Debug, Eq, Ord, PartialEq, PartialOrd)]
pub enum Completion {
    ArtifactSucceeded(StepId),
    Terminal(StepId),
}

impl Completion {
    pub fn artifact_succeeded(id: StepId) -> Self {
        Self::ArtifactSucceeded(id)
    }

    pub fn terminal(id: StepId) -> Self {
        Self::Terminal(id)
    }
}

#[derive(Clone, Debug)]
pub struct PlanNode {
    id: StepId,
    ordinal: StepOrdinal,
    payload: StepPayload,
    publish_mode: Option<PublishMode>,
    dependencies: Vec<Dependency>,
}

impl PlanNode {
    pub(crate) fn new(
        id: StepId,
        ordinal: StepOrdinal,
        payload: StepPayload,
        dependencies: Vec<Dependency>,
    ) -> Self {
        Self {
            id,
            ordinal,
            payload,
            publish_mode: None,
            dependencies,
        }
    }

    pub(crate) fn with_publish_mode(mut self, publish_mode: Option<PublishMode>) -> Self {
        self.publish_mode = publish_mode;
        self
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
}

impl Serialize for PlanNode {
    fn serialize<S>(&self, serializer: S) -> Result<S::Ok, S::Error>
    where
        S: Serializer,
    {
        let mut node = serializer.serialize_struct("PlanNode", 4)?;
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
            StepPayload::Exec(spec) => Self::Exec {
                timeout_ms: spec.timeout.map(|value| value.as_millis()),
                env_names: spec.env.keys().map(String::as_str).collect(),
            },
        }
    }
}

#[derive(Clone, Debug, DeriveSerialize)]
pub struct Plan {
    nodes: Vec<PlanNode>,
}

impl Plan {
    pub(crate) fn try_new(mut nodes: Vec<PlanNode>) -> Result<Self, PlannerError> {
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
        validate_semantics(&nodes)?;
        Ok(Self { nodes })
    }

    pub fn nodes(&self) -> &[PlanNode] {
        &self.nodes
    }

    pub fn node(&self, id: &StepId) -> Option<&PlanNode> {
        self.nodes.iter().find(|node| &node.id == id)
    }

    pub fn dependencies(&self, id: &StepId) -> Option<&[Dependency]> {
        self.node(id).map(PlanNode::dependencies)
    }

    pub fn ready_after(&self, completions: &[Completion]) -> Vec<StepId> {
        let artifact_success = completions
            .iter()
            .filter_map(|completion| match completion {
                Completion::ArtifactSucceeded(id) => Some(id),
                Completion::Terminal(_) => None,
            })
            .collect::<BTreeSet<_>>();
        let terminal = completions
            .iter()
            .map(|completion| match completion {
                Completion::ArtifactSucceeded(id) | Completion::Terminal(id) => id,
            })
            .collect::<BTreeSet<_>>();
        self.nodes
            .iter()
            .filter(|node| !terminal.contains(&node.id))
            .filter(|node| {
                node.dependencies.iter().all(|dependency| match dependency {
                    Dependency::Artifact { producer, .. } => artifact_success.contains(producer),
                    Dependency::AllSelectedTestsTerminal { tests } => {
                        tests.iter().all(|id| terminal.contains(id))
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

fn validate_semantics(nodes: &[PlanNode]) -> Result<(), PlannerError> {
    let selected_tests = nodes
        .iter()
        .filter_map(|node| match &node.payload {
            StepPayload::BuiltIn { kind, .. } if kind.is_test() => Some(node.id.clone()),
            StepPayload::BuiltIn { .. } | StepPayload::Exec(_) => None,
        })
        .collect::<Vec<_>>();

    for (position, node) in nodes.iter().enumerate() {
        let expected_id = match &node.payload {
            StepPayload::BuiltIn { kind, .. } => StepId::new(kind.identity()),
            StepPayload::Exec(_) => StepId::new(format!("exec.{}", node.ordinal.get())),
        };
        if node.id != expected_id {
            return Err(PlannerError::InvalidNodeIdentity {
                id: node.id.clone(),
            });
        }

        let expected_dependencies = match &node.payload {
            StepPayload::BuiltIn {
                kind: StepKind::Yaxunit | StepKind::Va,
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
            } => vec![Dependency::artifact(
                StepId::new(StepKind::MakeCf.identity()),
                ArtifactKind::CfArtifact,
            )],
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
                kind: StepKind::Prepare | StepKind::MakeCf,
                ..
            }
            | StepPayload::Exec(_) => Vec::new(),
            StepPayload::BuiltIn {
                kind: StepKind::ReportPublish,
                ..
            } => return Err(PlannerError::ReportWithoutTests),
        };
        if node.dependencies != expected_dependencies {
            return Err(PlannerError::InvalidDependencies {
                id: node.id.clone(),
            });
        }
    }
    Ok(())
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
    #[error("release.publish requires a selected v8.make.cf artifact")]
    ReleaseWithoutArtifact,
    #[error("step {consumer} references missing node {missing}")]
    MissingNodeReference { consumer: StepId, missing: StepId },
    #[error("pipeline graph contains a cycle")]
    Cycle,
    #[error("pipeline contains too many steps")]
    TooManySteps,
    #[error("duplicate pipeline step ordinal {ordinal:?}")]
    DuplicateOrdinal { ordinal: StepOrdinal },
    #[error("pipeline node identity does not match its payload: {id}")]
    InvalidNodeIdentity { id: StepId },
    #[error("pipeline node has invalid typed dependencies: {id}")]
    InvalidDependencies { id: StepId },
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
