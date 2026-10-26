mod context;
mod gitlab;
mod inputs;
mod metadata;
mod result;
pub use context::{SonarContext, resolve_sonar_context};
pub use gitlab::{GitLabSonarExport, GitLabSonarReports, render_gitlab_reports};
pub use inputs::SonarInputs;
pub use metadata::{SonarSubmission, parse_metadata};
pub use result::{SonarResult, publish_sonar_artifacts};

pub(crate) fn validate_continuation_checkout(
    prefix: &crate::domain::PlanPrefix<'_>,
    states: &std::collections::BTreeMap<crate::domain::StepId, crate::domain::StepState>,
) -> Result<(), SonarError> {
    if prefix.nodes.iter().any(|node| {
        node.payload().built_in_kind() == Some(crate::config::StepKind::SonarScan)
            && !states
                .get(node.id())
                .is_some_and(crate::domain::StepState::is_terminal)
    }) {
        return Err(SonarError("pending sonar.scan requires a verified checkout; run it in the checkout job before handoff".into()));
    }
    Ok(())
}

#[cfg(test)]
mod continuation_tests {
    use super::*;
    use crate::{
        config::StepKind,
        domain::{PlanNode, PlanPrefix, StepId, StepOrdinal, StepPayload, StepState},
    };

    #[test]
    fn pending_sonar_cannot_resume_without_checkout_but_saved_result_can() {
        let node = PlanNode::new(
            StepId::new("sonar.scan"),
            StepOrdinal::new(0),
            StepPayload::BuiltIn {
                kind: StepKind::SonarScan,
                timeout: None,
                retry: 0,
            },
            vec![],
        );
        let prefix = PlanPrefix {
            target: node.id(),
            nodes: vec![&node],
        };
        let mut states = std::collections::BTreeMap::new();
        assert!(validate_continuation_checkout(&prefix, &states).is_err());
        states.insert(node.id().clone(), StepState::Ready);
        assert!(validate_continuation_checkout(&prefix, &states).is_err());
        states.insert(node.id().clone(), StepState::Succeeded);
        assert!(validate_continuation_checkout(&prefix, &states).is_ok());
        states.insert(node.id().clone(), StepState::InfraFailed);
        assert!(validate_continuation_checkout(&prefix, &states).is_ok());
    }
}

pub(crate) fn portable_result_path(path: &str) -> bool {
    matches!(
        path,
        "results/sonar/sonar.scan/result.json"
            | "results/sonar/sonar.scan/report-task.txt"
            | "results/sonar/sonar.scan/scanner.log"
    )
}

#[derive(Debug, thiserror::Error)]
#[error("SonarQube: {0}")]
pub struct SonarError(pub String);

impl From<std::io::Error> for SonarError {
    fn from(error: std::io::Error) -> Self {
        Self(error.to_string())
    }
}
