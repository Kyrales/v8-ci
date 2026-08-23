use super::{ArtifactKind, StepId, StepOrdinal, StepPayload};
use crate::config::StepKind;
use serde::ser::{Serialize, SerializeStruct, Serializer};
use serde::Serialize as DeriveSerialize;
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
    dependencies: Vec<Dependency>,
}

impl PlanNode {
    pub fn new(
        id: StepId,
        ordinal: StepOrdinal,
        payload: StepPayload,
        dependencies: Vec<Dependency>,
    ) -> Self {
        Self {
            id,
            ordinal,
            payload,
            dependencies,
        }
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
        node.serialize_field("step", &StablePayload::from(&self.payload))?;
        node.serialize_field("dependencies", &self.dependencies)?;
        node.end()
    }
}

#[derive(DeriveSerialize)]
#[serde(tag = "type", rename_all = "kebab-case")]
enum StablePayload<'a> {
    BuiltIn {
        kind: &'static str,
        timeout_ms: Option<u128>,
        retry: u8,
    },
    Exec {
        timeout_ms: Option<u128>,
        env_names: Vec<&'a str>,
    },
}

impl<'a> From<&'a StepPayload> for StablePayload<'a> {
    fn from(payload: &'a StepPayload) -> Self {
        match payload {
            StepPayload::BuiltIn {
                kind,
                timeout,
                retry,
            } => Self::BuiltIn {
                kind: canonical_id(*kind),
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

#[derive(Clone, Debug, DeriveSerialize)]
pub struct Plan {
    nodes: Vec<PlanNode>,
}

impl Plan {
    pub fn try_new(mut nodes: Vec<PlanNode>) -> Result<Self, PlannerError> {
        nodes.sort_by_key(|node| (node.ordinal, node.id.clone()));
        let mut positions = BTreeMap::new();
        for (position, node) in nodes.iter().enumerate() {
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
}
