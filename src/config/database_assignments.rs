use super::{ConfigError, InfobaseConfig, PipelineDefinition, Presence, RawStepSpec, StepKind};
use std::collections::{BTreeMap, BTreeSet};

/// Resolve the assignments for an expanded pipeline against the selected profile.
pub fn assignments(
    pipeline: &PipelineDefinition,
    base: &InfobaseConfig,
) -> Result<BTreeMap<String, String>, ConfigError> {
    assignments_for_profile(pipeline, base, None)
}

pub(crate) fn assignments_for_profile(
    pipeline: &PipelineDefinition,
    base: &InfobaseConfig,
    profile: Option<&str>,
) -> Result<BTreeMap<String, String>, ConfigError> {
    let InfobaseConfig::Server(server) = base else {
        return Ok(BTreeMap::new());
    };
    assign_server(pipeline, &server.databases, profile)
}

pub(super) fn assign_server(
    pipeline: &PipelineDefinition,
    databases: &super::DatabaseAssignments,
    profile: Option<&str>,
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
        let name = match step.databases_by_profile.get(profile.unwrap_or_default()) {
            Some(name) => name.as_deref(),
            None => match &step.database {
                Presence::Value(name) => Some(name.as_str()),
                Presence::Null => None,
                Presence::Missing => fallback,
            },
        }
        .map(str::trim)
        .filter(|name| {
            !name.is_empty() && !name.contains([';', ',']) && !name.chars().any(char::is_control)
        })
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

#[cfg(test)]
mod selected_assignment_tests {
    use super::*;
    use crate::domain::{Plan, PlanExecution, PlanNode, StepId, StepOrdinal, StepPayload};

    fn expanded_single_step(kind: StepKind, database: Option<&str>) -> Plan {
        let node = PlanNode::new(
            StepId::new("stage"),
            StepOrdinal::new(0),
            StepPayload::BuiltIn {
                kind,
                timeout: None,
                retry: 0,
            },
            vec![],
        )
        .with_database_reference(database.map(str::to_owned));
        Plan::try_new_with_execution(
            vec![node],
            PlanExecution {
                mode: super::super::PipelineExecutionMode::Graph,
                max_parallel: 1,
                expanded: true,
            },
        )
        .unwrap()
    }

    #[test]
    fn expanded_plan_uses_only_bound_database_references() {
        let plan = expanded_single_step(StepKind::Prepare, Some("release_db"));
        let assigned = databases_for_plan(&plan).unwrap();
        assert_eq!(assigned.prepare, "release_db");
        assert!(assigned.yaxunit.is_empty());
        assert!(assigned.va.is_empty());
    }

    #[test]
    fn expanded_sonar_plan_leaves_profile_assignments_in_place() {
        let plan = expanded_single_step(StepKind::SonarScan, None);
        assert!(databases_for_plan(&plan).is_none());
    }
}

pub(crate) fn databases_for_plan(plan: &crate::domain::Plan) -> Option<super::DatabaseAssignments> {
    if !plan.execution().expanded
        || !plan.nodes().iter().any(|node| node.database_reference().is_some())
    {
        return None;
    }
    let mut assignments = super::DatabaseAssignments::default();
    let mut vanessa = Vec::new();
    for node in plan.nodes() {
        let Some(reference) = node.database_reference() else {
            continue;
        };
        match node.payload().built_in_kind() {
            Some(StepKind::Prepare) => assignments.prepare = reference.to_owned(),
            Some(StepKind::Syntax) => assignments.syntax = Some(reference.to_owned()),
            Some(StepKind::Yaxunit) => assignments.yaxunit = reference.to_owned(),
            Some(StepKind::Va) => vanessa.push(reference),
            _ => {}
        }
    }
    assignments.va = vanessa.join(",");
    Some(assignments)
}
