use super::{SonarError, SonarSubmission, parse_metadata};
use crate::{
    config::RedactionSet,
    executor::sonar::SonarContainerOutput,
    run_store::{ArtifactDestination, ArtifactMetadata, RunStore},
};
use serde::{Deserialize, Serialize};
use url::Url;

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(tag = "status", rename_all = "snake_case", deny_unknown_fields)]
pub enum SonarResult {
    Submitted {
        submission: SonarSubmission,
        input_manifest_sha256: String,
        attempt: u32,
    },
    Failed {
        message: String,
        attempt: u32,
    },
}

impl SonarResult {
    pub fn submitted(
        output: &SonarContainerOutput,
        server: &Url,
        manifest_sha256: &str,
        expected_attempt: u32,
    ) -> Result<Self, SonarError> {
        if output.exit_code != 0 || output.attempt != expected_attempt {
            return Err(SonarError(
                "scanner result is unsuccessful or belongs to a stale attempt".into(),
            ));
        }
        if manifest_sha256.len() != 64 || !manifest_sha256.bytes().all(|c| c.is_ascii_hexdigit()) {
            return Err(SonarError("invalid scanner input manifest digest".into()));
        }
        Ok(Self::Submitted {
            submission: parse_metadata(&output.metadata, server)?,
            input_manifest_sha256: manifest_sha256.into(),
            attempt: expected_attempt,
        })
    }
    pub fn failed(message: &str, redactions: &RedactionSet, attempt: u32) -> Self {
        Self::Failed {
            message: redactions.redact(message),
            attempt,
        }
    }
    pub fn submission(&self) -> Option<&SonarSubmission> {
        match self {
            Self::Submitted { submission, .. } => Some(submission),
            Self::Failed { .. } => None,
        }
    }
}

pub fn publish_sonar_artifacts(
    store: &mut RunStore,
    result: &SonarResult,
    metadata: Option<&[u8]>,
    log: &str,
    redactions: &RedactionSet,
) -> Result<Vec<ArtifactMetadata>, SonarError> {
    let bytes = serde_json::to_vec_pretty(result)
        .map_err(|_| SonarError("cannot encode Sonar result".into()))?;
    let text = std::str::from_utf8(&bytes)
        .map_err(|_| SonarError("invalid Sonar result encoding".into()))?;
    // Do not rewrite a URL containing a secret into a superficially valid link.
    if redactions.redact(text) != text {
        return Err(SonarError(
            "secret value in Sonar result; publication refused".into(),
        ));
    }
    let mut files = vec![
        ("result.json", bytes),
        ("scanner.log", redactions.redact(log).into_bytes()),
        // A failed retry must overwrite any portable metadata from an older success.
        ("report-task.txt", Vec::new()),
    ];
    if let (Some(submission), Some(_)) = (result.submission(), metadata) {
        // Keep validated fields only; arbitrary scanner/plugin metadata is not portable evidence.
        files[2] = (
            "report-task.txt",
            format!(
                "dashboardUrl={}\nceTaskId={}\nceTaskUrl={}\n",
                submission.dashboard_url, submission.ce_task_id, submission.ce_task_url
            )
            .into_bytes(),
        );
    }
    let parent = store.root().join("staging");
    std::fs::create_dir_all(&parent)?;
    let staging = tempfile::Builder::new()
        .prefix("sonar-publish-")
        .tempdir_in(parent)?;
    let mut published = Vec::new();
    for (name, bytes) in files {
        let path = staging.path().join(name);
        std::fs::write(&path, bytes)?;
        let destination = ArtifactDestination::new(format!("results/sonar/sonar.scan/{name}"))
            .map_err(|e| SonarError(e.to_string()))?;
        published.push(
            store
                .publish_artifact(&path, &destination)
                .map_err(|e| SonarError(e.to_string()))?,
        );
    }
    Ok(published)
}
