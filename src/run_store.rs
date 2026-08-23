use crate::domain::{AppExitCode, Plan, StepState};
use fs2::FileExt;
use serde::{de::DeserializeOwned, Deserialize, Serialize};
use std::collections::BTreeMap;
use std::fs::{self, File, OpenOptions};
use std::io::{self, BufWriter, Write};
use std::path::{Component, Path, PathBuf};
use uuid::Uuid;

const RUN_FILE: &str = "run.json";
const LEASE_FILE: &str = ".lease";

pub struct RunStore {
    root: PathBuf,
    record: RunRecord,
    _lease: RunLease,
}

impl RunStore {
    pub fn create(build_root: &Path) -> Result<Self, RunStoreError> {
        let runs = build_root.join("v8-ci");
        fs::create_dir_all(&runs)?;
        Self::reconcile(build_root)?;
        let root = runs.join(Uuid::new_v4().to_string());
        fs::create_dir(&root)?;
        let lease =
            RunLease::acquire(&root)?.ok_or(RunStoreError::LeaseBusy { path: root.clone() })?;
        let mut store = Self {
            root,
            record: RunRecord::default(),
            _lease: lease,
        };
        store.persist()?;
        Ok(store)
    }

    pub fn root(&self) -> &Path {
        &self.root
    }

    pub fn lease(&self) -> &RunLease {
        &self._lease
    }

    pub fn write_plan(&self, plan: &Plan) -> Result<(), RunStoreError> {
        atomic_json(&self.root.join("plan.json"), plan)
    }

    pub fn transition(&mut self, step: &str, state: StepState) -> Result<(), RunStoreError> {
        self.record.states.insert(step.to_owned(), state);
        self.persist()
    }

    pub fn publish_artifact(
        &mut self,
        staged: &Path,
        target: &Path,
    ) -> Result<ArtifactMetadata, RunStoreError> {
        let root = self.root.canonicalize()?;
        let staged = staged
            .canonicalize()
            .map_err(|source| RunStoreError::Io { source })?;
        if !staged.starts_with(&root) || !staged.is_file() {
            return Err(RunStoreError::PathEscape { path: staged });
        }
        let target = safe_relative(target)?;
        let target = self.root.join(&target);
        let parent = target.parent().ok_or_else(|| RunStoreError::PathEscape {
            path: target.clone(),
        })?;
        fs::create_dir_all(parent)?;
        let canonical_parent = parent.canonicalize()?;
        if !canonical_parent.starts_with(&root) {
            return Err(RunStoreError::PathEscape { path: target });
        }
        if target.exists() && !target.canonicalize()?.starts_with(&root) {
            return Err(RunStoreError::PathEscape { path: target });
        }
        let size = staged.metadata()?.len();
        atomic_replace(&staged, &target)?;
        let relative_path = target
            .strip_prefix(&self.root)
            .map_err(|_| RunStoreError::PathEscape {
                path: target.clone(),
            })?
            .to_string_lossy()
            .replace('\\', "/");
        let metadata = ArtifactMetadata {
            relative_path: relative_path.clone(),
            size,
        };
        self.record
            .artifacts
            .insert(relative_path, metadata.clone());
        self.persist()?;
        Ok(metadata)
    }

    pub fn register_infobase(
        &mut self,
        kind: DatabasePayloadKind,
        path: &Path,
    ) -> Result<DatabasePayload, RunStoreError> {
        let root = self.root.canonicalize()?;
        let canonical = path.canonicalize()?;
        if !canonical.starts_with(&root) {
            return Err(RunStoreError::PathEscape { path: canonical });
        }
        let relative = canonical
            .strip_prefix(&root)
            .map_err(|_| RunStoreError::PathEscape {
                path: canonical.clone(),
            })?
            .to_path_buf();
        if !kind.accepts(&relative) {
            return Err(RunStoreError::InvalidDatabasePath { path: relative });
        }
        let payload = DatabasePayload { kind, relative };
        if !self.record.database_payloads.contains(&payload) {
            self.record.database_payloads.push(payload.clone());
            self.record.database_payloads.sort();
            self.persist()?;
        }
        Ok(payload)
    }

