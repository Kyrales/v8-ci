use super::{
    BoundedHttpClient, IntegrationError, PublicationEvidence, ReleasePublication, ReleasePublisher,
    ReleaseRequest, ReleaseRetention, reject_reparse_chain,
};
use crate::ci_context::RefKind;
use crate::config::PublishMode;
use crate::run_store::ArtifactMetadata;
use async_trait::async_trait;
use reqwest::{Method, StatusCode, multipart};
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
    owner: String,
    project: String,
    token: String,
    snapshot_retention: Option<usize>,
}

impl GitFlicPublisher {
    pub fn new(
        endpoint: Url,
        project: String,
        token: String,
        connect_timeout: Duration,
    ) -> Result<Self, IntegrationError> {
        Self::build(
            BoundedHttpClient::new(endpoint, connect_timeout)?,
            project,
            token,
        )
    }

    #[doc(hidden)]
    pub fn for_local_test(
        endpoint: Url,
        project: String,
        token: String,
        connect_timeout: Duration,
    ) -> Result<Self, IntegrationError> {
        Self::build(
            BoundedHttpClient::for_local_test(endpoint, connect_timeout)?,
            project,
            token,
        )
    }

    fn build(
        client: BoundedHttpClient,
        project: String,
        token: String,
    ) -> Result<Self, IntegrationError> {
        let mut parts = project.split('/');
        let owner = parts.next().unwrap_or_default();
        let project = parts.next().unwrap_or_default();
        if !safe_segment(owner) || !safe_segment(project) || parts.next().is_some() {
            return Err(IntegrationError::InvalidResponse(
                "invalid GitFlic project identity",
            ));
        }
        Ok(Self {
            client,
            owner: owner.to_owned(),
            project: project.to_owned(),
            token,
            snapshot_retention: None,
        })
    }

    pub fn with_snapshot_retention(mut self, retention: usize) -> Self {
        self.snapshot_retention = Some(retention.clamp(1, 100));
        self
    }

    fn project_path(&self) -> String {
        format!("project/{}/{}/", self.owner, self.project)
    }

    async fn get_tag(
        &self,
        tag: &str,
        cancellation: CancellationToken,
        deadline: Instant,
    ) -> Result<Option<RemoteTag>, IntegrationError> {
        let (status, body) = self
            .client
            .request(
                Method::GET,
                &format!("{}tag/{}", self.project_path(), encode(tag)),
                None,
                Some(&self.token),
                cancellation.clone(),
                deadline,
            )
            .await?;
        match status {
            StatusCode::NOT_FOUND => Ok(None),
            StatusCode::BAD_REQUEST => self.find_tag_in_list(tag, cancellation, deadline).await,
            status if status.is_success() => Ok(Some(serde_json::from_slice(&body)?)),
            status => Err(IntegrationError::Remote(status)),
        }
    }

    async fn find_tag_in_list(
        &self,
        tag: &str,
        cancellation: CancellationToken,
        deadline: Instant,
    ) -> Result<Option<RemoteTag>, IntegrationError> {
        const MAX_PAGES: usize = 100;
        let mut page_number = 0;
        loop {
            let (status, body) = self
                .client
                .request(
                    Method::GET,
                    &format!("{}tag?size=100&page={page_number}", self.project_path()),
                    None,
                    Some(&self.token),
                    cancellation.clone(),
                    deadline,
                )
                .await?;
            if !status.is_success() {
                return Err(IntegrationError::Remote(status));
            }
            let page = parse_tag_page(&body)?;
            if page.total_pages > MAX_PAGES {
                return Err(IntegrationError::InvalidResponse(
                    "GitFlic tag pagination exceeds the safety limit",
                ));
            }
            if let Some(found) = page
                .tags
                .into_iter()
                .find(|candidate| candidate.name == tag)
            {
                return Ok(Some(found));
            }
            page_number += 1;
            if page_number >= page.total_pages {
                return Ok(None);
            }
        }
    }

    async fn list_releases(
        &self,
        cancellation: CancellationToken,
        deadline: Instant,
    ) -> Result<Vec<RemoteRelease>, IntegrationError> {
        const MAX_PAGES: usize = 100;
        let mut releases = Vec::new();
        let mut page_number = 0;
        loop {
            let (status, body) = self
                .client
                .request(
                    Method::GET,
                    &format!("{}release?size=100&page={page_number}", self.project_path()),
                    None,
                    Some(&self.token),
                    cancellation.clone(),
                    deadline,
                )
                .await?;
            if !status.is_success() {
                return Err(IntegrationError::Remote(status));
            }
            let page = parse_release_page(&body)?;
            if page.total_pages > MAX_PAGES {
                return Err(IntegrationError::InvalidResponse(
                    "GitFlic release pagination exceeds the safety limit",
                ));
            }
            releases.extend(page.releases);
            page_number += 1;
            if page_number >= page.total_pages {
                return Ok(releases);
            }
        }
    }

