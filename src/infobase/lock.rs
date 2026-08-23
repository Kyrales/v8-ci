use fs2::FileExt;
use serde::Serialize;
use sha2::{Digest, Sha256};
use std::fs::{self, File, OpenOptions};
use std::io::{self, Write};
use std::path::{Path, PathBuf};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};
use thiserror::Error;
use tokio_util::sync::CancellationToken;
use uuid::Uuid;

#[derive(Clone, Debug, Eq, PartialEq)]
pub struct DatabaseLockKey {
    endpoint: String,
    file_name: String,
}

impl DatabaseLockKey {
    pub fn new(cluster_endpoint: &str, database_ref: &str) -> Result<Self, LockError> {
        let endpoint = cluster_endpoint.trim().to_ascii_lowercase();
        let database = database_ref.trim().to_owned();
        if endpoint.is_empty() || database.is_empty() {
            return Err(LockError::InvalidKey);
        }
        let mut digest = Sha256::new();
        digest.update((endpoint.len() as u64).to_le_bytes());
        digest.update(endpoint.as_bytes());
        digest.update((database.len() as u64).to_le_bytes());
        digest.update(database.as_bytes());
        let file_name = format!("{:x}", digest.finalize());
        Ok(Self {
            endpoint,
            file_name,
        })
    }

    pub fn file_name(&self) -> &str {
        &self.file_name
    }

    pub fn normalized_endpoint(&self) -> &str {
        &self.endpoint
    }
}

#[derive(Clone, Debug)]
pub struct LockOwner {
    pub run_id: String,
    pub host: String,
}

pub struct DatabaseLockLease {
    file: File,
    marker: PathBuf,
}

impl DatabaseLockLease {
    pub fn mark_dirty(&self, message: &str) -> Result<(), LockError> {
        atomic_write(&self.marker, message.as_bytes())
    }

    pub fn is_dirty(&self) -> bool {
        self.marker.is_file()
    }

    pub fn clear_dirty(&self) -> Result<(), LockError> {
        match fs::remove_file(&self.marker) {
            Ok(()) => Ok(()),
            Err(error) if error.kind() == io::ErrorKind::NotFound => Ok(()),
            Err(error) => Err(error.into()),
        }
    }

    pub fn unlock(&self) -> Result<(), LockError> {
        FileExt::unlock(&self.file).map_err(LockError::Io)
    }
}

impl Drop for DatabaseLockLease {
    fn drop(&mut self) {
        let _ = FileExt::unlock(&self.file);
    }
}

pub fn acquire(
    root: &Path,
    key: &DatabaseLockKey,
    owner: &LockOwner,
    timeout: Duration,
) -> Result<DatabaseLockLease, LockError> {
    acquire_inner(root, key, owner, timeout, None)
}

pub fn acquire_cancellable(
    root: &Path,
    key: &DatabaseLockKey,
    owner: &LockOwner,
    timeout: Duration,
    cancellation: &CancellationToken,
) -> Result<DatabaseLockLease, LockError> {
    acquire_inner(root, key, owner, timeout, Some(cancellation))
}

fn acquire_inner(
    root: &Path,
    key: &DatabaseLockKey,
    owner: &LockOwner,
    timeout: Duration,
    cancellation: Option<&CancellationToken>,
) -> Result<DatabaseLockLease, LockError> {
    fs::create_dir_all(root)?;
    let lock_path = root.join(format!("{}.lock", key.file_name));
    let file = OpenOptions::new()
        .read(true)
        .write(true)
        .create(true)
        .truncate(false)
        .open(&lock_path)?;
    let started = Instant::now();
    loop {
        if cancellation.is_some_and(CancellationToken::is_cancelled) {
            return Err(LockError::Cancelled);
        }
        match file.try_lock_exclusive() {
            Ok(()) => break,
            Err(error) if is_contention(&error) && started.elapsed() < timeout => {
                std::thread::sleep(Duration::from_millis(5));
            }
            Err(error) if is_contention(&error) => {
                return Err(LockError::Timeout {
                    key: key.file_name.clone(),
                });
            }
            Err(error) => return Err(error.into()),
        }
    }
    let metadata = OwnerMetadata {
        run_id: &owner.run_id,
        host: &owner.host,
        pid: std::process::id(),
        timestamp: SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap_or_default()
            .as_secs(),
    };
    let bytes = serde_json::to_vec_pretty(&metadata)?;
    atomic_write(&root.join(format!("{}.owner.json", key.file_name)), &bytes)?;
    Ok(DatabaseLockLease {
        file,
        marker: root.join(format!("{}.dirty", key.file_name)),
    })
}

pub fn verify_exclusive_semantics(root: &Path) -> Result<(), LockError> {
    fs::create_dir_all(root)?;
    let path = root.join(format!(".verify-{}.lock", Uuid::new_v4()));
    let first = OpenOptions::new()
        .read(true)
        .write(true)
        .create_new(true)
        .open(&path)?;
    let second = OpenOptions::new().read(true).write(true).open(&path)?;
    first.try_lock_exclusive()?;
    let result = second.try_lock_exclusive();
    let _ = FileExt::unlock(&first);
    let verified = match result {
        Err(error) if is_contention(&error) => Ok(()),
        Ok(()) => {
            let _ = FileExt::unlock(&second);
            Err(LockError::UnverifiedSemantics)
        }
        Err(error) => Err(error.into()),
    };
    drop(second);
    drop(first);
    let _ = fs::remove_file(path);
    verified
}

fn is_contention(error: &io::Error) -> bool {
    error.kind() == io::ErrorKind::WouldBlock || matches!(error.raw_os_error(), Some(32 | 33))
}

#[derive(Serialize)]
struct OwnerMetadata<'owner> {
    run_id: &'owner str,
    host: &'owner str,
    pid: u32,
    timestamp: u64,
}

fn atomic_write(path: &Path, bytes: &[u8]) -> Result<(), LockError> {
    let parent = path.parent().ok_or(LockError::InvalidRoot)?;
    fs::create_dir_all(parent)?;
    let temporary = parent.join(format!(".{}.tmp", Uuid::new_v4()));
    let result = (|| {
        let mut file = OpenOptions::new()
            .write(true)
            .create_new(true)
            .open(&temporary)?;
        file.write_all(bytes)?;
        file.sync_all()?;
        drop(file);
        fs::rename(&temporary, path)?;
        Ok::<(), io::Error>(())
    })();
    if result.is_err() {
        let _ = fs::remove_file(&temporary);
    }
    result.map_err(LockError::Io)
}

#[derive(Debug, Error)]
pub enum LockError {
    #[error("cluster endpoint and database Ref must be non-empty")]
    InvalidKey,
    #[error("lock root has no parent")]
    InvalidRoot,
    #[error("database lock timed out: {key}")]
    Timeout { key: String },
    #[error("database lock acquisition was cancelled")]
    Cancelled,
    #[error("shared filesystem exclusive-lock semantics are unverified")]
    UnverifiedSemantics,
    #[error("lock I/O failed: {0}")]
    Io(#[from] io::Error),
    #[error("lock metadata serialization failed: {0}")]
    Json(#[from] serde_json::Error),
}