    pub fn cleanup_infobases(&mut self) -> Result<CleanupOutcome, RunStoreError> {
        let mut removed = Vec::new();
        let mut remaining = Vec::new();
        let payloads = self.record.database_payloads.clone();
        for payload in payloads {
            let display = slash_path(&payload.relative);
            let path = self.root.join(&payload.relative);
            match fs::symlink_metadata(&path) {
                Ok(_) => {}
                Err(error) if error.kind() == io::ErrorKind::NotFound => {
                    removed.push(display);
                    continue;
                }
                Err(_) => {
                    remaining.push(display);
                    continue;
                }
            }
            let canonical = match path.canonicalize() {
                Ok(path) => path,
                Err(_) => {
                    remaining.push(display);
                    continue;
                }
            };
            let root = self.root.canonicalize()?;
            if !canonical.starts_with(&root) || !payload.kind.accepts(&payload.relative) {
                remaining.push(display);
                continue;
            }
            let result = if payload.kind.is_directory() {
                fs::remove_dir_all(&path)
            } else {
                fs::remove_file(&path)
            };
            if result.is_ok() {
                removed.push(display);
            } else {
                remaining.push(display);
            }
        }
        self.record.database_payloads.retain(|payload| {
            remaining
                .iter()
                .any(|path| path == &slash_path(&payload.relative))
        });
        let outcome = CleanupOutcome {
            removed,
            remaining,
            retained: false,
        };
        self.record.cleanup = Some(outcome.clone());
        self.persist()?;
        Ok(outcome)
    }

    pub fn finish(
        &mut self,
        requested: AppExitCode,
        keep_failed_infobase: bool,
    ) -> Result<AppExitCode, RunStoreError> {
        let cleanup = if keep_failed_infobase && requested != AppExitCode::Success {
            CleanupOutcome {
                removed: Vec::new(),
                remaining: self
                    .record
                    .database_payloads
                    .iter()
                    .map(|payload| slash_path(&payload.relative))
                    .collect(),
                retained: true,
            }
        } else {
            self.cleanup_infobases()?
        };
        let exit = if cleanup.remaining.is_empty() || cleanup.retained {
            requested
        } else {
            AppExitCode::Infra
        };
        self.record.cleanup = Some(cleanup);
        self.record.terminal_exit = Some(exit);
        self.persist()?;
        Ok(exit)
    }

    pub fn reconcile(build_root: &Path) -> Result<ReconcileReport, RunStoreError> {
        let runs = build_root.join("v8-ci");
        if !runs.exists() {
            return Ok(ReconcileReport::default());
        }
        let mut report = ReconcileReport::default();
        for entry in fs::read_dir(&runs)? {
            let root = entry?.path();
            if !root.is_dir() || !root.join(RUN_FILE).is_file() {
                continue;
            }
            let record: RunRecord = read_json(&root.join(RUN_FILE))?;
            if record.terminal_exit.is_none() || record.database_payloads.is_empty() {
                continue;
            }
            let Some(lease) = RunLease::acquire(&root)? else {
                report.active += 1;
                continue;
            };
            let mut store = Self {
                root,
                record,
                _lease: lease,
            };
            let outcome = store.cleanup_infobases()?;
            if outcome.remaining.is_empty() {
                report.cleaned += 1;
            } else {
                store.record.terminal_exit = Some(AppExitCode::Infra);
                store.persist()?;
                report.failed += 1;
            }
        }
        Ok(report)
    }

    fn persist(&mut self) -> Result<(), RunStoreError> {
        self.record.version = self
            .record
            .version
            .checked_add(1)
            .ok_or(RunStoreError::VersionOverflow)?;
        atomic_json(&self.root.join(RUN_FILE), &self.record)
    }
}

pub struct RunLease {
    _file: File,
}

impl RunLease {
    fn acquire(root: &Path) -> Result<Option<Self>, RunStoreError> {
        let file = OpenOptions::new()
            .read(true)
            .write(true)
            .create(true)
            .truncate(false)
            .open(root.join(LEASE_FILE))?;
        match file.try_lock_exclusive() {
            Ok(()) => Ok(Some(Self { _file: file })),
            Err(error) if is_lock_contention(&error) => Ok(None),
            Err(source) => Err(RunStoreError::Io { source }),
        }
    }
}

