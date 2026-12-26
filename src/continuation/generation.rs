use fs2::FileExt;
use serde::{Deserialize, Serialize};
use std::fs::{self, File, OpenOptions};
use std::io::{self, Read, Write};
use std::path::{Path, PathBuf};
use std::time::{Duration, SystemTime, UNIX_EPOCH};
use thiserror::Error;
use uuid::Uuid;

const RECORD_FILE: &str = "generation.json";
const LOCK_FILE: &str = "generation.lock";

#[cfg(test)]
mod preflight_tests {
    use super::*;
    #[test]
    fn readonly_recovery_handles_legacy_export_and_pending_without_a_lock_file() {
        let root = tempfile::tempdir().unwrap();
        let mut record = GenerationStore::initialize(root.path()).unwrap();
        let store = GenerationStore::open(root.path()).unwrap();
        fs::remove_file(root.path().join(LOCK_FILE)).unwrap();
        for state in [
            GenerationState::Claimed,
            GenerationState::Executing,
            GenerationState::HandoffPending,
            GenerationState::Exported,
        ] {
            record.state = state;
            record.attempt_id = Some(AttemptId::new());
            record.pending_export_sha256 = Some("abc".into());
            record.pending_next_nonce = Some(Uuid::new_v4().to_string());
            record.lease_deadline_unix_ms = 0;
            let bytes = serde_json::to_vec(&record).unwrap();
            fs::write(root.path().join(RECORD_FILE), &bytes).unwrap();
            let (inspected, recovery) = store.inspect_recovery(100).unwrap();
            match state {
                GenerationState::Claimed => {
                    assert!(matches!(recovery, RecoveryAction::ResumeClaim { .. }))
                }
                GenerationState::Executing => {
                    assert!(matches!(recovery, RecoveryAction::ResumeJournal { .. }))
                }
                GenerationState::HandoffPending => {
                    assert!(matches!(recovery, RecoveryAction::ExportOnly { .. }))
                }
                GenerationState::Exported => {
                    assert_eq!(inspected.generation, record.generation + 1);
                    assert_eq!(inspected.nonce, record.pending_next_nonce.clone().unwrap());
                    assert_eq!(recovery, RecoveryAction::None);
                }
                _ => unreachable!(),
            }
            assert_eq!(fs::read(root.path().join(RECORD_FILE)).unwrap(), bytes);
            assert!(!root.path().join(LOCK_FILE).exists());
        }
        record.state = GenerationState::Executing;
        record.lease_deadline_unix_ms = 1000;
        fs::write(
            root.path().join(RECORD_FILE),
            serde_json::to_vec(&record).unwrap(),
        )
        .unwrap();
        assert!(matches!(
            store.inspect_recovery(100),
            Err(GenerationError::LeaseActive)
        ));
        assert!(!root.path().join(LOCK_FILE).exists());
    }
}

#[derive(Clone, Copy, Debug, Eq, PartialEq, Serialize, Deserialize)]
#[serde(transparent)]
pub struct AttemptId(Uuid);

impl AttemptId {
    pub fn new() -> Self {
        Self(Uuid::new_v4())
    }
}

impl Default for AttemptId {
    fn default() -> Self {
        Self::new()
    }
}

