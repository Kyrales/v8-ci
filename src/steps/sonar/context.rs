use super::SonarError;
use crate::{
    ci_context::{CiContext, RefKind},
    config::EnvSource,
};

#[derive(Clone, Debug, PartialEq, Eq)]
pub enum SonarContext {
    Main,
    Branch(String),
    PullRequest {
        key: String,
        branch: String,
        base: String,
    },
}

impl SonarContext {
    pub fn arguments(&self) -> Vec<String> {
        match self {
            Self::Main => vec![],
            Self::Branch(branch) => vec![format!("-Dsonar.branch.name={branch}")],
            Self::PullRequest { key, branch, base } => vec![
                format!("-Dsonar.pullrequest.key={key}"),
                format!("-Dsonar.pullrequest.branch={branch}"),
                format!("-Dsonar.pullrequest.base={base}"),
            ],
        }
    }
}

pub fn resolve_sonar_context(
    ci: Option<&CiContext>,
    env: &dyn EnvSource,
) -> Result<SonarContext, SonarError> {
    let get = |key: &str| -> Result<Option<String>, SonarError> {
        let value = env
            .get(key)
            .map_err(|_| SonarError(format!("cannot read {key}")))?
            .filter(|value| !value.is_empty());
        if value
            .as_ref()
            .is_some_and(|value| value.chars().any(char::is_control))
        {
            return Err(SonarError(format!("invalid {key}")));
        }
        Ok(value)
    };
    if get("CI_COMMIT_TAG")?.is_some() || ci.is_some_and(|ci| ci.ref_kind == RefKind::Tag) {
        return Ok(SonarContext::Main);
    }
    let mr_key = get("CI_MERGE_REQUEST_IID")?;
    if get("CI_PIPELINE_SOURCE")?.as_deref() == Some("merge_request_event") || mr_key.is_some() {
        let required =
            |key| get(key)?.ok_or_else(|| SonarError(format!("incomplete MR context: {key}")));
        return Ok(SonarContext::PullRequest {
            key: required("CI_MERGE_REQUEST_IID")?,
            branch: required("CI_MERGE_REQUEST_SOURCE_BRANCH_NAME")?,
            base: required("CI_MERGE_REQUEST_TARGET_BRANCH_NAME")?,
        });
    }
    Ok(ci
        .map(|ci| ci.ref_name.clone())
        .or(get("CI_COMMIT_BRANCH")?)
        .filter(|branch| !branch.is_empty())
        .map(SonarContext::Branch)
        .unwrap_or(SonarContext::Main))
}
