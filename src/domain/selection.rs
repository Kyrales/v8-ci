use super::{Dependency, StepId, StepOrdinal, VaGroup};
use serde::{Deserialize, Serialize};
use std::collections::BTreeSet;

#[derive(Clone, Debug, Default, Eq, PartialEq, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct StageSelection {
    pub ids: BTreeSet<StepId>,
}

#[derive(Clone, Copy, Debug, Eq, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "kebab-case")]
pub enum DependencyOrigin {
    Artifact,
    ExplicitNeeds,
    Gateway,
    AggregateWait,
    ExecBarrier,
    VaBarrier,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct SelectionEdge {
    pub origin: DependencyOrigin,
    pub dependency: Dependency,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct SelectableStage {
    pub id: StepId,
    pub ordinal: StepOrdinal,
    pub pipeline_ordinal: Option<StepOrdinal>,
    pub step: StageDescriptor,
    pub required_ids: Vec<StepId>,
    pub va_group: Option<VaGroup>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub database_reference: Option<String>,
    pub selectable: bool,
    pub edges: Vec<SelectionEdge>,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct SelectionCatalog {
    pub nodes: Vec<SelectableStage>,
    pub fingerprint: String,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct SelectionMetadata {
    pub mode: SelectionMode,
    pub ids: BTreeSet<StepId>,
    pub catalog_fingerprint: String,
}

#[derive(Clone, Copy, Debug, Eq, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "kebab-case")]
pub enum SelectionMode {
    Full,
    Subset,
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
#[serde(tag = "type", rename_all = "kebab-case")]
pub enum StageDescriptor {
    BuiltIn { kind: crate::config::StepKind },
    Exec,
    VaBarrier,
    Gateway(super::GatewayPlan),
}

#[derive(Clone, Debug, Eq, PartialEq, thiserror::Error)]
pub enum SelectionError {
    #[error("Выберите хотя бы один этап")]
    Empty,
    #[error("Неизвестный этап: {id}")]
    Unknown { id: StepId },
    #[error("Технический этап нельзя выбирать: {id}")]
    TechnicalStage { id: StepId },
    #[error("Для этапа {stage} необходим этап {required}. Отметьте его на графе")]
    MissingRequired { stage: StepId, required: StepId },
    #[error("Для отчёта выберите хотя бы один этап проверки")]
    ReportWithoutTests,
    #[error("Неверный выбранный план: {0}")]
    InvalidPlan(super::PlannerError),
}

impl SelectionCatalog {
    pub fn execution_ids(&self, selection: &StageSelection) -> Result<BTreeSet<StepId>, SelectionError> {
        self.validate(selection)?;
        let mut ids = selection.ids.clone();
        for barrier in self.nodes.iter().filter(|node| node.step == StageDescriptor::VaBarrier) {
            if barrier.edges.iter().any(|edge| {
                edge.dependency.referenced_ids().iter().any(|member| selection.ids.contains(member))
            }) {
                ids.insert(barrier.id.clone());
            }
        }
        Ok(ids)
    }

    pub fn validate(&self, selection: &StageSelection) -> Result<(), SelectionError> {
        if selection.ids.is_empty() {
            return Err(SelectionError::Empty);
        }
        let mut report = false;
        let mut tests = false;
        for id in &selection.ids {
            let node = self
                .nodes
                .iter()
                .find(|node| &node.id == id)
                .ok_or_else(|| SelectionError::Unknown { id: id.clone() })?;
            if !node.selectable {
                return Err(SelectionError::TechnicalStage { id: id.clone() });
            }
            if let StageDescriptor::BuiltIn { kind } = node.step {
                report |= kind == crate::config::StepKind::ReportPublish;
                tests |= kind.is_test();
            }
            for required in &node.required_ids {
                if !selection.ids.contains(required) {
                    return Err(SelectionError::MissingRequired {
                        stage: id.clone(),
                        required: required.clone(),
                    });
                }
            }
        }
        if report && !tests {
            return Err(SelectionError::ReportWithoutTests);
        }
        Ok(())
    }
}
