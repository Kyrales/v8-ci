use super::{ConfigError, DatabaseAssignments, InfobaseConfig, PipelineDefinition, RawStepSpec, StepKind};
use std::collections::BTreeMap;

pub(crate) struct ProfileDatabases<'a> {
    profile: &'a DatabaseAssignments,
    va: Vec<&'a str>,
}

impl<'a> ProfileDatabases<'a> {
    pub(crate) fn new(profile: &'a DatabaseAssignments) -> Self {
        Self { profile, va: profile.va_names() }
    }

    pub(crate) fn name(&self, kind: StepKind, va_index: usize) -> Option<&'a str> {
        match kind {
            StepKind::Prepare => Some(self.profile.prepare.as_str()),
            StepKind::Syntax => self.profile.syntax.as_deref(),
            StepKind::Yaxunit => Some(self.profile.yaxunit.as_str()),
            StepKind::Va => self.va.get(va_index).copied(),
            _ => None,
        }
        .map(str::trim)
        .filter(|name| !name.is_empty() && !name.contains([';', ',']) && !name.chars().any(char::is_control))
    }
}

pub(crate) fn needs_database(kind: StepKind) -> bool {
    matches!(kind, StepKind::Prepare | StepKind::Syntax | StepKind::Yaxunit | StepKind::Va)
}

fn check_references<'a>(
    references: impl IntoIterator<Item = (&'a str, Option<&'a str>)>,
) -> Result<(), ConfigError> {
    let mut used = BTreeMap::new();
    for (stage, reference) in references {
        let name = reference.ok_or_else(|| ConfigError::StepDatabaseAssignment {
            stage: stage.to_owned(),
            reason: "database is missing for the selected profile",
        })?;
        if let Some(first) = used.insert(name.to_lowercase(), stage) {
            return Err(ConfigError::DuplicateStageDatabase {
                stage: stage.to_owned(),
                first: first.to_owned(),
            });
        }
    }
    Ok(())
}

pub(crate) fn validate_stage_databases(
    catalog: &crate::domain::SelectionCatalog,
    selection: Option<&crate::domain::StageSelection>,
) -> Result<(), ConfigError> {
    use crate::domain::StageDescriptor;
    check_references(catalog.nodes.iter().filter_map(|node| {
        if selection.is_none_or(|selected| selected.ids.contains(&node.id))
            && matches!(node.step, StageDescriptor::BuiltIn { kind } if needs_database(kind))
        {
            Some((node.id.as_str(), node.database_reference.as_deref()))
        } else {
            None
        }
    }))
}

/// Resolve the assignments for an expanded pipeline against the selected profile.
pub fn assignments(
    pipeline: &PipelineDefinition,
    base: &InfobaseConfig,
) -> Result<BTreeMap<String, String>, ConfigError> {
    let InfobaseConfig::Server(server) = base else {
        return Ok(BTreeMap::new());
    };
    if !pipeline.expanded {
        return Ok(BTreeMap::new());
    }
    let databases = ProfileDatabases::new(&server.databases);
    let mut va_index = 0;
    let references = pipeline.steps.iter().filter_map(|step| {
        let RawStepSpec::Extended(step) = step else { return None };
        let kind = StepKind::from_identity(&step.step).filter(|kind| needs_database(*kind))?;
        let name = databases.name(kind, va_index);
        if kind == StepKind::Va {
            va_index += 1;
        }
        Some((step.id.as_deref().unwrap_or(&step.step), name))
    }).collect::<Vec<_>>();
    check_references(references.iter().copied())?;
    Ok(references.into_iter().filter_map(|(id, name)| Some((id.to_owned(), name?.to_owned()))).collect())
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
    if !plan.nodes().iter().any(|node| node.database_reference().is_some())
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
