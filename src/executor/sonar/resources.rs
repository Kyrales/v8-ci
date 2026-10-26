use super::{DockerSession, SonarError};
use serde::{Deserialize, Serialize};
use std::{
    collections::BTreeMap,
    fs,
    io::{Read, Write},
    path::Path,
};
use tokio_util::sync::CancellationToken;

pub(super) const OWNER: &str = "io.v8-ci.sonar.owner";
pub(super) const SCHEMA: &str = "io.v8-ci.sonar.schema";
pub(super) const CACHE: &str = "io.v8-ci.sonar.cache";

/// Written before creation, including names whose create reply may be lost.
/// No process environment, Docker credentials or scanner token enters this file.
#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct SonarResourceRecord {
    pub schema: u32,
    pub context: String,
    pub endpoint: String,
    pub image_id: String,
    pub nonce: String,
    pub containers: Vec<String>,
    #[serde(default)]
    pub container_ids: BTreeMap<String, String>,
    #[serde(default)]
    pub unconfirmed_creates: Vec<String>,
    pub volumes: Vec<String>,
    #[serde(default)]
    pub cache: Option<String>,
    pub phase: String,
    pub cleanup: String,
}

impl SonarResourceRecord {
    pub(super) fn load(path: &Path) -> Result<Self, SonarError> {
        use cap_fs_ext::{FollowSymlinks, OpenOptionsFollowExt};
        let parent = path
            .parent()
            .ok_or_else(|| SonarError("missing resource record parent".into()))?;
        let name = path
            .file_name()
            .ok_or_else(|| SonarError("missing resource record name".into()))?;
        let dir = cap_std::fs::Dir::open_ambient_dir(parent, cap_std::ambient_authority())?;
        let mut options = cap_std::fs::OpenOptions::new();
        options.read(true).follow(FollowSymlinks::No);
        let mut bytes = Vec::new();
        dir.open_with(name, &options)?
            .take(65537)
            .read_to_end(&mut bytes)?;
        if bytes.len() > 65536 {
            return Err(SonarError("scanner ownership record is too large".into()));
        }
        let record: Self = serde_json::from_slice(&bytes)
            .map_err(|_| SonarError("invalid scanner resource record".into()))?;
        record.validate()?;
        Ok(record)
    }

    pub(super) fn save(&self, path: &Path) -> Result<(), SonarError> {
        let parent = path
            .parent()
            .ok_or_else(|| SonarError("missing resource record parent".into()))?;
        fs::create_dir_all(parent)?;
        let mut file = tempfile::NamedTempFile::new_in(parent)?;
        serde_json::to_writer_pretty(file.as_file_mut(), self)
            .map_err(|_| SonarError("cannot encode scanner resource record".into()))?;
        file.flush()?;
        file.as_file().sync_all()?;
        file.persist(path)
            .map_err(|e| SonarError(e.error.to_string()))?;
        #[cfg(unix)]
        fs::File::open(parent)?.sync_all()?;
        Ok(())
    }

    pub(crate) fn validate(&self) -> Result<(), SonarError> {
        if self.schema != 1 || uuid::Uuid::parse_str(&self.nonce).is_err() {
            return Err(SonarError("invalid scanner ownership record".into()));
        }
        let prefix = format!("v8-ci-sonar-{}-", self.nonce);
        if self
            .containers
            .iter()
            .chain(&self.volumes)
            .chain(&self.unconfirmed_creates)
            .any(|name| {
                !name.starts_with(&prefix)
                    || !name.bytes().all(|c| c.is_ascii_alphanumeric() || c == b'-')
            })
        {
            return Err(SonarError("invalid scanner resource name".into()));
        }
        Ok(())
    }
}

pub(super) async fn cleanup(
    session: &DockerSession<'_>,
    record: &mut SonarResourceRecord,
    path: &Path,
) -> Result<(), SonarError> {
    record.validate()?;
    record.cleanup = "uncertain".into();
    record.save(path)?;
    // Caller cancellation never prevents stopping an already-created container.
    let cancellation = CancellationToken::new();
    let mut failed = false;
    let mut confirmed_absent = Vec::new();
    for name in record.containers.iter().rev() {
        let result = async {
            if let Some(value) = session
                .inspect("container", name, cancellation.clone())
                .await?
            {
                owned(&value["Config"]["Labels"], &record.nonce)?;
                if record
                    .container_ids
                    .get(name)
                    .is_some_and(|id| value["Id"].as_str() != Some(id.as_str()))
                {
                    return Err(SonarError(
                        "scanner container ID changed; resource left untouched".into(),
                    ));
                }
                if value["State"]["Running"].as_bool() == Some(true) {
                    session
                        .checked(&["stop", "--time", "5", name], cancellation.clone())
                        .await?;
                }
                session
                    .checked(&["rm", "--force", name], cancellation.clone())
                    .await?;
                if session
                    .inspect("container", name, cancellation.clone())
                    .await?
                    .is_some()
                {
                    return Err(SonarError("scanner container removal unconfirmed".into()));
                }
                confirmed_absent.push(name.clone());
            } else if record.unconfirmed_creates.contains(name) {
                return Err(SonarError(
                    "scanner create may still complete; ownership record retained".into(),
                ));
            }
            Ok::<_, SonarError>(())
        }
        .await;
        failed |= result.is_err();
    }
    record
        .unconfirmed_creates
        .retain(|name| !confirmed_absent.contains(name));
    record.save(path)?;
    // A delayed container create may still attach these volumes. Keep their
    // ownership intact rather than let Docker recreate unlabelled replacements.
    if record
        .unconfirmed_creates
        .iter()
        .any(|name| record.containers.contains(name))
    {
        return Err(SonarError(
            "scanner create is unresolved; work volumes retained".into(),
        ));
    }
    for name in record.volumes.iter().rev() {
        let result = async {
            if let Some(value) = session
                .inspect("volume", name, cancellation.clone())
                .await?
            {
                owned(&value["Labels"], &record.nonce)?;
                session
                    .checked(&["volume", "rm", name], cancellation.clone())
                    .await?;
                if session
                    .inspect("volume", name, cancellation.clone())
                    .await?
                    .is_some()
                {
                    return Err(SonarError("scanner volume removal unconfirmed".into()));
                }
                confirmed_absent.push(name.clone());
            } else if record.unconfirmed_creates.contains(name) {
                return Err(SonarError(
                    "scanner volume create may still complete; ownership record retained".into(),
                ));
            }
            Ok::<_, SonarError>(())
        }
        .await;
        failed |= result.is_err();
    }
    record
        .unconfirmed_creates
        .retain(|name| !confirmed_absent.contains(name));
    record.save(path)?;
    if failed {
        return Err(SonarError(
            "scanner cleanup unconfirmed; ownership record retained for reconciliation".into(),
        ));
    }
    record.cleanup = "clean".into();
    record.phase = "finished".into();
    record.save(path)
}

pub(super) fn owned(labels: &serde_json::Value, nonce: &str) -> Result<(), SonarError> {
    if labels[OWNER].as_str() != Some(nonce) || labels[SCHEMA].as_str() != Some("1") {
        return Err(SonarError(
            "scanner resource ownership mismatch; foreign resource left untouched".into(),
        ));
    }
    Ok(())
}