#[derive(Clone, Copy, Debug, Eq, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "kebab-case")]
pub enum GenerationState {
    Ready,
    Claimed,
    Executing,
    HandoffPending,
    Exported,
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct GenerationRecord {
    pub version: u8,
    pub generation: u64,
    pub nonce: String,
    pub state: GenerationState,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub attempt_id: Option<AttemptId>,
    #[serde(default)]
    pub lease_deadline_unix_ms: u128,
    #[serde(default)]
    pub journal_cursor: u64,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub pending_export_sha256: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub pending_next_nonce: Option<String>,
}

#[derive(Clone, Debug, Eq, PartialEq)]
pub struct GenerationLease {
    pub generation: u64,
    pub nonce: String,
    pub attempt_id: AttemptId,
    pub deadline_unix_ms: u128,
}

#[derive(Clone, Debug, Eq, PartialEq)]
pub enum RecoveryAction {
    None,
    ResumeClaim {
        attempt_id: AttemptId,
    },
    ResumeJournal {
        attempt_id: AttemptId,
        cursor: u64,
    },
    ExportOnly {
        attempt_id: AttemptId,
        pending_export_sha256: String,
    },
}

#[derive(Clone, Debug, Eq, PartialEq)]
pub struct GenerationClaim {
    pub lease: GenerationLease,
    pub action: RecoveryAction,
}

#[derive(Clone, Debug)]
pub struct GenerationStore {
    root: PathBuf,
}

impl GenerationStore {
    pub fn initialize(root: &Path) -> Result<GenerationRecord, GenerationError> {
        let store = Self::open(root)?;
        store.with_locked(|existing| {
            if let Some(existing) = existing {
                return Ok((existing.clone(), false));
            }
            Ok((
                GenerationRecord {
                    version: 1,
                    generation: 1,
                    nonce: Uuid::new_v4().to_string(),
                    state: GenerationState::Ready,
                    attempt_id: None,
                    lease_deadline_unix_ms: 0,
                    journal_cursor: 0,
                    pending_export_sha256: None,
                    pending_next_nonce: None,
                },
                true,
            ))
        })
    }

    pub fn open(root: &Path) -> Result<Self, GenerationError> {
        reject_reparse_chain(root)?;
        Ok(Self {
            root: root.canonicalize()?,
        })
    }

    pub fn record(&self) -> Result<GenerationRecord, GenerationError> {
        self.with_locked(|existing| Ok((existing.cloned().ok_or(GenerationError::Missing)?, false)))
    }

    pub(crate) fn inspect_record(&self) -> Result<GenerationRecord, GenerationError> {
        let path = self.root.join(RECORD_FILE);
        reject_reparse_chain(&path)?;
        let record = read_optional(&path)?.ok_or(GenerationError::Missing)?;
        if record.version != 1 || record.generation == 0 || Uuid::parse_str(&record.nonce).is_err()
        {
            return Err(GenerationError::Ambiguous);
        }
        Ok(record)
    }

    pub fn claim(
        &self,
        generation: u64,
        nonce: &str,
        lease: Duration,
    ) -> Result<GenerationLease, GenerationError> {
        if lease.is_zero() {
            return Err(GenerationError::InvalidTransition);
        }
        let attempt_id = AttemptId::new();
        let record = self.with_locked(|existing| {
            let mut existing = existing.cloned().ok_or(GenerationError::Missing)?;
            if existing.generation != generation
                || existing.nonce != nonce
                || existing.state != GenerationState::Ready
            {
                return Err(GenerationError::AlreadyClaimedOrStale);
            }
            existing.state = GenerationState::Claimed;
            existing.attempt_id = Some(attempt_id);
            existing.lease_deadline_unix_ms = now_ms().saturating_add(lease.as_millis());
            Ok((existing, true))
        })?;
        Ok(GenerationLease {
            generation,
            nonce: nonce.to_owned(),
            attempt_id,
            deadline_unix_ms: record.lease_deadline_unix_ms,
        })
    }

    pub fn claim_or_recover(
        &self,
        generation: u64,
        nonce: &str,
        lease: Duration,
        now_unix_ms: u128,
    ) -> Result<GenerationClaim, GenerationError> {
        match self.reconcile(now_unix_ms)? {
            RecoveryAction::None => {
                self.claim(generation, nonce, lease)
                    .map(|lease| GenerationClaim {
                        lease,
                        action: RecoveryAction::None,
                    })
            }
            action => {
                let record = self.record()?;
                if record.generation != generation || record.nonce != nonce {
                    return Err(GenerationError::AlreadyClaimedOrStale);
                }
                let attempt_id = match action {
                    RecoveryAction::ResumeClaim { attempt_id }
                    | RecoveryAction::ResumeJournal { attempt_id, .. }
                    | RecoveryAction::ExportOnly { attempt_id, .. } => attempt_id,
                    RecoveryAction::None => unreachable!("handled above"),
                };
                let recovered = self.recover_expired_attempt(attempt_id, lease, now_unix_ms)?;
                Ok(GenerationClaim {
                    lease: recovered,
                    action,
                })
            }
        }
    }

