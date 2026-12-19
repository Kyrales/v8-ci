use super::{
    BoundedHttpClient, IntegrationError, PublicationEvidence, ReleasePublication, ReleasePublisher,
    ReleaseRequest, ReleaseRetention, reject_reparse_chain,
};
use crate::ci_context::RefKind;
use crate::config::{PublishMode, RedactionSet, SecretString};
use crate::process::{
    ProcessLogContext, ProcessPort, ProcessRequest, ProcessSensitivity, ProcessStatus,
    SystemProcessPort, resolve_executable,
};
use crate::run_store::ArtifactMetadata;
use async_trait::async_trait;
use reqwest::{Method, StatusCode};
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use std::collections::{BTreeMap, BTreeSet};
use std::ffi::OsString;
use std::fs;
use std::path::{Path, PathBuf};
use std::sync::Arc;
use std::time::Duration;
use tokio::time::Instant;
use tokio_util::sync::CancellationToken;
use url::Url;
use uuid::Uuid;

pub struct GitFlicPublisher {
    client: BoundedHttpClient,
    registry_client: BoundedHttpClient,
    registry_public_origin: Url,
    owner: String,
    project: String,
    token: String,
    registry_token: String,
    snapshot_retention: Option<usize>,
    process: Arc<dyn ProcessPort>,
    allow_file_transport: bool,
    log: Option<ProcessLogContext>,
}

impl GitFlicPublisher {
    pub fn new(
        endpoint: Url,
        project: String,
        token: String,
        connect_timeout: Duration,
    ) -> Result<Self, IntegrationError> {
        let registry = registry_origin(&endpoint)?;
        Self::build(
            BoundedHttpClient::new(endpoint, connect_timeout)?,
            BoundedHttpClient::new(registry.clone(), connect_timeout)?,
            registry,
            project,
            token.clone(),
            token,
            false,
        )
    }

    #[doc(hidden)]
    pub fn for_local_test(
        endpoint: Url,
        project: String,
        token: String,
        connect_timeout: Duration,
    ) -> Result<Self, IntegrationError> {
        let registry = registry_origin(&endpoint)?;
        Self::build(
            BoundedHttpClient::for_local_test(endpoint, connect_timeout)?,
            BoundedHttpClient::for_local_test(registry, connect_timeout)?,
            Url::parse("https://registry.gitflic.test/")
                .map_err(|_| IntegrationError::UntrustedOrigin)?,
            project,
            token.clone(),
            token,
            true,
        )
    }

