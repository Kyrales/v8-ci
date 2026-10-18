use super::{
    BoundedHttpClient, IntegrationError, PublicationEvidence, ReleaseFile, ReleasePublication,
    ReleasePublisher, ReleaseRequest, ReleaseRetention,
};
use crate::config::PublishMode;
use async_trait::async_trait;
use reqwest::{Method, StatusCode, header::HeaderName};
use serde_json::json;
use sha2::{Digest, Sha256};
use std::time::Duration;
use tokio::time::Instant;
use tokio_util::sync::CancellationToken;
use url::Url;

pub struct GitLabPublisher {
    client: BoundedHttpClient,
    project: String,
    token: String,
    registry_token: String,
    snapshot_retention: usize,
}

impl GitLabPublisher {
    pub fn new(
        api_url: Url,
        project: String,
        token: String,
        registry_token: String,
        connect_timeout: Duration,
    ) -> Result<Self, IntegrationError> {
        if project.is_empty()
            || project.split('/').any(|part| {
                part.is_empty()
                    || !part
                        .bytes()
                        .all(|b| b.is_ascii_alphanumeric() || matches!(b, b'.' | b'_' | b'-'))
            })
        {
            return Err(IntegrationError::InvalidResponse(
                "invalid GitLab project identity",
            ));
        }
        Ok(Self {
            client: BoundedHttpClient::new(api_url, connect_timeout)?,
            project,
            token,
            registry_token,
            snapshot_retention: 5,
        })
    }

    #[doc(hidden)]
    pub fn for_local_test(
        api_url: Url,
        project: String,
        token: String,
        registry_token: String,
        connect_timeout: Duration,
    ) -> Result<Self, IntegrationError> {
        let mut publisher = Self::new(api_url, project, token, registry_token, connect_timeout)?;
        publisher.client =
            BoundedHttpClient::for_local_test(publisher.client.origin.clone(), connect_timeout)?;
        Ok(publisher)
    }

    pub fn with_snapshot_retention(mut self, value: usize) -> Self {
        self.snapshot_retention = value;
        self
    }

    fn project_path(&self) -> String {
        url::form_urlencoded::byte_serialize(self.project.as_bytes()).collect()
    }

    fn package_name(request: &ReleaseRequest) -> Result<String, IntegrationError> {
        request
            .context
            .project
            .as_str()
            .rsplit('/')
            .next()
            .map(str::to_owned)
            .filter(|v| !v.is_empty())
            .ok_or(IntegrationError::InvalidResponse(
                "invalid GitLab project identity",
            ))
    }

    fn tag(request: &ReleaseRequest) -> String {
        match request.context.ref_kind {
            crate::ci_context::RefKind::Tag => request.context.ref_name.clone(),
            crate::ci_context::RefKind::Branch => format!(
                "snapshot-{}",
                request
                    .context
                    .commit_sha
                    .get(..12)
                    .unwrap_or(&request.context.commit_sha)
            ),
        }
    }

    async fn put_package(
        &self,
        package: &str,
        version: &str,
        file: &ReleaseFile,
        cancellation: CancellationToken,
        deadline: Instant,
    ) -> Result<(), IntegrationError> {
        let name = std::path::Path::new(&file.metadata.relative_path)
            .file_name()
            .and_then(|v| v.to_str())
            .ok_or(IntegrationError::InvalidArtifact(
                file.metadata.relative_path.clone().into(),
            ))?;
        let path = format!(
            "projects/{}/packages/generic/{}/{}/{}",
            self.project_path(),
            package,
            version,
            name
        );
        let (status, _) = self
            .client
            .request_raw_with_header(
                Method::PUT,
                &path,
                file.bytes.clone(),
                HeaderName::from_static("private-token"),
                &self.registry_token,
                cancellation,
                deadline,
            )
            .await?;
        if !matches!(
            status,
            StatusCode::CREATED | StatusCode::OK | StatusCode::NO_CONTENT
        ) {
            return Err(IntegrationError::Remote(status));
        }
        Ok(())
    }
}