    pub fn mark_executing(
        &self,
        lease: &GenerationLease,
        journal_cursor: u64,
    ) -> Result<GenerationRecord, GenerationError> {
        self.transition(lease, GenerationState::Claimed, |record| {
            record.state = GenerationState::Executing;
            record.journal_cursor = journal_cursor;
            Ok(())
        })
    }

    // Called with the authoritative run lease held. This final segment wrote
    // no output handoff, so its original input remains the recovery frontier.
    pub(crate) fn reopen_failed_final_segment(
        &self,
        generation: u64,
    ) -> Result<(), GenerationError> {
        self.with_locked(|existing| {
            let mut record = existing.cloned().ok_or(GenerationError::Missing)?;
            if record.generation != generation {
                return Err(GenerationError::InvalidTransition);
            }
            match record.state {
                GenerationState::Ready => Ok((record, false)),
                GenerationState::Executing => {
                    record.state = GenerationState::Ready;
                    record.attempt_id = None;
                    record.lease_deadline_unix_ms = 0;
                    record.journal_cursor = 0;
                    Ok((record, true))
                }
                _ => Err(GenerationError::InvalidTransition),
            }
        })?;
        Ok(())
    }

    pub fn recover_expired_attempt(
        &self,
        attempt_id: AttemptId,
        lease: Duration,
        now_unix_ms: u128,
    ) -> Result<GenerationLease, GenerationError> {
        if lease.is_zero() {
            return Err(GenerationError::InvalidTransition);
        }
        let record = self.with_locked(|existing| {
            let mut existing = existing.cloned().ok_or(GenerationError::Missing)?;
            if existing.attempt_id != Some(attempt_id)
                || existing.lease_deadline_unix_ms > now_unix_ms
                || !matches!(
                    existing.state,
                    GenerationState::Claimed
                        | GenerationState::Executing
                        | GenerationState::HandoffPending
                )
            {
                return Err(GenerationError::InvalidTransition);
            }
            existing.lease_deadline_unix_ms = now_ms().saturating_add(lease.as_millis());
            Ok((existing, true))
        })?;
        Ok(GenerationLease {
            generation: record.generation,
            nonce: record.nonce,
            attempt_id,
            deadline_unix_ms: record.lease_deadline_unix_ms,
        })
    }

    pub fn advance_journal(
        &self,
        lease: &GenerationLease,
        journal_cursor: u64,
    ) -> Result<GenerationRecord, GenerationError> {
        self.transition(lease, GenerationState::Executing, |record| {
            if journal_cursor < record.journal_cursor {
                return Err(GenerationError::InvalidTransition);
            }
            record.journal_cursor = journal_cursor;
            Ok(())
        })
    }

    pub fn renew(
        &self,
        lease: &GenerationLease,
        duration: Duration,
    ) -> Result<GenerationLease, GenerationError> {
        if duration.is_zero() {
            return Err(GenerationError::InvalidTransition);
        }
        let record = self.with_locked(|existing| {
            let mut existing = existing.cloned().ok_or(GenerationError::Missing)?;
            if existing.generation != lease.generation
                || existing.nonce != lease.nonce
                || existing.attempt_id != Some(lease.attempt_id)
                || existing.lease_deadline_unix_ms < now_ms()
                || !matches!(
                    existing.state,
                    GenerationState::Claimed
                        | GenerationState::Executing
                        | GenerationState::HandoffPending
                )
            {
                return Err(GenerationError::InvalidTransition);
            }
            existing.lease_deadline_unix_ms = now_ms().saturating_add(duration.as_millis());
            Ok((existing, true))
        })?;
        Ok(GenerationLease {
            generation: record.generation,
            nonce: record.nonce,
            attempt_id: lease.attempt_id,
            deadline_unix_ms: record.lease_deadline_unix_ms,
        })
    }

