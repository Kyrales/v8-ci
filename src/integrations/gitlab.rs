use super::{
    BoundedHttpClient, IntegrationError, PublicationEvidence, ReleaseFile, ReleasePackageManifest,
    ReleasePublication, ReleasePublisher, ReleaseRequest, ReleaseRetention,
};
use crate::config::PublishMode;
use async_trait::async_trait;
use reqwest::{Method, StatusCode, header::HeaderName};
use serde_json::json;
use sha2::{Digest, Sha256};
use std::collections::BTreeSet;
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

fn has_release_link(links: &[serde_json::Value], name: &str, url: &str) -> bool {
    links
        .iter()
        .any(|link| link["name"].as_str() == Some(name) && link["url"].as_str() == Some(url))
}

fn verify_release_links(
    links: &[serde_json::Value],
    expected: &[(&str, String)],
    package_prefix: &str,
) -> Result<(), IntegrationError> {
    for link in links {
        let name = link["name"]
            .as_str()
            .ok_or(IntegrationError::InvalidResponse(
                "invalid GitLab release link name",
            ))?;
        let url = link["url"]
            .as_str()
            .ok_or(IntegrationError::InvalidResponse(
                "invalid GitLab release link URL",
            ))?;
        let managed = url.starts_with(package_prefix)
            || expected
                .iter()
                .any(|(expected_name, expected_url)| name == *expected_name || url == expected_url);
        if managed
            && !expected
                .iter()
                .any(|(expected_name, expected_url)| name == *expected_name && url == expected_url)
        {
            return Err(IntegrationError::InvalidResponse(
                "GitLab release link conflict",
            ));
        }
    }
    Ok(())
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

    fn tag(request: &ReleaseRequest) -> Result<String, IntegrationError> {
        match request.context.ref_kind {
            crate::ci_context::RefKind::Tag => Ok(request.context.ref_name.clone()),
            crate::ci_context::RefKind::Branch => {
                let pipeline = &request.context.pipeline_id;
                if pipeline.is_empty()
                    || pipeline.len() > 20
                    || !pipeline.bytes().all(|byte| byte.is_ascii_digit())
                {
                    return Err(IntegrationError::InvalidResponse(
                        "invalid GitLab pipeline identity for snapshot",
                    ));
                }
                Ok(format!(
                    "snapshot-{}-pipeline-{pipeline}",
                    request
                        .context
                        .commit_sha
                        .get(..12)
                        .unwrap_or(&request.context.commit_sha)
                        .to_ascii_lowercase()
                ))
            }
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
        let name = file.basename()?;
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

    async fn get_optional(
        &self,
        path: &str,
        cancellation: CancellationToken,
        deadline: Instant,
    ) -> Result<Option<serde_json::Value>, IntegrationError> {
        let (status, body) = self
            .client
            .request_with_header(
                Method::GET,
                path,
                HeaderName::from_static("private-token"),
                &self.token,
                cancellation,
                deadline,
            )
            .await?;
        if status == StatusCode::NOT_FOUND {
            return Ok(None);
        }
        if !status.is_success() {
            return Err(IntegrationError::Remote(status));
        }
        Ok(Some(serde_json::from_slice(&body)?))
    }

    async fn verify_package_files(
        &self,
        package: &str,
        tag: &str,
        manifest: &ReleasePackageManifest,
        cancellation: CancellationToken,
        deadline: Instant,
    ) -> Result<BTreeSet<String>, IntegrationError> {
        let project = self.project_path();
        let version = url::form_urlencoded::byte_serialize(tag.as_bytes()).collect::<String>();
        let packages = self.list_all(
            &format!("projects/{project}/packages?package_type=generic&package_name={package}&package_version={version}"),
            cancellation.clone(),
            deadline,
        ).await?;
        let mut candidates = packages.iter().filter(|entry| {
            entry["name"].as_str() == Some(package)
                && entry["version"].as_str() == Some(tag)
                && entry["package_type"].as_str() == Some("generic")
        });
        let Some(entry) = candidates.next() else {
            return Ok(BTreeSet::new());
        };
        if candidates.next().is_some() {
            return Err(IntegrationError::InvalidResponse(
                "ambiguous GitLab package version",
            ));
        }
        let id = entry["id"]
            .as_u64()
            .ok_or(IntegrationError::InvalidResponse(
                "invalid GitLab package id",
            ))?;
        let entries = self
            .list_all(
                &format!("projects/{project}/packages/{id}/package_files"),
                cancellation.clone(),
                deadline,
            )
            .await?;
        let mut present = BTreeSet::new();
        for entry in entries {
            let name = entry["file_name"]
                .as_str()
                .ok_or(IntegrationError::InvalidResponse(
                    "invalid GitLab package file name",
                ))?;
            let expected = manifest
                .files
                .get(name)
                .ok_or(IntegrationError::InvalidResponse(
                    "GitLab package contains unexpected files",
                ))?;
            if !present.insert(name.to_owned()) {
                return Err(IntegrationError::InvalidResponse(
                    "duplicate GitLab package file",
                ));
            }
            let size = entry["size"].as_u64();
            if size.is_some_and(|size| size != expected.size) {
                return Err(IntegrationError::InvalidResponse(
                    "GitLab package file size conflict",
                ));
            }
            let matches = match (size, entry["file_sha256"].as_str()) {
                (Some(_), Some(hash)) if !hash.is_empty() => {
                    hash.eq_ignore_ascii_case(&expected.sha256)
                }
                _ => {
                    self.client
                        .matches_package_file(
                            &format!(
                                "projects/{project}/packages/generic/{package}/{version}/{name}"
                            ),
                            (HeaderName::from_static("job-token"), &self.registry_token),
                            expected,
                            &cancellation,
                            deadline,
                        )
                        .await?
                }
            };
            if !matches {
                return Err(IntegrationError::InvalidResponse(
                    "GitLab package file SHA-256 conflict",
                ));
            }
        }
        Ok(present)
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
        let manifest = ReleasePackageManifest::from_request(&request)?;
        let tag = Self::tag(&request)?;
        let encoded_tag = url::form_urlencoded::byte_serialize(tag.as_bytes()).collect::<String>();
        let package = Self::package_name(&request)?;
        if mode == PublishMode::DryRun {
            let body = serde_json::to_vec(&json!({
                "provider": "gitlab",
                "project": self.project,
                "tag": tag,
                "files": manifest.files.values().collect::<Vec<_>>(),
            }))?;
            return Ok(ReleasePublication::DryRun {
                evidence: PublicationEvidence {
                    file_name: "gitlab-release.json".into(),
                    bytes: body,
                },
            });
        }

        let project = self.project_path();
        let tag_collection = format!("projects/{project}/repository/tags");
        let tag_path = format!("{tag_collection}/{encoded_tag}");
        let release_collection = format!("projects/{project}/releases");
        let release_path = format!("{release_collection}/{encoded_tag}");
        let links_path = format!("{release_path}/assets/links");
        let package_prefix = self.client.public_url(&format!(
            "projects/{project}/packages/generic/{package}/{encoded_tag}/"
        ))?;
        let expected_links = manifest
            .files
            .values()
            .map(|file| {
                let url = package_prefix
                    .join(&file.name)
                    .map_err(|_| IntegrationError::OriginDrift)?;
                Ok((file.display_name.as_str(), url.to_string()))
            })
            .collect::<Result<Vec<_>, IntegrationError>>()?;
        let marker_prefix = "<!-- v8-ci release manifest v1:";
        let marker = format!("{marker_prefix} {} -->", manifest.fingerprint()?);
        let description = format!(
            "v8-ci release for {}\n\n{marker}",
            request.context.project.as_str()
        );
        let validate_tag = |value: &serde_json::Value| {
            if value["commit"]["id"]
                .as_str()
                .is_some_and(|id| id.eq_ignore_ascii_case(&request.context.commit_sha))
            {
                Ok(())
            } else {
                Err(IntegrationError::InvalidResponse(
                    "GitLab release tag points to another commit",
                ))
            }
        };
        let validate_release = |value: &serde_json::Value| {
            let existing = value["description"].as_str().unwrap_or_default();
            let markers: Vec<_> = existing
                .lines()
                .filter(|line| line.contains(marker_prefix))
                .collect();
            let legacy_cf = manifest.files.len() == 2
                && manifest.files.keys().any(|name| name.ends_with(".cf"))
                && existing.lines().next()
                    == Some(
                        format!("v8-ci release for {}", request.context.project.as_str()).as_str(),
                    );
            if value["tag_name"].as_str() != Some(tag.as_str())
                || (markers.as_slice() != [marker.as_str()] && !(markers.is_empty() && legacy_cf))
            {
                return Err(IntegrationError::InvalidResponse(
                    "GitLab release artifact set conflict",
                ));
            }
            Ok(())
        };

        let existing_tag = self
            .get_optional(&tag_path, cancellation.clone(), deadline)
            .await?;
        if let Some(existing) = &existing_tag {
            validate_tag(existing)?;
        }
        let existing_release = self
            .get_optional(&release_path, cancellation.clone(), deadline)
            .await?;
        let mut links = Vec::new();
        if let Some(existing) = &existing_release {
            validate_release(existing)?;
            if existing_tag.is_none() {
                return Err(IntegrationError::InvalidResponse(
                    "GitLab release has no matching tag",
                ));
            }
            links = self
                .list_all(&links_path, cancellation.clone(), deadline)
                .await?;
            verify_release_links(&links, &expected_links, package_prefix.as_str())?;
        }

        let mut present = self
            .verify_package_files(&package, &tag, &manifest, cancellation.clone(), deadline)
            .await?;
        let header = HeaderName::from_static("private-token");
        if existing_tag.is_none() {
            let (status, _) = self
                .client
                .request_json_with_header(
                    Method::POST,
                    &tag_collection,
                    serde_json::to_vec(
                        &json!({"tag_name": tag, "ref": request.context.commit_sha}),
                    )?,
                    header.clone(),
                    &self.token,
                    cancellation.clone(),
                    deadline,
                )
                .await?;
            if matches!(status, StatusCode::BAD_REQUEST | StatusCode::CONFLICT) {
                let remote = self
                    .get_optional(&tag_path, cancellation.clone(), deadline)
                    .await?
                    .ok_or(IntegrationError::InvalidResponse(
                        "GitLab release tag disappeared",
                    ))?;
                validate_tag(&remote)?;
            } else if !status.is_success() {
                return Err(IntegrationError::Remote(status));
            }
        }
        let mut uploaded = false;
        for entry in &request.files {
            let name = entry.basename()?;
            if present.contains(name) {
                continue;
            }
            match self
                .put_package(&package, &tag, entry, cancellation.clone(), deadline)
                .await
            {
                Ok(()) => uploaded = true,
                Err(
                    error @ (IntegrationError::Http
                    | IntegrationError::Remote(
                        StatusCode::BAD_REQUEST | StatusCode::CONFLICT,
                    )),
                ) => {
                    present = self
                        .verify_package_files(
                            &package,
                            &tag,
                            &manifest,
                            cancellation.clone(),
                            deadline,
                        )
                        .await?;
                    if !present.contains(name) {
                        return Err(error);
                    }
                }
                Err(error) => return Err(error),
            }
        }
        if uploaded {
            present = self
                .verify_package_files(&package, &tag, &manifest, cancellation.clone(), deadline)
                .await?;
        }
        if present.len() != manifest.files.len() {
            return Err(IntegrationError::InvalidResponse(
                "GitLab release package is incomplete",
            ));
        }

        if existing_release.is_none() {
            let (status, _) = self
                .client
                .request_json_with_header(
                    Method::POST,
                    &release_collection,
                    serde_json::to_vec(&json!({
                        "name": request.title,
                        "tag_name": tag,
                        "ref": request.context.commit_sha,
                        "description": description,
                    }))?,
                    header.clone(),
                    &self.token,
                    cancellation.clone(),
                    deadline,
                )
                .await?;
            if status == StatusCode::CONFLICT {
                let remote = self
                    .get_optional(&release_path, cancellation.clone(), deadline)
                    .await?
                    .ok_or(IntegrationError::InvalidResponse(
                        "GitLab release disappeared",
                    ))?;
                validate_release(&remote)?;
                links = self
                    .list_all(&links_path, cancellation.clone(), deadline)
                    .await?;
                verify_release_links(&links, &expected_links, package_prefix.as_str())?;
            } else if !status.is_success() {
                return Err(IntegrationError::Remote(status));
            }
        }
        for (name, url) in &expected_links {
            if has_release_link(&links, name, url) {
                continue;
            }
            let (status, _) = self
                .client
                .request_json_with_header(
                    Method::POST,
                    &links_path,
                    serde_json::to_vec(&json!({"name": name, "url": url, "link_type": "package"}))?,
                    header.clone(),
                    &self.token,
                    cancellation.clone(),
                    deadline,
                )
                .await?;
            if matches!(status, StatusCode::BAD_REQUEST | StatusCode::CONFLICT) {
                links = self
                    .list_all(&links_path, cancellation.clone(), deadline)
                    .await?;
                verify_release_links(&links, &expected_links, package_prefix.as_str())?;
                if !has_release_link(&links, name, url) {
                    return Err(IntegrationError::InvalidResponse(
                        "GitLab release link conflict",
                    ));
                }
            } else if !status.is_success() {
                return Err(IntegrationError::Remote(status));
            }
        }
        let release_id = tag.clone();
        let retention = if request.context.ref_kind == crate::ci_context::RefKind::Branch {
            self.retain_snapshots(&project, &tag, cancellation, deadline)
                .await?
        } else {
            ReleaseRetention::default()
        };
        Ok(ReleasePublication::Published {
            release_id,
            uploaded,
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
