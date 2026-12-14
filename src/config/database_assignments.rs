use super::{ConfigError, InfobaseConfig, PipelineDefinition, Presence, RawStepSpec, StepKind};
use std::collections::{BTreeMap, BTreeSet};

/// Resolve the assignments for an expanded pipeline against the selected profile.
pub fn assignments(
    pipeline: &PipelineDefinition,
    base: &InfobaseConfig,
) -> Result<BTreeMap<String, String>, ConfigError> {
    let InfobaseConfig::Server(server) = base else {
        return Ok(BTreeMap::new());
    };
    assign_server(pipeline, &server.databases)
}

pub(super) fn assign_server(
    pipeline: &PipelineDefinition,
    databases: &super::DatabaseAssignments,
) -> Result<BTreeMap<String, String>, ConfigError> {
    if !pipeline.expanded {
        return Ok(BTreeMap::new());
    }

    let legacy_va = databases.va_names();
    let mut resolved = BTreeMap::new();
    let mut used = BTreeSet::new();
    for step in &pipeline.steps {
        let RawStepSpec::Extended(step) = step else {
            continue;
        };
        let kind = StepKind::from_identity(&step.step);
        let fallback = match kind {
            Some(StepKind::Prepare) => Some(databases.prepare.as_str()),
            Some(StepKind::Syntax) => databases.syntax.as_deref(),
            Some(StepKind::Yaxunit) => Some(databases.yaxunit.as_str()),
            Some(StepKind::Va) => step
                .legacy_va_index
                .and_then(|index| index.checked_sub(1))
                .and_then(|index| legacy_va.get(index).copied()),
            _ => continue,
        };
        let stage = step.id.as_deref().unwrap_or(&step.step);
        let name = match &step.database {
            Presence::Value(name) => Some(name.as_str()),
            Presence::Null => None,
            Presence::Missing => fallback,
        }
        .map(str::trim)
        .filter(|name| !name.is_empty() && !name.contains([';', ',']) && !name.chars().any(char::is_control))
        .ok_or_else(|| ConfigError::StepDatabaseAssignment {
            stage: stage.to_owned(),
            reason: "database is missing for the selected profile",
        })?;
        if !used.insert(name.to_lowercase()) {
            return Err(ConfigError::StepDatabaseAssignment {
                stage: stage.to_owned(),
                reason: "database is assigned to more than one stage",
            });
        }
        resolved.insert(stage.to_owned(), name.to_owned());
    }
    Ok(resolved)
}