    pub fn mark_handoff_pending(
        &self,
        lease: &GenerationLease,
        pending_export_sha256: String,
    ) -> Result<GenerationRecord, GenerationError> {
        if pending_export_sha256.len() != 64
            || !pending_export_sha256
                .bytes()
                .all(|byte| byte.is_ascii_hexdigit())
        {
            return Err(GenerationError::InvalidTransition);
        }
        self.transition(lease, GenerationState::Executing, |record| {
            record.state = GenerationState::HandoffPending;
            record.pending_export_sha256 = Some(pending_export_sha256);
            record.pending_next_nonce = Some(Uuid::new_v4().to_string());
            Ok(())
        })
    }

    pub fn mark_exported(
        &self,
        lease: &GenerationLease,
    ) -> Result<GenerationRecord, GenerationError> {
        self.transition(lease, GenerationState::HandoffPending, |record| {
            record.state = GenerationState::Exported;
            record.lease_deadline_unix_ms = 0;
            Ok(())
        })
    }

    pub fn complete_export(
        &self,
        lease: &GenerationLease,
    ) -> Result<GenerationRecord, GenerationError> {
        self.transition(lease, GenerationState::HandoffPending, |record| {
            advance_exported_record(record)
        })
    }

    pub fn next_ready(
        &self,
        exported_generation: u64,
    ) -> Result<GenerationRecord, GenerationError> {
        self.with_locked(|existing| {
            let mut existing = existing.cloned().ok_or(GenerationError::Missing)?;
            if existing.state != GenerationState::Exported
                || existing.generation != exported_generation
            {
                return Err(GenerationError::InvalidTransition);
            }
            advance_exported_record(&mut existing)?;
            Ok((existing, true))
        })
    }

    pub fn reconcile(&self, now_unix_ms: u128) -> Result<RecoveryAction, GenerationError> {
        let record = self.with_locked(|existing| {
            let mut existing = existing.cloned().ok_or(GenerationError::Missing)?;
            let changed = existing.state == GenerationState::Exported;
            if changed {
                advance_exported_record(&mut existing)?;
            }
            Ok((existing, changed))
        })?;
        recovery_action(&record, now_unix_ms)
    }

    pub(crate) fn inspect_recovery(
        &self,
        now_unix_ms: u128,
    ) -> Result<(GenerationRecord, RecoveryAction), GenerationError> {
        let mut record = self.inspect_record()?;
        if record.state == GenerationState::Exported {
            advance_exported_record(&mut record)?;
        }
        let action = recovery_action(&record, now_unix_ms)?;
        Ok((record, action))
    }

    fn transition(
        &self,
        lease: &GenerationLease,
        required: GenerationState,
        change: impl FnOnce(&mut GenerationRecord) -> Result<(), GenerationError>,
    ) -> Result<GenerationRecord, GenerationError> {
        self.with_locked(|existing| {
            let mut existing = existing.cloned().ok_or(GenerationError::Missing)?;
            if existing.generation != lease.generation
                || existing.nonce != lease.nonce
                || existing.attempt_id != Some(lease.attempt_id)
                || existing.state != required
                || existing.lease_deadline_unix_ms < now_ms()
            {
                return Err(GenerationError::InvalidTransition);
            }
            change(&mut existing)?;
            Ok((existing, true))
        })
    }

