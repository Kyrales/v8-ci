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
        Self::new_with_tls_verification(
            api_url,
            project,
            token,
            registry_token,
            connect_timeout,
            false,
        )
    }

    pub fn new_with_tls_verification(
        api_url: Url,
        project: String,
        token: String,
        registry_token: String,
        connect_timeout: Duration,
        insecure_skip_tls_verify: bool,
    ) -> Result<Self, IntegrationError> {
        Self::with_client(api_url, project, token, registry_token, |url| {
            BoundedHttpClient::new_for_gitlab(url, connect_timeout, insecure_skip_tls_verify)
        })
    }

    fn with_client(
        mut api_url: Url,
        project: String,
        token: String,
        registry_token: String,
        create_client: impl FnOnce(Url) -> Result<BoundedHttpClient, IntegrationError>,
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
        // CI_API_V4_URL has no trailing slash; preserve its last path segment on join.
        if !api_url.path().ends_with('/') {
            api_url.set_path(&format!("{}/", api_url.path()));
        }
        Ok(Self {
            client: create_client(api_url)?,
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
        Self::with_client(api_url, project, token, registry_token, |url| {
            BoundedHttpClient::for_local_test(url, connect_timeout)
        })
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
        let encoded_version =
            url::form_urlencoded::byte_serialize(version.as_bytes()).collect::<String>();
        let path = format!(
            "projects/{}/packages/generic/{}/{}/{}",
            self.project_path(),
            package,
            encoded_version,
            name
        );
        let (status, _) = self
            .client
            .request_raw_with_header(
                Method::PUT,
                &path,
                file.bytes.clone(),
                HeaderName::from_static("job-token"),
                &self.registry_token,
                cancellation.clone(),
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
        let encoded_tag = url::form_urlencoded::byte_serialize(tag.as_bytes()).collect::<String>();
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
        if status == StatusCode::BAD_REQUEST || status == StatusCode::CONFLICT {
            let tag_path = format!(
                "projects/{project}/repository/tags/{}",
                url::form_urlencoded::byte_serialize(tag.as_bytes()).collect::<String>()
            );
            let (verify_status, verify_body) = self
                .client
                .request_with_header(
                    Method::GET,
                    &tag_path,
                    HeaderName::from_static("private-token"),
                    &self.token,
                    cancellation.clone(),
                    deadline,
                )
                .await?;
            let matches_commit = verify_status.is_success()
                && serde_json::from_slice::<serde_json::Value>(&verify_body)
                    .ok()
                    .and_then(|value| value.get("commit")?.get("id")?.as_str().map(str::to_owned))
                    .as_deref()
                    == Some(request.context.commit_sha.as_str());
            if !matches_commit {
                return Err(IntegrationError::Remote(status));
            }
        } else if !(status.is_success() || status == StatusCode::CONFLICT) {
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
                cancellation.clone(),
                deadline,
            )
            .await?;
        if !(status.is_success() || status == StatusCode::CONFLICT) {
            return Err(IntegrationError::Remote(status));
        }
        if status == StatusCode::CONFLICT {
            let (existing_status, existing_body) = self
                .client
                .request_with_header(
                    Method::GET,
                    &format!("projects/{project}/releases/{encoded_tag}"),
                    HeaderName::from_static("private-token"),
                    &self.token,
                    cancellation.clone(),
                    deadline,
                )
                .await?;
            let existing: serde_json::Value = serde_json::from_slice(&existing_body)?;
            if !existing_status.is_success() || existing["tag_name"].as_str() != Some(tag.as_str())
            {
                return Err(IntegrationError::InvalidResponse("GitLab release conflict"));
            }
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
                format!("projects/{project}/packages/generic/{package}/{encoded_tag}/{name}");
            let link_body = serde_json::to_vec(&json!({
                "name": name,
                "url": self.client.public_url(&package_path)?.to_string(),
                "link_type": "package"
            }))?;
            let (link_status, _) = self
                .client
                .request_json_with_header(
                    Method::POST,
                    &format!("projects/{project}/releases/{encoded_tag}/assets/links"),
                    link_body,
                    HeaderName::from_static("private-token"),
                    &self.token,
                    cancellation.clone(),
                    deadline,
                )
                .await?;
            if !(link_status.is_success()
                || link_status == StatusCode::CONFLICT
                || link_status == StatusCode::BAD_REQUEST)
            {
                return Err(IntegrationError::Remote(link_status));
            }
            if link_status == StatusCode::CONFLICT || link_status == StatusCode::BAD_REQUEST {
                let links = self
                    .list_all(
                        &format!("projects/{project}/releases/{encoded_tag}/assets/links"),
                        cancellation.clone(),
                        deadline,
                    )
                    .await?;
                let expected_url = self.client.public_url(&package_path)?.to_string();
                if !links.iter().any(|link| {
                    link["name"].as_str() == Some(name)
                        && link["url"].as_str() == Some(expected_url.as_str())
                }) {
                    return Err(IntegrationError::InvalidResponse(
                        "GitLab release link conflict",
                    ));
                }
            }
        }
        let retention = if request.context.ref_kind == crate::ci_context::RefKind::Branch {
            self.retain_snapshots(&project, &tag, cancellation, deadline)
                .await?
        } else {
            ReleaseRetention::default()
        };
        Ok(ReleasePublication::Published {
            release_id,
            uploaded: true,
            retention: ReleaseRetention { ..retention },
        })
    }
}

impl GitLabPublisher {
    async fn list_all(
        &self,
        path: &str,
        cancellation: CancellationToken,
        deadline: Instant,
    ) -> Result<Vec<serde_json::Value>, IntegrationError> {
        let mut values = Vec::new();
        for page in 1.. {
            let separator = if path.contains('?') { '&' } else { '?' };
            let (status, body) = self
                .client
                .request_with_header(
                    Method::GET,
                    &format!("{path}{separator}per_page=100&page={page}"),
                    HeaderName::from_static("private-token"),
                    &self.token,
                    cancellation.clone(),
                    deadline,
                )
                .await?;
            if !status.is_success() {
                return Err(IntegrationError::Remote(status));
            }
            let items = serde_json::from_slice::<Vec<serde_json::Value>>(&body)
                .map_err(|_| IntegrationError::InvalidResponse("invalid GitLab list"))?;
            let complete = items.len() < 100;
            values.extend(items);
            if complete {
                return Ok(values);
            }
        }
        unreachable!()
    }

    async fn retain_snapshots(
        &self,
        project: &str,
        current_tag: &str,
        cancellation: CancellationToken,
        deadline: Instant,
    ) -> Result<ReleaseRetention, IntegrationError> {
        let mut snapshots = self
            .list_all(
                &format!("projects/{project}/releases"),
                cancellation.clone(),
                deadline,
            )
            .await?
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
        let mut outcome = ReleaseRetention::default();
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
            if status != StatusCode::NOT_FOUND && !status.is_success() {
                return Err(IntegrationError::Remote(status));
            }
            if status.is_success() {
                outcome.deleted_release_objects += 1;
            }
            let encoded_tag =
                url::form_urlencoded::byte_serialize(tag.as_bytes()).collect::<String>();
            let tag_delete_path = format!("projects/{project}/repository/tags/{encoded_tag}");
            let (tag_status, _) = self
                .client
                .request_with_header(
                    Method::DELETE,
                    &tag_delete_path,
                    HeaderName::from_static("private-token"),
                    &self.token,
                    cancellation.clone(),
                    deadline,
                )
                .await?;
            if tag_status != StatusCode::NOT_FOUND && !tag_status.is_success() {
                return Err(IntegrationError::Remote(tag_status));
            }
            if tag_status.is_success() {
                outcome.deleted_git_tags.push(tag.clone());
            }
            let package = url::form_urlencoded::byte_serialize(
                self.project
                    .split('/')
                    .next_back()
                    .unwrap_or("v8-ci")
                    .as_bytes(),
            )
            .collect::<String>();
            let package_list_path = format!(
                "projects/{project}/packages?package_type=generic&package_name={package}&package_version={encoded_tag}"
            );
            let packages = self
                .list_all(&package_list_path, cancellation.clone(), deadline)
                .await?;
            for package in packages {
                if package.get("version").and_then(|v| v.as_str()) != Some(tag.as_str())
                    || package.get("name").and_then(|v| v.as_str())
                        != self.project.split('/').next_back()
                {
                    continue;
                }
                let id = package.get("id").and_then(|v| v.as_u64()).ok_or(
                    IntegrationError::InvalidResponse("invalid GitLab package id"),
                )?;
                let (delete_status, _) = self
                    .client
                    .request_with_header(
                        Method::DELETE,
                        &format!("projects/{project}/packages/{id}"),
                        HeaderName::from_static("private-token"),
                        &self.token,
                        cancellation.clone(),
                        deadline,
                    )
                    .await?;
                if delete_status != StatusCode::NOT_FOUND && !delete_status.is_success() {
                    return Err(IntegrationError::Remote(delete_status));
                }
            }
        }
        Ok(outcome)
    }
}

#[allow(dead_code)]
fn checksum(bytes: &[u8]) -> String {
    format!("{:x}", Sha256::digest(bytes))
}

#[cfg(test)]
#[path = "gitlab_tls_tests.rs"]
mod tls_tests;
