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

#[derive(Debug, thiserror::Error)]
#[error("SonarQube: {0}")]
pub struct SonarError(pub String);

impl From<std::io::Error> for SonarError {
    fn from(error: std::io::Error) -> Self {
        Self(error.to_string())
    }
}
