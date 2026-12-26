use fs2::FileExt;
use serde::Serialize;
use sha2::{Digest, Sha256};
use std::fs::{self, File, Metadata, OpenOptions};
use std::io::{self, Read, Write};
use std::path::{Path, PathBuf};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};
use thiserror::Error;
use tokio_util::sync::CancellationToken;
use uuid::Uuid;

#[cfg(unix)]
const SHARED_FILE_MODE: u32 = 0o660;

#[derive(Clone, Copy, Debug, Default, Eq, PartialEq)]
pub enum LockAccessMode {
    #[default]
    Private,
    Shared,
}

#[derive(Clone, Debug, Eq, PartialEq)]
pub struct DatabaseLockKey {
    endpoint: String,
    file_name: String,
}

impl DatabaseLockKey {
    pub fn new(cluster_endpoint: &str, database_ref: &str) -> Result<Self, LockError> {
        let endpoint = Self::normalize_endpoint(cluster_endpoint)?;
        let database = database_ref.trim().to_owned();
        if database.is_empty() {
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

    pub(crate) fn normalize_endpoint(cluster_endpoint: &str) -> Result<String, LockError> {
        let endpoint = cluster_endpoint.trim().to_ascii_lowercase();
        if endpoint.is_empty() {
            return Err(LockError::InvalidKey);
        }
        Ok(endpoint)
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

#[derive(Debug)]
pub struct DatabaseLockLease {
    file: File,
    lock_path: PathBuf,
    marker: PathBuf,
    mode: LockAccessMode,
}

impl DatabaseLockLease {
    pub fn mark_dirty(&self, message: &str) -> Result<(), LockError> {
        atomic_write(&self.marker, message.as_bytes(), self.mode)
    }

    pub(crate) fn read_dirty(&self, limit: u64) -> Result<Option<Vec<u8>>, LockError> {
        if !self.is_dirty()? {
            return Ok(None);
        }
        let file = open_nofollow_existing(&self.marker, true, false)
            .map_err(|error| io_err("open dirty marker", &self.marker, error))?;
        let mut bytes = Vec::new();
        file.take(limit.saturating_add(1))
            .read_to_end(&mut bytes)
            .map_err(|error| io_err("read dirty marker", &self.marker, error))?;
        if bytes.len() as u64 > limit {
            return Err(io_err(
                "read dirty marker",
                &self.marker,
                io::ErrorKind::InvalidData.into(),
            ));
        }
        Ok(Some(bytes))
    }

    pub fn is_dirty(&self) -> Result<bool, LockError> {
        if self.mode == LockAccessMode::Shared {
            return ensure_optional_existing_shared_file(
                &self.marker,
                "inspect dirty marker",
                false,
                true,
            );
        }
        let metadata = match fs::symlink_metadata(&self.marker) {
            Ok(metadata) => metadata,
            Err(error) if error.kind() == io::ErrorKind::NotFound => return Ok(false),
            Err(error) => return Err(io_err("inspect dirty marker", &self.marker, error)),
        };
        ensure_regular_non_symlink(&self.marker, "inspect dirty marker", &metadata)?;
        Ok(true)
    }

    pub fn clear_dirty(&self) -> Result<(), LockError> {
        if self.mode == LockAccessMode::Shared
            && !ensure_optional_existing_shared_file(
                &self.marker,
                "clear dirty marker",
                true,
                true,
            )?
        {
            return Ok(());
        }
        match fs::remove_file(&self.marker) {
            Ok(()) => Ok(()),
            Err(error) if error.kind() == io::ErrorKind::NotFound => Ok(()),
            Err(error) => Err(io_err("remove dirty marker", &self.marker, error)),
        }
    }

    pub fn unlock(&self) -> Result<(), LockError> {
        FileExt::unlock(&self.file)
            .map_err(|error| io_err("unlock database lock", &self.lock_path, error))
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
    acquire_with_mode(
        root,
        key,
        owner,
        timeout,
        None,
        LockAccessMode::Private,
    )
}

pub fn acquire_cancellable(
    root: &Path,
    key: &DatabaseLockKey,
    owner: &LockOwner,
    timeout: Duration,
    cancellation: &CancellationToken,
) -> Result<DatabaseLockLease, LockError> {
    acquire_with_mode(
        root,
        key,
        owner,
        timeout,
        Some(cancellation),
        LockAccessMode::Private,
    )
}

pub fn acquire_with_mode(
    root: &Path,
    key: &DatabaseLockKey,
    owner: &LockOwner,
    timeout: Duration,
    cancellation: Option<&CancellationToken>,
    mode: LockAccessMode,
) -> Result<DatabaseLockLease, LockError> {
    if mode == LockAccessMode::Shared {
        inspect_shared_lock_dir(root)?;
    } else {
        fs::create_dir_all(root).map_err(|error| io_err("create lock directory", root, error))?;
    }
    let lock_path = root.join(format!("{}.lock", key.file_name));
    let file = open_lock_file(&lock_path, mode)?;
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
            Err(error) => return Err(io_err("acquire exclusive lock", &lock_path, error)),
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
    atomic_write(
        &root.join(format!("{}.owner.json", key.file_name)),
        &bytes,
        mode,
    )?;
    Ok(DatabaseLockLease {
        file,
        lock_path,
        marker: root.join(format!("{}.dirty", key.file_name)),
        mode,
    })
}

pub fn verify_exclusive_semantics(root: &Path) -> Result<(), LockError> {
    verify_exclusive_semantics_with_mode(root, LockAccessMode::Private)
}

pub fn verify_exclusive_semantics_with_mode(
    root: &Path,
    mode: LockAccessMode,
) -> Result<(), LockError> {
    if mode == LockAccessMode::Shared {
        inspect_shared_lock_dir(root)?;
    } else {
        fs::create_dir_all(root).map_err(|error| io_err("create lock directory", root, error))?;
    }
    let path = root.join(format!(".verify-{}.lock", Uuid::new_v4()));
    let first = open_verify_lock_file(&path, mode)?;
    let second = open_second_verify_lock_file(&path, &first, mode)?;
    first
        .try_lock_exclusive()
        .map_err(|error| io_err("acquire verification lock", &path, error))?;
    let result = second.try_lock_exclusive();
    let _ = FileExt::unlock(&first);
    let verified = match result {
        Err(error) if is_contention(&error) => Ok(()),
        Ok(()) => {
            let _ = FileExt::unlock(&second);
            Err(LockError::UnverifiedSemantics)
        }
        Err(error) => Err(io_err("probe exclusive lock contention", &path, error)),
    };
    drop(second);
    drop(first);
    match fs::remove_file(&path) {
        Ok(()) => verified,
        Err(error) if error.kind() == io::ErrorKind::NotFound => verified,
        Err(error) => {
            if verified.is_ok() && mode == LockAccessMode::Shared {
                Err(io_err("remove verification lock", &path, error))
            } else {
                verified
            }
        }
    }
}

fn open_lock_file(lock_path: &Path, mode: LockAccessMode) -> Result<File, LockError> {
    if mode == LockAccessMode::Private {
        return OpenOptions::new()
            .read(true)
            .write(true)
            .create(true)
            .truncate(false)
            .open(lock_path)
            .map_err(|error| io_err("open lock file", lock_path, error));
    }

    #[cfg(unix)]
    {
        match open_existing_shared_file(lock_path, "open shared lock file", true, true) {
            Ok(file) => return Ok(file),
            Err(LockError::Io { source, .. }) if source.kind() == io::ErrorKind::NotFound => {}
            Err(error) => return Err(error),
        }

        let parent = lock_path.parent().ok_or(LockError::InvalidRoot)?;
        let temporary = parent.join(format!(".{}.lock.tmp", Uuid::new_v4()));
        let file = open_nofollow_create_new(&temporary, true)
            .map_err(|error| io_err("create shared lock file", &temporary, error))?;
        if let Err(error) = finalize_new_shared_file(&temporary, "create shared lock file", &file) {
            drop(file);
            let _ = fs::remove_file(&temporary);
            return Err(error);
        }
        let link_result = fs::hard_link(&temporary, lock_path);
        let remove_result = fs::remove_file(&temporary);
        match link_result {
            Ok(()) => match remove_result {
                Ok(()) => Ok(file),
                Err(error) if error.kind() == io::ErrorKind::NotFound => Ok(file),
                Err(error) => Err(io_err("remove temporary shared lock file", &temporary, error)),
            },
            Err(error) if error.kind() == io::ErrorKind::AlreadyExists => {
                drop(file);
                open_existing_shared_file(lock_path, "open shared lock file", true, true)
            }
            Err(error) => Err(io_err("publish shared lock file", lock_path, error)),
        }
    }

    #[cfg(not(unix))]
    {
        match open_nofollow_create_new(lock_path, true) {
            Ok(file) => {
                finalize_new_shared_file(lock_path, "create shared lock file", &file)?;
                Ok(file)
            }
            Err(error) if error.kind() == io::ErrorKind::AlreadyExists => {
                open_existing_shared_file(lock_path, "open shared lock file", true, true)
            }
            Err(error) => Err(io_err("create shared lock file", lock_path, error)),
        }
    }
}

fn open_verify_lock_file(path: &Path, mode: LockAccessMode) -> Result<File, LockError> {
    let mut options = OpenOptions::new();
    options.read(true).write(true).create_new(true);
    if mode == LockAccessMode::Shared {
        apply_nofollow_flags(&mut options, false);
    }
    let file = options
        .open(path)
        .map_err(|error| io_err("create verification lock", path, error))?;
    if mode == LockAccessMode::Shared {
        finalize_new_shared_file(path, "create verification lock", &file)?;
    }
    Ok(file)
}

fn open_second_verify_lock_file(
    path: &Path,
    first: &File,
    mode: LockAccessMode,
) -> Result<File, LockError> {
    if mode == LockAccessMode::Private {
        return OpenOptions::new()
            .read(true)
            .write(true)
            .open(path)
            .map_err(|error| io_err("open verification lock", path, error));
    }

    let expected_meta = first
        .metadata()
        .map_err(|error| io_err("inspect verification lock", path, error))?;
    let second = open_nofollow_existing(path, true, true)
        .map_err(|error| io_err("open verification lock", path, error))?;
    verify_opened_file_matches(
        path,
        "open verification lock",
        &second,
        &expected_meta,
        mode,
    )?;
    Ok(second)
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

fn atomic_write(path: &Path, bytes: &[u8], mode: LockAccessMode) -> Result<(), LockError> {
    let parent = path.parent().ok_or(LockError::InvalidRoot)?;
    fs::create_dir_all(parent).map_err(|error| io_err("create lock directory", parent, error))?;
    if mode == LockAccessMode::Shared {
        ensure_optional_existing_shared_file(path, "prepare shared target", true, true)?;
    }
    let temporary = parent.join(format!(".{}.tmp", Uuid::new_v4()));
    let result = (|| {
        let mut file = if mode == LockAccessMode::Shared {
            let file = open_nofollow_create_new(&temporary, false)
                .map_err(|error| io_err("create shared temporary file", &temporary, error))?;
            finalize_new_shared_file(&temporary, "create shared temporary file", &file)?;
            file
        } else {
            OpenOptions::new()
                .write(true)
                .create_new(true)
                .open(&temporary)
                .map_err(|error| io_err("create temporary file", &temporary, error))?
        };
        file.write_all(bytes)
            .map_err(|error| io_err("write temporary file", &temporary, error))?;
        file.sync_all()
            .map_err(|error| io_err("sync temporary file", &temporary, error))?;
        drop(file);
        if mode == LockAccessMode::Shared {
            ensure_optional_existing_shared_file(
                path,
                "verify shared target before rename",
                true,
                true,
            )?;
        }
        fs::rename(&temporary, path)
            .map_err(|error| io_err("publish protocol file", path, error))?;
        Ok::<(), LockError>(())
    })();
    if result.is_err() {
        let _ = fs::remove_file(&temporary);
    }
    result
}

const ATOMIC_REPLACEMENT_ATTEMPTS: usize = 3;

fn ensure_optional_existing_shared_file(
    path: &Path,
    operation: &'static str,
    write: bool,
    allow_atomic_replacement: bool,
) -> Result<bool, LockError> {
    let max_attempts = if allow_atomic_replacement {
        ATOMIC_REPLACEMENT_ATTEMPTS
    } else {
        1
    };
    for attempt in 0..max_attempts {
        match fs::symlink_metadata(path) {
            Ok(metadata) => {
                ensure_regular_non_symlink(path, operation, &metadata)?;
                validate_shared_existing_permissions(path, operation, &metadata)?;
                match open_nofollow_existing(path, true, write) {
                    Ok(file) => {
                        match verify_opened_file_matches(
                            path,
                            operation,
                            &file,
                            &metadata,
                            LockAccessMode::Shared,
                        ) {
                            Ok(()) => return Ok(true),
                            Err(LockError::UnsafeObject { reason, .. })
                                if allow_atomic_replacement
                                    && attempt + 1 < max_attempts
                                    && reason
                                        == "protocol object changed between inspection and open" =>
                            {
                                continue;
                            }
                            Err(error) => return Err(error),
                        }
                    }
                    Err(error) if error.kind() == io::ErrorKind::NotFound => return Ok(false),
                    Err(error) => return Err(io_err(operation, path, error)),
                }
            }
            Err(error) if error.kind() == io::ErrorKind::NotFound => return Ok(false),
            Err(error) => return Err(io_err(operation, path, error)),
        }
    }
    unreachable!("max_attempts is always >= 1")
}

fn open_existing_shared_file(
    path: &Path,
    operation: &'static str,
    read: bool,
    write: bool,
) -> Result<File, LockError> {
    let metadata = fs::symlink_metadata(path).map_err(|error| io_err(operation, path, error))?;
    ensure_regular_non_symlink(path, operation, &metadata)?;
    validate_shared_existing_permissions(path, operation, &metadata)?;
    let file = open_nofollow_existing(path, read, write)
        .map_err(|error| io_err(operation, path, error))?;
    verify_opened_file_matches(path, operation, &file, &metadata, LockAccessMode::Shared)?;
    Ok(file)
}

fn open_nofollow_create_new(path: &Path, read: bool) -> io::Result<File> {
    let mut options = OpenOptions::new();
    options.read(read).write(true).create_new(true);
    apply_nofollow_flags(&mut options, false);
    options.open(path)
}

fn open_nofollow_existing(path: &Path, read: bool, write: bool) -> io::Result<File> {
    let mut options = OpenOptions::new();
    options.read(read).write(write);
    apply_nofollow_flags(&mut options, true);
    options.open(path)
}

fn apply_nofollow_flags(options: &mut OpenOptions, nonblock_on_unix: bool) {
    #[cfg(unix)]
    {
        use std::os::unix::fs::OpenOptionsExt;
        let flags = if nonblock_on_unix {
            libc::O_NOFOLLOW | libc::O_NONBLOCK
        } else {
            libc::O_NOFOLLOW
        };
        options.custom_flags(flags);
    }
    #[cfg(windows)]
    {
        let _ = nonblock_on_unix;
        use std::os::windows::fs::OpenOptionsExt;
        use windows_sys::Win32::Storage::FileSystem::FILE_FLAG_OPEN_REPARSE_POINT;
        options.custom_flags(FILE_FLAG_OPEN_REPARSE_POINT);
    }
}

fn finalize_new_shared_file(
    path: &Path,
    operation: &'static str,
    file: &File,
) -> Result<(), LockError> {
    let metadata = file
        .metadata()
        .map_err(|error| io_err(operation, path, error))?;
    ensure_regular_non_symlink(path, operation, &metadata)?;
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        file.set_permissions(fs::Permissions::from_mode(SHARED_FILE_MODE))
            .map_err(|error| io_err(operation, path, error))?;
        let updated = file
            .metadata()
            .map_err(|error| io_err(operation, path, error))?;
        let mode = updated.permissions().mode() & 0o777;
        if mode != SHARED_FILE_MODE {
            return Err(LockError::IncompatiblePermissions {
                operation,
                path: path.to_path_buf(),
                reason: format!("expected mode 0660 after creation, got {:04o}", mode),
            });
        }
    }
    Ok(())
}

fn verify_opened_file_matches(
    path: &Path,
    operation: &'static str,
    file: &File,
    expected: &Metadata,
    mode: LockAccessMode,
) -> Result<(), LockError> {
    let actual = file
        .metadata()
        .map_err(|error| io_err(operation, path, error))?;
    ensure_regular_non_symlink(path, operation, &actual)?;
    if mode == LockAccessMode::Shared {
        validate_shared_existing_permissions(path, operation, &actual)?;
    }
    #[cfg(unix)]
    {
        use std::os::unix::fs::MetadataExt;
        if actual.dev() != expected.dev() || actual.ino() != expected.ino() {
            return Err(LockError::UnsafeObject {
                operation,
                path: path.to_path_buf(),
                reason: "protocol object changed between inspection and open".into(),
            });
        }
    }
    #[cfg(not(unix))]
    {
        let _ = expected;
    }
    Ok(())
}

fn ensure_regular_non_symlink(
    path: &Path,
    operation: &'static str,
    metadata: &Metadata,
) -> Result<(), LockError> {
    if metadata.file_type().is_symlink() || windows_reparse(metadata) {
        return Err(LockError::UnsafeObject {
            operation,
            path: path.to_path_buf(),
            reason: "symbolic links and reparse points are not allowed".into(),
        });
    }
    if !metadata.is_file() {
        return Err(LockError::UnsafeObject {
            operation,
            path: path.to_path_buf(),
            reason: "expected a regular file".into(),
        });
    }
    Ok(())
}

pub fn inspect_shared_lock_dir(root: &Path) -> Result<(), LockError> {
    #[cfg(unix)]
    if !root.is_absolute() {
        return Err(io_err(
            "validate shared lock root",
            root,
            io::Error::new(
                io::ErrorKind::InvalidInput,
                "shared lock root must be an absolute path",
            ),
        ));
    }
    let metadata = fs::symlink_metadata(root)
        .map_err(|error| io_err("inspect shared lock root", root, error))?;
    if metadata.file_type().is_symlink() || windows_reparse(&metadata) {
        return Err(LockError::UnsafeObject {
            operation: "inspect shared lock root",
            path: root.to_path_buf(),
            reason: "shared lock root must not be a symbolic link".into(),
        });
    }
    if !metadata.is_dir() {
        return Err(LockError::UnsafeObject {
            operation: "inspect shared lock root",
            path: root.to_path_buf(),
            reason: "shared lock root must be a directory".into(),
        });
    }
    #[cfg(unix)]
    {
        use std::ffi::CString;
        use std::os::unix::ffi::OsStrExt;
        use std::os::unix::fs::{MetadataExt, PermissionsExt};

        let mode = metadata.permissions().mode() & 0o7777;
        if (mode & 0o007) != 0 {
            return Err(LockError::IncompatiblePermissions {
                operation: "inspect shared lock root",
                path: root.to_path_buf(),
                reason: format!(
                    "shared lock directory must not grant permissions to others (got {:04o})",
                    mode
                ),
            });
        }
        if (mode & 0o070) != 0 {
            if (mode & 0o2000) == 0 {
                return Err(LockError::IncompatiblePermissions {
                    operation: "inspect shared lock root",
                    path: root.to_path_buf(),
                    reason: format!(
                        "group-shared lock directory requires setgid (2770), got {:04o}",
                        mode
                    ),
                });
            }
            if (mode & 0o070) != 0o070 {
                return Err(LockError::IncompatiblePermissions {
                    operation: "inspect shared lock root",
                    path: root.to_path_buf(),
                    reason: format!(
                        "group-shared lock directory requires group rwx (2770), got {:04o}",
                        mode
                    ),
                });
            }
            if (mode & 0o1000) != 0 {
                return Err(LockError::IncompatiblePermissions {
                    operation: "inspect shared lock root",
                    path: root.to_path_buf(),
                    reason: format!(
                        "group-shared lock directory must not set sticky bit (got {:04o})",
                        mode
                    ),
                });
            }
            if mode != 0o2770 {
                return Err(LockError::IncompatiblePermissions {
                    operation: "inspect shared lock root",
                    path: root.to_path_buf(),
                    reason: format!(
                        "group-shared lock directory requires exact mode 2770, got {:04o}",
                        mode
                    ),
                });
            }
        } else {
            if mode != 0o700 {
                return Err(LockError::IncompatiblePermissions {
                    operation: "inspect shared lock root",
                    path: root.to_path_buf(),
                    reason: format!(
                        "single-user shared lock directory requires mode 0700, got {:04o}",
                        mode
                    ),
                });
            }
            let euid = unsafe { libc::geteuid() };
            if metadata.uid() != euid {
                return Err(LockError::IncompatiblePermissions {
                    operation: "inspect shared lock root",
                    path: root.to_path_buf(),
                    reason: "single-user shared lock directory must be owned by the current user"
                        .into(),
                });
            }
        }
        let c_path = CString::new(root.as_os_str().as_bytes()).map_err(|_| {
            io_err(
                "inspect shared lock root",
                root,
                io::Error::new(
                    io::ErrorKind::InvalidInput,
                    "shared lock root contains NUL byte",
                ),
            )
        })?;
        let rc = unsafe { libc::access(c_path.as_ptr(), libc::R_OK | libc::W_OK | libc::X_OK) };
        if rc != 0 {
            return Err(io_err(
                "access shared lock root",
                root,
                io::Error::last_os_error(),
            ));
        }
    }
    Ok(())
}

pub fn inspect_shared_protocol_files(root: &Path) -> Result<(), LockError> {
    inspect_shared_lock_dir(root)?;
    let entries =
        fs::read_dir(root).map_err(|error| io_err("scan shared lock directory", root, error))?;
    for entry in entries {
        let entry = entry.map_err(|error| io_err("scan shared lock directory", root, error))?;
        let file_name = entry.file_name();
        let Some(name) = file_name.to_str() else {
            continue;
        };
        if name.starts_with('.') {
            continue;
        }
        if name.ends_with(".lock") || name.ends_with(".owner.json") || name.ends_with(".dirty") {
            let allow_atomic_replacement = !name.ends_with(".lock");
            let _ = ensure_optional_existing_shared_file(
                &entry.path(),
                "inspect shared protocol file",
                true,
                allow_atomic_replacement,
            )?;
        }
    }
    Ok(())
}

fn validate_shared_existing_permissions(
    path: &Path,
    operation: &'static str,
    metadata: &Metadata,
) -> Result<(), LockError> {
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        let mode = metadata.permissions().mode() & 0o777;
        if (mode & SHARED_FILE_MODE) != SHARED_FILE_MODE || (mode & 0o007) != 0 {
            return Err(LockError::IncompatiblePermissions {
                operation,
                path: path.to_path_buf(),
                reason: format!(
                    "shared protocol file requires group rw (0660) and no others access, got {:04o}",
                    mode
                ),
            });
        }
    }
    #[cfg(not(unix))]
    {
        let _ = (path, operation, metadata);
    }
    Ok(())
}

#[cfg(windows)]
fn windows_reparse(metadata: &Metadata) -> bool {
    use std::os::windows::fs::MetadataExt;
    use windows_sys::Win32::Storage::FileSystem::FILE_ATTRIBUTE_REPARSE_POINT;
    metadata.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0
}

#[cfg(not(windows))]
fn windows_reparse(_metadata: &Metadata) -> bool {
    false
}

fn io_err(operation: &'static str, path: &Path, source: io::Error) -> LockError {
    LockError::Io {
        operation,
        path: path.to_path_buf(),
        source,
    }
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
    #[error("lock {operation} failed for {path}: {source}")]
    Io {
        operation: &'static str,
        path: PathBuf,
        #[source]
        source: io::Error,
    },
    #[error("unsafe lock {operation} object at {path}: {reason}")]
    UnsafeObject {
        operation: &'static str,
        path: PathBuf,
        reason: String,
    },
    #[error("incompatible permissions for {operation} at {path}: {reason}")]
    IncompatiblePermissions {
        operation: &'static str,
        path: PathBuf,
        reason: String,
    },
    #[error("lock metadata serialization failed: {0}")]
    Json(#[from] serde_json::Error),
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::fs;

    fn test_key() -> DatabaseLockKey {
        DatabaseLockKey::new("tcp://1c-server:1541", "ProdBase").expect("valid key")
    }

    fn test_owner() -> LockOwner {
        LockOwner {
            run_id: "run-1".into(),
            host: "ci-host".into(),
        }
    }

    #[test]
    fn shared_protocol_creates_0660_files_under_umask_0077() {
        #[cfg(unix)]
        {
            const CHILD_ENV: &str = "V8_CI_LOCK_TEST_SHARED_UMASK_CHILD";
            if std::env::var_os(CHILD_ENV).is_some() {
                use std::os::unix::fs::PermissionsExt;

                unsafe {
                    libc::umask(0o077);
                }
                let temp = tempfile::tempdir().expect("tempdir");
                let root = temp.path().join("shared-locks");
                prepare_shared_test_dir(&root);
                let foreign_verify = root.join(".verify-foreign.lock");
                fs::write(&foreign_verify, b"keep").expect("write foreign verify");

                verify_exclusive_semantics_with_mode(&root, LockAccessMode::Shared)
                    .expect("verify exclusive semantics");
                assert!(
                    foreign_verify.exists(),
                    "foreign verify lock must not be removed"
                );
                let remaining_verify: Vec<_> = fs::read_dir(&root)
                    .expect("read_dir")
                    .filter_map(|entry| entry.ok())
                    .filter(|entry| {
                        entry
                            .file_name()
                            .to_string_lossy()
                            .starts_with(".verify-")
                    })
                    .collect();
                assert_eq!(remaining_verify.len(), 1);

                let probe_path = root.join(".verify-probe.lock");
                let probe_file = open_verify_lock_file(&probe_path, LockAccessMode::Shared)
                    .expect("open verify lock file");
                let probe_mode = probe_file
                    .metadata()
                    .expect("probe metadata")
                    .permissions()
                    .mode()
                    & 0o777;
                assert_eq!(probe_mode, 0o660);
                drop(probe_file);
                let _ = fs::remove_file(&probe_path);

                let key = test_key();
                let lease = acquire_with_mode(
                    &root,
                    &key,
                    &test_owner(),
                    Duration::from_secs(1),
                    None,
                    LockAccessMode::Shared,
                )
                .expect("acquire shared lock");
                lease.mark_dirty("dirty reason").expect("mark dirty");
                assert!(lease.is_dirty().expect("is_dirty"));

                for suffix in ["lock", "owner.json", "dirty"] {
                    let path = root.join(format!("{}.{}", key.file_name(), suffix));
                    let mode = fs::symlink_metadata(&path)
                        .expect("protocol file metadata")
                        .permissions()
                        .mode()
                        & 0o777;
                    assert_eq!(
                        mode,
                        0o660,
                        "expected 0660 for {}, got {:o}",
                        path.display(),
                        mode
                    );
                }

                let current_umask = unsafe { libc::umask(0o077) };
                unsafe {
                    libc::umask(current_umask);
                }
                assert_eq!(current_umask, 0o077, "process umask must remain 0077");
                return;
            }

            let exe = std::env::current_exe().expect("current_exe");
            let output = std::process::Command::new(exe)
                .args([
                    "--exact",
                    "infobase::lock::tests::shared_protocol_creates_0660_files_under_umask_0077",
                    "--nocapture",
                ])
                .env(CHILD_ENV, "1")
                .output()
                .expect("spawn isolated umask child");
            assert!(
                output.status.success(),
                "child failed:\nstdout:\n{}\nstderr:\n{}",
                String::from_utf8_lossy(&output.stdout),
                String::from_utf8_lossy(&output.stderr)
            );
        }

        #[cfg(not(unix))]
        {
            let temp = tempfile::tempdir().expect("tempdir");
            let root = temp.path().join("shared-locks");
            prepare_shared_test_dir(&root);
            verify_exclusive_semantics_with_mode(&root, LockAccessMode::Shared)
                .expect("verify exclusive semantics");
            let key = test_key();
            let lease = acquire_with_mode(
                &root,
                &key,
                &test_owner(),
                Duration::from_secs(1),
                None,
                LockAccessMode::Shared,
            )
            .expect("acquire shared lock");
            assert!(!lease.is_dirty().expect("is_dirty false"));
            lease.mark_dirty("dirty reason").expect("mark dirty");
            assert!(lease.is_dirty().expect("is_dirty true"));
            lease.clear_dirty().expect("clear dirty");
            assert!(!lease.is_dirty().expect("is_dirty cleared"));
        }
    }

    #[test]
    fn shared_protocol_reuses_foreign_group_lock_without_chmod() {
        let temp = tempfile::tempdir().expect("tempdir");
        let root = temp.path().join("shared-locks");
        prepare_shared_test_dir(&root);
        let key = test_key();
        let lock_path = root.join(format!("{}.lock", key.file_name()));
        fs::write(&lock_path, b"existing-lock").expect("seed lock file");

        #[cfg(unix)]
        let ino_before = {
            use std::os::unix::fs::{MetadataExt, PermissionsExt};
            fs::set_permissions(&lock_path, fs::Permissions::from_mode(0o660))
                .expect("set 0660");
            fs::symlink_metadata(&lock_path).expect("meta").ino()
        };

        let lease = acquire_with_mode(
            &root,
            &key,
            &test_owner(),
            Duration::from_secs(1),
            None,
            LockAccessMode::Shared,
        )
        .expect("reuse existing 0660 lock");
        lease.unlock().expect("unlock");
        drop(lease);

        assert!(lock_path.exists(), ".lock must never be deleted on unlock/drop");
        assert_eq!(fs::read(&lock_path).expect("read lock"), b"existing-lock");

        let lease2 = acquire_with_mode(
            &root,
            &key,
            &test_owner(),
            Duration::from_secs(1),
            None,
            LockAccessMode::Shared,
        )
        .expect("reacquire lock");
        drop(lease2);

        #[cfg(unix)]
        {
            use std::os::unix::fs::{MetadataExt, PermissionsExt};
            let meta_after = fs::symlink_metadata(&lock_path).expect("meta after");
            assert_eq!(meta_after.ino(), ino_before, ".lock inode must be preserved");
            assert_eq!(meta_after.permissions().mode() & 0o777, 0o660);

            let bad_key = DatabaseLockKey::new("tcp://1c-server:1541", "BadPermsBase").unwrap();
            let bad_lock_path = root.join(format!("{}.lock", bad_key.file_name()));
            fs::write(&bad_lock_path, b"keep").expect("seed 0600 lock");
            fs::set_permissions(&bad_lock_path, fs::Permissions::from_mode(0o600))
                .expect("set 0600");
            let bad_ino = fs::symlink_metadata(&bad_lock_path).expect("bad meta").ino();

            let err = acquire_with_mode(
                &root,
                &bad_key,
                &test_owner(),
                Duration::from_secs(1),
                None,
                LockAccessMode::Shared,
            )
            .expect_err("existing 0600 lock must fail closed");
            assert!(
                err.to_string().contains(&bad_lock_path.display().to_string()),
                "error must mention path: {err}"
            );
            let bad_meta_after = fs::symlink_metadata(&bad_lock_path).expect("bad meta after");
            assert_eq!(bad_meta_after.ino(), bad_ino);
            assert_eq!(bad_meta_after.permissions().mode() & 0o777, 0o600);
        }
    }

    #[test]
    fn shared_dirty_eacces_fails_closed_without_unlinking() {
        let temp = tempfile::tempdir().expect("tempdir");
        let root = temp.path().join("shared-locks");
        prepare_shared_test_dir(&root);
        let key = test_key();
        let lease = acquire_with_mode(
            &root,
            &key,
            &test_owner(),
            Duration::from_secs(1),
            None,
            LockAccessMode::Shared,
        )
        .expect("acquire shared lock");
        let dirty_path = root.join(format!("{}.dirty", key.file_name()));

        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            for mode in [0o600_u32, 0o000_u32] {
                fs::write(&dirty_path, b"foreign-dirty").expect("seed dirty");
                fs::set_permissions(&dirty_path, fs::Permissions::from_mode(mode))
                    .expect("set dirty perms");

                let dirty_err = lease
                    .is_dirty()
                    .expect_err("incompatible/inaccessible dirty marker must fail closed");
                assert!(
                    dirty_err.to_string().contains(&dirty_path.display().to_string()),
                    "is_dirty error must contain path: {dirty_err}"
                );

                let clear_err = lease
                    .clear_dirty()
                    .expect_err("clear_dirty must fail closed without unlinking");
                assert!(
                    clear_err.to_string().contains(&dirty_path.display().to_string()),
                    "clear_dirty error must contain path: {clear_err}"
                );
                assert!(
                    dirty_path.exists(),
                    "inaccessible dirty marker must not be unlinked (mode {mode:o})"
                );

                fs::set_permissions(&dirty_path, fs::Permissions::from_mode(0o660))
                    .expect("restore perms for cleanup");
                fs::remove_file(&dirty_path).expect("cleanup");
            }
        }

        #[cfg(not(unix))]
        {
            fs::create_dir_all(&dirty_path).expect("create directory at dirty path");
            let dirty_err = lease
                .is_dirty()
                .expect_err("non-file dirty marker must fail closed");
            assert!(dirty_err.to_string().contains(&dirty_path.display().to_string()));
            let clear_err = lease
                .clear_dirty()
                .expect_err("clear_dirty must fail closed on non-file dirty marker");
            assert!(clear_err.to_string().contains(&dirty_path.display().to_string()));
            assert!(dirty_path.exists());
            fs::remove_dir(&dirty_path).expect("cleanup dir");
        }
    }

    #[test]
    fn shared_lock_rejects_symlink_protocol_objects() {
        let temp = tempfile::tempdir().expect("tempdir");
        let root = temp.path().join("shared-locks");
        prepare_shared_test_dir(&root);
        let outside = temp.path().join("outside-target.txt");
        fs::write(&outside, b"untouched").expect("write outside target");

        #[cfg(unix)]
        {
            use std::os::unix::fs::symlink;

            // 1. Symlink on .lock
            let key_lock = DatabaseLockKey::new("tcp://1c-server:1541", "SymlinkLock").unwrap();
            let lock_link = root.join(format!("{}.lock", key_lock.file_name()));
            symlink(&outside, &lock_link).expect("symlink .lock");
            let err = acquire_with_mode(
                &root,
                &key_lock,
                &test_owner(),
                Duration::from_secs(1),
                None,
                LockAccessMode::Shared,
            )
            .expect_err("symlink .lock must be rejected");
            assert!(err.to_string().contains(&lock_link.display().to_string()));
            assert_eq!(fs::read(&outside).expect("read outside"), b"untouched");

            // 2. Symlink on .owner.json
            let key_owner = DatabaseLockKey::new("tcp://1c-server:1541", "SymlinkOwner").unwrap();
            let owner_link = root.join(format!("{}.owner.json", key_owner.file_name()));
            symlink(&outside, &owner_link).expect("symlink .owner.json");
            let err = acquire_with_mode(
                &root,
                &key_owner,
                &test_owner(),
                Duration::from_secs(1),
                None,
                LockAccessMode::Shared,
            )
            .expect_err("symlink .owner.json must be rejected");
            assert!(err.to_string().contains(&owner_link.display().to_string()));
            assert_eq!(fs::read(&outside).expect("read outside"), b"untouched");

            // 3. Symlink on .dirty (live and dangling)
            let key_dirty = DatabaseLockKey::new("tcp://1c-server:1541", "SymlinkDirty").unwrap();
            let lease = acquire_with_mode(
                &root,
                &key_dirty,
                &test_owner(),
                Duration::from_secs(1),
                None,
                LockAccessMode::Shared,
            )
            .expect("acquire for dirty symlink check");
            let dirty_link = root.join(format!("{}.dirty", key_dirty.file_name()));
            symlink(&outside, &dirty_link).expect("symlink .dirty");
            let err = lease.is_dirty().expect_err("symlink .dirty must fail");
            assert!(err.to_string().contains(&dirty_link.display().to_string()));
            let err = lease
                .mark_dirty("overwrite attempt")
                .expect_err("mark_dirty on symlink must fail");
            assert!(err.to_string().contains(&dirty_link.display().to_string()));
            let err = lease
                .clear_dirty()
                .expect_err("clear_dirty on symlink must fail");
            assert!(err.to_string().contains(&dirty_link.display().to_string()));
            assert_eq!(fs::read(&outside).expect("read outside"), b"untouched");
            assert!(fs::symlink_metadata(&dirty_link).is_ok());
            fs::remove_file(&dirty_link).expect("remove symlink");

            let dangling = temp.path().join("does-not-exist");
            symlink(&dangling, &dirty_link).expect("dangling symlink .dirty");
            let err = lease
                .is_dirty()
                .expect_err("dangling symlink .dirty must fail");
            assert!(err.to_string().contains(&dirty_link.display().to_string()));
        }

        #[cfg(windows)]
        {
            // Directory/junction in place of protocol objects is always rejected even without symlink privilege
            let key_lock = DatabaseLockKey::new("tcp://1c-server:1541", "DirLock").unwrap();
            let lock_dir = root.join(format!("{}.lock", key_lock.file_name()));
            fs::create_dir_all(&lock_dir).expect("dir at .lock");
            let err = acquire_with_mode(
                &root,
                &key_lock,
                &test_owner(),
                Duration::from_secs(1),
                None,
                LockAccessMode::Shared,
            )
            .expect_err("directory .lock must be rejected");
            assert!(err.to_string().contains(&lock_dir.display().to_string()));

            let key_dirty = DatabaseLockKey::new("tcp://1c-server:1541", "SymlinkDirtyWin").unwrap();
            let lease = acquire_with_mode(
                &root,
                &key_dirty,
                &test_owner(),
                Duration::from_secs(1),
                None,
                LockAccessMode::Shared,
            )
            .expect("acquire");
            let dirty_link = root.join(format!("{}.dirty", key_dirty.file_name()));
            if std::os::windows::fs::symlink_file(&outside, &dirty_link).is_ok() {
                assert!(lease.is_dirty().is_err());
                assert!(lease.mark_dirty("x").is_err());
                assert!(lease.clear_dirty().is_err());
                assert_eq!(fs::read(&outside).expect("read outside"), b"untouched");
            }
        }
    }

    #[test]
    fn private_mode_preserves_existing_local_permissions() {
        #[cfg(unix)]
        {
            const CHILD_ENV: &str = "V8_CI_LOCK_TEST_PRIVATE_UMASK_CHILD";
            if std::env::var_os(CHILD_ENV).is_some() {
                use std::os::unix::fs::PermissionsExt;

                unsafe {
                    libc::umask(0o077);
                }
                let temp = tempfile::tempdir().expect("tempdir");
                let root = temp.path().join("private-locks");
                verify_exclusive_semantics(&root).expect("verify private semantics");
                let key = test_key();
                let lease = acquire(&root, &key, &test_owner(), Duration::from_secs(1))
                    .expect("acquire private lock");
                assert!(!lease.is_dirty().expect("is_dirty false"));
                lease.mark_dirty("dirty").expect("mark dirty");
                assert!(lease.is_dirty().expect("is_dirty true"));

                for suffix in ["lock", "owner.json", "dirty"] {
                    let path = root.join(format!("{}.{}", key.file_name(), suffix));
                    let mode = fs::symlink_metadata(&path)
                        .expect("private file metadata")
                        .permissions()
                        .mode()
                        & 0o777;
                    assert_eq!(
                        mode,
                        0o600,
                        "private mode must preserve umask 0077 (0600) for {}, got {:o}",
                        path.display(),
                        mode
                    );
                }

                lease.clear_dirty().expect("clear dirty");
                assert!(!lease.is_dirty().expect("is_dirty cleared"));
                return;
            }

            let exe = std::env::current_exe().expect("current_exe");
            let output = std::process::Command::new(exe)
                .args([
                    "--exact",
                    "infobase::lock::tests::private_mode_preserves_existing_local_permissions",
                    "--nocapture",
                ])
                .env(CHILD_ENV, "1")
                .output()
                .expect("spawn isolated private umask child");
            assert!(
                output.status.success(),
                "child failed:\nstdout:\n{}\nstderr:\n{}",
                String::from_utf8_lossy(&output.stdout),
                String::from_utf8_lossy(&output.stderr)
            );
        }

        #[cfg(not(unix))]
        {
            let temp = tempfile::tempdir().expect("tempdir");
            let root = temp.path().join("private-locks");
            verify_exclusive_semantics(&root).expect("verify private semantics");
            let key = test_key();
            let lease = acquire(&root, &key, &test_owner(), Duration::from_secs(1))
                .expect("acquire private lock");
            assert!(!lease.is_dirty().expect("is_dirty false"));
            lease.mark_dirty("dirty").expect("mark dirty");
            assert!(lease.is_dirty().expect("is_dirty true"));
            lease.clear_dirty().expect("clear dirty");
            assert!(!lease.is_dirty().expect("is_dirty cleared"));
        }
    }

    #[cfg(unix)]
    #[test]
    fn shared_lock_rejects_fifo_without_hanging() {
        use std::ffi::CString;
        use std::os::unix::ffi::OsStrExt;

        let temp = tempfile::tempdir().expect("tempdir");
        let root = temp.path().join("shared-locks");
        prepare_shared_test_dir(&root);
        let key = DatabaseLockKey::new("tcp://1c-server:1541", "FifoLock").unwrap();
        let lock_fifo = root.join(format!("{}.lock", key.file_name()));
        let c_path = CString::new(lock_fifo.as_os_str().as_bytes()).expect("cstr");
        let rc = unsafe { libc::mkfifo(c_path.as_ptr(), 0o660) };
        assert_eq!(rc, 0, "mkfifo failed: {}", io::Error::last_os_error());

        let err = acquire_with_mode(
            &root,
            &key,
            &test_owner(),
            Duration::from_secs(1),
            None,
            LockAccessMode::Shared,
        )
        .expect_err("FIFO .lock must fail immediately without hanging");
        assert!(err.to_string().contains(&lock_fifo.display().to_string()));
    }

    fn prepare_shared_test_dir(root: &Path) {
        fs::create_dir_all(root).expect("create root");
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            fs::set_permissions(root, fs::Permissions::from_mode(0o700)).expect("set 0700");
        }
    }

    #[cfg(unix)]
    #[test]
    fn inspect_shared_lock_dir_rejects_world_or_unsetgid_and_accepts_2770_and_0700() {
        use std::os::unix::fs::PermissionsExt;

        let temp = tempfile::tempdir().expect("tempdir");
        let world = temp.path().join("world");
        fs::create_dir_all(&world).unwrap();
        fs::set_permissions(&world, fs::Permissions::from_mode(0o777)).unwrap();
        let err = inspect_shared_lock_dir(&world).expect_err("0777 must fail");
        assert!(err.to_string().contains("others"), "{err}");

        let no_setgid = temp.path().join("no-setgid");
        fs::create_dir_all(&no_setgid).unwrap();
        fs::set_permissions(&no_setgid, fs::Permissions::from_mode(0o770)).unwrap();
        let err = inspect_shared_lock_dir(&no_setgid).expect_err("0770 without setgid must fail");
        assert!(err.to_string().contains("setgid"), "{err}");

        let sticky = temp.path().join("sticky");
        fs::create_dir_all(&sticky).unwrap();
        fs::set_permissions(&sticky, fs::Permissions::from_mode(0o3770)).unwrap();
        let err = inspect_shared_lock_dir(&sticky).expect_err("sticky bit must fail");
        assert!(err.to_string().contains("sticky"), "{err}");

        let no_owner_exec = temp.path().join("no-owner-exec");
        fs::create_dir_all(&no_owner_exec).unwrap();
        fs::set_permissions(&no_owner_exec, fs::Permissions::from_mode(0o2670)).unwrap();
        let err = inspect_shared_lock_dir(&no_owner_exec).expect_err("2670 must fail");
        assert!(err.to_string().contains("2770"), "{err}");

        let setuid = temp.path().join("setuid");
        fs::create_dir_all(&setuid).unwrap();
        fs::set_permissions(&setuid, fs::Permissions::from_mode(0o6770)).unwrap();
        let err = inspect_shared_lock_dir(&setuid).expect_err("6770 must fail");
        assert!(err.to_string().contains("2770"), "{err}");

        let single = temp.path().join("single");
        fs::create_dir_all(&single).unwrap();
        fs::set_permissions(&single, fs::Permissions::from_mode(0o700)).unwrap();
        inspect_shared_lock_dir(&single).expect("0700 owned by current user must pass");

        let group = temp.path().join("group");
        fs::create_dir_all(&group).unwrap();
        fs::set_permissions(&group, fs::Permissions::from_mode(0o2770)).unwrap();
        inspect_shared_lock_dir(&group).expect("2770 must pass");
    }

    #[cfg(unix)]
    #[test]
    fn inspect_shared_protocol_files_rejects_incompatible_0600_lock() {
        use std::os::unix::fs::PermissionsExt;

        let temp = tempfile::tempdir().expect("tempdir");
        let root = temp.path().join("proto");
        prepare_shared_test_dir(&root);
        let lock = root.join("abc123.lock");
        fs::write(&lock, b"").unwrap();
        fs::set_permissions(&lock, fs::Permissions::from_mode(0o600)).unwrap();
        let err = inspect_shared_protocol_files(&root).expect_err("0600 .lock must fail");
        assert!(err.to_string().contains("abc123.lock"), "{err}");
    }

    #[cfg(unix)]
    #[test]
    fn shared_lock_concurrent_first_create_never_exposes_0600_under_umask_0077() {
        const CHILD_ENV: &str = "V8_CI_LOCK_TEST_CONCURRENT_CREATE_CHILD";
        if std::env::var_os(CHILD_ENV).is_some() {
            use std::sync::{Arc, Barrier};

            unsafe {
                libc::umask(0o077);
            }
            let temp = tempfile::tempdir().expect("tempdir");
            let root = temp.path().join("concurrent-create");
            prepare_shared_test_dir(&root);

            for round in 0..20 {
                let key = DatabaseLockKey::new("tcp://1c-server:1541", &format!("RaceDb{round}"))
                    .unwrap();
                let barrier = Arc::new(Barrier::new(4));
                let mut handles = Vec::new();
                for worker in 0..3 {
                    let root = root.clone();
                    let key = key.clone();
                    let barrier = Arc::clone(&barrier);
                    handles.push(std::thread::spawn(move || {
                        barrier.wait();
                        let lease = acquire_with_mode(
                            &root,
                            &key,
                            &LockOwner {
                                run_id: format!("run-{round}-{worker}"),
                                host: "runner".into(),
                            },
                            Duration::from_secs(5),
                            None,
                            LockAccessMode::Shared,
                        )
                        .expect("concurrent acquire must wait, never fail with 0600");
                        drop(lease);
                    }));
                }
                let scan_root = root.clone();
                let scan_barrier = Arc::clone(&barrier);
                handles.push(std::thread::spawn(move || {
                    scan_barrier.wait();
                    for _ in 0..10 {
                        inspect_shared_protocol_files(&scan_root)
                            .expect("concurrent preflight scan must never observe 0600");
                    }
                }));
                for handle in handles {
                    handle.join().expect("worker panicked");
                }
            }
            let leftover_tmp: Vec<_> = fs::read_dir(&root)
                .expect("read_dir")
                .filter_map(|entry| entry.ok())
                .filter(|entry| entry.file_name().to_string_lossy().ends_with(".tmp"))
                .collect();
            assert!(
                leftover_tmp.is_empty(),
                "temporary lock files must not remain: {leftover_tmp:?}"
            );
            return;
        }

        let current_exe = std::env::current_exe().expect("current_exe");
        let output = std::process::Command::new(current_exe)
            .env(CHILD_ENV, "1")
            .arg("--exact")
            .arg("infobase::lock::tests::shared_lock_concurrent_first_create_never_exposes_0600_under_umask_0077")
            .arg("--nocapture")
            .output()
            .expect("spawn umask child");
        assert!(
            output.status.success(),
            "child failed:\nstdout:\n{}\nstderr:\n{}",
            String::from_utf8_lossy(&output.stdout),
            String::from_utf8_lossy(&output.stderr)
        );
    }

    #[cfg(unix)]
    #[test]
    fn inspect_shared_protocol_files_tolerates_concurrent_atomic_owner_replacement() {
        use std::sync::atomic::{AtomicBool, Ordering};
        use std::sync::Arc;

        let temp = tempfile::tempdir().expect("tempdir");
        let root = temp.path().join("atomic-owner");
        prepare_shared_test_dir(&root);
        let owner_path = root.join("abc123.owner.json");
        atomic_write(&owner_path, br#"{"run_id":"init"}"#, LockAccessMode::Shared).unwrap();

        let done = Arc::new(AtomicBool::new(false));
        let writer_done = Arc::clone(&done);
        let writer_path = owner_path.clone();
        let writer = std::thread::spawn(move || {
            let mut i = 0u64;
            while !writer_done.load(Ordering::Relaxed) {
                let payload = format!(r#"{{"run_id":"{i}"}}"#);
                atomic_write(&writer_path, payload.as_bytes(), LockAccessMode::Shared).unwrap();
                i += 1;
            }
        });

        for _ in 0..80 {
            inspect_shared_protocol_files(&root)
                .expect("atomic replacement of .owner.json must not fail preflight");
        }
        done.store(true, Ordering::Relaxed);
        writer.join().expect("writer panicked");
    }
}