    fn with_locked(
        &self,
        transition: impl FnOnce(
            Option<&GenerationRecord>,
        ) -> Result<(GenerationRecord, bool), GenerationError>,
    ) -> Result<GenerationRecord, GenerationError> {
        let lock = open_nofollow(&self.root.join(LOCK_FILE), true)?;
        lock.lock_exclusive()?;
        let result = (|| {
            let path = self.root.join(RECORD_FILE);
            let existing = read_optional(&path)?;
            let (next, changed) = transition(existing.as_ref())?;
            if changed {
                atomic_write(&path, &serde_json::to_vec_pretty(&next)?)?;
            }
            Ok(next)
        })();
        let _ = FileExt::unlock(&lock);
        result
    }
}

fn recovery_action(
    record: &GenerationRecord,
    now_unix_ms: u128,
) -> Result<RecoveryAction, GenerationError> {
    if record.lease_deadline_unix_ms > now_unix_ms
        && matches!(
            record.state,
            GenerationState::Claimed | GenerationState::Executing | GenerationState::HandoffPending
        )
    {
        return Err(GenerationError::LeaseActive);
    }
    let action = match record.state {
        GenerationState::Ready => RecoveryAction::None,
        GenerationState::Claimed => RecoveryAction::ResumeClaim {
            attempt_id: record.attempt_id.ok_or(GenerationError::Ambiguous)?,
        },
        GenerationState::Executing => RecoveryAction::ResumeJournal {
            attempt_id: record.attempt_id.ok_or(GenerationError::Ambiguous)?,
            cursor: record.journal_cursor,
        },
        GenerationState::HandoffPending => RecoveryAction::ExportOnly {
            attempt_id: record.attempt_id.ok_or(GenerationError::Ambiguous)?,
            pending_export_sha256: record
                .pending_export_sha256
                .clone()
                .ok_or(GenerationError::Ambiguous)?,
        },
        GenerationState::Exported => unreachable!("legacy export was advanced above"),
    };
    Ok(action)
}

fn advance_exported_record(record: &mut GenerationRecord) -> Result<(), GenerationError> {
    record.generation = record
        .generation
        .checked_add(1)
        .ok_or(GenerationError::InvalidTransition)?;
    record.nonce = record
        .pending_next_nonce
        .take()
        .ok_or(GenerationError::Ambiguous)?;
    record.state = GenerationState::Ready;
    record.attempt_id = None;
    record.lease_deadline_unix_ms = 0;
    record.journal_cursor = 0;
    record.pending_export_sha256 = None;
    Ok(())
}

fn now_ms() -> u128 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_millis()
}

fn reject_reparse_chain(path: &Path) -> Result<(), GenerationError> {
    if !path.is_absolute() {
        return Err(GenerationError::InvalidPath);
    }
    let mut current = PathBuf::new();
    for component in path.components() {
        current.push(component);
        if current.parent().is_none() {
            continue;
        }
        let metadata = fs::symlink_metadata(&current)?;
        if metadata.file_type().is_symlink() || windows_reparse(&metadata) {
            return Err(GenerationError::InvalidPath);
        }
    }
    Ok(())
}

fn open_nofollow(path: &Path, create: bool) -> Result<File, GenerationError> {
    let mut options = OpenOptions::new();
    options
        .read(true)
        .write(create)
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
    Ok(options.open(path)?)
}

fn read_optional(path: &Path) -> Result<Option<GenerationRecord>, GenerationError> {
    let mut file = match open_nofollow(path, false) {
        Ok(file) => file,
        Err(GenerationError::Io(error)) if error.kind() == io::ErrorKind::NotFound => {
            return Ok(None);
        }
        Err(error) => return Err(error),
    };
    if file.metadata()?.len() > 64 * 1024 {
        return Err(GenerationError::Ambiguous);
    }
    let mut bytes = Vec::new();
    file.read_to_end(&mut bytes)?;
    Ok(Some(serde_json::from_slice(&bytes)?))
}

fn atomic_write(path: &Path, bytes: &[u8]) -> Result<(), GenerationError> {
    let parent = path.parent().ok_or(GenerationError::InvalidPath)?;
    let temporary = parent.join(format!(".generation-{}.tmp", Uuid::new_v4()));
    let result = (|| {
        let mut file = OpenOptions::new()
            .write(true)
            .create_new(true)
            .open(&temporary)?;
        file.write_all(bytes)?;
        file.sync_all()?;
        drop(file);
        replace_file(&temporary, path)?;
        #[cfg(unix)]
        File::open(parent)?.sync_all()?;
        Ok::<(), io::Error>(())
    })();
    if result.is_err() {
        let _ = fs::remove_file(&temporary);
    }
    result.map_err(GenerationError::Io)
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
pub enum GenerationError {
    #[error("generation state does not exist")]
    Missing,
    #[error("generation is stale, replayed or already claimed")]
    AlreadyClaimedOrStale,
    #[error("invalid or backward generation transition")]
    InvalidTransition,
    #[error("generation process lease is still active")]
    LeaseActive,
    #[error("generation recovery state is ambiguous")]
    Ambiguous,
    #[error("invalid generation state path")]
    InvalidPath,
    #[error(transparent)]
    Io(#[from] io::Error),
    #[error(transparent)]
    Json(#[from] serde_json::Error),
}
