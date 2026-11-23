use super::RunIdentity;
use fs2::FileExt;
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use std::fs::{self, File, OpenOptions};
use std::io::{self, Read, Write};
use std::path::{Path, PathBuf};
use thiserror::Error;
use uuid::Uuid;

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
#[serde(untagged, deny_unknown_fields)]
// Preserve the existing public/serialized identity shape; reservations are sparse.
#[allow(clippy::large_enum_variant)]
pub enum ReservationIdentity {
    Managed { run: RunIdentity },
    Ordinary { local_run: OrdinaryRunIdentity },
}

impl ReservationIdentity {
    fn run_id(&self) -> &str {
        match self {
            Self::Managed { run } => &run.run_id,
            Self::Ordinary { local_run } => &local_run.run_id,
        }
    }
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct OrdinaryRunIdentity {
    pub run_id: String,
    pub run_root: PathBuf,
    pub registry_root: PathBuf,
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
#[serde(tag = "kind", rename_all = "kebab-case")]
pub enum ReservationResource {
    File {
        resource_id: String,
    },
    Server {
        cluster_id: String,
        reference: String,
    },
}

impl ReservationResource {
    fn matches(&self, other: &Self) -> bool {
        match (self, other) {
            (
                Self::Server {
                    cluster_id,
                    reference,
                },
                Self::Server {
                    cluster_id: expected,
                    reference: name,
                },
            ) => cluster_id == expected && reference.trim().eq_ignore_ascii_case(name.trim()),
            _ => self == other,
        }
    }

    fn validate(&self) -> bool {
        match self {
            Self::File { resource_id } => safe_id(resource_id),
            Self::Server {
                cluster_id,
                reference,
            } => {
                safe_id(cluster_id)
                    && !reference.is_empty()
                    && reference.len() <= 512
                    && !reference.chars().any(char::is_control)
            }
        }
    }

    fn key(&self) -> Result<String, ReservationError> {
        let canonical = match self {
            Self::Server {
                cluster_id,
                reference,
            } => Self::Server {
                cluster_id: cluster_id.clone(),
                reference: reference.trim().to_ascii_lowercase(),
            },
            other => other.clone(),
        };
        let bytes = serde_json::to_vec(&canonical)?;
        Ok(format!("{:x}", Sha256::digest(bytes)))
    }
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
#[serde(tag = "state", rename_all = "kebab-case")]
pub enum ReservationLifecycle {
    Active,
    MutationPending { operation: String },
    Released,
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct DurableReservation {
    pub version: u8,
    pub generation: u64,
    pub identity: ReservationIdentity,
    pub profile: String,
    pub resource: ReservationResource,
    pub lifecycle: ReservationLifecycle,
}

#[derive(Clone, Debug)]
pub struct ReservationStore {
    root: PathBuf,
}

impl ReservationStore {
    pub fn open(root: &Path) -> Result<Self, ReservationError> {
        reject_reparse_chain(root)?;
        let canonical = root.canonicalize().map_err(ReservationError::Io)?;
        Ok(Self { root: canonical })
    }

    pub fn claim(
        &self,
        identity: ReservationIdentity,
        profile: String,
        resource: ReservationResource,
    ) -> Result<DurableReservation, ReservationError> {
        if profile.trim().is_empty()
            || profile.len() > 256
            || profile.chars().any(char::is_control)
            || !resource.validate()
        {
            return Err(ReservationError::Invalid);
        }
        if let ReservationIdentity::Ordinary { local_run } = &identity {
            if Uuid::parse_str(&local_run.run_id).is_err() || local_run.registry_root != self.root {
                return Err(ReservationError::Invalid);
            }
            reject_reparse_chain(&local_run.run_root)?;
            if local_run.run_root.canonicalize()? != local_run.run_root {
                return Err(ReservationError::Invalid);
            }
        }
        let key_resource = resource.clone();
        self.with_record(&key_resource, |path, existing| match existing {
            Some(existing)
                if !matches!(existing.lifecycle, ReservationLifecycle::Released)
                    && existing.identity != identity =>
            {
                Err(existing.owner_mismatch(&identity, &resource, path))
            }
            Some(existing)
                if !matches!(existing.lifecycle, ReservationLifecycle::Released)
                    && (existing.profile != profile || existing.resource != resource) =>
            {
                Err(ReservationError::IdentityMismatch)
            }
            Some(existing) if !matches!(existing.lifecycle, ReservationLifecycle::Released) => {
                Ok((existing.clone(), false))
            }
            existing => {
                let reservation = DurableReservation {
                    version: 1,
                    generation: existing.map_or(1, |value| value.generation.saturating_add(1)),
                    identity,
                    profile,
                    resource,
                    lifecycle: ReservationLifecycle::Active,
                };
                Ok((reservation, true))
            }
        })
    }

    pub fn continue_owner(
        &self,
        resource: &ReservationResource,
        identity: &ReservationIdentity,
        profile: &str,
    ) -> Result<DurableReservation, ReservationError> {
        self.with_record(resource, |path, existing| {
            let existing = existing.ok_or(ReservationError::Missing)?;
            if &existing.identity != identity {
                return Err(existing.owner_mismatch(identity, resource, path));
            }
            if existing.profile != profile || &existing.resource != resource {
                return Err(ReservationError::IdentityMismatch);
            }
            if !matches!(existing.lifecycle, ReservationLifecycle::Active) {
                return Err(ReservationError::NotActive);
            }
            Ok((existing.clone(), false))
        })
    }

    pub fn begin_mutation(
        &self,
        resource: &ReservationResource,
        identity: &ReservationIdentity,
        operation: &str,
    ) -> Result<DurableReservation, ReservationError> {
        if !safe_id(operation) {
            return Err(ReservationError::Invalid);
        }
        self.with_record(resource, |path, existing| {
            let mut existing = existing.cloned().ok_or(ReservationError::Missing)?;
            if &existing.identity != identity {
                return Err(existing.owner_mismatch(identity, resource, path));
            }
            if !matches!(existing.lifecycle, ReservationLifecycle::Active) {
                return Err(ReservationError::IdentityMismatch);
            }
            existing.generation = existing.generation.saturating_add(1);
            existing.lifecycle = ReservationLifecycle::MutationPending {
                operation: operation.to_owned(),
            };
            Ok((existing, true))
        })
    }

    pub fn complete_mutation(
        &self,
        resource: &ReservationResource,
        identity: &ReservationIdentity,
    ) -> Result<DurableReservation, ReservationError> {
        self.with_record(resource, |_, existing| {
            let mut existing = existing.cloned().ok_or(ReservationError::Missing)?;
            if &existing.identity != identity
                || !matches!(
                    existing.lifecycle,
                    ReservationLifecycle::MutationPending { .. }
                )
            {
                return Err(ReservationError::IdentityMismatch);
            }
            existing.generation = existing.generation.saturating_add(1);
            existing.lifecycle = ReservationLifecycle::Active;
            Ok((existing, true))
        })
    }

    pub fn release(
        &self,
        resource: &ReservationResource,
        identity: &ReservationIdentity,
    ) -> Result<DurableReservation, ReservationError> {
        self.with_record(resource, |_, existing| {
            let mut existing = existing.cloned().ok_or(ReservationError::Missing)?;
            if &existing.identity != identity {
                return Err(ReservationError::IdentityMismatch);
            }
            if matches!(
                existing.lifecycle,
                ReservationLifecycle::MutationPending { .. }
            ) {
                return Err(ReservationError::AmbiguousMutation);
            }
            existing.generation = existing.generation.saturating_add(1);
            existing.lifecycle = ReservationLifecycle::Released;
            Ok((existing, true))
        })
    }

    /// Recovery of a persisted release intention, after the caller has verified
    /// and quiesced its own consumers. A subsequent owner must never be touched.
    pub fn finish_release(
        &self,
        resource: &ReservationResource,
        identity: &ReservationIdentity,
    ) -> Result<DurableReservation, ReservationError> {
        self.with_record(resource, |_, existing| {
            let mut record = existing.cloned().ok_or(ReservationError::Missing)?;
            if &record.identity != identity
                || matches!(record.lifecycle, ReservationLifecycle::Released)
            {
                return Ok((record, false));
            }
            if matches!(
                record.lifecycle,
                ReservationLifecycle::MutationPending { .. }
            ) {
                return Err(ReservationError::AmbiguousMutation);
            }
            record.generation = record.generation.saturating_add(1);
            record.lifecycle = ReservationLifecycle::Released;
            Ok((record, true))
        })
    }

    fn with_record(
        &self,
        resource: &ReservationResource,
        transition: impl FnOnce(
            &Path,
            Option<&DurableReservation>,
        ) -> Result<(DurableReservation, bool), ReservationError>,
    ) -> Result<DurableReservation, ReservationError> {
        let key = resource.key()?;
        let lock_path = self.root.join(format!("{key}.lock"));
        let lock = open_nofollow(&lock_path, true)?;
        lock.lock_exclusive().map_err(ReservationError::Io)?;
        let result = (|| {
            let mut record_path = self.root.join(format!("{key}.json"));
            // Keep older case-sensitive records addressable without rewriting ownership.
            if matches!(resource, ReservationResource::Server { .. }) {
                let mut matches = Vec::new();
                for entry in fs::read_dir(&self.root)? {
                    let path = entry?.path();
                    if path
                        .extension()
                        .is_some_and(|extension| extension == "json")
                        // Database locks share this root and write <hash>.owner.json.
                        // Both current and legacy reservations use a SHA-256 stem.
                        && path.file_stem().and_then(|stem| stem.to_str()).is_some_and(|stem| {
                            stem.len() == 64
                                && stem.bytes().all(|byte| byte.is_ascii_digit() || (b'a'..=b'f').contains(&byte))
                        })
                        && let Some(record) = read_optional(&path)?
                        && resource.matches(&record.resource)
                        && !matches!(record.lifecycle, ReservationLifecycle::Released)
                    {
                        matches.push(path);
                    }
                }
                if matches.len() > 1 {
                    return Err(ReservationError::AmbiguousOwners);
                }
                if let Some(path) = matches.pop() {
                    record_path = path;
                } else if !record_path.exists() {
                    let legacy_key = format!("{:x}", Sha256::digest(serde_json::to_vec(resource)?));
                    let legacy_path = self.root.join(format!("{legacy_key}.json"));
                    if legacy_path.exists() {
                        record_path = legacy_path;
                    }
                }
            }
            let existing = read_optional(&record_path)?;
            let (next, changed) = transition(&record_path, existing.as_ref())?;
            if changed {
                atomic_write(&record_path, &serde_json::to_vec_pretty(&next)?)?;
            }
            Ok(next)
        })();
        let _ = FileExt::unlock(&lock);
        result
    }
}

impl DurableReservation {
    fn owner_mismatch(
        &self,
        expected_owner: &ReservationIdentity,
        resource: &ReservationResource,
        path: &Path,
    ) -> ReservationError {
        if self.identity.run_id() != expected_owner.run_id()
            && self.resource.matches(resource)
            && !matches!(self.lifecycle, ReservationLifecycle::Released)
        {
            ReservationError::ForeignOwner {
                path: path.to_owned(),
                owner: Box::new(self.identity.clone()),
            }
        } else {
            ReservationError::IdentityMismatch
        }
    }
}

fn safe_id(value: &str) -> bool {
    !value.is_empty()
        && value.len() <= 256
        && value
            .bytes()
            .all(|byte| byte.is_ascii_alphanumeric() || matches!(byte, b'.' | b'_' | b'-'))
}

fn reject_reparse_chain(path: &Path) -> Result<(), ReservationError> {
    if !path.is_absolute() {
        return Err(ReservationError::Invalid);
    }
    let mut current = PathBuf::new();
    for component in path.components() {
        current.push(component);
        if current.parent().is_none() {
            continue;
        }
        let metadata = fs::symlink_metadata(&current).map_err(ReservationError::Io)?;
        if metadata.file_type().is_symlink() || windows_reparse(&metadata) {
            return Err(ReservationError::ReparsePoint);
        }
    }
    Ok(())
}

fn open_nofollow(path: &Path, create: bool) -> Result<File, ReservationError> {
    let mut options = OpenOptions::new();
    options
        .read(true)
        .write(true)
        .create(create)
        .truncate(false);
    #[cfg(unix)]
    {
        use std::os::unix::fs::OpenOptionsExt;
        options.custom_flags(libc::O_NOFOLLOW);
    }
    #[cfg(windows)]
    {
        use std::os::windows::fs::OpenOptionsExt;
        use windows_sys::Win32::Storage::FileSystem::FILE_FLAG_OPEN_REPARSE_POINT;
        options.custom_flags(FILE_FLAG_OPEN_REPARSE_POINT);
    }
    let file = options.open(path).map_err(ReservationError::Io)?;
    if !file.metadata().map_err(ReservationError::Io)?.is_file() {
        return Err(ReservationError::Invalid);
    }
    Ok(file)
}

fn read_optional(path: &Path) -> Result<Option<DurableReservation>, ReservationError> {
    let mut file = match open_nofollow(path, false) {
        Ok(file) => file,
        Err(ReservationError::Io(error)) if error.kind() == io::ErrorKind::NotFound => {
            return Ok(None);
        }
        Err(error) => return Err(error),
    };
    if file.metadata().map_err(ReservationError::Io)?.len() > 64 * 1024 {
        return Err(ReservationError::Invalid);
    }
    let mut bytes = Vec::new();
    file.read_to_end(&mut bytes).map_err(ReservationError::Io)?;
    let reservation = serde_json::from_slice(&bytes)?;
    Ok(Some(reservation))
}

fn atomic_write(path: &Path, bytes: &[u8]) -> Result<(), ReservationError> {
    let parent = path.parent().ok_or(ReservationError::Invalid)?;
    let temporary = parent.join(format!(".reservation-{}.tmp", Uuid::new_v4()));
    let result = (|| {
        let mut file = OpenOptions::new()
            .write(true)
            .create_new(true)
            .open(&temporary)?;
        file.write_all(bytes)?;
        file.sync_all()?;
        drop(file);
        replace_file(&temporary, path)?;
        sync_parent(parent)?;
        Ok::<(), io::Error>(())
    })();
    if result.is_err() {
        let _ = fs::remove_file(&temporary);
    }
    result.map_err(ReservationError::Io)
}

#[cfg(not(windows))]
fn sync_parent(parent: &Path) -> io::Result<()> {
    File::open(parent)?.sync_all()
}

#[cfg(windows)]
fn sync_parent(_parent: &Path) -> io::Result<()> {
    // MoveFileExW with MOVEFILE_WRITE_THROUGH above provides the Windows durability barrier.
    Ok(())
}

#[cfg(not(windows))]
fn replace_file(source: &Path, destination: &Path) -> io::Result<()> {
    fs::rename(source, destination)
}

#[cfg(windows)]
fn replace_file(source: &Path, destination: &Path) -> io::Result<()> {
    use std::os::windows::ffi::OsStrExt;
    use windows_sys::Win32::Storage::FileSystem::{
        MOVEFILE_REPLACE_EXISTING, MOVEFILE_WRITE_THROUGH, MoveFileExW,
    };
    let wide = |path: &Path| {
        let mut value = path.as_os_str().encode_wide().collect::<Vec<_>>();
        value.push(0);
        value
    };
    let source = wide(source);
    let destination = wide(destination);
    if unsafe {
        MoveFileExW(
            source.as_ptr(),
            destination.as_ptr(),
            MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH,
        )
    } == 0
    {
        Err(io::Error::last_os_error())
    } else {
        Ok(())
    }
}

#[cfg(windows)]
fn windows_reparse(metadata: &fs::Metadata) -> bool {
    use std::os::windows::fs::MetadataExt;
    use windows_sys::Win32::Storage::FileSystem::FILE_ATTRIBUTE_REPARSE_POINT;
    metadata.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0
}

#[cfg(not(windows))]
fn windows_reparse(_: &fs::Metadata) -> bool {
    false
}

#[derive(Debug, Error)]
pub enum ReservationError {
    #[error("invalid durable reservation")]
    Invalid,
    #[error("durable reservation is owned by another run")]
    ForeignOwner {
        path: PathBuf,
        owner: Box<ReservationIdentity>,
    },
    #[error("multiple durable reservations match this resource")]
    AmbiguousOwners,
    #[error("durable reservation identity, profile or resource mismatch")]
    IdentityMismatch,
    #[error("durable reservation does not exist")]
    Missing,
    #[error("durable reservation is not active")]
    NotActive,
    #[error("durable reservation mutation is ambiguous and fails closed")]
    AmbiguousMutation,
    #[error("durable reservation path contains a reparse point")]
    ReparsePoint,
    #[error(transparent)]
    Io(#[from] io::Error),
    #[error(transparent)]
    Json(#[from] serde_json::Error),
}