    fn build(
        client: BoundedHttpClient,
        registry_client: BoundedHttpClient,
        registry_public_origin: Url,
        project: String,
        token: String,
        registry_token: String,
        allow_file_transport: bool,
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
            registry_client,
            registry_public_origin,
            owner: owner.to_owned(),
            project: project.to_owned(),
            token,
            registry_token,
            snapshot_retention: None,
            process: Arc::new(SystemProcessPort::new()),
            allow_file_transport,
            log: None,
        })
    }

    pub fn with_snapshot_retention(mut self, retention: usize) -> Self {
        self.snapshot_retention = Some(retention.clamp(1, 100));
        self
    }

    pub fn with_registry_token(mut self, token: String) -> Self {
        self.registry_token = token;
        self
    }

    pub fn with_log(mut self, log: ProcessLogContext) -> Self {
        self.log = Some(log);
        self
    }

    #[doc(hidden)]
    pub fn with_process_for_test(mut self, process: Arc<dyn ProcessPort>) -> Self {
        self.process = process;
        self
    }

    fn project_path(&self) -> String {
        format!("project/{}/{}/", self.owner, self.project)
    }

    fn package_path(&self, version: &str, file_name: &str) -> String {
        format!(
            "project/{}/{}/package/-/generic/{}/{}/{}",
            self.owner,
            self.project,
            self.project,
            encode(version),
            encode(file_name)
        )
    }

    fn release_description(
        &self,
        request: &ReleaseRequest,
        identity: &ReleaseIdentity,
        manifest: &super::ReleasePackageManifest,
    ) -> Result<String, IntegrationError> {
        let version = identity.package_version()?;
        let mut links = Vec::with_capacity(request.files.len());
        for (name, file) in &manifest.files {
            let url = self
                .registry_public_origin
                .join(&self.package_path(&version, name))
                .map_err(|_| IntegrationError::OriginDrift)?;
            links.push(format!("- [{}]({url})", file.display_name));
        }
        if manifest.files.keys().any(|name| name.ends_with(".cfe")) {
            return Ok(format!(
                "{}\n\n{MANAGED_ARTIFACTS_START} {} -->\n{}\n{MANAGED_ARTIFACTS_END}",
                request.title,
                manifest.fingerprint()?,
                links.join("\n"),
            ));
        }
        Ok(format!(
            "{}\n\nCF artifacts:\n{}",
            request.title,
            links.join("\n")
        ))
    }

    async fn verify_package_files(
        &self,
        version: &str,
        manifest: &super::ReleasePackageManifest,
        cancellation: CancellationToken,
        deadline: Instant,
    ) -> Result<BTreeSet<String>, IntegrationError> {
        let Some((_, files)) = self
            .read_package_version(version, cancellation.clone(), deadline)
            .await?
        else {
            return Ok(BTreeSet::new());
        };
        let mut names = BTreeSet::new();
        let mut present = BTreeSet::new();
        for file in files {
            let name = file["name"]
                .as_str()
                .ok_or(IntegrationError::InvalidResponse(
                    "invalid GitFlic package file name",
                ))?;
            let expected = manifest
                .files
                .get(name)
                .ok_or(IntegrationError::InvalidResponse(
                    "GitFlic package contains unexpected files",
                ))?;
            if !names.insert(name.to_owned()) {
                return Err(IntegrationError::InvalidResponse(
                    "duplicate GitFlic package file",
                ));
            }
            let auth = format!("token {}", self.registry_token);
            if self
                .registry_client
                .matches_package_file(
                    &self.package_path(version, name),
                    (reqwest::header::AUTHORIZATION, &auth),
                    expected,
                    &cancellation,
                    deadline,
                )
                .await?
            {
                present.insert(name.to_owned());
            }
        }
        Ok(present)
    }

    async fn reconcile_package_files(
        &self,
        request: &ReleaseRequest,
        version: &str,
        manifest: &super::ReleasePackageManifest,
        mut present: BTreeSet<String>,
        cancellation: CancellationToken,
        deadline: Instant,
    ) -> Result<bool, IntegrationError> {
        let mut uploaded = false;
        let mut recheck = false;
        let (checksums, artifacts): (Vec<_>, Vec<_>) = request
            .files
            .iter()
            .partition(|file| file.metadata.relative_path.ends_with(".sha256"));
        for file in artifacts.into_iter().chain(checksums) {
            let name = file.basename()?;
            if present.contains(name) {
                continue;
            }
            let upload = self
                .registry_client
                .request_raw_authenticated(
                    Method::PUT,
                    &self.package_path(version, name),
                    file.bytes.clone(),
                    &self.registry_token,
                    cancellation.clone(),
                    deadline,
                )
                .await;
            match upload {
                Ok((status, _)) if status.is_success() => uploaded = true,
                Ok((StatusCode::CONFLICT, _)) | Err(IntegrationError::Http) => {
                    present = self
                        .verify_package_files(version, manifest, cancellation.clone(), deadline)
                        .await?;
                    if !present.contains(name) {
                        if matches!(upload, Ok((StatusCode::CONFLICT, _))) {
                            recheck = true;
                            uploaded |= self
                                .replace_conflicting_file(
                                    version,
                                    name,
                                    file.bytes.clone(),
                                    &manifest.files[name],
                                    cancellation.clone(),
                                    deadline,
                                )
                                .await?;
                        } else {
                            return Err(IntegrationError::GitFlicPackageFileMismatch(
                                name.to_owned(),
                            ));
                        }
                    }
                }
                Ok((status, _)) => return Err(IntegrationError::Remote(status)),
                Err(error) => return Err(error),
            }
        }
        if uploaded || recheck {
            present = self
                .verify_package_files(version, manifest, cancellation, deadline)
                .await?;
        }
        if let Some(name) = manifest.files.keys().find(|name| !present.contains(*name)) {
            return Err(IntegrationError::GitFlicPackageFileMismatch(name.clone()));
        }
        Ok(uploaded)
    }

    async fn replace_conflicting_file(
        &self,
        version: &str,
        name: &str,
        bytes: Vec<u8>,
        expected: &super::PackageFile,
        cancellation: CancellationToken,
        deadline: Instant,
    ) -> Result<bool, IntegrationError> {
        let (path, files) = self
            .read_package_version(version, cancellation.clone(), deadline)
            .await?
            .ok_or_else(|| IntegrationError::GitFlicPackageFileMismatch(name.to_owned()))?;
        if let Some(file) = files
            .iter()
            .find(|file| file["name"].as_str() == Some(name))
        {
            let id = file["id"]
                .as_str()
                .filter(|id| Uuid::parse_str(id).is_ok())
                .ok_or(IntegrationError::InvalidResponse(
                    "invalid GitFlic package file ID",
                ))?;
            let auth = format!("token {}", self.registry_token);
            if self
                .registry_client
                .matches_package_file(
                    &self.package_path(version, name),
                    (reqwest::header::AUTHORIZATION, &auth),
                    expected,
                    &cancellation,
                    deadline,
                )
                .await?
            {
                return Ok(false);
            }
            let (status, _) = self
                .client
                .request(
                    Method::POST,
                    &format!("{path}/{}/delete", encode(id)),
                    None,
                    Some(&self.token),
                    cancellation.clone(),
                    deadline,
                )
                .await?;
            if !status.is_success() && status != StatusCode::NOT_FOUND {
                return Err(IntegrationError::Remote(status));
            }
        }
        let upload = self
            .registry_client
            .request_raw_authenticated(
                Method::PUT,
                &self.package_path(version, name),
                bytes,
                &self.registry_token,
                cancellation,
                deadline,
            )
            .await;
        match upload {
            Ok((status, _)) if status.is_success() => Ok(true),
            Ok((StatusCode::CONFLICT, _)) | Err(IntegrationError::Http) => Ok(false),
            Ok((status, _)) => Err(IntegrationError::Remote(status)),
            Err(error) => Err(error),
        }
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
        description: &str,
        cancellation: CancellationToken,
        deadline: Instant,
    ) -> Result<Option<RemoteRelease>, IntegrationError> {
        let release = self.find_release(identity, cancellation, deadline).await?;
        if let Some(release) = &release {
            validate_release_manifest(release, description)?;
        }
        Ok(release)
    }

    async fn find_release(
        &self,
        identity: &ReleaseIdentity,
        cancellation: CancellationToken,
        deadline: Instant,
    ) -> Result<Option<RemoteRelease>, IntegrationError> {
        let release = self
            .list_releases(cancellation, deadline)
            .await?
            .into_iter()
            .find(|release| release.tag_name == identity.tag);
        let Some(release) = release else {
            return Ok(None);
        };
        validate_release_identity(&release, identity)?;
        Ok(Some(release))
    }

    async fn refresh_release_manifest(
        &self,
        release: RemoteRelease,
        identity: &ReleaseIdentity,
        description: &str,
        cancellation: CancellationToken,
        deadline: Instant,
    ) -> Result<RemoteRelease, IntegrationError> {
        let title = release
            .title
            .as_deref()
            .ok_or_else(release_manifest_conflict)?;
        let body = serde_json::to_vec(&serde_json::json!({
            "title": title,
            "description": description,
            "tagName": identity.tag,
            "preRelease": identity.pre_release,
        }))?;
        let (status, body) = self
            .client
            .request_json_authenticated(
                Method::PUT,
                &format!("{}release/{}", self.project_path(), encode(&release.id)),
                body,
                &self.token,
                cancellation,
                deadline,
            )
            .await?;
        if !status.is_success() {
            return Err(IntegrationError::Remote(status));
        }
        let updated: RemoteRelease = serde_json::from_slice(&body)?;
        if updated.id != release.id {
            return Err(release_manifest_conflict());
        }
        validate_release_identity(&updated, identity)?;
        validate_release_manifest(&updated, description)?;
        Ok(updated)
    }

    async fn list_tags(
        &self,
        cancellation: CancellationToken,
        deadline: Instant,
    ) -> Result<Vec<RemoteTag>, IntegrationError> {
        const MAX_PAGES: usize = 100;
        let mut tags = Vec::new();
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
            tags.extend(page.tags);
            page_number += 1;
            if page_number >= page.total_pages {
                return Ok(tags);
            }
        }
    }

    async fn git_credentials(
        &self,
        cancellation: CancellationToken,
        deadline: Instant,
    ) -> Result<GitCredentials, IntegrationError> {
        let (status, body) = self
            .client
            .request(
                Method::GET,
                "user/me",
                None,
                Some(&self.token),
                cancellation.clone(),
                deadline,
            )
            .await?;
        if !status.is_success() {
            return Err(IntegrationError::Remote(status));
        }
        let user: CurrentUser = serde_json::from_slice(&body)?;
        if !safe_segment(&user.username) {
            return Err(IntegrationError::InvalidResponse(
                "invalid GitFlic user identity",
            ));
        }
        let project_path = self.project_path();
        let (status, body) = self
            .client
            .request(
                Method::GET,
                project_path.trim_end_matches('/'),
                None,
                Some(&self.token),
                cancellation,
                deadline,
            )
            .await?;
        if !status.is_success() {
            return Err(IntegrationError::Remote(status));
        }
        let project: RemoteProject = serde_json::from_slice(&body)?;
        let transport = validate_git_transport(
            &project.http_transport_url,
            &self.owner,
            &self.project,
            self.allow_file_transport,
        )?;
        Ok(GitCredentials {
            username: user.username,
            token: self.token.clone(),
            transport,
        })
    }

    fn snapshot_package_candidate(
        &self,
        release: &RemoteRelease,
    ) -> Result<Option<SnapshotPackageCandidate>, IntegrationError> {
        let invalid =
            || IntegrationError::InvalidResponse("invalid GitFlic snapshot package contract");
        let description = release.description.as_deref().unwrap_or_default();
        let managed = managed_artifact_section(description)?;
        let legacy = description
            .split_once("\n\nCF artifacts:\n")
            .map(|(_, links)| links);
        if managed.is_none() && legacy.is_none() {
            return if description.contains("CF artifacts:") {
                Err(invalid())
            } else {
                Ok(None)
            };
        }
        if !automatic_snapshot_tag(&release.tag_name)
            || release.commit_id.len() < 12
            || !release.commit_id.bytes().all(|b| b.is_ascii_hexdigit())
            || release.tag_name
                != format!("snapshot-{}", release.commit_id[..12].to_ascii_lowercase())
        {
            return Err(invalid());
        }
        let identity = ReleaseIdentity {
            tag: release.tag_name.clone(),
            commit: release.commit_id.to_ascii_lowercase(),
            pre_release: true,
        };
        let version = identity.package_version()?;
        if let Some((_, links)) = managed {
            let prefix = self
                .registry_public_origin
                .join(&self.package_path(&version, ""))
                .map_err(|_| IntegrationError::OriginDrift)?;
            let mut files = BTreeSet::new();
            let mut last = "";
            for line in links.lines() {
                let (label, url) = line
                    .strip_prefix("- [")
                    .and_then(|line| line.split_once("]("))
                    .and_then(|(label, url)| url.strip_suffix(')').map(|url| (label, url)))
                    .ok_or_else(invalid)?;
                let name = url.strip_prefix(prefix.as_str()).ok_or_else(invalid)?;
                if label.is_empty()
                    || !safe_segment(name)
                    || name <= last
                    || !(name.ends_with(".cfe")
                        || name.ends_with(".cfe.sha256")
                        || name.ends_with("_snap.cf")
                        || name.ends_with("_snap.cf.sha256"))
                {
                    return Err(invalid());
                }
                last = name;
                files.insert(name.to_owned());
            }
            if !files.iter().any(|name| name.ends_with(".cfe"))
                || files
                    .iter()
                    .filter(|name| name.ends_with("_snap.cf"))
                    .count()
                    > 1
                || files.iter().any(|name| match name.strip_suffix(".sha256") {
                    Some(binary) => !files.contains(binary),
                    None => !files.contains(&format!("{name}.sha256")),
                })
            {
                return Err(invalid());
            }
            return Ok(Some(SnapshotPackageCandidate { version, files }));
        }
        let links = legacy.ok_or_else(invalid)?;
        let cf_name = links
            .strip_prefix("- [")
            .and_then(|line| line.split_once("]("))
            .map(|(name, _)| name)
            .ok_or_else(invalid)?;
        if !safe_segment(cf_name) || !cf_name.ends_with("_snap.cf") {
            return Err(invalid());
        }
        let expected = [cf_name.to_owned(), format!("{cf_name}.sha256")]
            .into_iter()
            .map(|name| {
                let url = self
                    .registry_public_origin
                    .join(&self.package_path(&version, &name))
                    .map_err(|_| IntegrationError::OriginDrift)?;
                Ok(format!("- [{name}]({url})"))
            })
            .collect::<Result<Vec<_>, IntegrationError>>()?
            .join("\n");
        if links != expected {
            return Err(invalid());
        }
        Ok(Some(SnapshotPackageCandidate {
            version,
            files: BTreeSet::from([cf_name.to_owned(), format!("{cf_name}.sha256")]),
        }))
    }

    fn references_snapshot_package(
        &self,
        release: &RemoteRelease,
        candidate: &SnapshotPackageCandidate,
    ) -> Result<bool, IntegrationError> {
        let prefix = self
            .registry_public_origin
            .join(&self.package_path(&candidate.version, ""))
            .map_err(|_| IntegrationError::OriginDrift)?;
        let description = release.description.as_deref().unwrap_or_default();
        for address in description
            .split(|c: char| c.is_whitespace() || matches!(c, '(' | ')' | '<' | '>' | '"' | '\''))
        {
            let Ok(url) = self.registry_public_origin.join(address) else {
                continue;
            };
            // URL path escaping must not bypass protection of a retained release.
            let encoded = format!("path={}", url.path().replace('+', "%2B"));
            let decoded = url::form_urlencoded::parse(encoded.as_bytes())
                .next()
                .map(|(_, path)| path.into_owned())
                .unwrap_or_default();
            if url.origin() == prefix.origin() && decoded.starts_with(prefix.path()) {
                return Ok(true);
            }
        }
        Ok(false)
    }

    async fn read_package_version(
        &self,
        version: &str,
        cancellation: CancellationToken,
        deadline: Instant,
    ) -> Result<Option<(String, Vec<serde_json::Value>)>, IntegrationError> {
        let invalid = || IntegrationError::InvalidResponse("invalid GitFlic package metadata");
        let base = format!("registry/project/{}/{}/package", self.owner, self.project);
        let mut selected = None;
        let mut page = 0;
        loop {
            let (status, body) = self
                .client
                .request(
                    Method::GET,
                    &format!("{base}?size=100&page={page}"),
                    None,
                    Some(&self.token),
                    cancellation.clone(),
                    deadline,
                )
                .await?;
            if !status.is_success() {
                return Err(IntegrationError::Remote(status));
            }
            let value: serde_json::Value = serde_json::from_slice(&body)?;
            let pages = value
                .pointer("/page/totalPages")
                .and_then(serde_json::Value::as_u64)
                .ok_or_else(invalid)?;
            if pages > 100
                || page >= 100
                || value
                    .pointer("/page/number")
                    .and_then(serde_json::Value::as_u64)
                    != Some(page)
            {
                return Err(invalid());
            }
            let packages = match value.pointer("/_embedded/simplePackageInfoModelList") {
                Some(serde_json::Value::Array(packages)) => packages.as_slice(),
                None if value
                    .pointer("/page/totalElements")
                    .and_then(serde_json::Value::as_u64)
                    == Some(0) =>
                {
                    &[]
                }
                _ => return Err(invalid()),
            };
            for package in packages {
                if package["name"].as_str() == Some(self.project.as_str())
                    && package["type"].as_str() == Some("generic")
                {
                    if selected.is_some() {
                        return Err(invalid());
                    }
                    let id = package["id"]
                        .as_str()
                        .filter(|id| safe_segment(id))
                        .ok_or_else(invalid)?;
                    selected = Some(id.to_owned());
                }
            }
            page += 1;
            if page >= pages {
                break;
            }
        }
        let Some(id) = selected else {
            return Ok(None);
        };
        let path = format!("{base}/{}/{}", encode(&id), encode(version));
        let (status, body) = self
            .client
            .request(
                Method::GET,
                &path,
                None,
                Some(&self.token),
                cancellation.clone(),
                deadline,
            )
            .await?;
        if status == StatusCode::NOT_FOUND {
            return Ok(None);
        }
        if !status.is_success() {
            return Err(IntegrationError::Remote(status));
        }
        let value: serde_json::Value = serde_json::from_slice(&body)?;
        if value["version"].as_str() != Some(version) {
            return Err(invalid());
        }
        let files = value["packageFiles"]
            .as_array()
            .ok_or_else(invalid)?
            .clone();
        Ok(Some((path, files)))
    }

    async fn delete_snapshot_package_version(
        &self,
        candidate: &SnapshotPackageCandidate,
        cancellation: CancellationToken,
        deadline: Instant,
    ) -> Result<bool, IntegrationError> {
        let Some((path, files)) = self
            .read_package_version(&candidate.version, cancellation.clone(), deadline)
            .await?
        else {
            return Ok(false);
        };
        let invalid =
            || IntegrationError::InvalidResponse("invalid GitFlic snapshot package metadata");
        let names = files
            .iter()
            .map(|file| file["name"].as_str().map(str::to_owned).ok_or_else(invalid))
            .collect::<Result<BTreeSet<_>, _>>()?;
        if files.len() != names.len() || names != candidate.files {
            return Err(invalid());
        }
        let (status, _) = self
            .client
            .request(
                Method::POST,
                &format!("{path}/delete"),
                None,
                Some(&self.token),
                cancellation.clone(),
                deadline,
            )
            .await?;
        if !status.is_success() && status != StatusCode::NOT_FOUND {
            return Err(IntegrationError::Remote(status));
        }
        let deleted = status.is_success();
        let (status, _) = self
            .client
            .request(
                Method::GET,
                &path,
                None,
                Some(&self.token),
                cancellation,
                deadline,
            )
            .await?;
        if status != StatusCode::NOT_FOUND {
            return Err(IntegrationError::InvalidResponse(
                "GitFlic package version deletion was not confirmed",
            ));
        }
        Ok(deleted)
    }

    async fn apply_retention(
        &self,
        identity: &ReleaseIdentity,
        cancellation: CancellationToken,
        deadline: Instant,
    ) -> Result<ReleaseRetention, IntegrationError> {
        let Some(retain) = self.snapshot_retention.filter(|_| identity.pre_release) else {
            return Ok(ReleaseRetention::default());
        };
        let releases = self.list_releases(cancellation.clone(), deadline).await?;
        let mut snapshots = releases
            .iter()
            .filter(|release| release.pre_release && automatic_snapshot_tag(&release.tag_name))
            .cloned()
            .collect::<Vec<_>>();
        snapshots.sort_by(|left, right| right.created_at.cmp(&left.created_at));
        snapshots.retain(|release| release.tag_name != identity.tag);
        let delete_from = retain.saturating_sub(1).min(snapshots.len());
        let keep = std::iter::once(identity.tag.clone())
            .chain(
                snapshots
                    .iter()
                    .take(delete_from)
                    .map(|release| release.tag_name.clone()),
            )
            .collect::<BTreeSet<_>>();
        let expired = snapshots.into_iter().skip(delete_from).collect::<Vec<_>>();
        let expired_ids = expired
            .iter()
            .map(|release| release.id.as_str())
            .collect::<BTreeSet<_>>();
        let candidates = expired
            .iter()
            .map(|release| self.snapshot_package_candidate(release))
            .collect::<Result<Vec<_>, _>>()?;
        for candidate in candidates.iter().flatten() {
            for release in releases
                .iter()
                .filter(|release| !expired_ids.contains(release.id.as_str()))
            {
                if self.references_snapshot_package(release, candidate)? {
                    return Err(IntegrationError::InvalidResponse(
                        "GitFlic snapshot package is referenced by a retained release",
                    ));
                }
            }
        }
        let mut outcome = ReleaseRetention::default();
        for (release, candidate) in expired.into_iter().zip(candidates) {
            let uuids = release
                .attachment_files
                .as_ref()
                .ok_or(IntegrationError::InvalidResponse(
                    "GitFlic attachment set is missing",
                ))?
                .iter()
                .map(|file| {
                    file.uuid.clone().ok_or(IntegrationError::InvalidResponse(
                        "GitFlic attachment UUID is missing",
                    ))
                })
                .collect::<Result<Vec<_>, _>>()?;
            if let Some(candidate) = candidate {
                outcome.deleted_package_versions += usize::from(
                    self.delete_snapshot_package_version(
                        &candidate,
                        cancellation.clone(),
                        deadline,
                    )
                    .await?,
                );
            }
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
        }
        let stale_tags = self
            .list_tags(cancellation.clone(), deadline)
            .await?
            .into_iter()
            .map(|tag| tag.name)
            .filter(|tag| automatic_snapshot_tag(tag) && !keep.contains(tag))
            .collect::<Vec<_>>();
        if stale_tags.is_empty() {
            return Ok(outcome);
        }
        let credentials = self.git_credentials(cancellation.clone(), deadline).await?;
        outcome.deleted_git_tags = delete_snapshot_tags(
            self.process.as_ref(),
            &credentials,
            &stale_tags,
            cancellation,
            deadline,
            self.log.clone(),
        )
        .await?;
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
        let manifest = super::ReleasePackageManifest::from_request(&request)?;
        let has_cfe = manifest.files.keys().any(|name| name.ends_with(".cfe"));
        if !has_cfe {
            validate_release_bytes(&request)?;
        } else if let Some(name) = manifest.files.keys().find(|name| name.ends_with(".cf")) {
            let expected =
                crate::steps::make_cf::release_cf_name(&crate::steps::make_cf::CfNamingContext {
                    project: request
                        .context
                        .project
                        .as_str()
                        .rsplit('/')
                        .next()
                        .unwrap_or_default()
                        .to_owned(),
                    ref_kind: request.context.ref_kind,
                    ref_name: request.context.ref_name.clone(),
                })
                .map_err(|_| IntegrationError::InvalidResponse("invalid release file name"))?;
            if *name != expected {
                return Err(IntegrationError::InvalidResponse(
                    "invalid release file name",
                ));
            }
        }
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
                    files: request
                        .files
                        .iter()
                        .map(|file| DryRunFile {
                            name: Path::new(&file.metadata.relative_path)
                                .file_name()
                                .and_then(|name| name.to_str())
                                .unwrap_or_default(),
                            size: file.metadata.size,
                            sha256: &file.metadata.sha256,
                            display_name: file.display_name.as_deref(),
                        })
                        .collect(),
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

        let existing_tag = self
            .get_tag(&identity.tag, cancellation.clone(), deadline)
            .await?;
        let description = self.release_description(&request, &identity, &manifest)?;
        if let Some(tag) = &existing_tag {
            validate_tag_identity(tag, &identity)?;
        }
        let existing_release = self
            .find_release(&identity, cancellation.clone(), deadline)
            .await?;
        let refreshed_description = existing_release
            .as_ref()
            .map(|release| refreshed_artifact_description(release, &description))
            .transpose()?
            .flatten();
        if existing_tag.is_none() && existing_release.is_some() {
            return Err(IntegrationError::InvalidResponse(
                "GitFlic release has no matching tag",
            ));
        }
        let version = identity.package_version()?;
        let present = self
            .verify_package_files(&version, &manifest, cancellation.clone(), deadline)
            .await?;
        match existing_tag {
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

        let uploaded = self
            .reconcile_package_files(
                &request,
                &version,
                &manifest,
                present,
                cancellation.clone(),
                deadline,
            )
            .await?;
        let release = match (existing_release, refreshed_description) {
            (Some(release), Some(description)) => {
                self.refresh_release_manifest(
                    release,
                    &identity,
                    &description,
                    cancellation.clone(),
                    deadline,
                )
                .await?
            }
            (Some(release), None) => release,
            (None, _) => {
                let body = serde_json::to_vec(&CreateRelease {
                    title: &request.title,
                    description: &description,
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
                        validate_release_manifest(&release, &description)?;
                        release
                    }
                    Ok((StatusCode::CONFLICT, _)) | Err(IntegrationError::Http) => self
                        .reconcile_release(&identity, &description, cancellation.clone(), deadline)
                        .await?
                        .ok_or(IntegrationError::InvalidResponse(
                            "GitFlic release was not reconciled",
                        ))?,
                    Err(IntegrationError::Deadline) => {
                        let release = self
                            .reconcile_release(
                                &identity,
                                &description,
                                cancellation.clone(),
                                Instant::now() + Duration::from_secs(2),
                            )
                            .await?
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
        let retention = self
            .apply_retention(&identity, cancellation, deadline)
            .await?;
        Ok(ReleasePublication::Published {
            release_id: release.id,
            uploaded,
            retention,
        })
    }
}

struct SnapshotPackageCandidate {
    version: String,
    files: BTreeSet<String>,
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
            RefKind::Branch => (
                format!("snapshot-{}", commit[..12].to_ascii_lowercase()),
                true,
            ),
            RefKind::Tag if automatic_snapshot_tag(&request.context.ref_name) => {
                return Err(IntegrationError::InvalidResponse(
                    "automatic snapshot tag cannot be published explicitly",
                ));
            }
            RefKind::Tag if safe_tag(&request.context.ref_name) => {
                (request.context.ref_name.clone(), false)
            }
            RefKind::Tag => return Err(IntegrationError::InvalidResponse("invalid tag identity")),
        };
        Ok(Self {
            tag,
            commit: commit.to_ascii_lowercase(),
            pre_release,
        })
    }

    fn package_version(&self) -> Result<String, IntegrationError> {
        if self.pre_release {
            let upper = u32::from_str_radix(&self.commit[..6], 16)
                .map_err(|_| IntegrationError::InvalidResponse("invalid commit identity"))?;
            let lower = u32::from_str_radix(&self.commit[6..12], 16)
                .map_err(|_| IntegrationError::InvalidResponse("invalid commit identity"))?;
            Ok(format!("0.{upper}.{lower}"))
        } else {
            Ok(self
                .tag
                .strip_prefix(['v', 'V'])
                .unwrap_or(&self.tag)
                .replace('_', "."))
        }
    }
}

struct GitCredentials {
    username: String,
    token: String,
    transport: Url,
}

#[derive(Deserialize)]
struct CurrentUser {
    username: String,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct RemoteProject {
    http_transport_url: String,
}

fn validate_git_transport(
    value: &str,
    owner: &str,
    project: &str,
    allow_file: bool,
) -> Result<Url, IntegrationError> {
    let url = Url::parse(value)
        .map_err(|_| IntegrationError::InvalidResponse("invalid GitFlic Git transport URL"))?;
    if !url.username().is_empty()
        || url.password().is_some()
        || url.query().is_some()
        || url.fragment().is_some()
    {
        return Err(IntegrationError::InvalidResponse(
            "invalid GitFlic Git transport URL",
        ));
    }
    if url.scheme() == "file" && allow_file {
        return Ok(url);
    }
    if url.scheme() != "https" {
        return Err(IntegrationError::InvalidResponse(
            "invalid GitFlic Git transport URL",
        ));
    }
    let segments = url
        .path_segments()
        .ok_or(IntegrationError::InvalidResponse(
            "invalid GitFlic Git transport URL",
        ))?
        .filter(|segment| !segment.is_empty())
        .collect::<Vec<_>>();
    let identity = match segments.as_slice() {
        [owner, project] => Some((*owner, *project)),
        ["project", owner, project] => Some((*owner, *project)),
        _ => None,
    };
    let Some((actual_owner, actual_project)) = identity else {
        return Err(IntegrationError::InvalidResponse(
            "GitFlic Git transport identity mismatch",
        ));
    };
    let actual_project = actual_project
        .strip_suffix(".git")
        .unwrap_or(actual_project);
    if actual_owner != owner || actual_project != project {
        return Err(IntegrationError::InvalidResponse(
            "GitFlic Git transport identity mismatch",
        ));
    }
    Ok(url)
}

struct AskPassDirectory {
    root: PathBuf,
}

impl AskPassDirectory {
    fn create() -> Result<Self, IntegrationError> {
        let root = crate::user_storage::directory("cache/temporary")?
            .join(format!("v8-ci-git-askpass-{}", uuid::Uuid::new_v4()));
        fs::create_dir(&root)?;
        fs::create_dir_all(root.join("objects"))?;
        fs::create_dir_all(root.join("refs/heads"))?;
        fs::create_dir_all(root.join("refs/tags"))?;
        fs::write(root.join("HEAD"), b"ref: refs/heads/main\n")?;
        fs::write(
            root.join("config"),
            b"[core]\nrepositoryformatversion = 0\nbare = true\n",
        )?;
        Ok(Self { root })
    }

    fn write_helper(&self) -> Result<PathBuf, IntegrationError> {
        #[cfg(windows)]
        let (name, contents) = (
            "askpass.cmd",
            "@echo off\r\n\"%SystemRoot%\\System32\\WindowsPowerShell\\v1.0\\powershell.exe\" -NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"%~dp0askpass.ps1\" \"%~1\"\r\n",
        );
        #[cfg(unix)]
        let (name, contents) = (
            "askpass",
            "#!/bin/sh\ncase \"$1\" in\n  *Username*) printf '%s\\n' \"$V8_CI_GIT_USERNAME\" ;;\n  *Password*) printf '%s\\n' \"$V8_CI_GIT_TOKEN\" ;;\n  *) exit 1 ;;\nesac\n",
        );
        let path = self.root.join(name);
        fs::write(&path, contents)?;
        #[cfg(windows)]
        fs::write(
            self.root.join("askpass.ps1"),
            "param([string]$Prompt)\r\n$name=if($Prompt -like '*Username*'){'V8_CI_GIT_USERNAME'}elseif($Prompt -like '*Password*'){'V8_CI_GIT_TOKEN'}else{exit 1}\r\n[Console]::Out.WriteLine([Environment]::GetEnvironmentVariable($name))\r\n",
        )?;
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            fs::set_permissions(&path, fs::Permissions::from_mode(0o700))?;
        }
        Ok(path)
    }
}

impl Drop for AskPassDirectory {
    fn drop(&mut self) {
        let _ = fs::remove_dir_all(&self.root);
    }
}

async fn delete_snapshot_tags(
    process: &dyn ProcessPort,
    credentials: &GitCredentials,
    tags: &[String],
    cancellation: CancellationToken,
    deadline: Instant,
    log: Option<ProcessLogContext>,
) -> Result<Vec<String>, IntegrationError> {
    if tags.iter().any(|tag| !automatic_snapshot_tag(tag)) {
        return Err(IntegrationError::InvalidResponse(
            "invalid automatic snapshot tag deletion candidate",
        ));
    }
    let git = resolve_executable(Path::new("git"))
        .map_err(|_| IntegrationError::InvalidResponse("GitFlic snapshot tag deletion failed"))?;
    let askpass = AskPassDirectory::create()?;
    let helper = askpass.write_helper()?;
    let redactions = RedactionSet::from_secrets([
        SecretString::new(credentials.username.clone()),
        SecretString::new(credentials.token.clone()),
    ]);
    let mut deleted = Vec::with_capacity(tags.len());
    for tag in tags {
        if cancellation.is_cancelled() {
            return Err(IntegrationError::Cancelled);
        }
        let timeout = deadline.saturating_duration_since(Instant::now());
        if timeout.is_zero() {
            return Err(IntegrationError::Deadline);
        }
        let env = BTreeMap::from([
            (OsString::from("GIT_TERMINAL_PROMPT"), OsString::from("0")),
            (
                OsString::from("GIT_ASKPASS_REQUIRE"),
                OsString::from("force"),
            ),
            (OsString::from("GIT_ASKPASS"), helper.as_os_str().to_owned()),
            (
                OsString::from("V8_CI_GIT_USERNAME"),
                OsString::from(&credentials.username),
            ),
            (
                OsString::from("V8_CI_GIT_TOKEN"),
                OsString::from(&credentials.token),
            ),
        ]);
        let output = process
            .run(
                ProcessRequest {
                    executable: git.clone(),
                    args: vec![
                        OsString::from("push"),
                        OsString::from(credentials.transport.as_str()),
                        OsString::from(format!(":refs/tags/{tag}")),
                    ],
                    cwd: askpass.root.clone(),
                    env,
                    timeout,
                    sensitivity: ProcessSensitivity::sensitive(redactions.clone()),
                    log: log.clone(),
                },
                cancellation.clone(),
            )
            .await
            .map_err(|error| match error {
                crate::process::ProcessError::Cancelled => IntegrationError::Cancelled,
                crate::process::ProcessError::Timeout => IntegrationError::Deadline,
                _ => IntegrationError::InvalidResponse("GitFlic snapshot tag deletion failed"),
            })?;
        if output.status != ProcessStatus::Exited(0) {
            return Err(IntegrationError::InvalidResponse(
                "GitFlic snapshot tag deletion failed",
            ));
        }
        deleted.push(tag.clone());
    }
    Ok(deleted)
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
    title: Option<String>,
    tag_name: String,
    commit_id: String,
    pre_release: bool,
    #[serde(default)]
    description: Option<String>,
    #[serde(default, deserialize_with = "null_to_some_default")]
    attachment_files: Option<Vec<RemoteAttachment>>,
    #[serde(default)]
    created_at: Option<String>,
}

#[derive(Clone, Deserialize)]
#[serde(rename_all = "camelCase")]
struct RemoteAttachment {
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

const MANAGED_ARTIFACTS_PREFIX: &str = "<!-- v8-ci release artifacts";
const MANAGED_ARTIFACTS_START: &str = "<!-- v8-ci release artifacts v1:";
const MANAGED_ARTIFACTS_END: &str = "<!-- end v8-ci release artifacts -->";

fn managed_artifact_section(description: &str) -> Result<Option<(&str, &str)>, IntegrationError> {
    let invalid = || IntegrationError::InvalidResponse("invalid GitFlic release artifact manifest");
    let Some((before, remainder)) = description.split_once(MANAGED_ARTIFACTS_PREFIX) else {
        if description.contains(MANAGED_ARTIFACTS_END) {
            return Err(invalid());
        }
        return Ok(None);
    };
    let (opening, body) = remainder.split_once('\n').ok_or_else(invalid)?;
    let fingerprint = opening
        .strip_prefix(" v1: ")
        .and_then(|opening| opening.strip_suffix(" -->"))
        .filter(|hash| hash.len() == 64 && hash.bytes().all(|byte| byte.is_ascii_hexdigit()))
        .ok_or_else(invalid)?;
    let (body, after) = body.split_once(MANAGED_ARTIFACTS_END).ok_or_else(invalid)?;
    if before.contains(MANAGED_ARTIFACTS_END)
        || body.contains(MANAGED_ARTIFACTS_PREFIX)
        || after.contains(MANAGED_ARTIFACTS_PREFIX)
        || after.contains(MANAGED_ARTIFACTS_END)
    {
        return Err(invalid());
    }
    let links = body
        .strip_suffix('\n')
        .filter(|links| !links.is_empty())
        .ok_or_else(invalid)?;
    Ok(Some((fingerprint, links)))
}

fn validate_release_manifest(
    release: &RemoteRelease,
    description: &str,
) -> Result<(), IntegrationError> {
    let actual = release.description.as_deref().unwrap_or_default();
    let matches = match managed_artifact_section(description)? {
        Some(expected) => managed_artifact_section(actual)? == Some(expected),
        None => actual == description,
    };
    if matches
        && release
            .attachment_files
            .as_deref()
            .is_some_and(<[RemoteAttachment]>::is_empty)
    {
        Ok(())
    } else {
        Err(release_manifest_conflict())
    }
}

fn refreshed_artifact_description(
    release: &RemoteRelease,
    description: &str,
) -> Result<Option<String>, IntegrationError> {
    if validate_release_manifest(release, description).is_ok() {
        return Ok(None);
    }
    let actual = release
        .description
        .as_deref()
        .ok_or_else(release_manifest_conflict)?;
    let (Some((old_hash, old_links)), Some((new_hash, new_links))) = (
        managed_artifact_section(actual)?,
        managed_artifact_section(description)?,
    ) else {
        return Err(release_manifest_conflict());
    };
    if old_links != new_links
        || !release
            .attachment_files
            .as_deref()
            .is_some_and(<[RemoteAttachment]>::is_empty)
        || release.title.is_none()
        || Uuid::parse_str(&release.id).is_err()
    {
        return Err(release_manifest_conflict());
    }
    Ok(Some(actual.replacen(
        &format!("{MANAGED_ARTIFACTS_START} {old_hash} -->"),
        &format!("{MANAGED_ARTIFACTS_START} {new_hash} -->"),
        1,
    )))
}

fn release_manifest_conflict() -> IntegrationError {
    IntegrationError::InvalidResponse("GitFlic release conflicts with generic CF package contract")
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

fn null_to_some_default<'de, D, T>(deserializer: D) -> Result<Option<T>, D::Error>
where
    D: serde::Deserializer<'de>,
    T: Deserialize<'de> + Default,
{
    Option::<T>::deserialize(deserializer).map(|value| Some(value.unwrap_or_default()))
}

fn validate_release_bytes(request: &ReleaseRequest) -> Result<(), IntegrationError> {
    use crate::steps::make_cf::{CfNamingContext, cf_checksum_contents, release_cf_name};
    if request.files.len() != 2 {
        return Err(IntegrationError::InvalidResponse(
            "release files must contain the CF and checksum pair",
        ));
    }
    let supplied_name = Path::new(&request.files[0].metadata.relative_path)
        .file_name()
        .and_then(|name| name.to_str())
        .ok_or(IntegrationError::InvalidResponse(
            "invalid release file name",
        ))?;
    let project = request.context.project.as_str().rsplit('/').next().ok_or(
        IntegrationError::InvalidResponse("invalid GitFlic project identity"),
    )?;
    let cf_name = release_cf_name(&CfNamingContext {
        project: project.to_owned(),
        ref_kind: request.context.ref_kind,
        ref_name: request.context.ref_name.clone(),
    })
    .map_err(|_| IntegrationError::InvalidResponse("invalid release file name"))?;
    if supplied_name != cf_name {
        return Err(IntegrationError::InvalidResponse(
            "invalid release file name",
        ));
    }
    let expected = [
        format!("results/{cf_name}"),
        format!("results/{cf_name}.sha256"),
    ];
    for (file, relative) in request.files.iter().zip(expected.iter()) {
        if file.metadata.relative_path != *relative
            || file.bytes.len() as u64 != file.metadata.size
            || format!("{:x}", Sha256::digest(&file.bytes)) != file.metadata.sha256
        {
            return Err(IntegrationError::InvalidArtifact(
                file.metadata.relative_path.clone().into(),
            ));
        }
    }
    let expected_checksum = cf_checksum_contents(&request.files[0].metadata.sha256, &cf_name)
        .map_err(|_| IntegrationError::InvalidResponse("invalid release checksum"))?;
    if request.files[1].bytes != expected_checksum {
        return Err(IntegrationError::InvalidResponse(
            "invalid release checksum",
        ));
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
        || !path
            .file_name()
            .and_then(|value| value.to_str())
            .is_some_and(|name| name.ends_with(".cf") || name.ends_with(".cf.sha256"))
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

fn registry_origin(endpoint: &Url) -> Result<Url, IntegrationError> {
    let mut registry = endpoint.clone();
    registry.set_path("/");
    registry.set_query(None);
    if registry.host_str() == Some("api.gitflic.ru") {
        registry
            .set_host(Some("registry.gitflic.ru"))
            .map_err(|_| IntegrationError::UntrustedOrigin)?;
    }
    Ok(registry)
}

pub fn automatic_snapshot_tag(name: &str) -> bool {
    name.strip_prefix("snapshot-").is_some_and(|suffix| {
        suffix.len() == 12
            && suffix
                .bytes()
                .all(|byte| byte.is_ascii_digit() || matches!(byte, b'a'..=b'f'))
    })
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
    files: Vec<DryRunFile<'a>>,
}

#[derive(Serialize)]
struct DryRunFile<'a> {
    name: &'a str,
    size: u64,
    sha256: &'a str,
    #[serde(skip_serializing_if = "Option::is_none")]
    display_name: Option<&'a str>,
}
