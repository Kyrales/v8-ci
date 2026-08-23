use crate::config::RedactionSet;
use crate::domain::{AppExitCode, Plan, StepId, StepState};
use cap_fs_ext::{DirExt, FollowSymlinks, OpenOptionsFollowExt};
use cap_std::ambient_authority;
use cap_std::fs::{Dir, OpenOptions as CapOpenOptions};
use serde::{de::DeserializeOwned, Deserialize, Serialize};
use std::collections::BTreeMap;
use std::fs::{self, File};
use std::io::{self, BufWriter, Write};
use std::path::{Component, Path, PathBuf};
use std::time::Instant;
use uuid::Uuid;

const RUN_FILE: &str = "run.json";
const PLAN_FILE: &str = "plan.json";
const LEASES_DIR: &str = ".leases";

pub struct RunStore {
    root: PathBuf,
    dir: Dir,
    record: RunRecord,
    redactions: RedactionSet,
    _lease: RunLease,
    #[cfg(test)]
    fail_after_publication: bool,
}

impl RunStore {
    pub fn create(build_root: &Path) -> Result<Self, RunStoreError> {
        Self::create_with_redactions(build_root, RedactionSet::default())
    }

    pub fn create_with_redactions(
        build_root: &Path,
        redactions: RedactionSet,
    ) -> Result<Self, RunStoreError> {
        let (runs_path, runs) = managed_runs(build_root, true)?;
        Self::reconcile_open(&runs_path, &runs)?;
        let id = Uuid::new_v4().to_string();
        runs.create_dir(&id)
            .map_err(|source| io_error("create run directory", &id, source))?;
        let dir = runs
            .open_dir_nofollow(&id)
            .map_err(|source| io_error("pin run directory", &id, source))?;
        let leases = open_leases(&runs)?;
        let lease = RunLease::acquire(&leases, &id)?
            .ok_or_else(|| RunStoreError::LeaseBusy { run_id: id.clone() })?;
        let mut store = Self {
            root: runs_path.join(&id),
            dir,
            record: RunRecord::default(),
            redactions,
            _lease: lease,
            #[cfg(test)]
            fail_after_publication: false,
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

    pub fn write_plan(&mut self, plan: &Plan) -> Result<(), RunStoreError> {
        self.record.states = plan
            .nodes()
            .iter()
            .map(|node| (node.id().as_str().to_owned(), StepState::Pending))
            .collect();
        self.persist()?;
        atomic_json(&self.dir, &self.root, Path::new(PLAN_FILE), plan)
    }

    pub fn transition(&mut self, step: &StepId, mut state: StepState) -> Result<(), RunStoreError> {
        let current = self
            .record
            .states
            .get(step.as_str())
            .ok_or_else(|| RunStoreError::UnknownStep { step: step.clone() })?;
        if !legal_transition(current, &state) {
            return Err(RunStoreError::IllegalTransition {
                step: step.clone(),
                from: current.clone(),
                to: state,
            });
        }
        redact_reason(&mut state, &self.redactions);
        self.record.states.insert(step.as_str().to_owned(), state);
        self.persist()
    }

    pub fn publish_artifact(
        &mut self,
        staged: &Path,
        destination: &ArtifactDestination,
    ) -> Result<ArtifactMetadata, RunStoreError> {
        let staged_relative =
            staged
                .strip_prefix(&self.root)
                .map_err(|_| RunStoreError::PathEscape {
                    path: staged.to_path_buf(),
                })?;
        let staged_relative = safe_relative(staged_relative)?;
        if !staged_relative.starts_with("staging") || staged_relative.components().count() < 2 {
            return Err(RunStoreError::InvalidArtifactSource {
                path: staged_relative,
            });
        }
        reject_reparse_chain(&self.dir, &staged_relative)?;
        let metadata = self
            .dir
            .metadata(&staged_relative)
            .map_err(|source| io_error("inspect staged artifact", &staged_relative, source))?;
        if !metadata.is_file() {
            return Err(RunStoreError::InvalidArtifactSource {
                path: staged_relative,
            });
        }
        ensure_parent_dirs(&self.dir, destination.relative())?;
        reject_reparse_parents(&self.dir, destination.relative())?;
        if let Ok(metadata) = self.dir.symlink_metadata(destination.relative()) {
            if metadata.file_type().is_symlink() {
                return Err(RunStoreError::ReparsePoint {
                    path: destination.relative().to_path_buf(),
                });
            }
        }
        let artifact = ArtifactMetadata {
            relative_path: slash_path(destination.relative()),
            size: metadata.len(),
        };
        self.record.publication = Some(PublicationIntent {
            staged: staged_relative.clone(),
            destination: destination.clone(),
            metadata: artifact.clone(),
        });
        self.persist()?;

        if let Err(source) = publish_replace(
            &self.dir,
            &self.root,
            &staged_relative,
            destination.relative(),
        ) {
            self.record.publication = None;
            self.persist()?;
            return Err(io_error("publish artifact", destination.relative(), source));
        }
        #[cfg(test)]
        if self.fail_after_publication {
            return Err(RunStoreError::ArtifactPublishedStatePending {
                destination: destination.clone(),
                source: Box::new(io_error(
                    "persist published artifact",
                    destination.relative(),
                    io::Error::other("injected post-publication failure"),
                )),
            });
        }
        self.record
            .artifacts
            .insert(artifact.relative_path.clone(), artifact.clone());
        self.record.publication = None;
        if let Err(source) = self.persist() {
            return Err(RunStoreError::ArtifactPublishedStatePending {
                destination: destination.clone(),
                source: Box::new(source),
            });
        }
        Ok(artifact)
    }

    pub fn register_infobase(
        &mut self,
        kind: DatabasePayloadKind,
        path: &Path,
    ) -> Result<DatabasePayload, RunStoreError> {
        let relative = path
            .strip_prefix(&self.root)
            .map_err(|_| RunStoreError::PathEscape {
                path: path.to_path_buf(),
            })?;
        let relative = safe_relative(relative)?;
        if !kind.accepts(&relative) {
            return Err(RunStoreError::InvalidDatabasePath { path: relative });
        }
        reject_reparse_chain(&self.dir, &relative)?;
        let payload = DatabasePayload { kind, relative };
        if !self.record.database_payloads.contains(&payload) {
            self.record.database_payloads.push(payload.clone());
            self.record.database_payloads.sort();
            self.persist()?;
        }
        Ok(payload)
    }

    pub fn cleanup_infobases(&mut self) -> Result<CleanupOutcome, RunStoreError> {
        let mut entries = Vec::new();
        let mut remaining_payloads = Vec::new();
        for payload in self.record.database_payloads.clone() {
            let started = Instant::now();
            let path = slash_path(&payload.relative);
            let bytes = payload_size(&self.dir, &payload.relative).unwrap_or(0);
            let error = match self.remove_payload(&payload) {
                Ok(()) => None,
                Err(source) if source.kind() == io::ErrorKind::NotFound => None,
                Err(source) => {
                    remaining_payloads.push(payload.clone());
                    Some(CleanupFailure {
                        operation: if payload.kind.is_directory() {
                            CleanupOperation::RemoveDirectory
                        } else {
                            CleanupOperation::RemoveFile
                        },
                        kind: format!("{:?}", source.kind()),
                        message: self.redactions.redact(&source.to_string()),
                    })
                }
            };
            entries.push(CleanupEntry {
                kind: payload.kind,
                path,
                bytes,
                duration_ms: started.elapsed().as_millis(),
                error,
            });
        }
        self.record.database_payloads = remaining_payloads;
        let outcome = CleanupOutcome::from_entries(entries, false);
        self.record.cleanup = Some(outcome.clone());
        self.persist()?;
        Ok(outcome)
    }

    fn remove_payload(&self, payload: &DatabasePayload) -> io::Result<()> {
        if !payload.kind.accepts(&payload.relative) {
            return Err(io::Error::new(
                io::ErrorKind::PermissionDenied,
                "invalid payload shape",
            ));
        }
        let metadata = self.dir.symlink_metadata(&payload.relative)?;
        if metadata.file_type().is_symlink() {
            return Err(io::Error::new(
                io::ErrorKind::PermissionDenied,
                "reparse point rejected",
            ));
        }
        reject_reparse_parents_io(&self.dir, &payload.relative)?;
        if payload.kind.is_directory() {
            self.dir.remove_dir_all(&payload.relative)
        } else {
            self.dir.remove_file(&payload.relative)
        }
    }

    pub fn finish(
        &mut self,
        requested: AppExitCode,
        keep_failed_infobase: bool,
    ) -> Result<AppExitCode, RunStoreError> {
        let retain = keep_failed_infobase && requested != AppExitCode::Success;
        self.record.lifecycle = RunLifecycle::Terminalizing { requested, retain };
        self.persist()?;
        let cleanup = if retain {
            CleanupOutcome::retained(&self.record.database_payloads)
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
        self.record.lifecycle = RunLifecycle::Terminal {
            exit,
            retained: retain,
        };
        self.persist()?;
        Ok(exit)
    }

    pub fn reconcile(build_root: &Path) -> Result<ReconcileReport, RunStoreError> {
        if !build_root.join("v8-ci").exists() {
            return Ok(ReconcileReport::default());
        }
        let (runs_path, runs) = managed_runs(build_root, false)?;
        Self::reconcile_open(&runs_path, &runs)
    }

    fn reconcile_open(runs_path: &Path, runs: &Dir) -> Result<ReconcileReport, RunStoreError> {
        let leases = open_leases(runs)?;
        let mut report = ReconcileReport::default();
        let entries = runs
            .entries()
            .map_err(|source| io_error("enumerate run directories", ".", source))?;
        for entry in entries {
            let entry =
                entry.map_err(|source| io_error("read run directory entry", ".", source))?;
            let id = entry.file_name().to_string_lossy().into_owned();
            if id == LEASES_DIR {
                continue;
            }
            let file_type = entry
                .file_type()
                .map_err(|source| io_error("inspect run entry", &id, source))?;
            if !file_type.is_dir() || file_type.is_symlink() {
                report.failed += 1;
                continue;
            }
            let Some(lease) = RunLease::acquire(&leases, &id)? else {
                report.active += 1;
                continue;
            };
            let dir = match runs.open_dir_nofollow(&id) {
                Ok(dir) => dir,
                Err(_) => {
                    report.failed += 1;
                    continue;
                }
            };
            let record: RunRecord = match read_json(&dir, Path::new(RUN_FILE)) {
                Ok(record) => record,
                Err(_) => {
                    report.failed += 1;
                    continue;
                }
            };
            let mut store = Self {
                root: runs_path.join(&id),
                dir,
                record,
                redactions: RedactionSet::default(),
                _lease: lease,
                #[cfg(test)]
                fail_after_publication: false,
            };
            if store.recover_publication().is_err() {
                report.failed += 1;
                continue;
            }
            if let RunLifecycle::Terminalizing {
                requested,
                retain: true,
            } = store.record.lifecycle
            {
                store.record.cleanup =
                    Some(CleanupOutcome::retained(&store.record.database_payloads));
                store.record.terminal_exit = Some(requested);
                store.record.lifecycle = RunLifecycle::Terminal {
                    exit: requested,
                    retained: true,
                };
                store.persist()?;
                continue;
            }
            let needs_cleanup = matches!(
                store.record.lifecycle,
                RunLifecycle::Terminalizing { retain: false, .. }
                    | RunLifecycle::Terminal {
                        retained: false,
                        ..
                    }
            ) && !store.record.database_payloads.is_empty();
            if !needs_cleanup {
                continue;
            }
            let requested = match store.record.lifecycle {
                RunLifecycle::Terminalizing { requested, .. } => requested,
                RunLifecycle::Terminal { exit, .. } => exit,
                RunLifecycle::Running => AppExitCode::Infra,
            };
            let outcome = store.cleanup_infobases()?;
            let exit = if outcome.remaining.is_empty() {
                requested
            } else {
                AppExitCode::Infra
            };
            store.record.lifecycle = RunLifecycle::Terminal {
                exit,
                retained: false,
            };
            store.record.terminal_exit = Some(exit);
            store.persist()?;
            if exit == AppExitCode::Infra && requested != AppExitCode::Infra {
                report.failed += 1;
            } else {
                report.cleaned += 1;
            }
        }
        Ok(report)
    }

    fn recover_publication(&mut self) -> Result<(), RunStoreError> {
        let Some(intent) = self.record.publication.clone() else {
            return Ok(());
        };
        let staged_consumed = self
            .dir
            .symlink_metadata(&intent.staged)
            .is_err_and(|error| error.kind() == io::ErrorKind::NotFound);
        if staged_consumed
            && self
                .dir
                .metadata(intent.destination.relative())
                .is_ok_and(|metadata| metadata.is_file() && metadata.len() == intent.metadata.size)
        {
            self.record
                .artifacts
                .insert(intent.metadata.relative_path.clone(), intent.metadata);
        }
        self.record.publication = None;
        self.persist()
    }

    fn persist(&mut self) -> Result<(), RunStoreError> {
        self.record.version = self
            .record
            .version
            .checked_add(1)
            .ok_or(RunStoreError::VersionOverflow)?;
        atomic_json(&self.dir, &self.root, Path::new(RUN_FILE), &self.record)
    }
}

pub struct RunLease {
    _file: File,
}

impl RunLease {
    fn acquire(leases: &Dir, run_id: &str) -> Result<Option<Self>, RunStoreError> {
        let path = format!("{run_id}.lock");
        let mut options = CapOpenOptions::new();
        options.read(true).write(true).create(true).truncate(false);
        options.follow(FollowSymlinks::No);
        let file = leases
            .open_with(&path, &options)
            .map_err(|source| io_error("open run lease", &path, source))?
            .into_std();
        match file.try_lock() {
            Ok(()) => Ok(Some(Self { _file: file })),
            Err(fs::TryLockError::WouldBlock) => Ok(None),
            Err(fs::TryLockError::Error(source)) => Err(io_error("lock run lease", path, source)),
        }
    }
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
pub struct ArtifactDestination(PathBuf);

impl ArtifactDestination {
    pub fn new(path: impl AsRef<Path>) -> Result<Self, RunStoreError> {
        let path = safe_relative(path.as_ref())?;
        let first = path
            .components()
            .next()
            .and_then(|component| match component {
                Component::Normal(value) => value.to_str(),
                _ => None,
            });
        if path.components().count() < 2
            || !matches!(
                first,
                Some("prepared" | "results" | "diagnostics" | "steps")
            )
            || path.file_name().is_none()
        {
            return Err(RunStoreError::InvalidArtifactDestination { path });
        }
        Ok(Self(path))
    }

    pub fn relative(&self) -> &Path {
        &self.0
    }
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
pub struct ArtifactMetadata {
    pub relative_path: String,
    pub size: u64,
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
struct PublicationIntent {
    staged: PathBuf,
    destination: ArtifactDestination,
    metadata: ArtifactMetadata,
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

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
pub struct CleanupFailure {
    pub operation: CleanupOperation,
    pub kind: String,
    pub message: String,
}

#[derive(Clone, Copy, Debug, Eq, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "kebab-case")]
pub enum CleanupOperation {
    RemoveFile,
    RemoveDirectory,
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
pub struct CleanupEntry {
    pub kind: DatabasePayloadKind,
    pub path: String,
    pub bytes: u64,
    pub duration_ms: u128,
    pub error: Option<CleanupFailure>,
}

#[derive(Clone, Debug, Default, Eq, PartialEq, Serialize, Deserialize)]
pub struct CleanupOutcome {
    pub removed: Vec<String>,
    pub remaining: Vec<String>,
    pub retained: bool,
    pub entries: Vec<CleanupEntry>,
    pub total_bytes: u64,
    pub total_duration_ms: u128,
}

impl CleanupOutcome {
    fn from_entries(entries: Vec<CleanupEntry>, retained: bool) -> Self {
        let removed = entries
            .iter()
            .filter(|entry| entry.error.is_none())
            .map(|entry| entry.path.clone())
            .collect();
        let remaining = entries
            .iter()
            .filter(|entry| entry.error.is_some())
            .map(|entry| entry.path.clone())
            .collect();
        let total_bytes = entries.iter().map(|entry| entry.bytes).sum();
        let total_duration_ms = entries.iter().map(|entry| entry.duration_ms).sum();
        Self {
            removed,
            remaining,
            retained,
            entries,
            total_bytes,
            total_duration_ms,
        }
    }

    fn retained(payloads: &[DatabasePayload]) -> Self {
        Self {
            remaining: payloads
                .iter()
                .map(|payload| slash_path(&payload.relative))
                .collect(),
            retained: true,
            ..Self::default()
        }
    }
}

#[derive(Clone, Debug, Default, Eq, PartialEq)]
pub struct ReconcileReport {
    pub active: usize,
    pub cleaned: usize,
    pub failed: usize,
}

#[derive(Clone, Copy, Debug, Default, Serialize, Deserialize)]
#[serde(tag = "phase", rename_all = "kebab-case")]
enum RunLifecycle {
    #[default]
    Running,
    Terminalizing {
        requested: AppExitCode,
        retain: bool,
    },
    Terminal {
        exit: AppExitCode,
        retained: bool,
    },
}

#[derive(Clone, Debug, Default, Serialize, Deserialize)]
struct RunRecord {
    version: u64,
    states: BTreeMap<String, StepState>,
    artifacts: BTreeMap<String, ArtifactMetadata>,
    database_payloads: Vec<DatabasePayload>,
    cleanup: Option<CleanupOutcome>,
    terminal_exit: Option<AppExitCode>,
    lifecycle: RunLifecycle,
    publication: Option<PublicationIntent>,
}

#[derive(Debug, thiserror::Error)]
pub enum RunStoreError {
    #[error("run store {operation} failed for {path}: {source}")]
    Io {
        operation: &'static str,
        path: PathBuf,
        #[source]
        source: io::Error,
    },
    #[error("run store JSON failed: {source}")]
    Json {
        #[from]
        source: serde_json::Error,
    },
    #[error("path escapes run root: {path}")]
    PathEscape { path: PathBuf },
    #[error("managed path is a symlink or reparse point: {path}")]
    ReparsePoint { path: PathBuf },
    #[error("path is not an allowed database payload: {path}")]
    InvalidDatabasePath { path: PathBuf },
    #[error("artifact source is not a regular file: {path}")]
    InvalidArtifactSource { path: PathBuf },
    #[error("artifact destination is not in a public artifact namespace: {path}")]
    InvalidArtifactDestination { path: PathBuf },
    #[error("run lease is already held for {run_id}")]
    LeaseBusy { run_id: String },
    #[error("unknown plan step {step}")]
    UnknownStep { step: StepId },
    #[error("illegal transition for {step}: {from:?} -> {to:?}")]
    IllegalTransition {
        step: StepId,
        from: StepState,
        to: StepState,
    },
    #[error(
        "artifact was published at {destination:?}, but state persistence is pending: {source}"
    )]
    ArtifactPublishedStatePending {
        destination: ArtifactDestination,
        #[source]
        source: Box<RunStoreError>,
    },
    #[error("run state version overflow")]
    VersionOverflow,
}

fn io_error(operation: &'static str, path: impl AsRef<Path>, source: io::Error) -> RunStoreError {
    RunStoreError::Io {
        operation,
        path: path.as_ref().to_path_buf(),
        source,
    }
}

fn managed_runs(build_root: &Path, create: bool) -> Result<(PathBuf, Dir), RunStoreError> {
    if create {
        fs::create_dir_all(build_root)
            .map_err(|source| io_error("create build root", build_root, source))?;
    }
    let build = build_root
        .canonicalize()
        .map_err(|source| io_error("canonicalize build root", build_root, source))?;
    let runs = build.join("v8-ci");
    match fs::symlink_metadata(&runs) {
        Ok(metadata) if metadata.file_type().is_symlink() => {
            return Err(RunStoreError::ReparsePoint { path: runs });
        }
        Ok(_) => {}
        Err(source) if source.kind() == io::ErrorKind::NotFound && create => {
            fs::create_dir(&runs)
                .map_err(|source| io_error("create managed root", &runs, source))?;
        }
        Err(source) => return Err(io_error("inspect managed root", &runs, source)),
    }
    let canonical = runs
        .canonicalize()
        .map_err(|source| io_error("canonicalize managed root", &runs, source))?;
    if canonical.parent() != Some(build.as_path()) {
        return Err(RunStoreError::ReparsePoint { path: runs });
    }
    let build_dir = Dir::open_ambient_dir(&build, ambient_authority())
        .map_err(|source| io_error("pin build root", &build, source))?;
    let dir = build_dir
        .open_dir_nofollow("v8-ci")
        .map_err(|source| io_error("pin managed root", &canonical, source))?;
    Ok((canonical, dir))
}

fn open_leases(runs: &Dir) -> Result<Dir, RunStoreError> {
    match runs.symlink_metadata(LEASES_DIR) {
        Ok(metadata) if metadata.file_type().is_symlink() => {
            return Err(RunStoreError::ReparsePoint {
                path: PathBuf::from(LEASES_DIR),
            });
        }
        Ok(_) => {}
        Err(source) if source.kind() == io::ErrorKind::NotFound => runs
            .create_dir(LEASES_DIR)
            .map_err(|source| io_error("create lease directory", LEASES_DIR, source))?,
        Err(source) => return Err(io_error("inspect lease directory", LEASES_DIR, source)),
    }
    runs.open_dir_nofollow(LEASES_DIR)
        .map_err(|source| io_error("pin lease directory", LEASES_DIR, source))
}

fn safe_relative(path: &Path) -> Result<PathBuf, RunStoreError> {
    if path.as_os_str().is_empty()
        || path.is_absolute()
        || path
            .components()
            .any(|part| !matches!(part, Component::Normal(_) | Component::CurDir))
    {
        Err(RunStoreError::PathEscape {
            path: path.to_path_buf(),
        })
    } else {
        Ok(path.to_path_buf())
    }
}

fn ensure_parent_dirs(dir: &Dir, path: &Path) -> Result<(), RunStoreError> {
    if let Some(parent) = path.parent() {
        dir.create_dir_all(parent)
            .map_err(|source| io_error("create artifact directory", parent, source))?;
    }
    Ok(())
}

fn reject_reparse_chain(dir: &Dir, path: &Path) -> Result<(), RunStoreError> {
    reject_reparse_parents(dir, path)?;
    let metadata = dir
        .symlink_metadata(path)
        .map_err(|source| io_error("inspect managed path", path, source))?;
    if metadata.file_type().is_symlink() {
        Err(RunStoreError::ReparsePoint {
            path: path.to_path_buf(),
        })
    } else {
        Ok(())
    }
}

fn reject_reparse_parents(dir: &Dir, path: &Path) -> Result<(), RunStoreError> {
    reject_reparse_parents_io(dir, path)
        .map_err(|source| io_error("inspect path parents", path, source))
}

fn reject_reparse_parents_io(dir: &Dir, path: &Path) -> io::Result<()> {
    let mut current = PathBuf::new();
    if let Some(parent) = path.parent() {
        for component in parent.components() {
            current.push(component);
            match dir.symlink_metadata(&current) {
                Ok(metadata) if metadata.file_type().is_symlink() => {
                    return Err(io::Error::new(
                        io::ErrorKind::PermissionDenied,
                        "reparse point rejected",
                    ));
                }
                Ok(_) => {}
                Err(source) if source.kind() == io::ErrorKind::NotFound => break,
                Err(source) => return Err(source),
            }
        }
    }
    Ok(())
}

fn legal_transition(from: &StepState, to: &StepState) -> bool {
    matches!(
        (from, to),
        (
            StepState::Pending,
            StepState::Ready | StepState::Skipped { .. } | StepState::Cancelled { .. }
        ) | (
            StepState::Ready,
            StepState::Running | StepState::Skipped { .. } | StepState::Cancelled { .. }
        ) | (
            StepState::Running,
            StepState::Succeeded
                | StepState::TestFailed
                | StepState::InfraFailed
                | StepState::Cancelled { .. }
        )
    )
}

fn redact_reason(state: &mut StepState, redactions: &RedactionSet) {
    match state {
        StepState::Cancelled { reason } | StepState::Skipped { reason } => {
            reason.message = redactions.redact(&reason.message);
        }
        StepState::Pending
        | StepState::Ready
        | StepState::Running
        | StepState::Succeeded
        | StepState::TestFailed
        | StepState::InfraFailed => {}
    }
}

fn slash_path(path: &Path) -> String {
    path.to_string_lossy().replace('\\', "/")
}

fn payload_size(dir: &Dir, path: &Path) -> io::Result<u64> {
    let metadata = dir.symlink_metadata(path)?;
    if metadata.file_type().is_symlink() {
        return Ok(0);
    }
    if metadata.is_file() {
        return Ok(metadata.len());
    }
    let child = dir.open_dir(path)?;
    let mut total = 0_u64;
    for entry in child.entries()? {
        let entry = entry?;
        total = total.saturating_add(payload_size(&child, Path::new(&entry.file_name()))?);
    }
    Ok(total)
}

fn read_json<T: DeserializeOwned>(dir: &Dir, path: &Path) -> Result<T, RunStoreError> {
    let file = dir
        .open(path)
        .map_err(|source| io_error("open JSON", path, source))?;
    Ok(serde_json::from_reader(file)?)
}

fn atomic_json(
    dir: &Dir,
    ambient_root: &Path,
    path: &Path,
    value: &impl Serialize,
) -> Result<(), RunStoreError> {
    let name = path
        .file_name()
        .ok_or_else(|| RunStoreError::PathEscape {
            path: path.to_path_buf(),
        })?
        .to_string_lossy();
    let temporary = PathBuf::from(format!(".{name}.{}.tmp", Uuid::new_v4()));
    let result = (|| {
        let mut options = CapOpenOptions::new();
        options.write(true).create_new(true);
        let file = dir
            .open_with(&temporary, &options)
            .map_err(|source| io_error("create JSON temporary", &temporary, source))?
            .into_std();
        let mut writer = BufWriter::new(file);
        serde_json::to_writer_pretty(&mut writer, value)?;
        writer
            .flush()
            .map_err(|source| io_error("flush JSON temporary", &temporary, source))?;
        writer
            .get_ref()
            .sync_all()
            .map_err(|source| io_error("sync JSON temporary", &temporary, source))?;
        drop(writer);
        atomic_replace(&ambient_root.join(&temporary), &ambient_root.join(path))
            .map_err(|source| io_error("replace JSON", path, source))?;
        sync_directory(dir).map_err(|source| io_error("sync run directory", ".", source))?;
        Ok(())
    })();
    if result.is_err() {
        let _ = dir.remove_file(&temporary);
    }
    result
}

fn sync_directory(dir: &Dir) -> io::Result<()> {
    let result = dir.try_clone()?.into_std_file().sync_all();
    #[cfg(windows)]
    if let Err(error) = &result {
        // Windows does not support flushing ordinary directory handles.
        if matches!(error.raw_os_error(), Some(1 | 5 | 50 | 87)) {
            return Ok(());
        }
    }
    result
}

#[cfg(not(windows))]
fn publish_replace(dir: &Dir, _root: &Path, source: &Path, target: &Path) -> io::Result<()> {
    dir.rename(source, dir, target)
}

#[cfg(windows)]
fn publish_replace(dir: &Dir, root: &Path, source: &Path, target: &Path) -> io::Result<()> {
    let source_parent = dir.open_dir_nofollow(source.parent().unwrap_or(Path::new("")))?;
    let target_parent = dir.open_dir_nofollow(target.parent().unwrap_or(Path::new("")))?;
    let result = atomic_replace(&root.join(source), &root.join(target));
    drop((source_parent, target_parent));
    result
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
        .chain([0])
        .collect::<Vec<_>>();
    let source = source
        .as_os_str()
        .encode_wide()
        .chain([0])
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

#[cfg(test)]
mod tests {
    use super::*;
    use tempfile::tempdir;

    #[test]
    fn post_replace_failure_is_distinct_and_leaves_recovery_intent() {
        let temp = tempdir().expect("temp dir");
        let mut store = RunStore::create(temp.path()).expect("store");
        let stage = store.root().join("staging/stage.dt");
        fs::create_dir_all(stage.parent().expect("stage parent")).expect("stage directory");
        fs::write(&stage, b"artifact").expect("stage");
        let destination = ArtifactDestination::new("prepared/prepared.dt").expect("destination");
        store.fail_after_publication = true;

        assert!(matches!(
            store.publish_artifact(&stage, &destination),
            Err(RunStoreError::ArtifactPublishedStatePending { .. })
        ));
        assert!(store.root().join("prepared/prepared.dt").is_file());
        let record: RunRecord = read_json(&store.dir, Path::new(RUN_FILE)).expect("record");
        assert!(record.publication.is_some());
        assert!(record.artifacts.is_empty());
    }
}