    async fn reconcile_release(
        &self,
        identity: &ReleaseIdentity,
        archive: &crate::steps::make_cf::ReleaseArchive,
        cancellation: CancellationToken,
        deadline: Instant,
    ) -> Result<Option<(RemoteRelease, bool)>, IntegrationError> {
        let release = self
            .list_releases(cancellation, deadline)
            .await?
            .into_iter()
            .find(|release| release.tag_name == identity.tag);
        let Some(release) = release else {
            return Ok(None);
        };
        validate_release_identity(&release, identity)?;
        let attached = exact_attachment(&release, archive);
        Ok(Some((release, attached)))
    }

    async fn apply_retention(
        &self,
        current_tag: &str,
        cancellation: CancellationToken,
        deadline: Instant,
    ) -> Result<ReleaseRetention, IntegrationError> {
        let Some(retain) = self.snapshot_retention else {
            return Ok(ReleaseRetention::default());
        };
        let mut snapshots = self
            .list_releases(cancellation.clone(), deadline)
            .await?
            .into_iter()
            .filter(|release| release.tag_name.starts_with("snapshot-"))
            .collect::<Vec<_>>();
        snapshots.sort_by(|left, right| right.created_at.cmp(&left.created_at));
        snapshots.retain(|release| release.tag_name != current_tag);
        let delete_from = retain.saturating_sub(1).min(snapshots.len());
        let mut outcome = ReleaseRetention::default();
        for release in snapshots.into_iter().skip(delete_from).take(100) {
            let uuids = release
                .attachment_files
                .iter()
                .map(|file| {
                    file.uuid.clone().ok_or(IntegrationError::InvalidResponse(
                        "GitFlic attachment UUID is missing",
                    ))
                })
                .collect::<Result<Vec<_>, _>>()?;
            if !uuids.is_empty() {
                let (status, _) = self
                    .client
                    .request_json_authenticated(
                        Method::DELETE,
                        &format!(
                            "{}release/{}/file",
                            self.project_path(),
                            encode(&release.id)
                        ),
                        serde_json::to_vec(&uuids)?,
                        &self.token,
                        cancellation.clone(),
                        deadline,
                    )
                    .await?;
                if !status.is_success() {
                    return Err(IntegrationError::Remote(status));
                }
                outcome.deleted_attachments += uuids.len();
            }
            let (status, _) = self
                .client
                .request(
                    Method::DELETE,
                    &format!("{}release/{}", self.project_path(), encode(&release.id)),
                    None,
                    Some(&self.token),
                    cancellation.clone(),
                    deadline,
                )
                .await?;
            if !status.is_success() {
                return Err(IntegrationError::Remote(status));
            }
            outcome.deleted_release_objects += 1;
            outcome.retained_git_tags.push(release.tag_name);
        }
        Ok(outcome)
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
        validate_release_bytes(&request)?;
        let identity = ReleaseIdentity::from_request(&request)?;
        match mode {
            PublishMode::Disabled => return Ok(ReleasePublication::Disabled),
            PublishMode::DryRun => {
                let bytes = serde_json::to_vec_pretty(&DryRunEvidence {
                    action: "gitflic-release",
                    project: format!("{}/{}", self.owner, self.project),
                    tag: &identity.tag,
                    commit_id: &identity.commit,
                    pre_release: identity.pre_release,
                    artifact: &request.archive.display_name,
                    sha256: &request.archive.metadata.sha256,
                })?;
                return Ok(ReleasePublication::DryRun {
                    evidence: PublicationEvidence {
                        file_name: "gitflic-dry-run.json".to_owned(),
                        bytes,
                    },
                });
            }
            PublishMode::Live => {}
        }

        match self
            .get_tag(&identity.tag, cancellation.clone(), deadline)
            .await?
        {
            Some(tag) => validate_tag_identity(&tag, &identity)?,
            None => {
                let body = serde_json::to_vec(&CreateTag {
                    tag_name: &identity.tag,
                    commit_id: &identity.commit,
                    message: &request.title,
                })?;
                let create = self
                    .client
                    .request_json_authenticated(
                        Method::POST,
                        &format!("{}tag/create", self.project_path()),
                        body,
                        &self.token,
                        cancellation.clone(),
                        deadline,
                    )
                    .await;
                match create {
                    Ok((status, body)) if status.is_success() => {
                        validate_tag_identity(&serde_json::from_slice(&body)?, &identity)?
                    }
                    Ok((StatusCode::CONFLICT, _)) | Err(IntegrationError::Http) => {
                        let tag = self
                            .get_tag(&identity.tag, cancellation.clone(), deadline)
                            .await?
                            .ok_or(IntegrationError::InvalidResponse(
                                "GitFlic tag was not reconciled",
                            ))?;
                        validate_tag_identity(&tag, &identity)?;
                    }
                    Err(IntegrationError::Deadline) => {
                        let tag = self
                            .get_tag(
                                &identity.tag,
                                cancellation.clone(),
                                Instant::now() + Duration::from_secs(2),
                            )
                            .await?
                            .ok_or(IntegrationError::InvalidResponse(
                                "GitFlic tag was not reconciled",
                            ))?;
                        validate_tag_identity(&tag, &identity)?;
                        return Ok(ReleasePublication::Ambiguous {
                            operation: "create-tag".into(),
                        });
                    }
                    Ok((status, _)) => return Err(IntegrationError::Remote(status)),
                    Err(error) => return Err(error),
                }
            }
        }

        let release = match self
            .reconcile_release(&identity, &request.archive, cancellation.clone(), deadline)
            .await?
        {
            Some((release, true)) => {
                let retention = self
                    .apply_retention(&identity.tag, cancellation.clone(), deadline)
                    .await?;
                return Ok(ReleasePublication::Published {
                    release_id: release.id,
                    uploaded: false,
                    retention,
                });
            }
            Some((release, false)) => release,
            None => {
                let body = serde_json::to_vec(&CreateRelease {
                    title: &request.title,
                    description: &request.title,
                    tag_name: &identity.tag,
                    pre_release: identity.pre_release,
                    attach_project_archive: false,
                    project_archive_format: "zip",
                })?;
                let create = self
                    .client
                    .request_json_authenticated(
                        Method::POST,
                        &format!("{}release", self.project_path()),
                        body,
                        &self.token,
                        cancellation.clone(),
                        deadline,
                    )
                    .await;
                match create {
                    Ok((status, body)) if status.is_success() => {
                        let release: RemoteRelease = serde_json::from_slice(&body)?;
                        validate_release_identity(&release, &identity)?;
                        release
                    }
                    Ok((StatusCode::CONFLICT, _)) | Err(IntegrationError::Http) => self
                        .reconcile_release(
                            &identity,
                            &request.archive,
                            cancellation.clone(),
                            deadline,
                        )
                        .await?
                        .map(|(release, _)| release)
                        .ok_or(IntegrationError::InvalidResponse(
                            "GitFlic release was not reconciled",
                        ))?,
                    Err(IntegrationError::Deadline) => {
                        let release = self
                            .reconcile_release(
                                &identity,
                                &request.archive,
                                cancellation.clone(),
                                Instant::now() + Duration::from_secs(2),
                            )
                            .await?
                            .map(|(release, _)| release)
                            .ok_or(IntegrationError::InvalidResponse(
                                "GitFlic release was not reconciled",
                            ))?;
                        validate_release_identity(&release, &identity)?;
                        return Ok(ReleasePublication::Ambiguous {
                            operation: "create-release".into(),
                        });
                    }
                    Ok((status, _)) => return Err(IntegrationError::Remote(status)),
                    Err(error) => return Err(error),
                }
            }
        };

        let form = multipart::Form::new().part(
            "files",
            multipart::Part::bytes(request.bytes.clone())
                .file_name(request.archive.display_name.clone()),
        );
        let upload = self
            .client
            .request_multipart_authenticated(
                Method::POST,
                &format!(
                    "{}release/{}/file",
                    self.project_path(),
                    encode(&release.id)
                ),
                form,
                &self.token,
                cancellation.clone(),
                deadline,
            )
            .await;
        match upload {
            Ok((status, body)) if status.is_success() => {
                let release: RemoteRelease = serde_json::from_slice(&body)?;
                validate_release_identity(&release, &identity)?;
                if !exact_attachment(&release, &request.archive) {
                    return Err(IntegrationError::InvalidResponse(
                        "GitFlic attachment identity mismatch",
                    ));
                }
                let retention = self
                    .apply_retention(&identity.tag, cancellation, deadline)
                    .await?;
                Ok(ReleasePublication::Published {
                    release_id: release.id,
                    uploaded: true,
                    retention,
                })
            }
            Ok((StatusCode::CONFLICT, _)) | Err(IntegrationError::Http) => match self
                .reconcile_release(&identity, &request.archive, cancellation.clone(), deadline)
                .await?
            {
                Some((release, true)) => {
                    let retention = self
                        .apply_retention(&identity.tag, cancellation, deadline)
                        .await?;
                    Ok(ReleasePublication::Published {
                        release_id: release.id,
                        uploaded: false,
                        retention,
                    })
                }
                _ => Ok(ReleasePublication::Ambiguous {
                    operation: "upload-artifact".into(),
                }),
            },
            Err(IntegrationError::Deadline) => match self
                .reconcile_release(
                    &identity,
                    &request.archive,
                    cancellation.clone(),
                    Instant::now() + Duration::from_secs(2),
                )
                .await?
            {
                Some((release, true)) => {
                    let retention = self
                        .apply_retention(
                            &identity.tag,
                            cancellation,
                            Instant::now() + Duration::from_secs(2),
                        )
                        .await?;
                    Ok(ReleasePublication::Published {
                        release_id: release.id,
                        uploaded: false,
                        retention,
                    })
                }
                _ => Ok(ReleasePublication::Ambiguous {
                    operation: "upload-artifact".into(),
                }),
            },
            Ok((status, _)) => Err(IntegrationError::Remote(status)),
            Err(error) => Err(error),
        }
    }
}