#[async_trait]
impl ReleasePublisher for GitLabPublisher {
    async fn publish(
        &self,
        request: ReleaseRequest,
        mode: PublishMode,
        cancellation: CancellationToken,
        deadline: Instant,
    ) -> Result<ReleasePublication, IntegrationError> {
        if mode == PublishMode::Disabled {
            return Ok(ReleasePublication::Disabled);
        }
        let tag = Self::tag(&request);
        let package = Self::package_name(&request)?;
        if mode == PublishMode::DryRun {
            let body = serde_json::to_vec(
                &json!({"provider":"gitlab","project":self.project,"tag":tag,"files":request.files.iter().map(|f| json!({"name":f.metadata.relative_path,"size":f.metadata.size,"sha256":f.metadata.sha256})).collect::<Vec<_>>() }),
            )?;
            return Ok(ReleasePublication::DryRun {
                evidence: PublicationEvidence {
                    file_name: "gitlab-release.json".into(),
                    bytes: body,
                },
            });
        }
        for file in &request.files {
            self.put_package(&package, &tag, file, cancellation.clone(), deadline)
                .await?;
        }
        let project = self.project_path();
        let tag_path = format!("projects/{project}/repository/tags");
        let tag_body =
            serde_json::to_vec(&json!({"tag_name":tag,"ref":request.context.commit_sha}))?;
        let (status, _) = self
            .client
            .request_json_with_header(
                Method::POST,
                &tag_path,
                tag_body,
                HeaderName::from_static("private-token"),
                &self.token,
                cancellation.clone(),
                deadline,
            )
            .await?;
        if !(status.is_success()
            || status == StatusCode::BAD_REQUEST
            || status == StatusCode::CONFLICT)
        {
            return Err(IntegrationError::Remote(status));
        }
        let release_path = format!("projects/{project}/releases");
        let body = serde_json::to_vec(
            &json!({"name":request.title,"tag_name":tag,"ref":request.context.commit_sha,"description":format!("v8-ci release for {}", request.context.project.as_str())}),
        )?;
        let (status, response) = self
            .client
            .request_json_with_header(
                Method::POST,
                &release_path,
                body,
                HeaderName::from_static("private-token"),
                &self.token,
                cancellation,
                deadline,
            )
            .await?;
        if !(status.is_success() || status == StatusCode::CONFLICT) {
            return Err(IntegrationError::Remote(status));
        }
        let release_id = serde_json::from_slice::<serde_json::Value>(&response)
            .ok()
            .and_then(|v| {
                v.get("tag_name")
                    .and_then(|v| v.as_str())
                    .map(str::to_owned)
            })
            .unwrap_or_else(|| tag.clone());
        for file in &request.files {
            let name = std::path::Path::new(&file.metadata.relative_path)
                .file_name()
                .and_then(|v| v.to_str())
                .ok_or(IntegrationError::InvalidArtifact(
                    file.metadata.relative_path.clone().into(),
                ))?;
            let package_path =
                format!("projects/{project}/packages/generic/{package}/{tag}/{name}");
            let link_body = serde_json::to_vec(&json!({
                "name": name,
                "url": self.client.public_url(&package_path)?.to_string(),
                "link_type": "package"
            }))?;
            let (link_status, _) = self
                .client
                .request_json_with_header(
                    Method::POST,
                    &format!("projects/{project}/releases/{tag}/assets/links"),
                    link_body,
                    HeaderName::from_static("private-token"),
                    &self.token,
                    CancellationToken::new(),
                    Instant::now() + Duration::from_secs(30),
                )
                .await?;
            if !(link_status.is_success() || link_status == StatusCode::CONFLICT) {
                return Err(IntegrationError::Remote(link_status));
            }
        }
        let deleted_release_objects =
            if request.context.ref_kind == crate::ci_context::RefKind::Branch {
                self.retain_snapshots(
                    &project,
                    &tag,
                    CancellationToken::new(),
                    Instant::now() + Duration::from_secs(30),
                )
                .await?
            } else {
                0
            };
        Ok(ReleasePublication::Published {
            release_id,
            uploaded: true,
            retention: ReleaseRetention {
                deleted_release_objects,
                ..ReleaseRetention::default()
            },
        })
    }
}

impl GitLabPublisher {
    async fn retain_snapshots(
        &self,
        project: &str,
        current_tag: &str,
        cancellation: CancellationToken,
        deadline: Instant,
    ) -> Result<usize, IntegrationError> {
        let path = format!("projects/{project}/releases?per_page=100");
        let (status, body) = self
            .client
            .request_with_header(
                Method::GET,
                &path,
                HeaderName::from_static("private-token"),
                &self.token,
                cancellation.clone(),
                deadline,
            )
            .await?;
        if status == StatusCode::NOT_FOUND {
            return Ok(0);
        }
        if !status.is_success() {
            return Err(IntegrationError::Remote(status));
        }
        let mut snapshots = serde_json::from_slice::<Vec<serde_json::Value>>(&body)
            .map_err(|_| IntegrationError::InvalidResponse("invalid GitLab release list"))?
            .into_iter()
            .filter_map(|value| {
                let tag = value.get("tag_name")?.as_str()?.to_owned();
                if tag.starts_with("snapshot-") && tag != current_tag {
                    Some((
                        value
                            .get("created_at")
                            .and_then(|v| v.as_str())
                            .unwrap_or_default()
                            .to_owned(),
                        tag,
                    ))
                } else {
                    None
                }
            })
            .collect::<Vec<_>>();
        snapshots.sort_by(|left, right| right.0.cmp(&left.0));
        let stale = snapshots
            .into_iter()
            .skip(self.snapshot_retention.saturating_sub(1));
        let mut deleted = 0;
        for (_, tag) in stale {
            let delete_path = format!(
                "projects/{project}/releases/{}",
                url::form_urlencoded::byte_serialize(tag.as_bytes()).collect::<String>()
            );
            let (status, _) = self
                .client
                .request_with_header(
                    Method::DELETE,
                    &delete_path,
                    HeaderName::from_static("private-token"),
                    &self.token,
                    cancellation.clone(),
                    deadline,
                )
                .await?;
            if status == StatusCode::NOT_FOUND {
                continue;
            }
            if !status.is_success() {
                return Err(IntegrationError::Remote(status));
            }
            deleted += 1;
        }
        Ok(deleted)
    }
}

#[allow(dead_code)]
fn checksum(bytes: &[u8]) -> String {
    format!("{:x}", Sha256::digest(bytes))
}
