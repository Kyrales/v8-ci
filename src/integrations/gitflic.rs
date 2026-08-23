use super::{
    reject_reparse_chain, BoundedHttpClient, IntegrationError, ReleasePublication,
    ReleasePublisher, ReleaseRequest,
};
use crate::config::PublishMode;
use crate::run_store::ArtifactMetadata;
use async_trait::async_trait;
use reqwest::{Method, StatusCode};
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use std::fs;
use std::path::Path;
use std::time::Duration;
use tokio::time::Instant;
use tokio_util::sync::CancellationToken;
use url::Url;

pub struct GitFlicPublisher {
    client: BoundedHttpClient,
    project: String,
    token: String,
}

impl GitFlicPublisher {
    pub fn new(
        endpoint: Url,
        project: String,
        token: String,
        connect_timeout: Duration,
    ) -> Result<Self, IntegrationError> {
        Ok(Self {
            client: BoundedHttpClient::new(endpoint, connect_timeout)?,
            project,
            token,
        })
    }

    #[doc(hidden)]
    pub fn for_local_test(
        endpoint: Url,
        project: String,
        token: String,
        connect_timeout: Duration,
    ) -> Result<Self, IntegrationError> {
        Ok(Self {
            client: BoundedHttpClient::for_local_test(endpoint, connect_timeout)?,
            project,
            token,
        })
    }
}

#[async_trait]
impl ReleasePublisher for GitFlicPublisher {
    async fn publish(
        &self,
        request: ReleaseRequest,
        mode: PublishMode,
        cancellation: CancellationToken,
        deadline: Instant,
    ) -> Result<ReleasePublication, IntegrationError> {
        validate_release_artifact(&request.run_root, &request.artifact_path, &request.artifact)?;
        match mode {
            PublishMode::Disabled => return Ok(ReleasePublication::Disabled),
            PublishMode::DryRun => {
                fs::create_dir_all(&request.evidence_root)?;
                let evidence = request.evidence_root.join("gitflic-dry-run.json");
                fs::write(
                    &evidence,
                    serde_json::to_vec_pretty(&DryRunEvidence {
                        action: "gitflic-release",
                        project: &self.project,
                        tag: &request.tag,
                        artifact: &request.artifact.relative_path,
                        sha256: &request.artifact.sha256,
                    })?,
                )?;
                return Ok(ReleasePublication::DryRun { evidence });
            }
            PublishMode::Live => {}
        }
        let project = encode(&self.project);
        let tag = encode(&request.tag);
        let (status, body) = self
            .client
            .request(
                Method::GET,
                &format!("releases/{project}/{tag}"),
                None,
                Some(&self.token),
                cancellation.clone(),
                deadline,
            )
            .await?;
        let mut release = match status {
            StatusCode::NOT_FOUND => None,
            status if status.is_success() => Some(serde_json::from_slice::<RemoteRelease>(&body)?),
            status => return Err(IntegrationError::Remote(status)),
        };
        if release
            .as_ref()
            .and_then(|value| value.artifact.as_ref())
            .is_some_and(|artifact| {
                artifact.name == file_name(&request.artifact_path)
                    && artifact.sha256 == request.artifact.sha256
            })
        {
            let release = release.expect("checked above");
            return Ok(ReleasePublication::Published {
                release_id: release.id,
                uploaded: false,
            });
        }
        if release.is_none() {
            let body = serde_json::to_vec(&CreateRelease {
                tag: &request.tag,
                title: &request.title,
            })?;
            let response = self
                .client
                .request(
                    Method::POST,
                    &format!("releases/{project}"),
                    Some(body),
                    Some(&self.token),
                    cancellation.clone(),
                    deadline,
                )
                .await;
            let (status, body) = match response {
                Ok(value) => value,
                Err(IntegrationError::Http) => {
                    return Ok(ReleasePublication::Ambiguous {
                        operation: "create-release".into(),
                    })
                }
                Err(error) => return Err(error),
            };
            if !status.is_success() {
                return Err(IntegrationError::Remote(status));
            }
            release = Some(serde_json::from_slice(&body)?);
        }
        let release = release.expect("created or reconciled release");
        let bytes = fs::read(&request.artifact_path)?;
        let path = format!(
            "releases/{project}/{}/artifacts/{}",
            encode(&release.id),
            encode(&file_name(&request.artifact_path))
        );
        let response = self
            .client
            .request(
                Method::POST,
                &path,
                Some(bytes),
                Some(&self.token),
                cancellation,
                deadline,
            )
            .await;
        match response {
            Ok((status, _)) if status.is_success() => Ok(ReleasePublication::Published {
                release_id: release.id,
                uploaded: true,
            }),
            Ok((status, _)) => Err(IntegrationError::Remote(status)),
            Err(IntegrationError::Http) => Ok(ReleasePublication::Ambiguous {
                operation: "upload-artifact".into(),
            }),
            Err(error) => Err(error),
        }
    }
}

pub fn validate_release_artifact(
    root: &Path,
    path: &Path,
    metadata: &ArtifactMetadata,
) -> Result<(), IntegrationError> {
    reject_reparse_chain(root, path)
        .map_err(|_| IntegrationError::InvalidArtifact(path.to_path_buf()))?;
    let root = root
        .canonicalize()
        .map_err(|_| IntegrationError::InvalidArtifact(root.to_path_buf()))?;
    let path = path
        .canonicalize()
        .map_err(|_| IntegrationError::InvalidArtifact(path.to_path_buf()))?;
    let expected = root
        .join(&metadata.relative_path)
        .canonicalize()
        .map_err(|_| IntegrationError::InvalidArtifact(path.clone()))?;
    let file =
        fs::symlink_metadata(&path).map_err(|_| IntegrationError::InvalidArtifact(path.clone()))?;
    if !path.starts_with(&root)
        || path != expected
        || !file.is_file()
        || file.file_type().is_symlink()
        || path.extension().and_then(|value| value.to_str()) != Some("cf")
        || metadata.size != file.len()
        || metadata.sha256.len() != 64
    {
        return Err(IntegrationError::InvalidArtifact(path));
    }
    let hash = format!("{:x}", Sha256::digest(fs::read(&path)?));
    if hash != metadata.sha256.to_ascii_lowercase() {
        return Err(IntegrationError::InvalidArtifact(path));
    }
    Ok(())
}

fn file_name(path: &Path) -> String {
    path.file_name()
        .unwrap_or_default()
        .to_string_lossy()
        .into_owned()
}
fn encode(value: &str) -> String {
    url::form_urlencoded::byte_serialize(value.as_bytes()).collect()
}

#[derive(Serialize)]
struct CreateRelease<'a> {
    tag: &'a str,
    title: &'a str,
}
#[derive(Deserialize)]
struct RemoteRelease {
    id: String,
    #[serde(default)]
    artifact: Option<RemoteArtifact>,
}
#[derive(Deserialize)]
struct RemoteArtifact {
    name: String,
    sha256: String,
}
#[derive(Serialize)]
struct DryRunEvidence<'a> {
    action: &'static str,
    project: &'a str,
    tag: &'a str,
    artifact: &'a str,
    sha256: &'a str,
}