struct ReleaseIdentity {
    tag: String,
    commit: String,
    pre_release: bool,
}

impl ReleaseIdentity {
    fn from_request(request: &ReleaseRequest) -> Result<Self, IntegrationError> {
        let commit = &request.context.commit_sha;
        if commit.len() < 12 || !commit.bytes().all(|byte| byte.is_ascii_hexdigit()) {
            return Err(IntegrationError::InvalidResponse("invalid commit identity"));
        }
        let (tag, pre_release) = match request.context.ref_kind {
            RefKind::Branch => (format!("snapshot-{}", &commit[..12]), true),
            RefKind::Tag if safe_tag(&request.context.ref_name) => {
                (request.context.ref_name.clone(), false)
            }
            RefKind::Tag => return Err(IntegrationError::InvalidResponse("invalid tag identity")),
        };
        Ok(Self {
            tag,
            commit: commit.clone(),
            pre_release,
        })
    }
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct CreateTag<'a> {
    tag_name: &'a str,
    commit_id: &'a str,
    message: &'a str,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct CreateRelease<'a> {
    title: &'a str,
    description: &'a str,
    tag_name: &'a str,
    pre_release: bool,
    attach_project_archive: bool,
    project_archive_format: &'static str,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct RemoteTag {
    name: String,
    commit_id: String,
}

struct RemoteTagPage {
    tags: Vec<RemoteTag>,
    total_pages: usize,
}

fn parse_tag_page(body: &[u8]) -> Result<RemoteTagPage, IntegrationError> {
    let value: serde_json::Value = serde_json::from_slice(body)?;
    let total_pages = value
        .get("page")
        .and_then(|page| page.get("totalPages"))
        .and_then(serde_json::Value::as_u64)
        .map(|pages| pages as usize)
        .unwrap_or(1)
        .max(1);
    let tags = value
        .get("_embedded")
        .and_then(|embedded| embedded.get("tagList"))
        .and_then(serde_json::Value::as_array)
        .ok_or(IntegrationError::InvalidResponse(
            "invalid GitFlic tag list",
        ))?
        .iter()
        .cloned()
        .map(|value| serde_json::from_value(value).map_err(IntegrationError::from))
        .collect::<Result<Vec<_>, _>>()?;
    Ok(RemoteTagPage { tags, total_pages })
}

#[derive(Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
struct RemoteRelease {
    id: String,
    tag_name: String,
    commit_id: String,
    pre_release: bool,
    #[serde(default, deserialize_with = "null_to_default")]
    attachment_files: Vec<RemoteAttachment>,
    #[serde(default)]
    created_at: Option<String>,
}

#[derive(Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
struct RemoteAttachment {
    name: String,
    size: u64,
    hash_sha256: String,
    #[serde(default)]
    uuid: Option<String>,
}

fn validate_tag_identity(
    tag: &RemoteTag,
    identity: &ReleaseIdentity,
) -> Result<(), IntegrationError> {
    if tag.name == identity.tag && tag.commit_id == identity.commit {
        Ok(())
    } else {
        Err(IntegrationError::InvalidResponse(
            "GitFlic tag identity mismatch",
        ))
    }
}

fn validate_release_identity(
    release: &RemoteRelease,
    identity: &ReleaseIdentity,
) -> Result<(), IntegrationError> {
    if release.tag_name == identity.tag
        && release.commit_id == identity.commit
        && release.pre_release == identity.pre_release
    {
        Ok(())
    } else {
        Err(IntegrationError::InvalidResponse(
            "GitFlic release identity mismatch",
        ))
    }
}

fn exact_attachment(
    release: &RemoteRelease,
    archive: &crate::steps::make_cf::ReleaseArchive,
) -> bool {
    release.attachment_files.iter().any(|file| {
        file.name == archive.display_name
            && file.size == archive.metadata.size
            && file
                .hash_sha256
                .eq_ignore_ascii_case(&archive.metadata.sha256)
    })
}

struct RemoteReleasePage {
    releases: Vec<RemoteRelease>,
    total_pages: usize,
}

fn parse_release_page(body: &[u8]) -> Result<RemoteReleasePage, IntegrationError> {
    let value: serde_json::Value = serde_json::from_slice(body)?;
    let total_elements = value
        .get("page")
        .and_then(|page| page.get("totalElements"))
        .and_then(serde_json::Value::as_u64);
    let total_pages = value
        .get("page")
        .and_then(|page| page.get("totalPages"))
        .and_then(serde_json::Value::as_u64)
        .map(|pages| pages as usize)
        .unwrap_or(1)
        .max(1);
    let array = if let Some(array) = value.as_array() {
        array.clone()
    } else {
        ["content", "data", "releases"]
            .into_iter()
            .find_map(|key| {
                value
                    .get(key)
                    .and_then(serde_json::Value::as_array)
                    .cloned()
            })
            .or_else(|| {
                value
                    .get("_embedded")
                    .and_then(|embedded| embedded.get("releaseTagModelList"))
                    .and_then(serde_json::Value::as_array)
                    .cloned()
            })
            .or_else(|| (total_elements == Some(0)).then(Vec::new))
            .ok_or(IntegrationError::InvalidResponse(
                "invalid GitFlic release list",
            ))?
    };
    let releases = array
        .into_iter()
        .map(|value| serde_json::from_value(value).map_err(IntegrationError::from))
        .collect::<Result<Vec<_>, _>>()?;
    Ok(RemoteReleasePage {
        releases,
        total_pages,
    })
}

fn null_to_default<'de, D, T>(deserializer: D) -> Result<T, D::Error>
where
    D: serde::Deserializer<'de>,
    T: Deserialize<'de> + Default,
{
    Option::<T>::deserialize(deserializer).map(Option::unwrap_or_default)
}

fn validate_release_bytes(request: &ReleaseRequest) -> Result<(), IntegrationError> {
    let relative = Path::new(&request.archive.metadata.relative_path);
    if relative.file_name().and_then(|value| value.to_str()) != Some(&request.archive.display_name)
        || !request.archive.display_name.ends_with(".cf.zip")
        || request.bytes.len() as u64 != request.archive.metadata.size
        || format!("{:x}", Sha256::digest(&request.bytes))
            != request.archive.metadata.sha256.to_ascii_lowercase()
    {
        return Err(IntegrationError::InvalidArtifact(relative.to_path_buf()));
    }
    Ok(())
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
        || !(path.extension().and_then(|value| value.to_str()) == Some("cf")
            || path
                .file_name()
                .and_then(|value| value.to_str())
                .is_some_and(|name| name.ends_with(".cf.zip")))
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

fn safe_segment(value: &str) -> bool {
    !value.is_empty()
        && value.len() <= 255
        && value
            .bytes()
            .all(|byte| byte.is_ascii_alphanumeric() || matches!(byte, b'.' | b'_' | b'-'))
}
fn safe_tag(value: &str) -> bool {
    safe_segment(value)
}
fn encode(value: &str) -> String {
    url::form_urlencoded::byte_serialize(value.as_bytes()).collect()
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct DryRunEvidence<'a> {
    action: &'static str,
    project: String,
    tag: &'a str,
    commit_id: &'a str,
    pre_release: bool,
    artifact: &'a str,
    sha256: &'a str,
}