fn is_lock_contention(error: &io::Error) -> bool {
    error.kind() == io::ErrorKind::WouldBlock
        || cfg!(windows) && matches!(error.raw_os_error(), Some(32 | 33))
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
pub struct ArtifactMetadata {
    pub relative_path: String,
    pub size: u64,
}

#[derive(Clone, Copy, Debug, Eq, Ord, PartialEq, PartialOrd, Serialize, Deserialize)]
#[serde(rename_all = "kebab-case")]
pub enum DatabasePayloadKind {
    StagingOneCd,
    PreparedOneCd,
    PreparedDump,
    StepInfobase,
    IbcmdData,
}

impl DatabasePayloadKind {
    fn accepts(self, path: &Path) -> bool {
        match self {
            Self::StagingOneCd => {
                path.starts_with("staging")
                    && path.components().count() >= 3
                    && path.file_name().is_some_and(|name| name == "1Cv8.1CD")
            }
            Self::PreparedOneCd => path == Path::new("prepared/1Cv8.1CD"),
            Self::PreparedDump => path == Path::new("prepared/prepared.dt"),
            Self::StepInfobase => {
                let parts = path.components().collect::<Vec<_>>();
                parts.len() == 3
                    && parts[0].as_os_str() == "steps"
                    && parts[2].as_os_str() == "infobase"
            }
            Self::IbcmdData => path == Path::new("ibcmd-data"),
        }
    }

    fn is_directory(self) -> bool {
        matches!(self, Self::StepInfobase | Self::IbcmdData)
    }
}

#[derive(Clone, Debug, Eq, Ord, PartialEq, PartialOrd, Serialize, Deserialize)]
pub struct DatabasePayload {
    pub kind: DatabasePayloadKind,
    pub relative: PathBuf,
}

#[derive(Clone, Debug, Default, Eq, PartialEq, Serialize, Deserialize)]
pub struct CleanupOutcome {
    pub removed: Vec<String>,
    pub remaining: Vec<String>,
    pub retained: bool,
}

#[derive(Clone, Debug, Default, Eq, PartialEq)]
pub struct ReconcileReport {
    pub active: usize,
    pub cleaned: usize,
    pub failed: usize,
}

#[derive(Clone, Debug, Default, Serialize, Deserialize)]
struct RunRecord {
    version: u64,
    states: BTreeMap<String, StepState>,
    artifacts: BTreeMap<String, ArtifactMetadata>,
    database_payloads: Vec<DatabasePayload>,
    cleanup: Option<CleanupOutcome>,
    terminal_exit: Option<AppExitCode>,
}

#[derive(Debug, thiserror::Error)]
pub enum RunStoreError {
    #[error("run store I/O failed: {source}")]
    Io {
        #[from]
        source: io::Error,
    },
    #[error("run store JSON failed: {source}")]
    Json {
        #[from]
        source: serde_json::Error,
    },
    #[error("path escapes run root: {path}")]
    PathEscape { path: PathBuf },
    #[error("path is not an allowed database payload: {path}")]
    InvalidDatabasePath { path: PathBuf },
    #[error("run lease is already held: {path}")]
    LeaseBusy { path: PathBuf },
    #[error("run state version overflow")]
    VersionOverflow,
}

fn safe_relative(path: &Path) -> Result<PathBuf, RunStoreError> {
    if path.is_absolute()
        || path.components().any(|part| {
            matches!(
                part,
                Component::ParentDir | Component::RootDir | Component::Prefix(_)
            )
        })
    {
        Err(RunStoreError::PathEscape {
            path: path.to_path_buf(),
        })
    } else {
        Ok(path.to_path_buf())
    }
}

fn slash_path(path: &Path) -> String {
    path.to_string_lossy().replace('\\', "/")
}

fn read_json<T: DeserializeOwned>(path: &Path) -> Result<T, RunStoreError> {
    Ok(serde_json::from_reader(File::open(path)?)?)
}

fn atomic_json(path: &Path, value: &impl Serialize) -> Result<(), RunStoreError> {
    let parent = path.parent().ok_or_else(|| RunStoreError::PathEscape {
        path: path.to_path_buf(),
    })?;
    fs::create_dir_all(parent)?;
    let name = path
        .file_name()
        .ok_or_else(|| RunStoreError::PathEscape {
            path: path.to_path_buf(),
        })?
        .to_string_lossy();
    let temporary = parent.join(format!(".{name}.{}.tmp", Uuid::new_v4()));
    let result = (|| {
        let file = OpenOptions::new()
            .write(true)
            .create_new(true)
            .open(&temporary)?;
        let mut writer = BufWriter::new(file);
        serde_json::to_writer_pretty(&mut writer, value)?;
        writer.flush()?;
        writer.get_ref().sync_all()?;
        drop(writer);
        atomic_replace(&temporary, path)?;
        sync_parent(parent);
        Ok(())
    })();
    if result.is_err() {
        let _ = fs::remove_file(&temporary);
    }
    result
}

fn sync_parent(parent: &Path) {
    if let Ok(directory) = File::open(parent) {
        let _ = directory.sync_all();
    }
}

#[cfg(not(windows))]
fn atomic_replace(source: &Path, target: &Path) -> io::Result<()> {
    fs::rename(source, target)
}

#[cfg(windows)]
fn atomic_replace(source: &Path, target: &Path) -> io::Result<()> {
    use std::os::windows::ffi::OsStrExt;
    use windows_sys::Win32::Storage::FileSystem::ReplaceFileW;

    if !target.exists() {
        return fs::rename(source, target);
    }
    let target = target
        .as_os_str()
        .encode_wide()
        .chain(std::iter::once(0))
        .collect::<Vec<_>>();
    let source = source
        .as_os_str()
        .encode_wide()
        .chain(std::iter::once(0))
        .collect::<Vec<_>>();
    let replaced = unsafe {
        ReplaceFileW(
            target.as_ptr(),
            source.as_ptr(),
            std::ptr::null(),
            0,
            std::ptr::null_mut(),
            std::ptr::null_mut(),
        )
    };
    if replaced == 0 {
        Err(io::Error::last_os_error())
    } else {
        Ok(())
    }
}
