use crate::config::RedactionSet;
use crate::domain::{AppExitCode, Plan, StepId, StepState};
use crate::executor::RunnerIdentity;
use cap_fs_ext::{DirExt, FollowSymlinks, OpenOptionsFollowExt};
use cap_std::ambient_authority;
use cap_std::fs::{Dir, OpenOptions as CapOpenOptions};
use serde::{Deserialize, Serialize, de::DeserializeOwned};
use sha2::{Digest, Sha256};
use std::collections::BTreeMap;
use std::fs::{self, File};
use std::io::{self, BufWriter, Read, Write};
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
    pending_attempt_reason: Option<RunMessage>,
    _lease: RunLease,
    #[cfg(test)]
    fail_after_publication: bool,
    #[cfg(test)]
    fail_before_publication: bool,
}

impl RunStore {
    pub fn create(build_root: &Path, redactions: RedactionSet) -> Result<Self, RunStoreError> {
        let (runs_path, runs) = managed_runs(build_root, true)?;
        Self::reconcile_open(&runs_path, &runs)?;
        let id = Uuid::new_v4().to_string();
        #[cfg(windows)]
        let _runs_guard = windows_stabilize_parents(&runs, &runs_path, Path::new(&id))
            .map_err(|source| io_error("stabilize managed root", &id, source))?;
        runs.create_dir(&id)
            .map_err(|source| io_error("create run directory", &id, source))?;
        let dir = runs
            .open_dir_nofollow(&id)
            .map_err(|source| io_error("pin run directory", &id, source))?;
        let leases = open_leases(&runs, &runs_path)?;
        let lease = RunLease::acquire(&leases, &runs_path, &id)?
            .ok_or_else(|| RunStoreError::LeaseBusy { run_id: id.clone() })?;
        let mut store = Self {
            root: runs_path.join(&id),
            dir,
            record: RunRecord {
                v8_ci_version: env!("CARGO_PKG_VERSION").to_owned(),
                started_unix_ms: std::time::SystemTime::now()
                    .duration_since(std::time::UNIX_EPOCH)
                    .unwrap_or_default()
                    .as_millis(),
                ..RunRecord::default()
            },
            redactions,
            pending_attempt_reason: None,
            _lease: lease,
            #[cfg(test)]
            fail_after_publication: false,
            #[cfg(test)]
            fail_before_publication: false,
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

    pub fn registered_artifact_path(
        &self,
        relative: &str,
    ) -> Result<Option<PathBuf>, RunStoreError> {
        let Some(expected) = self.record.artifacts.get(relative) else {
            return Ok(None);
        };
        let relative = safe_relative(Path::new(relative))?;
        reject_reparse_chain(&self.dir, &relative)?;
        let (metadata, sha256) = sync_and_hash(&self.dir, &relative)?;
        if !metadata.is_file() || metadata.len() != expected.size || sha256 != expected.sha256 {
            return Err(RunStoreError::InvalidArtifactSource { path: relative });
        }
        Ok(Some(self.root.join(relative)))
    }

    pub fn write_profile(&mut self, profile: Option<&str>) -> Result<(), RunStoreError> {
        self.ensure_running("write profile")?;
        self.record.profile = profile.map(ToOwned::to_owned);
        self.persist()
    }

    pub fn notification_summary(&self) -> String {
        let icon = if self
            .record
            .states
            .values()
            .any(|state| matches!(state, StepState::InfraFailed | StepState::Cancelled { .. }))
        {
            "❌"
        } else if self
            .record
            .states
            .values()
            .any(|state| matches!(state, StepState::TestFailed))
        {
            "⚠️"
        } else {
            "✅"
        };
        let mut summary = format!(
            "{icon} v8-ci run {}: ",
            self.root
                .file_name()
                .and_then(|value| value.to_str())
                .unwrap_or("run")
        );
        for (index, (step, state)) in self.record.states.iter().enumerate() {
            if index > 0 {
                summary.push_str(", ");
            }
            summary.push_str(step);
            summary.push('=');
            summary.push_str(step_state_name(state));
            if summary.chars().count() >= 4096 {
                summary = summary.chars().take(4093).collect();
                summary.push_str("...");
                break;
            }
        }
        self.redactions.redact(&summary)
    }

    pub fn record_attempt(
        &mut self,
        step: &StepId,
        attempt: u32,
        outcome: &str,
        duration_ms: u128,
    ) -> Result<(), RunStoreError> {
        self.ensure_running("record attempt")?;
        self.record
            .attempt_history
            .entry(step.as_str().to_owned())
            .or_default()
            .push(AttemptRecord {
                attempt,
                outcome: self.redactions.redact(outcome),
                duration_ms,
                reason: self.pending_attempt_reason.take().or_else(|| {
                    default_attempt_reason(outcome).map(|(code, message)| RunMessage {
                        step: Some(step.as_str().to_owned()),
                        code: code.to_owned(),
                        message: message.to_owned(),
                    })
                }),
            });
        self.persist()
    }

    pub fn record_error(
        &mut self,
        step: Option<&str>,
        code: &str,
        message: &str,
    ) -> Result<(), RunStoreError> {
        let issue = self.issue(step, code, message);
        self.record.errors.push(issue);
        self.persist()
    }

    pub fn record_attempt_error(
        &mut self,
        step: &str,
        code: &str,
        message: &str,
    ) -> Result<(), RunStoreError> {
        let issue = self.issue(Some(step), code, message);
        self.record.errors.push(issue.clone());
        self.pending_attempt_reason = Some(issue);
        self.persist()
    }

    pub fn record_attempt_reason(
        &mut self,
        step: &str,
        code: &str,
        message: &str,
    ) -> Result<(), RunStoreError> {
        self.pending_attempt_reason = Some(self.issue(Some(step), code, message));
        self.persist()
    }

    pub fn record_attempt_warning(
        &mut self,
        step: &str,
        code: &str,
        message: &str,
    ) -> Result<(), RunStoreError> {
        let issue = self.issue(Some(step), code, message);
        self.record.warnings.push(issue.clone());
        self.pending_attempt_reason = Some(issue);
        self.persist()
    }

    pub fn summary_value(&self, exit: AppExitCode) -> serde_json::Value {
        let duration_ms = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap_or_default()
            .as_millis()
            .saturating_sub(self.record.started_unix_ms);
        serde_json::json!({
            "v8_ci_version": self.record.v8_ci_version,
            "profile": self.record.profile,
            "duration_ms": duration_ms,
            "exit": exit,
            "states": self.record.states,
            "attempt_history": self.record.attempt_history,
            "errors": self.record.errors,
            "warnings": self.record.warnings,
        })
    }

    pub fn write_plan(&mut self, plan: &Plan) -> Result<(), RunStoreError> {
        self.ensure_running("write plan")?;
        if self.record.plan_written {
            return Err(RunStoreError::PlanAlreadyWritten);
        }
        self.record.plan_written = true;
        self.record.states = plan
            .nodes()
            .iter()
            .map(|node| (node.id().as_str().to_owned(), StepState::Pending))
            .collect();
        self.persist()?;
        atomic_json(&self.dir, &self.root, Path::new(PLAN_FILE), plan)
    }

    pub fn write_runner_identity(
        &mut self,
        identity: &RunnerIdentity,
    ) -> Result<(), RunStoreError> {
        self.ensure_running("write runner identity")?;
        self.record.runner_identity = Some(PersistedRunnerIdentity {
            executable: identity.executable.clone(),
            image_id: identity.image_id.clone(),
            version: identity.version.to_string(),
        });
        self.persist()
    }

    pub fn transition(&mut self, step: &StepId, mut state: StepState) -> Result<(), RunStoreError> {
        self.ensure_running("transition step")?;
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
        self.record_message(step, &state);
        self.record.states.insert(step.as_str().to_owned(), state);
        self.persist()
    }

    pub fn transition_many(
        &mut self,
        transitions: &[(StepId, StepState)],
    ) -> Result<(), RunStoreError> {
        self.ensure_running("transition steps")?;
        for (step, state) in transitions {
            let current = self
                .record
                .states
                .get(step.as_str())
                .ok_or_else(|| RunStoreError::UnknownStep { step: step.clone() })?;
            if !legal_transition(current, state) {
                return Err(RunStoreError::IllegalTransition {
                    step: step.clone(),
                    from: current.clone(),
                    to: state.clone(),
                });
            }
        }
        for (step, state) in transitions {
            let mut state = state.clone();
            redact_reason(&mut state, &self.redactions);
            self.record_message(step, &state);
            self.record.states.insert(step.as_str().to_owned(), state);
        }
        self.persist()
    }

    pub fn publish_artifact(
        &mut self,
        staged: &Path,
        destination: &ArtifactDestination,
    ) -> Result<ArtifactMetadata, RunStoreError> {
        self.ensure_running("publish artifact")?;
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
        #[cfg(windows)]
        let _source_guards = windows_stabilize_parents(&self.dir, &self.root, &staged_relative)
            .map_err(|source| io_error("stabilize staged artifact", &staged_relative, source))?;
        reject_reparse_chain(&self.dir, &staged_relative)?;
        let (metadata, sha256) = sync_and_hash(&self.dir, &staged_relative)?;
        if !metadata.is_file() {
            return Err(RunStoreError::InvalidArtifactSource {
                path: staged_relative,
            });
        }
        ensure_parent_dirs(&self.dir, &self.root, destination.relative())?;
        #[cfg(windows)]
        let _target_guards =
            windows_stabilize_parents(&self.dir, &self.root, destination.relative()).map_err(
                |source| {
                    io_error(
                        "stabilize artifact destination",
                        destination.relative(),
                        source,
                    )
                },
            )?;
        reject_reparse_parents(&self.dir, destination.relative())?;
        if let Ok(metadata) = self.dir.symlink_metadata(destination.relative())
            && metadata.file_type().is_symlink()
        {
            return Err(RunStoreError::ReparsePoint {
                path: destination.relative().to_path_buf(),
            });
        }
        let artifact = ArtifactMetadata {
            relative_path: slash_path(destination.relative()),
            size: metadata.len(),
            sha256,
        };
        self.record.publication_failure = None;
        self.record.publication = Some(PublicationIntent {
            staged: staged_relative.clone(),
            destination: destination.clone(),
            metadata: artifact.clone(),
        });
        self.persist()?;

        #[cfg(test)]
        if self.fail_before_publication {
            return Err(io_error(
                "publish artifact",
                destination.relative(),
                io::Error::other("injected replacement failure"),
            ));
        }
        if let Err(source) = publish_replace(
            &self.dir,
            &self.root,
            &staged_relative,
            destination.relative(),
        ) {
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
        self.ensure_running("register infobase")?;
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

    pub fn allocate_file_infobase(
        &mut self,
        kind: DatabasePayloadKind,
        database: &Path,
    ) -> Result<DatabasePayload, RunStoreError> {
        self.ensure_running("allocate file infobase")?;
        let database =
            database
                .strip_prefix(&self.root)
                .map_err(|_| RunStoreError::PathEscape {
                    path: database.to_path_buf(),
                })?;
        let database = safe_relative(database)?;
        if database.file_name().is_none_or(|name| name != "1Cv8.1CD") {
            return Err(RunStoreError::InvalidDatabasePath { path: database });
        }
        let relative = match kind {
            DatabasePayloadKind::StagingOneCd | DatabasePayloadKind::PreparedOneCd => {
                database.clone()
            }
            DatabasePayloadKind::StepInfobase => database
                .parent()
                .ok_or_else(|| RunStoreError::InvalidDatabasePath {
                    path: database.clone(),
                })?
                .to_path_buf(),
            DatabasePayloadKind::PreparedDump | DatabasePayloadKind::IbcmdData => {
                return Err(RunStoreError::InvalidDatabasePath { path: database });
            }
        };
        if !kind.accepts(&relative) {
            return Err(RunStoreError::InvalidDatabasePath { path: relative });
        }
        reject_reparse_parents(&self.dir, &database)?;
        match self.dir.symlink_metadata(&relative) {
            Ok(metadata) if metadata.file_type().is_symlink() => {
                return Err(RunStoreError::ReparsePoint { path: relative });
            }
            Ok(_) => {
                return Err(io_error(
                    "allocate file infobase",
                    &relative,
                    io::Error::new(io::ErrorKind::AlreadyExists, "managed payload exists"),
                ));
            }
            Err(source) if source.kind() == io::ErrorKind::NotFound => {}
            Err(source) => {
                return Err(io_error("inspect managed payload", &relative, source));
            }
        }

        let payload = DatabasePayload { kind, relative };
        self.record.database_payloads.push(payload.clone());
        self.record.database_payloads.sort();
        self.persist()?;

        ensure_parent_dirs(&self.dir, &self.root, &database)?;
        Ok(payload)
    }

    pub fn verify_file_infobase(&self, database: &Path) -> Result<(), RunStoreError> {
        let relative =
            database
                .strip_prefix(&self.root)
                .map_err(|_| RunStoreError::PathEscape {
                    path: database.to_path_buf(),
                })?;
        let relative = safe_relative(relative)?;
        if relative.file_name().is_none_or(|name| name != "1Cv8.1CD") {
            return Err(RunStoreError::InvalidDatabasePath { path: relative });
        }
        reject_reparse_chain(&self.dir, &relative)?;
        let mut options = CapOpenOptions::new();
        options.read(true).follow(FollowSymlinks::No);
        let file = self
            .dir
            .open_with(&relative, &options)
            .map_err(|source| io_error("open initialized file infobase", &relative, source))?;
        let metadata = file
            .metadata()
            .map_err(|source| io_error("inspect initialized file infobase", &relative, source))?;
        if !metadata.is_file() {
            return Err(RunStoreError::InvalidDatabaseFile { path: relative });
        }
        Ok(())
    }

    pub fn cleanup_infobases(&mut self) -> Result<CleanupOutcome, RunStoreError> {
        self.ensure_running("cleanup infobases")?;
        self.cleanup_infobases_unchecked()
    }

    fn cleanup_infobases_unchecked(&mut self) -> Result<CleanupOutcome, RunStoreError> {
        let mut entries = Vec::new();
        let mut remaining_payloads = Vec::new();
        for payload in self.record.database_payloads.clone() {
            let started = Instant::now();
            let path = slash_path(&payload.relative);
            let (bytes, size_error) = match payload_size(&self.dir, &payload.relative) {
                Ok(bytes) => (bytes, None),
                Err(source) => (
                    0,
                    Some(CleanupFailure {
                        operation: CleanupOperation::InspectSize,
                        kind: format!("{:?}", source.kind()),
                        message: self.redactions.redact(&source.to_string()),
                    }),
                ),
            };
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
                size_error,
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
        remove_payload_confined(
            &self.dir,
            &self.root,
            &payload.relative,
            payload.kind.is_directory(),
        )
    }

    pub fn finish(
        &mut self,
        requested: AppExitCode,
        keep_failed_infobase: bool,
    ) -> Result<AppExitCode, RunStoreError> {
        self.ensure_running("finish run")?;
        let retain = keep_failed_infobase && requested != AppExitCode::Success;
        self.record.lifecycle = RunLifecycle::Terminalizing { requested, retain };
        self.persist()?;
        let cleanup = if retain {
            CleanupOutcome::retained(&self.record.database_payloads)
        } else {
            self.cleanup_infobases_unchecked()?
        };
        let exit = if cleanup.remaining.is_empty() || cleanup.retained {
            requested
        } else {
            AppExitCode::Infra
        };
        self.record.cleanup = Some(cleanup);
        self.record.terminal_exit = Some(exit);
        self.record.duration_ms = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap_or_default()
            .as_millis()
            .saturating_sub(self.record.started_unix_ms);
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
        let leases = open_leases(runs, runs_path)?;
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
            let Some(lease) = RunLease::acquire(&leases, runs_path, &id)? else {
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
                pending_attempt_reason: None,
                _lease: lease,
                #[cfg(test)]
                fail_after_publication: false,
                #[cfg(test)]
                fail_before_publication: false,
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
            let needs_cleanup = match store.record.lifecycle {
                RunLifecycle::Terminalizing { retain: false, .. } => true,
                RunLifecycle::Terminal {
                    retained: false, ..
                } => !store.record.database_payloads.is_empty(),
                RunLifecycle::Running
                | RunLifecycle::Terminalizing { retain: true, .. }
                | RunLifecycle::Terminal { retained: true, .. } => false,
            };
            if !needs_cleanup {
                continue;
            }
            let requested = match store.record.lifecycle {
                RunLifecycle::Terminalizing { requested, .. } => requested,
                RunLifecycle::Terminal { exit, .. } => exit,
                RunLifecycle::Running => AppExitCode::Infra,
            };
            let outcome = store.cleanup_infobases_unchecked()?;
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
        #[cfg(windows)]
        let _source_guards =
            windows_stabilize_existing_parents(&self.dir, &self.root, &intent.staged)
                .map_err(|source| io_error("stabilize staged artifact", &intent.staged, source))?;
        #[cfg(windows)]
        let _target_guards = windows_stabilize_existing_parents(
            &self.dir,
            &self.root,
            intent.destination.relative(),
        )
        .map_err(|source| {
            io_error(
                "stabilize artifact destination",
                intent.destination.relative(),
                source,
            )
        })?;
        match sync_and_hash(&self.dir, &intent.staged) {
            Ok((metadata, hash)) => {
                if !metadata.is_file()
                    || metadata.len() != intent.metadata.size
                    || hash != intent.metadata.sha256
                {
                    return self.fail_publication_recovery(
                        &intent,
                        PublicationFailureKind::ContentMismatch,
                    );
                }
                publish_replace(
                    &self.dir,
                    &self.root,
                    &intent.staged,
                    intent.destination.relative(),
                )
                .map_err(|source| {
                    io_error(
                        "recover artifact publication",
                        intent.destination.relative(),
                        source,
                    )
                })?;
            }
            Err(RunStoreError::Io { source, .. }) if source.kind() == io::ErrorKind::NotFound => {
                let destination_hash = hash_file(&self.dir, intent.destination.relative());
                if !matches!(destination_hash, Ok(ref hash) if hash == &intent.metadata.sha256) {
                    return self.fail_publication_recovery(
                        &intent,
                        PublicationFailureKind::ContentMismatch,
                    );
                }
            }
            Err(error) => return Err(error),
        }
        self.record
            .artifacts
            .insert(intent.metadata.relative_path.clone(), intent.metadata);
        self.record.publication = None;
        self.record.publication_failure = None;
        self.persist()
    }

    fn fail_publication_recovery(
        &mut self,
        intent: &PublicationIntent,
        kind: PublicationFailureKind,
    ) -> Result<(), RunStoreError> {
        self.record.publication_failure = Some(PublicationFailure {
            classification: AppExitCode::Infra,
            kind,
            message: "publication outcome is ambiguous; staged content is unavailable or changed"
                .to_owned(),
        });
        self.persist()?;
        Err(RunStoreError::PublicationRecoveryAmbiguous {
            destination: intent.destination.clone(),
        })
    }

    fn persist(&mut self) -> Result<(), RunStoreError> {
        self.record.version = self
            .record
            .version
            .checked_add(1)
            .ok_or(RunStoreError::VersionOverflow)?;
        atomic_json(&self.dir, &self.root, Path::new(RUN_FILE), &self.record)
    }

    fn ensure_running(&self, operation: &'static str) -> Result<(), RunStoreError> {
        if matches!(self.record.lifecycle, RunLifecycle::Running) {
            Ok(())
        } else {
            Err(RunStoreError::NotRunning { operation })
        }
    }

    fn record_message(&mut self, step: &StepId, state: &StepState) {
        if matches!(state, StepState::InfraFailed)
            && self.record.errors.last().is_some_and(|message| {
                message.step.as_deref() == Some(step.as_str()) && message.code != "infra-failed"
            })
        {
            return;
        }
        let (target, code, message) = match state {
            StepState::InfraFailed => (&mut self.record.errors, "infra-failed", "step failed"),
            StepState::TestFailed => (&mut self.record.warnings, "test-failed", "tests failed"),
            StepState::Cancelled { reason } => (
                &mut self.record.errors,
                "cancelled",
                reason.message.as_str(),
            ),
            StepState::Skipped { reason } => (
                &mut self.record.warnings,
                "skipped",
                reason.message.as_str(),
            ),
            _ => return,
        };
        target.push(RunMessage {
            step: Some(step.as_str().to_owned()),
            code: code.to_owned(),
            message: self.redactions.redact(message),
        });
    }

    fn issue(&self, step: Option<&str>, code: &str, message: &str) -> RunMessage {
        RunMessage {
            step: step.map(ToOwned::to_owned),
            code: code.to_owned(),
            message: self.redactions.redact(message),
        }
    }
}

/// Cross-process ownership of a run.
///
/// Windows uses a non-unlinkable named kernel mutex scoped by the canonical managed-root path and
/// run id. Unix uses an advisory lock file; callers on Unix must treat the managed root as writable
/// only by cooperating v8-ci processes because a same-user writer can replace advisory-lock paths.
pub struct RunLease {
    #[cfg(not(windows))]
    _file: File,
    #[cfg(windows)]
    mutex: std::os::windows::io::OwnedHandle,
    #[cfg(windows)]
    identity: String,
}

impl RunLease {
    #[cfg(not(windows))]
    fn acquire(
        leases: &Dir,
        _runs_path: &Path,
        run_id: &str,
    ) -> Result<Option<Self>, RunStoreError> {
        let path = format!("{run_id}.lock");
        let mut options = CapOpenOptions::new();
        options.read(true).write(true).create(true).truncate(false);
        options.follow(FollowSymlinks::No);
        let file = leases
            .open_with(&path, &options)
            .map_err(|source| io_error("open run lease", &path, source))?
            .into_std();
        match fs2::FileExt::try_lock_exclusive(&file) {
            Ok(()) => Ok(Some(Self { _file: file })),
            Err(source) if source.kind() == io::ErrorKind::WouldBlock => Ok(None),
            Err(source) => Err(io_error("lock run lease", path, source)),
        }
    }

    #[cfg(windows)]
    fn acquire(
        _leases: &Dir,
        runs_path: &Path,
        run_id: &str,
    ) -> Result<Option<Self>, RunStoreError> {
        use std::os::windows::ffi::OsStrExt;
        use std::os::windows::io::{FromRawHandle, OwnedHandle};
        use windows_sys::Win32::Foundation::{WAIT_ABANDONED, WAIT_OBJECT_0, WAIT_TIMEOUT};
        use windows_sys::Win32::System::Threading::{CreateMutexW, WaitForSingleObject};

        let mut hasher = Sha256::new();
        hasher.update(runs_path.to_string_lossy().to_lowercase().as_bytes());
        hasher.update([0]);
        hasher.update(run_id.as_bytes());
        let identity: String = hasher
            .finalize()
            .iter()
            .map(|byte| format!("{byte:02x}"))
            .collect();
        {
            let mut held = windows_held_leases().lock().map_err(|_| {
                io_error(
                    "track named run lease",
                    run_id,
                    io::Error::other("lease registry poisoned"),
                )
            })?;
            if !held.insert(identity.clone()) {
                return Ok(None);
            }
        }
        let name = std::ffi::OsString::from(format!("Local\\v8-ci-{identity}"))
            .encode_wide()
            .chain([0])
            .collect::<Vec<_>>();
        let handle = unsafe { CreateMutexW(std::ptr::null(), 0, name.as_ptr()) };
        if handle.is_null() {
            windows_release_lease_identity(&identity);
            return Err(io_error(
                "create named run lease",
                run_id,
                io::Error::last_os_error(),
            ));
        }
        let mutex = unsafe { OwnedHandle::from_raw_handle(handle) };
        match unsafe { WaitForSingleObject(handle, 0) } {
            WAIT_OBJECT_0 | WAIT_ABANDONED => Ok(Some(Self { mutex, identity })),
            WAIT_TIMEOUT => {
                windows_release_lease_identity(&identity);
                Ok(None)
            }
            _ => {
                windows_release_lease_identity(&identity);
                Err(io_error(
                    "lock named run lease",
                    run_id,
                    io::Error::last_os_error(),
                ))
            }
        }
    }
}

#[cfg(windows)]
fn windows_held_leases() -> &'static std::sync::Mutex<std::collections::BTreeSet<String>> {
    static HELD: std::sync::OnceLock<std::sync::Mutex<std::collections::BTreeSet<String>>> =
        std::sync::OnceLock::new();
    HELD.get_or_init(|| std::sync::Mutex::new(std::collections::BTreeSet::new()))
}

#[cfg(windows)]
fn windows_release_lease_identity(identity: &str) {
    if let Ok(mut held) = windows_held_leases().lock() {
        held.remove(identity);
    }
}

#[cfg(windows)]
impl Drop for RunLease {
    fn drop(&mut self) {
        use std::os::windows::io::AsRawHandle;
        use windows_sys::Win32::System::Threading::ReleaseMutex;

        unsafe {
            ReleaseMutex(self.mutex.as_raw_handle());
        }
        windows_release_lease_identity(&self.identity);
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
    #[serde(default)]
    pub sha256: String,
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
struct PublicationIntent {
    staged: PathBuf,
    destination: ArtifactDestination,
    metadata: ArtifactMetadata,
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
struct PublicationFailure {
    classification: AppExitCode,
    kind: PublicationFailureKind,
    message: String,
}

#[derive(Clone, Copy, Debug, Eq, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "kebab-case")]
enum PublicationFailureKind {
    ContentMismatch,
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
                let legacy = parts.len() == 3 && parts[2].as_os_str() == "infobase";
                let attempt = parts.len() == 4
                    && parts[2]
                        .as_os_str()
                        .to_str()
                        .and_then(|value| value.strip_prefix("attempt-"))
                        .and_then(|value| value.parse::<u32>().ok())
                        .is_some_and(|value| value > 0)
                    && parts[3].as_os_str() == "infobase";
                parts
                    .first()
                    .is_some_and(|part| part.as_os_str() == "steps")
                    && (legacy || attempt)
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
    InspectSize,
    RemoveFile,
    RemoveDirectory,
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
pub struct CleanupEntry {
    pub kind: DatabasePayloadKind,
    pub path: String,
    pub bytes: u64,
    pub duration_ms: u128,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub size_error: Option<CleanupFailure>,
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
        let total_bytes = entries
            .iter()
            .filter(|entry| entry.error.is_none())
            .map(|entry| entry.bytes)
            .sum();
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
    #[serde(default)]
    v8_ci_version: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    profile: Option<String>,
    #[serde(default)]
    started_unix_ms: u128,
    #[serde(default)]
    duration_ms: u128,
    #[serde(default)]
    attempt_history: BTreeMap<String, Vec<AttemptRecord>>,
    #[serde(default)]
    errors: Vec<RunMessage>,
    #[serde(default)]
    warnings: Vec<RunMessage>,
    #[serde(default)]
    plan_written: bool,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    runner_identity: Option<PersistedRunnerIdentity>,
    states: BTreeMap<String, StepState>,
    artifacts: BTreeMap<String, ArtifactMetadata>,
    database_payloads: Vec<DatabasePayload>,
    cleanup: Option<CleanupOutcome>,
    terminal_exit: Option<AppExitCode>,
    lifecycle: RunLifecycle,
    publication: Option<PublicationIntent>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    publication_failure: Option<PublicationFailure>,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
struct AttemptRecord {
    attempt: u32,
    outcome: String,
    duration_ms: u128,
    #[serde(skip_serializing_if = "Option::is_none")]
    reason: Option<RunMessage>,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
struct RunMessage {
    #[serde(skip_serializing_if = "Option::is_none")]
    step: Option<String>,
    code: String,
    message: String,
}

fn default_attempt_reason(outcome: &str) -> Option<(&'static str, &'static str)> {
    match outcome {
        "test-failed" => Some(("attempt.test-failed", "tests failed")),
        "infra-failed" => Some(("attempt.infra-failed", "infrastructure failed")),
        "cancelled" => Some(("attempt.cancelled", "attempt cancelled")),
        "skipped" => Some(("attempt.skipped", "attempt skipped")),
        _ => None,
    }
}

fn step_state_name(state: &StepState) -> &'static str {
    match state {
        StepState::Pending => "pending",
        StepState::Ready => "ready",
        StepState::Running => "running",
        StepState::Succeeded => "succeeded",
        StepState::TestFailed => "test-failed",
        StepState::InfraFailed => "infra-failed",
        StepState::Cancelled { .. } => "cancelled",
        StepState::Skipped { .. } => "skipped",
    }
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
struct PersistedRunnerIdentity {
    executable: Option<PathBuf>,
    image_id: Option<String>,
    version: String,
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
    #[error("initialized database is not a regular file: {path}")]
    InvalidDatabaseFile { path: PathBuf },
    #[error("artifact source is not a regular file: {path}")]
    InvalidArtifactSource { path: PathBuf },
    #[error("artifact destination is not in a public artifact namespace: {path}")]
    InvalidArtifactDestination { path: PathBuf },
    #[error("run lease is already held for {run_id}")]
    LeaseBusy { run_id: String },
    #[error("unknown plan step {step}")]
    UnknownStep { step: StepId },
    #[error("the run plan has already been initialized")]
    PlanAlreadyWritten,
    #[error("cannot {operation} unless the run is running")]
    NotRunning { operation: &'static str },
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
    #[error("artifact publication recovery is ambiguous for {destination:?}")]
    PublicationRecoveryAmbiguous { destination: ArtifactDestination },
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

fn open_leases(runs: &Dir, _runs_path: &Path) -> Result<Dir, RunStoreError> {
    match runs.symlink_metadata(LEASES_DIR) {
        Ok(metadata) if metadata.file_type().is_symlink() => {
            return Err(RunStoreError::ReparsePoint {
                path: PathBuf::from(LEASES_DIR),
            });
        }
        Ok(_) => {}
        Err(source) if source.kind() == io::ErrorKind::NotFound => {
            #[cfg(windows)]
            let _guard = windows_stabilize_parents(runs, _runs_path, Path::new(LEASES_DIR))
                .map_err(|source| io_error("stabilize lease directory", LEASES_DIR, source))?;
            runs.create_dir(LEASES_DIR)
                .map_err(|source| io_error("create lease directory", LEASES_DIR, source))?;
        }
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

#[cfg(not(windows))]
fn ensure_parent_dirs(dir: &Dir, _root: &Path, path: &Path) -> Result<(), RunStoreError> {
    if let Some(parent) = path.parent() {
        dir.create_dir_all(parent)
            .map_err(|source| io_error("create artifact directory", parent, source))?;
    }
    Ok(())
}

#[cfg(windows)]
fn ensure_parent_dirs(dir: &Dir, root: &Path, path: &Path) -> Result<(), RunStoreError> {
    let mut current = PathBuf::new();
    if let Some(parent) = path.parent() {
        for component in parent.components() {
            current.push(component);
            match dir.symlink_metadata(&current) {
                Ok(metadata) if metadata.is_dir() && !metadata.file_type().is_symlink() => continue,
                Ok(_) => {
                    return Err(RunStoreError::ReparsePoint {
                        path: current.clone(),
                    });
                }
                Err(source) if source.kind() == io::ErrorKind::NotFound => {
                    let _guards =
                        windows_stabilize_parents(dir, root, &current).map_err(|source| {
                            io_error("stabilize artifact directory", &current, source)
                        })?;
                    dir.create_dir(&current).map_err(|source| {
                        io_error("create artifact directory", &current, source)
                    })?;
                }
                Err(source) => {
                    return Err(io_error("inspect artifact directory", &current, source));
                }
            }
        }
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
                | StepState::Skipped { .. }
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

fn sync_and_hash(dir: &Dir, path: &Path) -> Result<(fs::Metadata, String), RunStoreError> {
    let mut options = CapOpenOptions::new();
    options.read(true).write(true).follow(FollowSymlinks::No);
    let mut file = dir
        .open_with(path, &options)
        .map_err(|source| io_error("open artifact for hashing", path, source))?
        .into_std();
    let metadata = file
        .metadata()
        .map_err(|source| io_error("inspect artifact for hashing", path, source))?;
    if !metadata.is_file() {
        return Err(RunStoreError::InvalidArtifactSource {
            path: path.to_path_buf(),
        });
    }
    file.sync_all()
        .map_err(|source| io_error("sync staged artifact", path, source))?;
    let hash = hash_reader(&mut file).map_err(|source| io_error("hash artifact", path, source))?;
    Ok((metadata, hash))
}

fn hash_file(dir: &Dir, path: &Path) -> Result<String, RunStoreError> {
    let mut options = CapOpenOptions::new();
    options.read(true).follow(FollowSymlinks::No);
    let mut file = dir
        .open_with(path, &options)
        .map_err(|source| io_error("open artifact for hashing", path, source))?
        .into_std();
    hash_reader(&mut file).map_err(|source| io_error("hash artifact", path, source))
}

fn hash_reader(reader: &mut File) -> io::Result<String> {
    let mut hasher = Sha256::new();
    let mut buffer = [0_u8; 8192];
    loop {
        let read = reader.read(&mut buffer)?;
        if read == 0 {
            break;
        }
        hasher.update(&buffer[..read]);
    }
    Ok(hasher
        .finalize()
        .iter()
        .map(|byte| format!("{byte:02x}"))
        .collect())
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
    #[cfg(windows)]
    let _guards = windows_stabilize_parents(dir, ambient_root, path)
        .map_err(|source| io_error("stabilize JSON path", path, source))?;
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
        replace_json(dir, ambient_root, &temporary, path)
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
    #[cfg(unix)]
    if let Err(error) = &result {
        // Some overlay/network filesystems expose directory handles that cannot be fsynced.
        if error.raw_os_error() == Some(libc::EBADF) {
            return Ok(());
        }
    }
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
fn replace_json(dir: &Dir, _root: &Path, source: &Path, target: &Path) -> io::Result<()> {
    dir.rename(source, dir, target)
}

#[cfg(windows)]
fn replace_json(dir: &Dir, root: &Path, source: &Path, target: &Path) -> io::Result<()> {
    windows_atomic_replace(dir, root, source, target)
}

#[cfg(not(windows))]
fn publish_replace(dir: &Dir, _root: &Path, source: &Path, target: &Path) -> io::Result<()> {
    dir.rename(source, dir, target)?;
    sync_publication_parents(dir, source, target)
}

#[cfg(windows)]
fn publish_replace(dir: &Dir, root: &Path, source: &Path, target: &Path) -> io::Result<()> {
    windows_atomic_replace(dir, root, source, target)?;
    sync_publication_parents(dir, source, target)
}

fn sync_publication_parents(dir: &Dir, source: &Path, target: &Path) -> io::Result<()> {
    let source_parent_path = match source.parent() {
        Some(parent) => parent,
        None => Path::new("."),
    };
    let source_parent = dir.open_dir_nofollow(source_parent_path)?;
    sync_directory(&source_parent)?;
    let target_parent_path = match target.parent() {
        Some(parent) => parent,
        None => Path::new("."),
    };
    let target_parent = dir.open_dir_nofollow(target_parent_path)?;
    sync_directory(&target_parent)
}

#[cfg(not(windows))]
fn remove_payload_confined(
    dir: &Dir,
    _root: &Path,
    path: &Path,
    is_directory: bool,
) -> io::Result<()> {
    if is_directory {
        dir.remove_dir_all(path)
    } else {
        dir.remove_file(path)
    }
}

#[cfg(windows)]
fn remove_payload_confined(
    dir: &Dir,
    root: &Path,
    path: &Path,
    is_directory: bool,
) -> io::Result<()> {
    windows_remove_payload(dir, root, path, is_directory)
}

#[cfg(windows)]
fn windows_stabilize_parents(dir: &Dir, root: &Path, path: &Path) -> io::Result<Vec<File>> {
    windows_stabilize_parent_chain(dir, root, path, false)
}

#[cfg(windows)]
fn windows_stabilize_existing_parents(
    dir: &Dir,
    root: &Path,
    path: &Path,
) -> io::Result<Vec<File>> {
    windows_stabilize_parent_chain(dir, root, path, true)
}

#[cfg(windows)]
fn windows_stabilize_parent_chain(
    dir: &Dir,
    root: &Path,
    path: &Path,
    stop_at_missing: bool,
) -> io::Result<Vec<File>> {
    let root_guard = windows_open_managed(root, true, false)?;
    let pinned_root = dir.try_clone()?.into_std_file();
    if windows_file_identity(&root_guard)? != windows_file_identity(&pinned_root)? {
        return Err(io::Error::new(
            io::ErrorKind::PermissionDenied,
            "managed root identity changed",
        ));
    }
    let mut guards = vec![root_guard];
    let mut current = PathBuf::new();
    if let Some(parent) = path.parent() {
        for component in parent.components() {
            if matches!(component, Component::CurDir) {
                continue;
            }
            current.push(component);
            match windows_open_managed(&root.join(&current), true, false) {
                Ok(guard) => guards.push(guard),
                Err(source) if stop_at_missing && source.kind() == io::ErrorKind::NotFound => {
                    break;
                }
                Err(source) => return Err(source),
            }
        }
    }
    Ok(guards)
}

#[cfg(windows)]
fn windows_atomic_replace(dir: &Dir, root: &Path, source: &Path, target: &Path) -> io::Result<()> {
    use std::os::windows::ffi::OsStrExt;
    use std::os::windows::io::AsRawHandle;
    use windows_sys::Win32::Storage::FileSystem::{
        FILE_RENAME_INFO, FileRenameInfo, FileRenameInfoEx, SetFileInformationByHandle,
    };
    use windows_sys::Win32::System::WindowsProgramming::{
        FILE_RENAME_FLAG_POSIX_SEMANTICS, FILE_RENAME_FLAG_REPLACE_IF_EXISTS,
    };

    // The source is renamed through its opened handle. Non-delete-sharing handles keep the
    // canonical run root and every source/target ancestor bound while the kernel resolves the
    // final target name, so replacing an ambient pathname cannot redirect the operation.
    let _source_guards = windows_stabilize_parents(dir, root, source)?;
    let _target_guards = windows_stabilize_parents(dir, root, target)?;
    let source_file = windows_open_managed(&root.join(source), false, true)?;
    let target_name = root
        .join(target)
        .as_os_str()
        .encode_wide()
        .collect::<Vec<_>>();
    // Keep a trailing UTF-16 NUL in the variable-length rename buffer. Although
    // FileNameLength excludes it, some Windows filesystems inspect the terminator.
    let buffer_size =
        std::mem::offset_of!(FILE_RENAME_INFO, FileName) + (target_name.len() + 1) * 2;
    let mut buffer = vec![0_u8; buffer_size];
    let info = buffer.as_mut_ptr().cast::<FILE_RENAME_INFO>();
    unsafe {
        (*info).Anonymous.Flags =
            FILE_RENAME_FLAG_REPLACE_IF_EXISTS | FILE_RENAME_FLAG_POSIX_SEMANTICS;
        (*info).RootDirectory = std::ptr::null_mut();
        (*info).FileNameLength = (target_name.len() * 2) as u32;
        std::ptr::copy_nonoverlapping(
            target_name.as_ptr(),
            std::ptr::addr_of_mut!((*info).FileName).cast::<u16>(),
            target_name.len(),
        );
    }
    match windows_retry_rename(
        || {
            if unsafe {
                SetFileInformationByHandle(
                    source_file.as_raw_handle(),
                    FileRenameInfoEx,
                    buffer.as_ptr().cast(),
                    buffer.len() as u32,
                )
            } == 0
            {
                Err(io::Error::last_os_error())
            } else {
                Ok(())
            }
        },
        std::thread::sleep,
    ) {
        Ok(()) => return Ok(()),
        Err(error) if error.raw_os_error() == Some(87) => {}
        Err(error) => return Err(error),
    }
    unsafe {
        (*info).Anonymous.ReplaceIfExists = 1;
    }
    windows_retry_rename(
        || {
            if unsafe {
                SetFileInformationByHandle(
                    source_file.as_raw_handle(),
                    FileRenameInfo,
                    buffer.as_ptr().cast(),
                    buffer.len() as u32,
                )
            } == 0
            {
                Err(io::Error::last_os_error())
            } else {
                Ok(())
            }
        },
        std::thread::sleep,
    )
}

#[cfg(windows)]
fn windows_retry_rename(
    mut operation: impl FnMut() -> io::Result<()>,
    mut pause: impl FnMut(std::time::Duration),
) -> io::Result<()> {
    const MAX_RETRIES: u32 = 12;
    for attempt in 0..MAX_RETRIES {
        match operation() {
            Ok(()) => return Ok(()),
            Err(error) if matches!(error.raw_os_error(), Some(5 | 32 | 33)) => {
                pause(std::time::Duration::from_millis(2_u64 << attempt));
            }
            Err(error) => return Err(error),
        }
    }
    operation()
}

#[cfg(windows)]
fn windows_remove_payload(
    dir: &Dir,
    root: &Path,
    path: &Path,
    is_directory: bool,
) -> io::Result<()> {
    let _guards = windows_stabilize_parents(dir, root, path)?;
    let payload = windows_open_managed(&root.join(path), is_directory, true)?;
    if payload.metadata()?.is_dir() != is_directory {
        return Err(io::Error::new(
            io::ErrorKind::InvalidInput,
            "payload kind changed",
        ));
    }
    if is_directory {
        windows_remove_directory(payload, &root.join(path))
    } else {
        windows_mark_delete(&payload)
    }
}

#[cfg(windows)]
fn windows_remove_directory(directory: File, ambient_path: &Path) -> io::Result<()> {
    let cap_dir = Dir::from_std_file(directory.try_clone()?);
    let names = cap_dir
        .entries()?
        .map(|entry| entry.map(|entry| entry.file_name()))
        .collect::<io::Result<Vec<_>>>()?;
    for name in names {
        let child_path = ambient_path.join(&name);
        let child = windows_open_managed(&child_path, true, true)
            .or_else(|_| windows_open_managed(&child_path, false, true))?;
        if child.metadata()?.is_dir() {
            windows_remove_directory(child, &child_path)?;
        } else {
            windows_mark_delete(&child)?;
        }
    }
    windows_mark_delete(&directory)
}

#[cfg(windows)]
fn windows_open_managed(path: &Path, directory: bool, delete: bool) -> io::Result<File> {
    use std::os::windows::fs::{MetadataExt, OpenOptionsExt};
    use windows_sys::Win32::Storage::FileSystem::{
        DELETE, FILE_ATTRIBUTE_REPARSE_POINT, FILE_FLAG_BACKUP_SEMANTICS,
        FILE_FLAG_OPEN_REPARSE_POINT, FILE_LIST_DIRECTORY, FILE_READ_ATTRIBUTES, FILE_SHARE_READ,
        FILE_SHARE_WRITE, SYNCHRONIZE,
    };

    let mut access = FILE_READ_ATTRIBUTES | SYNCHRONIZE;
    if directory {
        access |= FILE_LIST_DIRECTORY;
    }
    if delete {
        access |= DELETE;
    }
    let file = fs::OpenOptions::new()
        .access_mode(access)
        .share_mode(FILE_SHARE_READ | FILE_SHARE_WRITE)
        .custom_flags(FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT)
        .open(path)?;
    if file.metadata()?.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0 {
        return Err(io::Error::new(
            io::ErrorKind::PermissionDenied,
            "reparse point rejected",
        ));
    }
    Ok(file)
}

#[cfg(windows)]
fn windows_file_identity(file: &File) -> io::Result<(u32, u64)> {
    use std::os::windows::io::AsRawHandle;
    use windows_sys::Win32::Storage::FileSystem::{
        BY_HANDLE_FILE_INFORMATION, GetFileInformationByHandle,
    };

    let mut information = unsafe { std::mem::zeroed::<BY_HANDLE_FILE_INFORMATION>() };
    if unsafe { GetFileInformationByHandle(file.as_raw_handle(), &mut information) } == 0 {
        return Err(io::Error::last_os_error());
    }
    Ok((
        information.dwVolumeSerialNumber,
        (u64::from(information.nFileIndexHigh) << 32) | u64::from(information.nFileIndexLow),
    ))
}

#[cfg(windows)]
fn windows_mark_delete(file: &File) -> io::Result<()> {
    use std::os::windows::io::AsRawHandle;
    use windows_sys::Win32::Storage::FileSystem::{
        FILE_DISPOSITION_FLAG_DELETE, FILE_DISPOSITION_FLAG_IGNORE_READONLY_ATTRIBUTE,
        FILE_DISPOSITION_FLAG_POSIX_SEMANTICS, FILE_DISPOSITION_INFO_EX, FileDispositionInfoEx,
        SetFileInformationByHandle,
    };

    let disposition = FILE_DISPOSITION_INFO_EX {
        Flags: FILE_DISPOSITION_FLAG_DELETE
            | FILE_DISPOSITION_FLAG_POSIX_SEMANTICS
            | FILE_DISPOSITION_FLAG_IGNORE_READONLY_ATTRIBUTE,
    };
    if unsafe {
        SetFileInformationByHandle(
            file.as_raw_handle(),
            FileDispositionInfoEx,
            std::ptr::addr_of!(disposition).cast(),
            std::mem::size_of_val(&disposition) as u32,
        )
    } == 0
    {
        Err(io::Error::last_os_error())
    } else {
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[cfg(windows)]
    use std::time::Duration;
    use tempfile::tempdir;

    #[test]
    fn notification_summary_warns_for_test_failures_without_reporting_infra_failure() {
        let temp = tempdir().unwrap();
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        store
            .record
            .states
            .insert("v8.test.yaxunit".into(), StepState::TestFailed);
        let summary = store.notification_summary();
        assert!(summary.starts_with("⚠️ "));
        assert!(!summary.starts_with("❌ "));

        store.record.states.clear();
        store
            .record
            .states
            .insert("v8.test.yaxunit".into(), StepState::Succeeded);
        assert!(store.notification_summary().starts_with("✅ "));

        store
            .record
            .states
            .insert("notify.send".into(), StepState::InfraFailed);
        assert!(store.notification_summary().starts_with("❌ "));
    }

    #[test]
    fn notification_summary_truncates_only_at_unicode_boundaries() {
        let temp = tempdir().unwrap();
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        store.record.states.insert(
            format!("v8.test.{}", "я".repeat(4096)),
            StepState::Succeeded,
        );

        let summary = store.notification_summary();

        assert!(summary.chars().count() <= 4096);
        assert!(summary.ends_with("..."));
    }

    #[test]
    fn registered_artifact_path_rejects_tampered_bytes() {
        let temp = tempdir().unwrap();
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        let staged = store.root().join("staging/report.html");
        fs::create_dir_all(staged.parent().unwrap()).unwrap();
        fs::write(&staged, b"exact").unwrap();
        let destination =
            ArtifactDestination::new(Path::new("results/publications/report.publish/report.html"))
                .unwrap();
        store.publish_artifact(&staged, &destination).unwrap();
        let relative = "results/publications/report.publish/report.html";
        assert!(store.registered_artifact_path(relative).unwrap().is_some());
        fs::write(store.root().join(relative), b"tampered").unwrap();
        assert!(store.registered_artifact_path(relative).is_err());
    }

    #[cfg(unix)]
    #[test]
    fn directory_sync_tolerates_ebadf_from_directory_handle() {
        let temp = tempdir().expect("temp dir");
        let dir = Dir::open_ambient_dir(temp.path(), ambient_authority()).expect("open temp dir");
        sync_directory(&dir).expect("directory fsync is optional on unsupported filesystems");
    }

    #[cfg(windows)]
    #[test]
    fn windows_rename_retries_only_transient_errors_with_a_bound() {
        for code in [5, 32, 33] {
            let mut attempts = 0;
            let mut pauses = Vec::new();
            let result = windows_retry_rename(
                || {
                    attempts += 1;
                    if attempts < 3 {
                        Err(io::Error::from_raw_os_error(code))
                    } else {
                        Ok(())
                    }
                },
                |delay| pauses.push(delay),
            );

            assert!(result.is_ok());
            assert_eq!(attempts, 3);
            assert_eq!(pauses, [Duration::from_millis(2), Duration::from_millis(4)]);
        }

        let mut attempts = 0;
        let result = windows_retry_rename(
            || {
                attempts += 1;
                Err(io::Error::from_raw_os_error(5))
            },
            |_| {},
        );
        assert_eq!(attempts, 13);
        assert_eq!(result.expect_err("bounded retry").raw_os_error(), Some(5));

        let mut attempts = 0;
        windows_retry_rename(
            || {
                attempts += 1;
                if attempts < 9 {
                    Err(io::Error::from_raw_os_error(5))
                } else {
                    Ok(())
                }
            },
            |_| {},
        )
        .expect("transient access denial can outlive the shortest backoff");
        assert_eq!(attempts, 9);
    }

    #[cfg(windows)]
    #[test]
    fn windows_rename_outlasts_delayed_bind_mount_release() {
        let mut attempts = 0;
        let result = windows_retry_rename(
            || {
                attempts += 1;
                if attempts < 13 {
                    Err(io::Error::from_raw_os_error(5))
                } else {
                    Ok(())
                }
            },
            |_| {},
        );

        assert!(result.is_ok());
        assert_eq!(attempts, 13);
    }

    #[cfg(windows)]
    #[test]
    fn windows_rename_does_not_retry_permanent_or_fallback_errors() {
        for code in [2, 87] {
            let mut attempts = 0;
            let result = windows_retry_rename(
                || {
                    attempts += 1;
                    Err(io::Error::from_raw_os_error(code))
                },
                |_| {},
            );

            assert_eq!(attempts, 1);
            assert_eq!(
                result.expect_err("original error").raw_os_error(),
                Some(code)
            );
        }
    }

    #[test]
    fn post_replace_failure_is_distinct_and_leaves_recovery_intent() {
        let temp = tempdir().expect("temp dir");
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).expect("store");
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

    #[test]
    fn injected_replace_failure_preserves_existing_artifact_with_valid_source() {
        let temp = tempdir().expect("temp dir");
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).expect("store");
        let stage = store.root().join("staging/stage.dt");
        let target = store.root().join("prepared/prepared.dt");
        fs::create_dir_all(stage.parent().expect("stage parent")).expect("stage directory");
        fs::create_dir_all(target.parent().expect("target parent")).expect("target directory");
        fs::write(&stage, b"current").expect("stage");
        fs::write(&target, b"previous").expect("existing artifact");
        let destination = ArtifactDestination::new("prepared/prepared.dt").expect("destination");
        store.fail_before_publication = true;

        assert!(store.publish_artifact(&stage, &destination).is_err());
        assert_eq!(fs::read(&target).expect("existing artifact"), b"previous");
        assert_eq!(fs::read(&stage).expect("staged artifact"), b"current");
        let record: RunRecord = read_json(&store.dir, Path::new(RUN_FILE)).expect("record");
        assert!(record.publication.is_some());
    }

    #[cfg(windows)]
    #[test]
    fn windows_parent_guards_block_run_directory_swap() {
        let temp = tempdir().expect("temp dir");
        let store = RunStore::create(temp.path(), RedactionSet::default()).expect("store");
        fs::create_dir(store.root().join("prepared")).expect("prepared directory");
        let _guards =
            windows_stabilize_parents(&store.dir, &store.root, Path::new("prepared/prepared.dt"))
                .expect("stabilize parents");

        assert!(fs::rename(store.root(), store.root().with_extension("swapped")).is_err());
    }
}
