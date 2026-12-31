mod access;
mod gateway;
mod ownership;
pub use access::{RunStoreAccess, SharedRunStore};

use crate::ci_context::CiContext;
use crate::config::RedactionSet;
use crate::config::{CanonicalConfigSnapshot, ContinuationPolicy};
use crate::continuation::{
    GenerationRecord, GenerationStore, ManagedRunLocator, ProvisionalInvocationIdentity,
    RecoveryAction, ReservationError, ReservationIdentity, ReservationResource, ReservationStore,
    RunIdentity, TrustedBinaryIdentity, context_sha256, verify_trusted_binary,
};
use crate::domain::{AppExitCode, ExecutablePlanSnapshot, Plan, StepId, StepState};
use crate::executor::RunnerIdentity;
use cap_fs_ext::{DirExt, FollowSymlinks, OpenOptionsFollowExt};
use cap_std::ambient_authority;
use cap_std::fs::{Dir, OpenOptions as CapOpenOptions};
use serde::{Deserialize, Serialize, de::DeserializeOwned};
use sha2::{Digest, Sha256};
use std::collections::{BTreeMap, BTreeSet};
use std::fs::{self, File};
use std::io::{self, BufWriter, Read, Write};
use std::path::{Component, Path, PathBuf};
use std::time::Instant;
use uuid::Uuid;

fn stage_clock_unix_ms() -> u64 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .unwrap_or_default()
        .as_millis()
        .try_into()
        .unwrap_or(u64::MAX)
}

const RUN_FILE: &str = "run.json";

fn valid_consumer_stage(stage: &str) -> bool {
    !stage.contains('/')
        && crate::infobase::ConsumerIdentity::parse(stage)
            .is_some_and(|identity| identity.stage == stage)
}
const PLAN_FILE: &str = "plan.json";
const LEASES_DIR: &str = ".leases";
const CI_CONTEXT_FILE: &str = "ci-context.json";
const IDENTITY_FILE: &str = "identity.json";
const CONFIG_SNAPSHOT_FILE: &str = "config.snapshot.json";
const EXECUTABLE_PLAN_FILE: &str = "executable-plan.json";
const INVOCATION_INDEX_DIR: &str = ".index";

mod recovery;
pub(crate) use recovery::{
    ContainerObservation, GraphRecovery, RECOVERY_HTML_PATH, RECOVERY_RESULT_PATH,
    RecoveryPublication,
};

pub(crate) struct ManagedInspection {
    pub root: PathBuf,
    pub plan: Plan,
    pub snapshot: CanonicalConfigSnapshot,
    pub states: BTreeMap<StepId, StepState>,
    pub gateway_branches: BTreeMap<StepId, crate::domain::GatewayBranch>,
    pub artifacts: BTreeMap<String, ArtifactMetadata>,
    pub docker_identity: Option<crate::executor::DockerIdentity>,
}

pub struct RunStore {
    root: PathBuf,
    dir: Dir,
    record: RunRecord,
    redactions: RedactionSet,
    pending_attempt_reasons: BTreeMap<String, RunMessage>,
    _lease: RunLease,
    managed: Option<ManagedBinding>,
    #[cfg(test)]
    fail_after_publication: bool,
    #[cfg(test)]
    fail_before_publication: bool,
}

#[derive(Clone, Copy, Debug, Eq, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "kebab-case")]
pub enum StageLogLifecycle {
    Opening,
    Active,
    Completed,
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
pub struct StageLogMetadata {
    pub step_id: String,
    pub plan_position: u32,
    pub relative_path: String,
    pub lifecycle: StageLogLifecycle,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub started_unix_ms: Option<u64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub finished_unix_ms: Option<u64>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub pending_terminal_state: Option<StepState>,
}

struct ManagedBinding {
    locator: ManagedRunLocator,
    provisional: ProvisionalInvocationIdentity,
    identity: Option<RunIdentity>,
    durable_lock_root: PathBuf,
}

pub enum CleanupCandidate {
    Bound {
        locator: ManagedRunLocator,
        identity: RunIdentity,
    },
    Provisional {
        locator: ManagedRunLocator,
        identity: ProvisionalInvocationIdentity,
    },
}

#[derive(Clone, Debug)]
pub struct CleanOptions {
    pub run_id: Option<String>,
    pub completed_before_unix_ms: u128,
    pub root_id: Option<String>,
    pub dry_run: bool,
}

#[derive(Clone, Debug, Eq, PartialEq)]
pub enum CleanActionOutcome {
    Removed,
    WouldRemove,
}

#[derive(Clone, Debug)]
pub struct CleanAction {
    pub path: PathBuf,
    pub root_id: String,
    pub run_id: String,
    pub candidate_logical_bytes: u64,
    pub outcome: CleanActionOutcome,
}

#[derive(Clone, Debug, Default)]
pub struct CleanReport {
    pub diagnostics: Vec<crate::clean_report::CleanDiagnostic>,
    pub examined: usize,
    pub removed: usize,
    pub skipped: usize,
    pub failed: usize,
    pub candidate_logical_bytes: u64,
    pub removed_logical_bytes: u64,
    pub actions: Vec<CleanAction>,
}

impl CleanReport {
    fn record_failure(&mut self, path: &Path, operation: &str) {
        self.failed += 1;
        self.diagnostics.push(crate::clean_report::CleanDiagnostic {
            path: path.to_owned(),
            operation: operation.into(),
        });
    }
}

impl RunStore {
    pub(crate) fn freeze_release_extensions(
        &mut self,
        extensions: Vec<String>,
    ) -> Result<(), RunStoreError> {
        self.ensure_running("configure CFE export")?;
        self.record.release_extensions = Some(extensions);
        self.persist()
    }

    pub(crate) fn release_extensions(&self) -> Option<&[String]> {
        self.record.release_extensions.as_deref()
    }

    pub(crate) fn freeze_prepared_release_project(
        &mut self,
        project: serde_yaml::Value,
    ) -> Result<(), RunStoreError> {
        self.ensure_running("configure prepared release export")?;
        self.record.prepared_release_project = Some(project);
        self.persist()
    }

    pub(crate) fn prepared_release_project(&self) -> Option<&serde_yaml::Value> {
        self.record.prepared_release_project.as_ref()
    }
    /// Opens a retained ordinary run or abandoned local Docker prepare workspace,
    /// retaining its lease. Managed identities use the separate trusted path.
    pub fn open_local_workspace(build_root: &Path, id: &str) -> Result<Self, RunStoreError> {
        if !Uuid::parse_str(id).is_ok_and(|uuid| uuid.to_string() == id) {
            return Err(invalid_managed_identity("invalid local workspace run_id"));
        }
        let (runs_path, runs) = managed_runs(build_root, false)?;
        let leases = open_leases(&runs, &runs_path)?;
        let lease = RunLease::acquire(&leases, &runs_path, id)?
            .ok_or_else(|| RunStoreError::LeaseBusy { run_id: id.into() })?;
        let dir = runs
            .open_dir_nofollow(id)
            .map_err(|source| io_error("open local workspace", id, source))?;
        let record: RunRecord = read_json(&dir, Path::new(RUN_FILE))?;
        if dir.symlink_metadata(IDENTITY_FILE).is_ok()
            || dir.symlink_metadata(CONFIG_SNAPSHOT_FILE).is_ok()
            || !(record
                .prepare_workspace
                .as_ref()
                .is_some_and(|workspace| workspace.is_pending() && workspace.run_id == id)
                || (matches!(record.lifecycle, RunLifecycle::CleanupPending)
                    && read_json::<crate::executor::sonar::SonarResourceRecord>(
                        &dir,
                        Path::new("sonar-resources.json"),
                    )
                    .is_ok_and(|resources| resources.validate().is_ok()))
                || matches!(record.lifecycle, RunLifecycle::Terminal { .. }))
        {
            return Err(invalid_managed_identity(
                "local workspace is not eligible for unmanaged open",
            ));
        }
        let mut store = Self {
            root: runs_path.join(id),
            dir,
            record,
            redactions: RedactionSet::default(),
            pending_attempt_reasons: BTreeMap::new(),
            _lease: lease,
            managed: None,
            #[cfg(test)]
            fail_after_publication: false,
            #[cfg(test)]
            fail_before_publication: false,
        };
        store.recover_publication()?;
        store.preserve_pending_workspace()?;
        Ok(store)
    }

    pub(crate) fn selected_profile(&self) -> Option<String> {
        self.record.profile.clone()
    }

    pub(crate) fn cleaned_exit(&self) -> Option<AppExitCode> {
        if self.workspace_pending() {
            return None;
        }
        match self.record.lifecycle {
            RunLifecycle::Terminal {
                exit,
                retained: false,
            } if self.record.database_payloads.is_empty() && !self.has_server_ownership() => {
                Some(exit)
            }
            _ => None,
        }
    }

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
                external_log_marker_nonce: Uuid::new_v4().to_string(),
                started_unix_ms: std::time::SystemTime::now()
                    .duration_since(std::time::UNIX_EPOCH)
                    .unwrap_or_default()
                    .as_millis(),
                ..RunRecord::default()
            },
            redactions,
            pending_attempt_reasons: BTreeMap::new(),
            _lease: lease,
            managed: None,
            #[cfg(test)]
            fail_after_publication: false,
            #[cfg(test)]
            fail_before_publication: false,
        };
        store.persist()?;
        Ok(store)
    }

    pub fn create_invocation(
        policy: &ContinuationPolicy,
        managed_root_id: &str,
        context: &CiContext,
        binary: TrustedBinaryIdentity,
        redactions: RedactionSet,
    ) -> Result<Self, RunStoreError> {
        policy
            .validate()
            .map_err(|_| invalid_managed_identity("continuation policy validation failed"))?;
        let run_id = Uuid::new_v4().to_string();
        let locator = ManagedRunLocator::new(managed_root_id.to_owned(), context, run_id.clone())
            .map_err(|_| invalid_managed_identity("invalid managed run locator"))?;
        let context_hash = context_sha256(context)
            .map_err(|_| invalid_managed_identity("ci_context validation failed"))?;
        let provisional = ProvisionalInvocationIdentity {
            project: context.project.clone(),
            pipeline_id: context.pipeline_id.clone(),
            commit_sha: context.commit_sha.clone(),
            runner_instance_id: policy.runner_instance_id.clone(),
            run_id,
            ci_context_sha256: context_hash,
            binary,
            config_fingerprint: None,
            plan_sha256: None,
        };
        let (root, dir, lease) = managed_run_directory(policy, &locator, true)?;
        let mut store = Self {
            root,
            dir,
            record: RunRecord {
                v8_ci_version: env!("CARGO_PKG_VERSION").to_owned(),
                external_log_marker_nonce: Uuid::new_v4().to_string(),
                started_unix_ms: std::time::SystemTime::now()
                    .duration_since(std::time::UNIX_EPOCH)
                    .unwrap_or_default()
                    .as_millis(),
                ..RunRecord::default()
            },
            redactions,
            pending_attempt_reasons: BTreeMap::new(),
            _lease: lease,
            managed: Some(ManagedBinding {
                locator: locator.clone(),
                provisional: provisional.clone(),
                identity: None,
                durable_lock_root: policy.durable_lock_root.clone(),
            }),
            #[cfg(test)]
            fail_after_publication: false,
            #[cfg(test)]
            fail_before_publication: false,
        };
        atomic_json(&store.dir, &store.root, Path::new(CI_CONTEXT_FILE), context)?;
        atomic_json(
            &store.dir,
            &store.root,
            Path::new(IDENTITY_FILE),
            &provisional,
        )?;
        write_managed_index_for_binding(&store.root, &locator, &provisional)?;
        store.persist()?;
        Ok(store)
    }

    pub fn bootstrap_invocation(
        executable: &Path,
        policy: &ContinuationPolicy,
        managed_root_id: &str,
        context: &CiContext,
        redactions: RedactionSet,
    ) -> Result<Self, RunStoreError> {
        let binary = verify_trusted_binary(executable, policy)
            .map_err(|_| invalid_managed_identity("trusted continuation binary check failed"))?;
        Self::create_invocation(policy, managed_root_id, context, binary, redactions)
    }

    pub fn locator(&self) -> Option<&ManagedRunLocator> {
        self.managed.as_ref().map(|managed| &managed.locator)
    }

    pub fn identity(&self) -> Option<&RunIdentity> {
        self.managed
            .as_ref()
            .and_then(|managed| managed.identity.as_ref())
    }

    pub fn initialize_generation(&self) -> Result<GenerationRecord, RunStoreError> {
        if self.managed.is_none() {
            return Err(invalid_managed_identity("run is not managed"));
        }
        GenerationStore::initialize(&self.root).map_err(|_| RunStoreError::InvalidGeneration)
    }

    pub fn reconcile_generation(&self, now_unix_ms: u128) -> Result<RecoveryAction, RunStoreError> {
        if self.managed.is_none() {
            return Err(invalid_managed_identity("run is not managed"));
        }
        GenerationStore::open(&self.root)
            .and_then(|store| store.reconcile(now_unix_ms))
            .map_err(|_| RunStoreError::InvalidGeneration)
    }

    pub fn claim_reservation(
        &mut self,
        profile: &str,
        resource: ReservationResource,
    ) -> Result<(), RunStoreError> {
        let Some(managed) = self.managed.as_ref() else {
            return Ok(());
        };
        let identity = managed
            .identity
            .clone()
            .ok_or_else(|| invalid_managed_identity("managed run identity is not bound"))?;
        let reservations = ReservationStore::open(&managed.durable_lock_root)
            .map_err(|error| RunStoreError::reservation(&resource, error))?;
        reservations
            .claim(
                ReservationIdentity::Managed { run: identity },
                profile.to_owned(),
                resource.clone(),
            )
            .map_err(|error| RunStoreError::reservation(&resource, error))?;
        self.record.reservation = Some(PersistedReservation {
            profile: profile.to_owned(),
            resource,
            released: false,
        });
        self.persist()
    }

    pub fn verify_reservation(&self) -> Result<(), RunStoreError> {
        self.verify_server_resources()?;
        let (Some(managed), Some(reservation)) =
            (self.managed.as_ref(), self.record.reservation.as_ref())
        else {
            return Ok(());
        };
        if reservation.released {
            return Err(RunStoreError::InvalidReservation);
        }
        let identity = managed
            .identity
            .clone()
            .ok_or_else(|| invalid_managed_identity("managed run identity is not bound"))?;
        ReservationStore::open(&managed.durable_lock_root)
            .and_then(|store| {
                store.continue_owner(
                    &reservation.resource,
                    &ReservationIdentity::Managed { run: identity },
                    &reservation.profile,
                )
            })
            .map_err(|_| RunStoreError::InvalidReservation)?;
        Ok(())
    }

    pub fn begin_reservation_mutation(&self, operation: &str) -> Result<(), RunStoreError> {
        self.begin_server_resources_mutation(operation)?;
        if self
            .record
            .server_resources
            .as_ref()
            .is_some_and(|owned| owned.version == 1)
        {
            return Ok(());
        }
        let (Some(managed), Some(reservation)) =
            (self.managed.as_ref(), self.record.reservation.as_ref())
        else {
            return Ok(());
        };
        let identity = managed
            .identity
            .clone()
            .ok_or_else(|| invalid_managed_identity("managed run identity is not bound"))?;
        ReservationStore::open(&managed.durable_lock_root)
            .and_then(|store| {
                store.begin_mutation(
                    &reservation.resource,
                    &ReservationIdentity::Managed { run: identity },
                    operation,
                )
            })
            .map_err(|error| RunStoreError::reservation(&reservation.resource, error))?;
        Ok(())
    }

    pub fn complete_reservation_mutation(&self) -> Result<(), RunStoreError> {
        self.complete_server_resources_mutation()?;
        if self
            .record
            .server_resources
            .as_ref()
            .is_some_and(|owned| owned.version == 1)
        {
            return Ok(());
        }
        let (Some(managed), Some(reservation)) =
            (self.managed.as_ref(), self.record.reservation.as_ref())
        else {
            return Ok(());
        };
        let identity = managed
            .identity
            .clone()
            .ok_or_else(|| invalid_managed_identity("managed run identity is not bound"))?;
        ReservationStore::open(&managed.durable_lock_root)
            .and_then(|store| {
                store.complete_mutation(
                    &reservation.resource,
                    &ReservationIdentity::Managed { run: identity },
                )
            })
            .map_err(|_| RunStoreError::InvalidReservation)?;
        Ok(())
    }

    pub fn release_reservation(&mut self) -> Result<(), RunStoreError> {
        if self.record.blocks_graph_cleanup() {
            return Err(RunStoreError::GraphRecoveryRequired);
        }
        self.release_server_resources()?;
        let (Some(managed), Some(reservation)) =
            (self.managed.as_ref(), self.record.reservation.as_mut())
        else {
            return Ok(());
        };
        if reservation.released {
            return Ok(());
        }
        let identity = managed
            .identity
            .clone()
            .ok_or_else(|| invalid_managed_identity("managed run identity is not bound"))?;
        let recovering = self.record.graph_recovery.is_some();
        ReservationStore::open(&managed.durable_lock_root)
            .and_then(|store| {
                let identity = ReservationIdentity::Managed { run: identity };
                if recovering {
                    store.finish_release(&reservation.resource, &identity)
                } else {
                    store.release(&reservation.resource, &identity)
                }
            })
            .map_err(|_| RunStoreError::InvalidReservation)?;
        reservation.released = true;
        self.persist()
    }

    /// Private immutable input; deliberately excluded from public artifact metadata.
    pub fn freeze_syntax_exceptions(&mut self, bytes: &[u8]) -> Result<PathBuf, RunStoreError> {
        let relative = Path::new("inputs/syntax-exceptions.txt");
        if bytes.len() > 4 * 1024 * 1024 {
            return Err(RunStoreError::InvalidSyntaxInput);
        }
        ensure_parent_dirs(&self.dir, &self.root, relative)?;
        reject_reparse_chain(&self.dir, Path::new("inputs"))?;
        let mut options = CapOpenOptions::new();
        options
            .write(true)
            .create_new(true)
            .follow(FollowSymlinks::No);
        match self.dir.open_with(relative, &options) {
            Ok(mut file) => {
                file.write_all(bytes)
                    .map_err(|source| io_error("freeze syntax input", relative, source))?;
                file.sync_all()
                    .map_err(|source| io_error("sync syntax input", relative, source))?;
            }
            Err(error) if error.kind() == io::ErrorKind::AlreadyExists => {
                let mut read_options = CapOpenOptions::new();
                read_options.read(true).follow(FollowSymlinks::No);
                let file = self
                    .dir
                    .open_with(relative, &read_options)
                    .map_err(|source| io_error("read syntax input", relative, source))?;
                let mut existing = Vec::new();
                file.take(4 * 1024 * 1024 + 1)
                    .read_to_end(&mut existing)
                    .map_err(|source| io_error("check syntax input", relative, source))?;
                if Sha256::digest(&existing) != Sha256::digest(bytes) {
                    return Err(RunStoreError::InvalidSyntaxInput);
                }
            }
            Err(source) => return Err(io_error("create syntax input", relative, source)),
        }
        Ok(self.root.join(relative))
    }

    pub fn bind_plan(
        &mut self,
        config: &CanonicalConfigSnapshot,
        executable: &impl Serialize,
        plan: &Plan,
    ) -> Result<RunIdentity, RunStoreError> {
        if self.identity().is_some() || self.record.plan_written {
            return Err(RunStoreError::PlanAlreadyWritten);
        }
        if let Some(frozen) = &config.syntax_exceptions {
            if format!("{:x}", Sha256::digest(frozen.content.as_bytes())) != frozen.sha256 {
                return Err(RunStoreError::InvalidSyntaxInput);
            }
            self.freeze_syntax_exceptions(frozen.content.as_bytes())?;
        }
        let executable_bytes = serde_json::to_vec(executable)?;
        let plan_sha256 = format!("{:x}", Sha256::digest(&executable_bytes));
        atomic_json(
            &self.dir,
            &self.root,
            Path::new(CONFIG_SNAPSHOT_FILE),
            config,
        )?;
        atomic_json(
            &self.dir,
            &self.root,
            Path::new(EXECUTABLE_PLAN_FILE),
            executable,
        )?;
        self.write_plan(plan)?;
        let managed = self
            .managed
            .as_mut()
            .ok_or_else(|| invalid_managed_identity("run is not managed"))?;
        managed.provisional.config_fingerprint = Some(config.fingerprint());
        managed.provisional.plan_sha256 = Some(plan_sha256);
        let identity = RunIdentity::try_from(managed.provisional.clone())
            .map_err(|_| invalid_managed_identity("managed run identity is not bound"))?;
        atomic_json(&self.dir, &self.root, Path::new(IDENTITY_FILE), &identity)?;
        write_managed_index_for_binding(&self.root, &managed.locator, &identity)?;
        managed.identity = Some(identity.clone());
        Ok(identity)
    }

    pub(crate) fn inspect_managed(
        policy: &ContinuationPolicy,
        locator: &ManagedRunLocator,
        expected: &RunIdentity,
        context: &CiContext,
    ) -> Result<ManagedInspection, RunStoreError> {
        let (root, dir, _) = managed_state_directory(policy, locator, false)?;
        ensure_preflight_lease_available(&root, &locator.run_id)?;
        let (_, plan, snapshot, record) =
            read_managed_contents(&dir, policy, locator, expected, context)?;
        let states = record
            .states
            .iter()
            .map(|(id, state)| (StepId::new(id), state.clone()))
            .collect();
        let gateway_branches = record.completed_gateway_branches(&plan, &states)?;
        Ok(ManagedInspection {
            root,
            plan,
            snapshot,
            states,
            gateway_branches,
            artifacts: record.artifacts,
            docker_identity: record.docker_identity,
        })
    }

    pub fn open_managed(
        policy: &ContinuationPolicy,
        locator: &ManagedRunLocator,
        expected: &RunIdentity,
        context: &CiContext,
        redactions: RedactionSet,
    ) -> Result<(Self, Plan, CanonicalConfigSnapshot), RunStoreError> {
        let (root, dir, lease) = managed_run_directory(policy, locator, false)?;
        let (identity, plan, config, record) =
            read_managed_contents(&dir, policy, locator, expected, context)?;
        let provisional = ProvisionalInvocationIdentity {
            project: identity.project.clone(),
            pipeline_id: identity.pipeline_id.clone(),
            commit_sha: identity.commit_sha.clone(),
            runner_instance_id: identity.runner_instance_id.clone(),
            run_id: identity.run_id.clone(),
            ci_context_sha256: identity.ci_context_sha256.clone(),
            binary: identity.binary.clone(),
            config_fingerprint: Some(identity.config_fingerprint.clone()),
            plan_sha256: Some(identity.plan_sha256.clone()),
        };
        Ok((
            Self {
                root,
                dir,
                record,
                redactions,
                pending_attempt_reasons: BTreeMap::new(),
                _lease: lease,
                managed: Some(ManagedBinding {
                    locator: locator.clone(),
                    provisional,
                    identity: Some(identity),
                    durable_lock_root: policy.durable_lock_root.clone(),
                }),
                #[cfg(test)]
                fail_after_publication: false,
                #[cfg(test)]
                fail_before_publication: false,
            },
            plan,
            config,
        ))
    }

    pub(crate) fn inspect_provisional_cleanup(
        policy: &ContinuationPolicy,
        locator: &ManagedRunLocator,
        expected: &ProvisionalInvocationIdentity,
        context: &CiContext,
    ) -> Result<(), RunStoreError> {
        let (root, dir, _) = managed_state_directory(policy, locator, false)?;
        ensure_preflight_lease_available(&root, &locator.run_id)?;
        let (_, record) = read_provisional_contents(&dir, policy, locator, expected, context)?;
        if !matches!(
            record.lifecycle,
            RunLifecycle::Running | RunLifecycle::CleanupPending
        ) {
            return Err(invalid_managed_identity(
                "provisional run is not eligible for cleanup",
            ));
        }
        Ok(())
    }

    pub fn open_provisional(
        policy: &ContinuationPolicy,
        locator: &ManagedRunLocator,
        expected: &ProvisionalInvocationIdentity,
        context: &CiContext,
        redactions: RedactionSet,
    ) -> Result<Self, RunStoreError> {
        if expected.config_fingerprint.is_some() || expected.plan_sha256.is_some() {
            return Err(invalid_managed_identity(
                "provisional identity unexpectedly bound to config or plan",
            ));
        }
        let (root, dir, lease) = managed_run_directory(policy, locator, false)?;
        let (identity, record) =
            read_provisional_contents(&dir, policy, locator, expected, context)?;
        Ok(Self {
            root,
            dir,
            record,
            redactions,
            pending_attempt_reasons: BTreeMap::new(),
            _lease: lease,
            managed: Some(ManagedBinding {
                locator: locator.clone(),
                provisional: identity,
                identity: None,
                durable_lock_root: policy.durable_lock_root.clone(),
            }),
            #[cfg(test)]
            fail_after_publication: false,
            #[cfg(test)]
            fail_before_publication: false,
        })
    }

    pub fn locate_managed(
        policy: &ContinuationPolicy,
        context: &CiContext,
        run_id: &str,
    ) -> Result<(ManagedRunLocator, RunIdentity), RunStoreError> {
        let mut found = None;
        for managed_root_id in policy.managed_state_roots.keys() {
            let locator =
                ManagedRunLocator::new(managed_root_id.clone(), context, run_id.to_owned())
                    .map_err(|_| invalid_managed_identity("invalid managed run locator"))?;
            let Ok(identity) = read_managed_index::<RunIdentity>(policy, &locator) else {
                continue;
            };
            if identity.project != context.project {
                return Err(invalid_managed_identity("index identity.project mismatch"));
            }
            if identity.pipeline_id != context.pipeline_id {
                return Err(invalid_managed_identity(
                    "index identity.pipeline_id mismatch",
                ));
            }
            if identity.commit_sha != context.commit_sha {
                return Err(invalid_managed_identity(
                    "index identity.commit_sha mismatch",
                ));
            }
            if identity.runner_instance_id != policy.runner_instance_id {
                return Err(invalid_managed_identity(
                    "index identity.runner_instance_id mismatch",
                ));
            }
            if identity.run_id != run_id {
                return Err(invalid_managed_identity("index identity.run_id mismatch"));
            }
            if found.is_some() {
                return Err(invalid_managed_identity(
                    "duplicate managed run found across roots",
                ));
            }
            found = Some((locator, identity));
        }
        found.ok_or_else(|| invalid_managed_identity("managed run not found in invocation index"))
    }

    pub fn locate_cleanup_candidate(
        policy: &ContinuationPolicy,
        context: &CiContext,
    ) -> Result<CleanupCandidate, RunStoreError> {
        Self::locate_indexed_candidate(policy, context, None)
    }

    pub(crate) fn locate_indexed_candidate(
        policy: &ContinuationPolicy,
        context: &CiContext,
        exact_run_id: Option<&str>,
    ) -> Result<CleanupCandidate, RunStoreError> {
        let mut found = None;
        for managed_root_id in policy.managed_state_roots.keys() {
            let probe =
                ManagedRunLocator::new(managed_root_id.clone(), context, "probe".to_owned())
                    .map_err(|_| invalid_managed_identity("invalid managed run locator"))?;
            let configured = policy
                .managed_state_roots
                .get(managed_root_id)
                .ok_or_else(|| invalid_managed_identity("unknown managed_root_id in policy"))?;
            reject_absolute_reparse_chain(configured)?;
            let pipeline = configured
                .canonicalize()
                .map_err(|source| io_error("canonicalize managed root", configured, source))?
                .join(&probe.project_key)
                .join(&probe.pipeline_id);
            let index = pipeline.join(INVOCATION_INDEX_DIR);
            if !index.is_dir() {
                continue;
            }
            reject_absolute_reparse_chain(&index)?;
            let entries = fs::read_dir(&index)
                .map_err(|source| io_error("enumerate invocation index", &index, source))?
                .take(1_025)
                .collect::<Result<Vec<_>, _>>()
                .map_err(|source| io_error("read invocation index", &index, source))?;
            if entries.len() > 1_024 {
                return Err(invalid_managed_identity(
                    "invocation index exceeds entry limit",
                ));
            }
            for entry in entries {
                let file_type = entry
                    .file_type()
                    .map_err(|source| io_error("inspect invocation index", entry.path(), source))?;
                if !file_type.is_file() || file_type.is_symlink() {
                    return Err(invalid_managed_identity(
                        "unexpected non-regular entry in invocation index",
                    ));
                }
                let Some(run_id) = entry
                    .path()
                    .file_stem()
                    .and_then(|value| value.to_str())
                    .map(str::to_owned)
                else {
                    return Err(invalid_managed_identity(
                        "invalid filename in invocation index",
                    ));
                };
                if exact_run_id.is_some_and(|expected| expected != run_id) {
                    continue;
                }
                let locator = ManagedRunLocator::new(managed_root_id.clone(), context, run_id)
                    .map_err(|_| invalid_managed_identity("invalid managed run locator"))?;
                let candidate =
                    if let Ok(identity) = read_managed_index::<RunIdentity>(policy, &locator) {
                        if identity.project != context.project
                            || identity.pipeline_id != context.pipeline_id
                            || identity.commit_sha != context.commit_sha
                            || identity.runner_instance_id != policy.runner_instance_id
                        {
                            continue;
                        }
                        CleanupCandidate::Bound {
                            locator: locator.clone(),
                            identity,
                        }
                    } else if let Ok(identity) =
                        read_managed_index::<ProvisionalInvocationIdentity>(policy, &locator)
                    {
                        if identity.project != context.project
                            || identity.pipeline_id != context.pipeline_id
                            || identity.commit_sha != context.commit_sha
                            || identity.runner_instance_id != policy.runner_instance_id
                            || identity.config_fingerprint.is_some()
                            || identity.plan_sha256.is_some()
                        {
                            continue;
                        }
                        CleanupCandidate::Provisional {
                            locator: locator.clone(),
                            identity,
                        }
                    } else {
                        continue;
                    };
                let run_path = configured
                    .canonicalize()
                    .map_err(|source| io_error("canonicalize managed root", configured, source))?
                    .join(locator.relative_path());
                reject_absolute_reparse_chain(&run_path)?;
                let run_dir = Dir::open_ambient_dir(&run_path, ambient_authority())
                    .map_err(|source| io_error("open cleanup candidate", &run_path, source))?;
                let record: RunRecord = read_json(&run_dir, Path::new(RUN_FILE))?;
                if !matches!(
                    record.lifecycle,
                    RunLifecycle::Running | RunLifecycle::CleanupPending
                ) && !record.graph_recovery.as_ref().is_some_and(|recovery| {
                    recovery.cleanup.is_some()
                        && matches!(candidate, CleanupCandidate::Bound { .. })
                }) {
                    continue;
                }
                if matches!(candidate, CleanupCandidate::Bound { .. }) {
                    let snapshot: CanonicalConfigSnapshot =
                        read_json(&run_dir, Path::new(CONFIG_SNAPSHOT_FILE))?;
                    let enabled = snapshot
                        .canonical
                        .get("cleanup")
                        .and_then(|value| value.get("enabled"))
                        .and_then(serde_json::Value::as_bool)
                        .unwrap_or(true);
                    if !enabled
                        && record.graph_recovery.is_none()
                        && !record
                            .prepare_workspace
                            .as_ref()
                            .is_some_and(|workspace| workspace.is_pending())
                    {
                        continue;
                    }
                }
                if found.is_some() {
                    return Err(invalid_managed_identity(
                        "multiple active cleanup candidates found for pipeline",
                    ));
                }
                found = Some(candidate);
            }
        }
        found.ok_or_else(|| invalid_managed_identity("no active cleanup candidate found"))
    }

    pub fn locate_manual_cleanup(
        policy: &ContinuationPolicy,
        run_id: &str,
        root_id: Option<&str>,
    ) -> Result<(ManagedRunLocator, RunIdentity, CiContext), RunStoreError> {
        uuid::Uuid::parse_str(run_id)
            .map_err(|_| invalid_managed_identity("invalid run_id UUID for manual cleanup"))?;
        let roots = match root_id {
            Some(id) => vec![(
                id,
                policy
                    .managed_state_roots
                    .get(id)
                    .ok_or_else(|| invalid_managed_identity("unknown root_id in policy"))?,
            )],
            None => policy
                .managed_state_roots
                .iter()
                .map(|(id, root)| (id.as_str(), root))
                .collect(),
        };
        let mut found = None;
        for (id, root) in roots {
            reject_absolute_reparse_chain(root)?;
            let root = root
                .canonicalize()
                .map_err(|source| io_error("canonicalize managed root", root, source))?;
            let projects = bounded_directories(&root)?;
            for project in projects {
                for pipeline in bounded_directories(&project)? {
                    let index_file = pipeline
                        .join(INVOCATION_INDEX_DIR)
                        .join(format!("{run_id}.json"));
                    if !index_file.is_file() {
                        continue;
                    }
                    reject_absolute_reparse_chain(&index_file)?;
                    let identity: RunIdentity =
                        serde_json::from_slice(&fs::read(&index_file).map_err(|source| {
                            io_error("read manual cleanup index", &index_file, source)
                        })?)?;
                    let context_path = pipeline.join(run_id).join(CI_CONTEXT_FILE);
                    reject_absolute_reparse_chain(&context_path)?;
                    let context: CiContext =
                        serde_json::from_slice(&fs::read(&context_path).map_err(|source| {
                            io_error("read manual cleanup context", &context_path, source)
                        })?)?;
                    let locator =
                        ManagedRunLocator::new(id.to_owned(), &context, run_id.to_owned())
                            .map_err(|_| invalid_managed_identity("invalid managed run locator"))?;
                    if identity.run_id != run_id {
                        return Err(invalid_managed_identity("manual cleanup run_id mismatch"));
                    }
                    if identity.runner_instance_id != policy.runner_instance_id {
                        return Err(invalid_managed_identity(
                            "manual cleanup runner_instance_id mismatch",
                        ));
                    }
                    if identity.project != context.project {
                        return Err(invalid_managed_identity(
                            "manual cleanup project mismatch",
                        ));
                    }
                    if identity.pipeline_id != context.pipeline_id {
                        return Err(invalid_managed_identity(
                            "manual cleanup pipeline_id mismatch",
                        ));
                    }
                    if identity.commit_sha != context.commit_sha {
                        return Err(invalid_managed_identity(
                            "manual cleanup commit_sha mismatch",
                        ));
                    }
                    if found.is_some() {
                        return Err(invalid_managed_identity(
                            "duplicate managed run found for manual cleanup",
                        ));
                    }
                    found = Some((locator, identity, context));
                }
            }
        }
        found.ok_or_else(|| invalid_managed_identity("manual cleanup run not found"))
    }

    pub fn root(&self) -> &Path {
        &self.root
    }

    pub fn set_redactions(&mut self, redactions: RedactionSet) {
        self.redactions = redactions;
    }

    pub(crate) fn redactions(&self) -> RedactionSet {
        self.redactions.clone()
    }

    pub(crate) fn has_stage(&self, id: &str) -> bool {
        self.record.states.contains_key(id)
    }

    pub fn state_snapshot(&self) -> BTreeMap<StepId, StepState> {
        self.record
            .states
            .iter()
            .map(|(id, state)| (StepId::new(id.clone()), state.clone()))
            .collect()
    }

    pub fn recover_interrupted_steps(&mut self) -> Result<Vec<StepId>, RunStoreError> {
        self.ensure_running("recover interrupted steps")?;
        let interrupted = self
            .record
            .states
            .iter()
            .filter(|(_, state)| matches!(state, StepState::Running))
            .map(|(id, _)| StepId::new(id))
            .collect::<Vec<_>>();
        if interrupted.is_empty() {
            return Ok(interrupted);
        }
        for step in &interrupted {
            self.record
                .states
                .insert(step.as_str().to_owned(), StepState::Ready);
            self.record.warnings.push(RunMessage {
                step: Some(step.as_str().to_owned()),
                code: "continuation.recovered".to_owned(),
                message: "interrupted step was requeued from the durable journal".to_owned(),
            });
        }
        self.persist()?;
        Ok(interrupted)
    }

    pub fn portable_artifact_paths(&self) -> Vec<PathBuf> {
        let mut paths = self
            .record
            .artifacts
            .keys()
            .filter(|path| {
                path.starts_with("results/tests/yaxunit/")
                    || crate::steps::sonar::portable_result_path(path)
                    || path.starts_with("results/tests/syntax/")
                    || path.starts_with("results/tests/va/")
                    || path.starts_with("results/publications/report.publish/")
                    || (path.starts_with("results/publications/release.publish/")
                        && path.ends_with(".json"))
            })
            .map(PathBuf::from)
            .collect::<Vec<_>>();
        if self.dir.exists("inputs/syntax-exceptions.txt") {
            paths.push(PathBuf::from("inputs/syntax-exceptions.txt"));
        }
        paths
    }

    pub fn artifact_metadata_with_prefix(&self, prefix: &str) -> Vec<ArtifactMetadata> {
        self.record
            .artifacts
            .iter()
            .filter(|(path, _)| path.starts_with(prefix))
            .map(|(_, metadata)| metadata.clone())
            .collect()
    }

    pub fn artifact_metadata(&self, relative: &str) -> Option<ArtifactMetadata> {
        self.record.artifacts.get(relative).cloned()
    }

    pub(crate) fn latest_completed_attempt(&self, step: &str) -> Option<u32> {
        self.record
            .attempt_history
            .get(step)?
            .iter()
            .map(|record| record.attempt)
            .max()
    }

    pub fn prepared_file_payload(
        &self,
    ) -> Result<Option<(PathBuf, DatabasePayload)>, RunStoreError> {
        let Some(payload) = self
            .record
            .database_payloads
            .iter()
            .find(|payload| payload.kind == DatabasePayloadKind::PreparedOneCd)
            .cloned()
        else {
            return Ok(None);
        };
        let path = self.root.join(&payload.relative);
        self.verify_file_infobase(&path)?;
        Ok(Some((path, payload)))
    }

    pub fn prepared_dump_payload(&self) -> Result<Option<PathBuf>, RunStoreError> {
        let Some(payload) = self
            .record
            .database_payloads
            .iter()
            .find(|payload| payload.kind == DatabasePayloadKind::PreparedDump)
        else {
            return Ok(None);
        };
        if payload.relative != Path::new("prepared/prepared.dt") {
            return Err(invalid_managed_identity(
                "unexpected prepared dump payload path",
            ));
        }
        let expected = self
            .record
            .artifacts
            .get("prepared/prepared.dt")
            .ok_or_else(|| invalid_managed_identity("prepared dump artifact metadata missing"))?;
        reject_reparse_chain(&self.dir, &payload.relative)?;
        let (metadata, hash) = sync_and_hash(&self.dir, &payload.relative)?;
        if metadata.len() != expected.size || hash != expected.sha256 {
            return Err(invalid_managed_identity(
                "prepared dump artifact integrity mismatch",
            ));
        }
        Ok(Some(self.root.join(&payload.relative)))
    }

    pub fn reservation_resource(&self) -> Option<&ReservationResource> {
        self.record
            .reservation
            .as_ref()
            .map(|value| &value.resource)
    }

    pub fn ci_context(&self) -> Result<Option<CiContext>, RunStoreError> {
        if self.managed.is_none() {
            return Ok(None);
        }
        read_json(&self.dir, Path::new(CI_CONTEXT_FILE)).map(Some)
    }

    pub fn begin_server_barrier(
        &mut self,
        reference: &str,
        destination: &Path,
    ) -> Result<(), RunStoreError> {
        self.ensure_running("begin server barrier")?;
        if self.record.server_barrier.is_some()
            || !self.record.server_group_barriers.is_empty()
            || reference.is_empty()
            || reference.len() > 1_024
        {
            return Err(RunStoreError::InvalidServerBarrier);
        }
        let relative = safe_relative(destination.strip_prefix(&self.root).map_err(|_| {
            RunStoreError::PathEscape {
                path: destination.to_path_buf(),
            }
        })?)?;
        if !(relative.starts_with("staging/cf")
            && relative.extension().is_some_and(|ext| ext == "cf")
            || relative.starts_with("staging/cfe")
                && relative.extension().is_some_and(|ext| ext == "cfe"))
        {
            return Err(RunStoreError::InvalidServerBarrier);
        }
        self.record.server_barrier = Some(ServerBarrierIntent {
            reference: reference.to_owned(),
            destination: relative,
            phase: ServerBarrierPhase::Intent,
        });
        self.persist()
    }

    pub fn advance_server_barrier(
        &mut self,
        phase: ServerBarrierPhase,
    ) -> Result<(), RunStoreError> {
        self.ensure_running("advance server barrier")?;
        let barrier = self
            .record
            .server_barrier
            .as_mut()
            .ok_or(RunStoreError::InvalidServerBarrier)?;
        let legal = matches!(
            (barrier.phase, phase),
            (ServerBarrierPhase::Intent, ServerBarrierPhase::Denied)
                | (ServerBarrierPhase::Denied, ServerBarrierPhase::Quiesced)
                | (ServerBarrierPhase::Quiesced, ServerBarrierPhase::Exported)
        );
        if !legal {
            return Err(RunStoreError::InvalidServerBarrier);
        }
        barrier.phase = phase;
        self.persist()
    }

    pub fn server_barrier(&self) -> Option<&ServerBarrierIntent> {
        self.record.server_barrier.as_ref()
    }

    pub fn clear_server_barrier(&mut self) -> Result<(), RunStoreError> {
        self.record.server_barrier = None;
        self.persist()
    }

    pub fn begin_consumer_server_barrier(
        &mut self,
        stage: &str,
        reference: &str,
        destination: &Path,
    ) -> Result<(), RunStoreError> {
        self.begin_group_server_barrier(stage, reference, destination)
    }

    pub fn advance_consumer_server_barrier(
        &mut self,
        stage: &str,
        phase: ServerBarrierPhase,
    ) -> Result<(), RunStoreError> {
        self.advance_group_server_barrier(stage, phase)
    }

    pub fn clear_consumer_server_barrier(&mut self, stage: &str) -> Result<(), RunStoreError> {
        self.clear_group_server_barrier(stage)
    }

    pub fn begin_group_server_barrier(
        &mut self,
        group: &str,
        reference: &str,
        destination: &Path,
    ) -> Result<(), RunStoreError> {
        self.ensure_running("begin VA group server barrier")?;
        if !valid_consumer_stage(group)
            || reference.is_empty()
            || reference.len() > 1024
            || self.record.server_barrier.is_some()
            || self.record.server_group_barriers.contains_key(group)
            || self
                .record
                .server_group_barriers
                .values()
                .any(|intent| intent.reference.eq_ignore_ascii_case(reference))
        {
            return Err(RunStoreError::InvalidServerBarrier);
        }
        let relative = safe_relative(destination.strip_prefix(&self.root).map_err(|_| {
            RunStoreError::PathEscape {
                path: destination.to_path_buf(),
            }
        })?)?;
        if !relative.starts_with(Path::new("staging/cf").join(group))
            || relative.extension().and_then(|value| value.to_str()) != Some("cf")
        {
            return Err(RunStoreError::InvalidServerBarrier);
        }
        self.record.server_group_barriers.insert(
            group.to_owned(),
            ServerBarrierIntent {
                reference: reference.to_owned(),
                destination: relative,
                phase: ServerBarrierPhase::Intent,
            },
        );
        self.persist()
    }

    pub fn advance_group_server_barrier(
        &mut self,
        group: &str,
        phase: ServerBarrierPhase,
    ) -> Result<(), RunStoreError> {
        self.ensure_running("advance VA group server barrier")?;
        let barrier = self
            .record
            .server_group_barriers
            .get_mut(group)
            .ok_or(RunStoreError::InvalidServerBarrier)?;
        if !matches!(
            (barrier.phase, phase),
            (ServerBarrierPhase::Intent, ServerBarrierPhase::Denied)
                | (ServerBarrierPhase::Denied, ServerBarrierPhase::Quiesced)
                | (ServerBarrierPhase::Quiesced, ServerBarrierPhase::Exported)
        ) {
            return Err(RunStoreError::InvalidServerBarrier);
        }
        barrier.phase = phase;
        self.persist()
    }

    pub fn group_server_barriers(&self) -> &BTreeMap<String, ServerBarrierIntent> {
        &self.record.server_group_barriers
    }

    pub fn clear_group_server_barrier(&mut self, group: &str) -> Result<(), RunStoreError> {
        if self.record.server_group_barriers.remove(group).is_none() {
            return Err(RunStoreError::InvalidServerBarrier);
        }
        self.persist()
    }

    pub fn begin_external_publication(
        &mut self,
        intent: ExternalPublicationIntent,
    ) -> Result<(), RunStoreError> {
        self.ensure_running("begin external publication")?;
        if self.record.external_publication.as_ref() == Some(&intent) {
            return Ok(());
        }
        if self.record.external_publication.is_some()
            || intent.provider.is_empty()
            || intent.provider.len() > 64
            || intent.operation_id.is_empty()
            || intent.operation_id.len() > 512
            || intent.request_sha256.len() != 64
            || !intent
                .request_sha256
                .bytes()
                .all(|byte| byte.is_ascii_hexdigit())
        {
            return Err(RunStoreError::InvalidExternalPublication);
        }
        self.record.external_publication = Some(intent);
        self.persist()
    }

    pub fn external_publication(&self) -> Option<&ExternalPublicationIntent> {
        self.record.external_publication.as_ref()
    }

    pub fn clear_external_publication(&mut self) -> Result<(), RunStoreError> {
        self.record.external_publication = None;
        self.persist()
    }

    pub fn begin_notification_intent(
        &mut self,
        intent: ExternalPublicationIntent,
    ) -> Result<(), RunStoreError> {
        self.ensure_running("begin notification")?;
        if self.record.notification_intent.as_ref() == Some(&intent) {
            return Ok(());
        }
        if self.record.notification_intent.is_some()
            || intent.provider != "telegram"
            || intent.operation_id.is_empty()
            || intent.request_sha256.len() != 64
            || !intent
                .request_sha256
                .bytes()
                .all(|byte| byte.is_ascii_hexdigit())
        {
            return Err(RunStoreError::InvalidExternalPublication);
        }
        self.record.notification_intent = Some(intent);
        self.record.notification_acknowledged_batches = 0;
        self.record.notification_in_flight_batch = None;
        self.persist()
    }

    pub fn prepare_notification_delivery(
        &mut self,
        intent: ExternalPublicationIntent,
        message: String,
        manifest: Vec<String>,
    ) -> Result<String, RunStoreError> {
        self.prepare_notification_bundle(intent, message, manifest, None, None)
    }

    pub(crate) fn prepare_notification_bundle(
        &mut self,
        intent: ExternalPublicationIntent,
        message: String,
        manifest: Vec<String>,
        bundle: Option<uuid::Uuid>,
        stage: Option<&StepId>,
    ) -> Result<String, RunStoreError> {
        self.ensure_running("prepare notification delivery")?;
        if let Some(existing) = &self.record.notification_intent {
            if existing.provider == intent.provider
                && existing.operation_id == intent.operation_id
                && self.record.notification_attachment_manifest == manifest
                && let Some(message) = &self.record.notification_message
            {
                return Ok(message.clone());
            }
            return Err(RunStoreError::InvalidExternalPublication);
        }
        if intent.provider != "telegram"
            || intent.operation_id.is_empty()
            || intent.request_sha256.len() != 64
            || !intent
                .request_sha256
                .bytes()
                .all(|byte| byte.is_ascii_hexdigit())
        {
            return Err(RunStoreError::InvalidExternalPublication);
        }
        self.record.notification_intent = Some(intent);
        self.record.notification_acknowledged_batches = 0;
        self.record.notification_in_flight_batch = None;
        self.record.notification_message = Some(message.clone());
        self.record.notification_attachment_manifest = manifest;
        self.record.notification_bundle = bundle;
        self.record.notification_stage = stage.map(|id| id.as_str().to_owned());
        self.persist()?;
        Ok(message)
    }

    pub(crate) fn notification_bundle(&self) -> Option<(Option<uuid::Uuid>, &[String])> {
        self.record.notification_intent.as_ref()?;
        Some((self.record.notification_bundle, &self.record.notification_attachment_manifest))
    }

    pub const fn notification_delivery_checkpoint(&self) -> (u32, Option<u32>) {
        (
            self.record.notification_acknowledged_batches,
            self.record.notification_in_flight_batch,
        )
    }

    pub fn mark_notification_batch_in_flight(&mut self, index: u32) -> Result<(), RunStoreError> {
        self.ensure_running("mark notification batch in flight")?;
        if self.record.notification_intent.is_none()
            || self.record.notification_in_flight_batch.is_some()
            || index != self.record.notification_acknowledged_batches
        {
            return Err(RunStoreError::InvalidExternalPublication);
        }
        self.record.notification_in_flight_batch = Some(index);
        self.persist()
    }

    pub fn acknowledge_notification_batch(&mut self, index: u32) -> Result<(), RunStoreError> {
        self.ensure_running("acknowledge notification batch")?;
        if self.record.notification_in_flight_batch != Some(index)
            || index != self.record.notification_acknowledged_batches
        {
            return Err(RunStoreError::InvalidExternalPublication);
        }
        self.record.notification_in_flight_batch = None;
        self.record.notification_acknowledged_batches += 1;
        self.persist()
    }

    pub fn reject_notification_batch(&mut self, index: u32) -> Result<(), RunStoreError> {
        self.ensure_running("reject notification batch")?;
        if self.record.notification_in_flight_batch != Some(index) {
            return Err(RunStoreError::InvalidExternalPublication);
        }
        self.record.notification_in_flight_batch = None;
        self.persist()
    }

    pub fn clear_notification_intent(&mut self) -> Result<(), RunStoreError> {
        self.reset_notification_intent();
        self.persist()
    }

    fn reset_notification_intent(&mut self) {
        self.record.notification_intent = None;
        self.record.notification_message = None;
        self.record.notification_attachment_manifest.clear();
        self.record.notification_bundle = None;
        self.record.notification_stage = None;
        self.record.notification_acknowledged_batches = 0;
        self.record.notification_in_flight_batch = None;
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

    pub fn notification_started_unix_ms(&self) -> u128 {
        self.record.started_unix_ms
    }

    pub fn notification_duration_ms(&self) -> u128 {
        std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .unwrap_or_default()
            .as_millis()
            .saturating_sub(self.record.started_unix_ms)
    }

    pub fn begin_va_execution(
        &mut self,
        step: &str,
        attempt: u32,
        database: &str,
    ) -> Result<(), RunStoreError> {
        self.ensure_running("record VA execution")?;
        let group = step
            .strip_prefix("v8.test.va.")
            .is_some_and(|suffix| !suffix.is_empty() && suffix.bytes().all(|b| b.is_ascii_digit()));
        let planned = if self.record.plan_written {
            let plan: NotificationPlan = read_json(&self.dir, Path::new(PLAN_FILE))?;
            plan.nodes.iter().any(|node| {
                node.id.as_str() == step && node.step.as_ref().and_then(|payload| payload.kind) == Some(crate::config::StepKind::Va)
            })
        } else {
            true
        };
        if !planned
            || (!self.record.plan_written && !(step == "v8.test.va" || group))
            || attempt == 0
            || database.trim().is_empty()
            || database.len() > 4096
            || database.chars().any(char::is_control)
            || self
                .record
                .va_group_executions
                .get(step)
                .is_some_and(|records| {
                    records
                        .last()
                        .is_some_and(|record| record.attempt >= attempt)
                })
        {
            return Err(RunStoreError::InvalidTestStatistics);
        }
        let database = self.redactions.redact(database);
        self.record
            .va_group_executions
            .entry(step.to_owned())
            .or_default()
            .push(VaGroupExecution {
                attempt,
                database,
                container: None,
                empty_selection: false,
            });
        self.persist()
    }

    pub fn mark_va_empty_selection(&mut self, diagnostic_step: &str) -> Result<(), RunStoreError> {
        self.ensure_running("record empty VA selection")?;
        let Some((step, attempt)) = diagnostic_step.rsplit_once("/attempt-") else {
            return Ok(());
        };
        let Ok(attempt) = attempt.parse::<u32>() else {
            return Ok(());
        };
        let step = if matches!(step, "va" | "v8-test-va") {
            "v8.test.va"
        } else {
            step
        };
        if let Some(record) = self
            .record
            .va_group_executions
            .get_mut(step)
            .and_then(|records| records.iter_mut().find(|record| record.attempt == attempt))
        {
            record.empty_selection = true;
        }
        self.persist()
    }

    pub fn note_va_container(
        &mut self,
        diagnostic_step: &str,
        container: &str,
    ) -> Result<(), RunStoreError> {
        self.ensure_running("record VA container")?;
        let Some((step, attempt)) = diagnostic_step.rsplit_once("/attempt-") else {
            return Ok(());
        };
        let Ok(attempt) = attempt.parse::<u32>() else {
            return Ok(());
        };
        let step = if matches!(step, "va" | "v8-test-va") {
            "v8.test.va"
        } else {
            step
        };
        let Some(record) = self
            .record
            .va_group_executions
            .get_mut(step)
            .and_then(|records| records.iter_mut().find(|record| record.attempt == attempt))
        else {
            return Ok(());
        };
        if container.trim().is_empty()
            || container.len() > 256
            || container.chars().any(char::is_control)
            || record.container.is_some()
        {
            return Err(RunStoreError::InvalidTestStatistics);
        }
        record.container = Some(self.redactions.redact(container));
        self.persist()
    }

    pub fn record_test_statistics(
        &mut self,
        step: &str,
        statistics: TestStatistics,
    ) -> Result<(), RunStoreError> {
        self.ensure_running("record test statistics")?;
        let is_test = if self.record.plan_written {
            let plan: NotificationPlan = read_json(&self.dir, Path::new(PLAN_FILE))?;
            plan.nodes.iter().any(|node| {
                node.id.as_str() == step
                    && node.step.as_ref().and_then(|step| step.kind)
                        .is_some_and(crate::config::StepKind::is_test)
            })
        } else {
            matches!(step, "v8.syntax" | "v8.test.yaxunit" | "v8.test.va")
        };
        if !is_test
            || statistics
                .passed
                .saturating_add(statistics.failed)
                .saturating_add(statistics.skipped)
                .saturating_add(statistics.errors)
                > statistics.total
        {
            return Err(RunStoreError::InvalidTestStatistics);
        }
        self.record
            .test_statistics
            .insert(step.to_owned(), statistics);
        self.persist()
    }

    pub(crate) fn clear_test_statistics(&mut self, step: &str) -> Result<(), RunStoreError> {
        self.ensure_running("clear test statistics")?;
        if self.record.test_statistics.remove(step).is_some() {
            self.persist()?;
        }
        Ok(())
    }

    pub fn notification_steps(&self) -> Result<Vec<NotificationStepRecord>, RunStoreError> {
        let mut plan: NotificationPlan = read_json(&self.dir, Path::new(PLAN_FILE))?;
        plan.nodes.sort_by_key(|node| node.ordinal);
        Ok(plan
            .nodes
            .into_iter()
            .filter_map(|node| {
                let id = node.id.as_str();
                let state = self.record.states.get(id)?;
                (state.is_terminal() && !matches!(id, "notify.send" | "v8.cleanup")).then(|| {
                    let duration = self
                        .record
                        .attempt_history
                        .get(id)
                        .map(|attempts| attempts.iter().map(|attempt| attempt.duration_ms).sum())
                        .unwrap_or(0);
                    (
                        id.to_owned(),
                        state.clone(),
                        duration,
                        self.record.test_statistics.get(id).copied(),
                        node.va_group,
                    )
                })
            })
            .collect())
    }

    pub fn record_cumulative_outcome(
        &mut self,
        segment: AppExitCode,
    ) -> Result<AppExitCode, RunStoreError> {
        let merged = merge_exit(
            self.record.cumulative_exit.unwrap_or(AppExitCode::Success),
            segment,
        );
        self.record.cumulative_exit = Some(merged);
        self.persist()?;
        Ok(merged)
    }

    pub fn cumulative_outcome(&self) -> AppExitCode {
        self.record.cumulative_exit.unwrap_or(AppExitCode::Success)
    }

    pub fn latest_attempt_failure(&self, step: &str) -> Option<(&str, &str)> {
        let attempt = self.record.attempt_history.get(step)?.last()?;
        if attempt.outcome != "infra-failed" {
            return None;
        }
        let reason = attempt.reason.as_ref()?;
        Some((&reason.code, &reason.message))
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
                reason: self
                    .pending_attempt_reasons
                    .remove(step.as_str())
                    .or_else(|| {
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
        self.pending_attempt_reasons
            .insert(attempt_reason_key(step).to_owned(), issue);
        self.persist()
    }

    pub fn record_attempt_reason(
        &mut self,
        step: &str,
        code: &str,
        message: &str,
    ) -> Result<(), RunStoreError> {
        self.pending_attempt_reasons.insert(
            attempt_reason_key(step).to_owned(),
            self.issue(Some(step), code, message),
        );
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
        self.pending_attempt_reasons
            .insert(attempt_reason_key(step).to_owned(), issue);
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
            "sonarqube": self.sonar_result().ok().flatten(),
        })
    }

    pub fn sonar_result(&self) -> Result<Option<crate::steps::sonar::SonarResult>, RunStoreError> {
        let relative = "results/sonar/sonar.scan/result.json";
        let Some(metadata) = self.artifact_metadata(relative) else {
            return Ok(None);
        };
        if metadata.size > 256 * 1024 {
            return Err(RunStoreError::InvalidArtifactSource {
                path: relative.into(),
            });
        }
        self.registered_artifact_path(relative)?;
        let result: crate::steps::sonar::SonarResult = read_json(&self.dir, Path::new(relative))?;
        if result.submission().is_some() {
            let succeeded = if self.record.plan_written {
                let plan: NotificationPlan = read_json(&self.dir, Path::new(PLAN_FILE))?;
                plan.nodes.iter().any(|node| {
                    node.step.as_ref().and_then(|step| step.kind) == Some(crate::config::StepKind::SonarScan)
                        && self.record.states.get(node.id.as_str()) == Some(&StepState::Succeeded)
                })
            } else {
                self.record.states.get("sonar.scan") == Some(&StepState::Succeeded)
            };
            if !succeeded {
                return Ok(None);
            }
        }
        Ok(Some(result))
    }

    pub fn write_plan(&mut self, plan: &Plan) -> Result<(), RunStoreError> {
        self.ensure_running("write plan")?;
        if self.record.plan_written {
            return Err(RunStoreError::PlanAlreadyWritten);
        }
        self.set_execution_intent(plan)?;
        self.record.plan_written = true;
        self.record.states = plan
            .nodes()
            .iter()
            .map(|node| (node.id().as_str().to_owned(), StepState::Pending))
            .collect();
        self.persist()?;
        atomic_json(&self.dir, &self.root, Path::new(PLAN_FILE), plan)
    }

    pub fn set_execution_intent(&mut self, plan: &Plan) -> Result<(), RunStoreError> {
        self.ensure_running("record execution selection")?;
        self.record.selection = plan.selection().cloned();
        let has_step = |kind| plan.nodes().iter().any(|node| node.payload().built_in_kind() == Some(kind));
        let optional_cleanup = plan.execution().expanded && has_step(crate::config::StepKind::Prepare);
        self.record.cleanup_intent = if (plan.selection().is_some() || optional_cleanup)
            && !has_step(crate::config::StepKind::Cleanup)
        {
            CleanupIntent::NotSelected
        } else {
            CleanupIntent::Selected
        };
        self.persist()
    }

    pub fn begin_stage_log(
        &mut self,
        step: &StepId,
        plan_position: u32,
    ) -> Result<StageLogMetadata, RunStoreError> {
        self.ensure_running("register stage log")?;
        let plan: NotificationPlan = read_json(&self.dir, Path::new(PLAN_FILE))?;
        if !plan
            .nodes
            .iter()
            .any(|node| node.id == *step && node.ordinal.get() == plan_position)
        {
            return Err(RunStoreError::StageLogPlanMismatch { step: step.clone() });
        }
        if let Some(existing) = self.record.stage_logs.get(step.as_str()) {
            return (existing.plan_position == plan_position)
                .then(|| existing.clone())
                .ok_or_else(|| RunStoreError::StageLogPlanMismatch { step: step.clone() });
        }

        let base = stage_log_filename(step.as_str());
        let mut relative_path = base.clone();
        if self
            .record
            .stage_logs
            .values()
            .any(|entry| entry.relative_path == relative_path)
        {
            let digest = format!("{:x}", Sha256::digest(step.as_str().as_bytes()));
            let stem = base.strip_suffix(".log").unwrap_or(&base);
            relative_path = format!("{stem}__{}.log", &digest[..12]);
        }
        safe_relative(Path::new(&relative_path))?;
        if self
            .record
            .stage_logs
            .values()
            .any(|entry| entry.relative_path == relative_path)
        {
            return Err(RunStoreError::StageLogNameCollision { step: step.clone() });
        }
        if fs::symlink_metadata(self.root.join(&relative_path)).is_ok() {
            return Err(RunStoreError::InvalidStageLogFile {
                path: PathBuf::from(&relative_path),
            });
        }
        let metadata = StageLogMetadata {
            step_id: step.as_str().to_owned(),
            plan_position,
            relative_path,
            lifecycle: StageLogLifecycle::Opening,
            started_unix_ms: None,
            finished_unix_ms: None,
            pending_terminal_state: None,
        };
        self.record
            .stage_logs
            .insert(step.as_str().to_owned(), metadata.clone());
        self.persist()?;
        create_stage_log_exclusive(&self.dir, Path::new(&metadata.relative_path))?;
        Ok(metadata)
    }

    pub fn activate_stage_log(&mut self, step: &StepId) -> Result<StageLogMetadata, RunStoreError> {
        self.ensure_running("activate stage log")?;
        let entry = self
            .record
            .stage_logs
            .get(step.as_str())
            .cloned()
            .ok_or_else(|| RunStoreError::UnknownStageLog { step: step.clone() })?;
        let relative = safe_relative(Path::new(&entry.relative_path))?;
        ensure_safe_stage_log_file(&self.dir, &self.root, &relative, true)?;
        let entry = self
            .record
            .stage_logs
            .get_mut(step.as_str())
            .expect("stage log was checked");
        if entry.lifecycle == StageLogLifecycle::Opening {
            entry.lifecycle = StageLogLifecycle::Active;
            self.persist()?;
        }
        Ok(self.record.stage_logs[step.as_str()].clone())
    }

    pub fn prepare_stage_log_terminal(
        &mut self,
        step: &StepId,
        state: StepState,
    ) -> Result<(), RunStoreError> {
        self.prepare_terminal_state(step, state)?;
        self.persist()
    }

    fn prepare_terminal_state(&mut self, step: &StepId, mut state: StepState) -> Result<(), RunStoreError> {
        self.ensure_running("prepare stage log terminal state")?;
        if !state.is_terminal() {
            return Err(RunStoreError::InvalidStageLogLifecycle { step: step.clone() });
        }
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
        let entry = self
            .record
            .stage_logs
            .get_mut(step.as_str())
            .ok_or_else(|| RunStoreError::UnknownStageLog { step: step.clone() })?;
        if entry.lifecycle != StageLogLifecycle::Active {
            return Err(RunStoreError::InvalidStageLogLifecycle { step: step.clone() });
        }
        entry.pending_terminal_state = Some(state);
        Ok(())
    }

    pub fn complete_stage_log(&mut self, step: &StepId) -> Result<(), RunStoreError> {
        self.ensure_running("complete stage log")?;
        let entry = self
            .record
            .stage_logs
            .get(step.as_str())
            .cloned()
            .ok_or_else(|| RunStoreError::UnknownStageLog { step: step.clone() })?;
        if entry.lifecycle != StageLogLifecycle::Active || entry.pending_terminal_state.is_none() {
            return Err(RunStoreError::InvalidStageLogLifecycle { step: step.clone() });
        }
        ensure_safe_stage_log_file(
            &self.dir,
            &self.root,
            Path::new(&entry.relative_path),
            false,
        )?;
        let entry = self
            .record
            .stage_logs
            .get_mut(step.as_str())
            .expect("stage log was checked");
        entry.lifecycle = StageLogLifecycle::Completed;
        entry.finished_unix_ms =
            Some(stage_clock_unix_ms().max(entry.started_unix_ms.unwrap_or(0)));
        self.persist()
    }

    pub fn clear_stage_log_terminal(&mut self, step: &StepId) -> Result<(), RunStoreError> {
        self.ensure_running("clear stage log terminal state")?;
        let entry = self
            .record
            .stage_logs
            .get_mut(step.as_str())
            .ok_or_else(|| RunStoreError::UnknownStageLog { step: step.clone() })?;
        let pending = entry
            .pending_terminal_state
            .as_ref()
            .ok_or_else(|| RunStoreError::InvalidStageLogLifecycle { step: step.clone() })?;
        if entry.lifecycle != StageLogLifecycle::Completed
            || self.record.states.get(step.as_str()) != Some(pending)
        {
            return Err(RunStoreError::InvalidStageLogLifecycle { step: step.clone() });
        }
        entry.pending_terminal_state = None;
        self.persist()
    }

    pub fn completed_stage_logs_before(
        &self,
        target: &StepId,
    ) -> Result<Vec<StageLogMetadata>, RunStoreError> {
        let target_position = self
            .record
            .stage_logs
            .get(target.as_str())
            .map(|entry| entry.plan_position)
            .or_else(|| {
                read_json::<NotificationPlan>(&self.dir, Path::new(PLAN_FILE))
                    .ok()?
                    .nodes
                    .into_iter()
                    .find(|node| node.id == *target)
                    .map(|node| node.ordinal.get())
            })
            .ok_or_else(|| RunStoreError::UnknownStep {
                step: target.clone(),
            })?;
        let mut logs = self
            .record
            .stage_logs
            .values()
            .filter(|entry| {
                entry.plan_position < target_position
                    && entry.lifecycle == StageLogLifecycle::Completed
                    && entry.pending_terminal_state.is_none()
                    && self
                        .record
                        .states
                        .get(&entry.step_id)
                        .is_some_and(StepState::is_terminal)
            })
            .cloned()
            .collect::<Vec<_>>();
        logs.sort_by_key(|entry| entry.plan_position);
        for entry in &logs {
            ensure_safe_stage_log_file(
                &self.dir,
                &self.root,
                Path::new(&entry.relative_path),
                false,
            )?;
        }
        Ok(logs)
    }

    pub fn reconcile_stage_logs(&mut self) -> Result<(), RunStoreError> {
        self.ensure_running("reconcile stage logs")?;
        self.reconcile_pending_external_log_imports()?;
        self.reconcile_external_import_markers()?;
        let steps = self.record.stage_logs.keys().cloned().collect::<Vec<_>>();
        for id in steps {
            let step = StepId::new(id.clone());
            let entry = self.record.stage_logs[&id].clone();
            match entry.lifecycle {
                StageLogLifecycle::Opening => {
                    self.activate_stage_log(&step)?;
                }
                StageLogLifecycle::Active => {
                    ensure_safe_stage_log_file(
                        &self.dir,
                        &self.root,
                        Path::new(&entry.relative_path),
                        false,
                    )?;
                    if let Some(recovered) = entry
                        .pending_terminal_state
                        .clone()
                        .filter(StepState::is_terminal)
                    {
                        self.append_stage_log_recovery(&step, &recovered)?;
                        self.complete_stage_log(&step)?;
                        let current = self
                            .record
                            .states
                            .get(&id)
                            .cloned()
                            .ok_or_else(|| RunStoreError::UnknownStep { step: step.clone() })?;
                        if current.is_terminal() && current != recovered {
                            return Err(RunStoreError::InvalidStageLogLifecycle { step });
                        }
                        self.record_message(&step, &recovered);
                        self.record.states.insert(id.clone(), recovered);
                        self.record
                            .stage_logs
                            .get_mut(&id)
                            .unwrap()
                            .pending_terminal_state = None;
                        self.persist()?;
                    } else if self
                        .record
                        .states
                        .get(&id)
                        .is_some_and(StepState::is_terminal)
                    {
                        let state = self.record.states[&id].clone();
                        self.record
                            .stage_logs
                            .get_mut(&id)
                            .unwrap()
                            .pending_terminal_state = Some(state);
                        self.persist()?;
                        self.append_stage_log_recovery(&step, &self.record.states[&id].clone())?;
                        self.complete_stage_log(&step)?;
                        self.clear_stage_log_terminal(&step)?;
                    }
                }
                StageLogLifecycle::Completed => {
                    ensure_safe_stage_log_file(
                        &self.dir,
                        &self.root,
                        Path::new(&entry.relative_path),
                        false,
                    )?;
                    let current = self
                        .record
                        .states
                        .get(&id)
                        .cloned()
                        .ok_or_else(|| RunStoreError::UnknownStep { step: step.clone() })?;
                    if let Some(recovered) = entry
                        .pending_terminal_state
                        .clone()
                        .filter(StepState::is_terminal)
                    {
                        if current.is_terminal() && current != recovered {
                            return Err(RunStoreError::InvalidStageLogLifecycle { step });
                        }
                        self.record_message(&step, &recovered);
                        self.record.states.insert(id.clone(), recovered);
                        self.record
                            .stage_logs
                            .get_mut(&id)
                            .unwrap()
                            .pending_terminal_state = None;
                        self.persist()?;
                    } else if current == StepState::Running {
                        let recovered = StepState::InfraFailed;
                        self.record_message(&step, &recovered);
                        self.record.states.insert(id.clone(), recovered);
                        self.persist()?;
                    } else if current.is_terminal() {
                        if entry
                            .pending_terminal_state
                            .as_ref()
                            .is_some_and(|pending| pending != &current)
                        {
                            return Err(RunStoreError::InvalidStageLogLifecycle { step });
                        }
                        if entry.pending_terminal_state.is_some() {
                            self.record
                                .stage_logs
                                .get_mut(&id)
                                .unwrap()
                                .pending_terminal_state = None;
                            self.persist()?;
                        }
                    }
                }
            }
        }
        Ok(())
    }

    fn reconcile_external_import_markers(&mut self) -> Result<(), RunStoreError> {
        let entries = self.record.stage_logs.values().cloned().collect::<Vec<_>>();
        let mut changed = false;
        let marker_nonce = self.record.external_log_marker_nonce.clone();
        if marker_nonce.is_empty() {
            return Ok(());
        }
        for entry in entries {
            let relative = Path::new(&entry.relative_path);
            if ensure_safe_stage_log_file(&self.dir, &self.root, relative, false).is_err() {
                continue;
            }
            let mut options = CapOpenOptions::new();
            options.read(true).write(true).follow(FollowSymlinks::No);
            let mut file = self
                .dir
                .open_with(relative, &options)
                .map_err(|source| io_error("open stage import markers", relative, source))?
                .into_std();
            let mut buffer = [0_u8; 64 * 1024];
            let mut line = Vec::with_capacity(2048);
            let mut line_start = 0_u64;
            let mut position = 0_u64;
            let mut overflow = false;
            let mut pending = BTreeMap::<String, (u64, ExternalImportMarker)>::new();
            let mut completed = Vec::new();
            loop {
                let count = file
                    .read(&mut buffer)
                    .map_err(|source| io_error("read stage import markers", relative, source))?;
                if count == 0 {
                    break;
                }
                for byte in &buffer[..count] {
                    if *byte == b'\n' {
                        if !overflow
                            && let Ok(text) = std::str::from_utf8(&line)
                            && let Some(marker) = parse_external_import_marker(text, &marker_nonce)
                        {
                            if marker.kind == ExternalImportMarkerKind::Begin {
                                if pending
                                    .insert(marker.identity.clone(), (line_start, marker))
                                    .is_some()
                                {
                                    return Err(RunStoreError::InvalidExternalPublication);
                                }
                            } else {
                                let Some((_, begin)) = pending.remove(&marker.identity) else {
                                    return Err(RunStoreError::InvalidExternalPublication);
                                };
                                if begin.start != marker.start
                                    || begin.end != marker.end
                                    || begin.sha256 != marker.sha256
                                {
                                    return Err(RunStoreError::InvalidExternalPublication);
                                }
                                completed.push((marker.identity, marker.end));
                            }
                        }
                        line.clear();
                        overflow = false;
                        line_start = position + 1;
                    } else if line.len() < 4096 {
                        line.push(*byte);
                    } else {
                        overflow = true;
                    }
                    position += 1;
                }
            }
            if let Some(truncate) = pending.values().map(|(offset, _)| *offset).min() {
                for identity in pending.keys() {
                    changed |= self
                        .record
                        .external_log_import_offsets
                        .remove(identity)
                        .is_some();
                }
                file.set_len(truncate).map_err(|source| {
                    io_error("truncate partial stage import", relative, source)
                })?;
                file.sync_all()
                    .map_err(|source| io_error("sync partial stage import", relative, source))?;
            }
            for (identity, end) in completed {
                let previous = self
                    .record
                    .external_log_import_offsets
                    .insert(identity, end);
                changed |= previous != Some(end);
            }
        }
        if changed {
            self.persist()?;
        }
        Ok(())
    }

    fn reconcile_pending_external_log_imports(&mut self) -> Result<(), RunStoreError> {
        let pending = self
            .record
            .pending_external_log_imports
            .clone()
            .into_iter()
            .collect::<Vec<_>>();
        if pending.is_empty() {
            return Ok(());
        }
        for (identity, import) in pending {
            let step = StepId::new(import.step_id);
            let file = self.open_stage_log_recovery(&step)?;
            let length = file
                .metadata()
                .map_err(|source| {
                    io_error(
                        "inspect partial stage import",
                        Path::new(step.as_str()),
                        source,
                    )
                })?
                .len();
            if length < import.log_offset {
                return Err(RunStoreError::InvalidExternalPublication);
            }
            file.set_len(import.log_offset).map_err(|source| {
                io_error(
                    "truncate partial stage import",
                    Path::new(step.as_str()),
                    source,
                )
            })?;
            file.sync_all().map_err(|source| {
                io_error(
                    "sync partial stage import",
                    Path::new(step.as_str()),
                    source,
                )
            })?;
            self.record.external_log_import_offsets.remove(&identity);
            self.record.pending_external_log_imports.remove(&identity);
        }
        self.persist()
    }

    fn append_stage_log_recovery(
        &self,
        step: &StepId,
        state: &StepState,
    ) -> Result<(), RunStoreError> {
        let mut file = self.open_stage_log_append(step)?;
        let offset = chrono::FixedOffset::east_opt(3 * 60 * 60).expect("Moscow offset");
        let timestamp = chrono::Utc::now()
            .with_timezone(&offset)
            .to_rfc3339_opts(chrono::SecondsFormat::Millis, false);
        let state = self.redactions.redact(&format!("{state:?}"));
        writeln!(
            file,
            "{timestamp} [ВОССТАНОВЛЕНИЕ] Завершение этапа восстановлено из durable state; итог={state}"
        )
        .map_err(|source| io_error("append stage recovery", Path::new(step.as_str()), source))?;
        writeln!(
            file,
            "{timestamp} [ЭТАП] Завершён после восстановления: {state}"
        )
        .map_err(|source| io_error("append stage recovery", Path::new(step.as_str()), source))?;
        file.sync_all()
            .map_err(|source| io_error("sync stage recovery", Path::new(step.as_str()), source))
    }

    pub(crate) fn open_stage_log_append(&self, step: &StepId) -> Result<File, RunStoreError> {
        let entry = self
            .record
            .stage_logs
            .get(step.as_str())
            .ok_or_else(|| RunStoreError::UnknownStep { step: step.clone() })?;
        let relative = safe_relative(Path::new(&entry.relative_path))?;
        let mut options = CapOpenOptions::new();
        options.write(true).append(true).follow(FollowSymlinks::No);
        let file = self
            .dir
            .open_with(&relative, &options)
            .map_err(|source| io_error("open stage log", &relative, source))?
            .into_std();
        if !file
            .metadata()
            .map_err(|source| io_error("inspect stage log", &relative, source))?
            .is_file()
        {
            return Err(RunStoreError::InvalidStageLogFile { path: relative });
        }
        if file_has_multiple_links(&file)
            .map_err(|source| io_error("inspect stage log links", &relative, source))?
        {
            return Err(RunStoreError::InvalidStageLogFile { path: relative });
        }
        Ok(file)
    }

    fn open_stage_log_recovery(&self, step: &StepId) -> Result<File, RunStoreError> {
        let entry = self
            .record
            .stage_logs
            .get(step.as_str())
            .ok_or_else(|| RunStoreError::UnknownStep { step: step.clone() })?;
        let relative = safe_relative(Path::new(&entry.relative_path))?;
        let mut options = CapOpenOptions::new();
        options.read(true).write(true).follow(FollowSymlinks::No);
        let file = self
            .dir
            .open_with(&relative, &options)
            .map_err(|source| io_error("open stage log recovery", &relative, source))?
            .into_std();
        if !file
            .metadata()
            .map_err(|source| io_error("inspect stage log recovery", &relative, source))?
            .is_file()
            || file_has_multiple_links(&file)
                .map_err(|source| io_error("inspect stage log recovery links", &relative, source))?
        {
            return Err(RunStoreError::InvalidStageLogFile { path: relative });
        }
        Ok(file)
    }

    pub(crate) fn open_stage_log_read(&self, step: &StepId) -> Result<File, RunStoreError> {
        let entry = self
            .record
            .stage_logs
            .get(step.as_str())
            .ok_or_else(|| RunStoreError::UnknownStep { step: step.clone() })?;
        let relative = safe_relative(Path::new(&entry.relative_path))?;
        let mut options = CapOpenOptions::new();
        options.read(true).follow(FollowSymlinks::No);
        let file = self
            .dir
            .open_with(&relative, &options)
            .map_err(|source| io_error("open stage log", &relative, source))?
            .into_std();
        if !file
            .metadata()
            .map_err(|source| io_error("inspect stage log", &relative, source))?
            .is_file()
            || file_has_multiple_links(&file)
                .map_err(|source| io_error("inspect stage log links", &relative, source))?
        {
            return Err(RunStoreError::InvalidStageLogFile { path: relative });
        }
        Ok(file)
    }

    pub(crate) fn open_managed_dir(&self, path: &Path) -> Result<Dir, RunStoreError> {
        let relative =
            path.strip_prefix(&self.root)
                .map_err(|_| RunStoreError::InvalidArtifactSource {
                    path: path.to_path_buf(),
                })?;
        let relative = safe_relative(relative)?;
        reject_reparse_chain(&self.dir, &relative)?;
        self.dir
            .open_dir(&relative)
            .map_err(|source| io_error("open managed directory", &relative, source))
    }

    pub fn external_log_import_offset(&self, identity: &str) -> u64 {
        self.record
            .external_log_import_offsets
            .get(identity)
            .copied()
            .unwrap_or(0)
    }

    pub fn external_log_marker_nonce(&self) -> &str {
        &self.record.external_log_marker_nonce
    }

    pub fn prepare_external_log_import(
        &mut self,
        step: &StepId,
        identity: String,
        source_end: u64,
    ) -> Result<(), RunStoreError> {
        self.ensure_running("prepare external log import")?;
        if identity.is_empty()
            || identity.len() > 1024
            || self
                .record
                .pending_external_log_imports
                .contains_key(&identity)
            || source_end < self.external_log_import_offset(&identity)
        {
            return Err(RunStoreError::InvalidExternalPublication);
        }
        let log_offset = self
            .open_stage_log_append(step)?
            .metadata()
            .map_err(|source| {
                io_error(
                    "inspect stage log import offset",
                    Path::new(step.as_str()),
                    source,
                )
            })?
            .len();
        self.record.pending_external_log_imports.insert(
            identity,
            PendingExternalLogImport {
                step_id: step.as_str().to_owned(),
                log_offset,
                source_end,
            },
        );
        self.persist()
    }

    pub fn commit_external_log_import(&mut self, identity: &str) -> Result<(), RunStoreError> {
        self.ensure_running("commit external log import")?;
        let pending = self
            .record
            .pending_external_log_imports
            .remove(identity)
            .ok_or(RunStoreError::InvalidExternalPublication)?;
        self.record
            .external_log_import_offsets
            .insert(identity.to_owned(), pending.source_end);
        self.persist()
    }

    pub fn abort_external_log_import(&mut self, identity: &str) -> Result<(), RunStoreError> {
        self.ensure_running("abort external log import")?;
        let pending = self
            .record
            .pending_external_log_imports
            .get(identity)
            .cloned()
            .ok_or(RunStoreError::InvalidExternalPublication)?;
        let step = StepId::new(pending.step_id);
        let file = self.open_stage_log_recovery(&step)?;
        let length = file
            .metadata()
            .map_err(|source| {
                io_error(
                    "inspect aborted stage import",
                    Path::new(step.as_str()),
                    source,
                )
            })?
            .len();
        if length < pending.log_offset {
            return Err(RunStoreError::InvalidExternalPublication);
        }
        file.set_len(pending.log_offset).map_err(|source| {
            io_error(
                "truncate aborted stage import",
                Path::new(step.as_str()),
                source,
            )
        })?;
        file.sync_all().map_err(|source| {
            io_error(
                "sync aborted stage import",
                Path::new(step.as_str()),
                source,
            )
        })?;
        self.record.pending_external_log_imports.remove(identity);
        self.persist()
    }

    pub fn write_runner_identity(
        &mut self,
        identity: &RunnerIdentity,
    ) -> Result<(), RunStoreError> {
        self.ensure_running("write runner identity")?;
        self.record.modern_runner = PersistedModernRunner::from_identity(identity)?;
        self.record.runner_identity = Some(PersistedRunnerIdentity {
            executable: identity.executable.clone(),
            image_id: identity.image_id.clone(),
            version: identity.version.to_string(),
        });
        self.persist()
    }

    pub(crate) fn requires_modern_runner(&self) -> bool {
        self.record.modern_runner.is_some()
    }

    pub(crate) fn verify_resumed_runner(&self, identity: &RunnerIdentity) -> Result<(), RunStoreError> {
        if self.record.modern_runner != PersistedModernRunner::from_identity(identity)? {
            return Err(RunStoreError::RunnerChanged);
        }
        Ok(())
    }

    pub fn write_docker_identity(
        &mut self,
        identity: &crate::executor::DockerIdentity,
    ) -> Result<(), RunStoreError> {
        self.record.docker_identity = Some(identity.clone());
        self.persist()
    }

    pub fn docker_identity(&self) -> Option<&crate::executor::DockerIdentity> {
        self.record.docker_identity.as_ref()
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
        self.start_stage_clock(step, &state);
        self.record_message(step, &state);
        self.complete_notification_stage(step, &state);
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
            self.start_stage_clock(step, &state);
            self.record_message(step, &state);
            self.complete_notification_stage(step, &state);
            self.record.states.insert(step.as_str().to_owned(), state);
        }
        self.persist()
    }

    fn complete_notification_stage(&mut self, step: &StepId, state: &StepState) {
        if *state == StepState::Succeeded
            && self.record.notification_stage.as_deref() == Some(step.as_str())
            && self.record.notification_in_flight_batch.is_none()
        {
            self.reset_notification_intent();
        }
    }

    fn start_stage_clock(&mut self, step: &StepId, state: &StepState) {
        if *state == StepState::Running
            && let Some(log) = self.record.stage_logs.get_mut(step.as_str())
        {
            log.started_unix_ms.get_or_insert_with(stage_clock_unix_ms);
        }
    }

    pub fn publish_artifact(
        &mut self,
        staged: &Path,
        destination: &ArtifactDestination,
    ) -> Result<ArtifactMetadata, RunStoreError> {
        self.ensure_running("publish artifact")?;
        self.publish_artifact_unchecked(staged, destination, None)
    }

    fn publish_artifact_unchecked(
        &mut self,
        staged: &Path,
        destination: &ArtifactDestination,
        expected_sha256: Option<&str>,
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
        #[cfg(windows)]
        let _source_guards = windows_stabilize_parents(&self.dir, &self.root, &staged_relative)
            .map_err(|source| io_error("stabilize staged artifact", &staged_relative, source))?;
        reject_reparse_chain(&self.dir, &staged_relative)?;
        let (metadata, sha256) = sync_and_hash(&self.dir, &staged_relative)?;
        if !metadata.is_file() || expected_sha256.is_some_and(|expected| sha256 != expected) {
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

    /// Checks durable evidence before allowing VA report collection.
    pub fn va_resources_quiescent(&self) -> bool {
        self.consumer_resources_quiescent()
    }

    pub fn consumer_resources_quiescent(&self) -> bool {
        self.record.server_barrier.is_none()
            && self.record.server_group_barriers.is_empty()
            && (self
                .record
                .graph_recovery
                .as_ref()
                .is_some_and(|recovery| recovery.cleanup.is_some())
                || (self.record.va_unsafe_groups.is_empty()
                    && !self.record.attempt_history.iter().any(|(id, attempts)| {
                        valid_consumer_stage(id)
                            && attempts.iter().any(|attempt| {
                                attempt.reason.as_ref().is_some_and(|reason| {
                                    matches!(
                                        reason.code.as_str(),
                                        "test.cleanup-uncertain" | "runner.cleanup-uncertain"
                                    )
                                })
                            })
                    })))
    }

    pub fn consumer_stage_resources_quiescent(&self, stage: &str) -> bool {
        valid_consumer_stage(stage)
            && self.record.server_barrier.is_none()
            && !self.record.server_group_barriers.contains_key(stage)
            && !self.record.va_unsafe_groups.contains(stage)
    }

    /// Removes only registered private infobases for one VA group after its
    /// processes have stopped; sibling workers and prepared artifacts stay owned.
    pub fn mark_consumer_unsafe(&mut self, stage: &str) -> Result<(), RunStoreError> {
        self.mark_va_group_unsafe(stage)
    }

    pub fn mark_va_group_unsafe(&mut self, group: &str) -> Result<(), RunStoreError> {
        self.ensure_running("record unsafe VA group")?;
        if !valid_consumer_stage(group) {
            return Err(RunStoreError::InvalidServerBarrier);
        }
        self.record.va_unsafe_groups.insert(group.to_owned());
        self.persist()
    }

    pub fn cleanup_consumer_infobases(&mut self, stage: &str) -> Result<(), RunStoreError> {
        self.cleanup_va_group_infobases(stage)
    }

    pub fn cleanup_va_group_infobases(&mut self, group: &str) -> Result<(), RunStoreError> {
        self.ensure_running("cleanup VA group infobases")?;
        if !valid_consumer_stage(group)
            || self.record.server_barrier.is_some()
            || self.record.server_group_barriers.contains_key(group)
            || self.record.va_unsafe_groups.contains(group)
        {
            return Err(RunStoreError::InvalidServerBarrier);
        }
        let payloads = self
            .record
            .database_payloads
            .iter()
            .filter(|payload| {
                payload.kind == DatabasePayloadKind::StepInfobase
                    && payload
                        .relative
                        .components()
                        .nth(1)
                        .and_then(|part| part.as_os_str().to_str())
                        .and_then(crate::infobase::ConsumerIdentity::parse)
                        .is_some_and(|consumer| consumer.stage == group)
            })
            .cloned()
            .collect::<Vec<_>>();
        for payload in payloads {
            match self.remove_payload(&payload) {
                Ok(()) => {}
                Err(error) if error.kind() == io::ErrorKind::NotFound => {}
                Err(error) => {
                    let _ = self.record_attempt_error(
                        group,
                        "test.cleanup-uncertain",
                        &error.to_string(),
                    );
                    return Err(io_error(
                        "cleanup VA group infobase",
                        self.root.join(&payload.relative),
                        error,
                    ));
                }
            }
            self.record
                .database_payloads
                .retain(|registered| registered != &payload);
            self.persist()?;
        }
        Ok(())
    }

    pub fn cleanup_infobases(&mut self) -> Result<CleanupOutcome, RunStoreError> {
        self.ensure_running("cleanup infobases")?;
        self.cleanup_infobases_unchecked()
    }

    fn cleanup_infobases_unchecked(&mut self) -> Result<CleanupOutcome, RunStoreError> {
        if self.record.blocks_graph_cleanup() {
            return Err(RunStoreError::GraphRecoveryRequired);
        }
        if self.workspace_pending() {
            return Err(RunStoreError::PendingPrepareWorkspace);
        }
        if self.record.server_barrier.is_some() || !self.record.server_group_barriers.is_empty() {
            return Err(RunStoreError::InvalidServerBarrier);
        }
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
        self.finish_with_retention(
            requested,
            keep_failed_infobase && requested != AppExitCode::Success,
        )
    }

    pub fn prepare_workspace(
        &self,
    ) -> Option<&crate::executor::docker_prepare::PrepareWorkspaceRecord> {
        self.record.prepare_workspace.as_ref()
    }

    pub fn write_prepare_workspace(
        &mut self,
        record: crate::executor::docker_prepare::PrepareWorkspaceRecord,
    ) -> Result<(), RunStoreError> {
        if !matches!(
            self.record.lifecycle,
            RunLifecycle::Running | RunLifecycle::CleanupPending
        ) {
            return Err(RunStoreError::NotRunning {
                operation: "write prepare workspace",
            });
        }
        self.record.prepare_workspace = Some(record);
        self.persist()
    }

    fn workspace_pending(&self) -> bool {
        sonar_resources_pending(&self.dir)
            || self
                .record
                .prepare_workspace
                .as_ref()
                .is_some_and(|workspace| workspace.is_pending())
    }

    pub(crate) fn sonar_cleanup_pending(&self) -> bool {
        sonar_resources_pending(&self.dir)
    }

    fn workspace_exit(&self, requested: AppExitCode) -> AppExitCode {
        if self
            .record
            .errors
            .iter()
            .any(|error| error.code == "prepare.workspace-missing")
        {
            AppExitCode::Infra
        } else {
            requested
        }
    }

    fn preserve_pending_workspace(&mut self) -> Result<bool, RunStoreError> {
        if !self.workspace_pending() {
            return Ok(false);
        }
        if self.record.terminal_exit.is_none() {
            self.record.duration_ms = self.notification_duration_ms();
        }
        self.record.lifecycle = RunLifecycle::CleanupPending;
        self.record.terminal_exit = Some(AppExitCode::Infra);
        self.persist()?;
        Ok(true)
    }

    pub fn finish_with_retention(
        &mut self,
        requested: AppExitCode,
        retain: bool,
    ) -> Result<AppExitCode, RunStoreError> {
        if let Some(recovery) = &self.record.graph_recovery {
            return Ok(recovery.exit);
        }
        if self.record.blocks_graph_cleanup() {
            return Err(RunStoreError::GraphRecoveryRequired);
        }
        if !matches!(
            self.record.lifecycle,
            RunLifecycle::Running | RunLifecycle::CleanupPending
        ) {
            return Err(RunStoreError::NotRunning {
                operation: "finish run",
            });
        }
        if self.preserve_pending_workspace()? {
            return Ok(AppExitCode::Infra);
        }
        crate::va_diagnostics::clear(self.root());
        let unsafe_ownership = self.has_server_ownership()
            && (!self.consumer_resources_quiescent() || self.verify_server_resources().is_err());
        let retain =
            retain || self.record.cleanup_intent == CleanupIntent::NotSelected || unsafe_ownership;
        let requested = if unsafe_ownership {
            AppExitCode::Infra
        } else {
            self.workspace_exit(requested)
        };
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
        if !retain && cleanup.remaining.is_empty() {
            self.release_reservation()?;
        }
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

    pub fn cleanup_retained_run(&mut self) -> Result<AppExitCode, RunStoreError> {
        if self.preserve_pending_workspace()? {
            return Ok(AppExitCode::Infra);
        }
        let exit = match self.record.lifecycle {
            RunLifecycle::Terminal {
                exit,
                retained: true,
            } => exit,
            _ => {
                return Err(RunStoreError::NotRunning {
                    operation: "manual cleanup retained run",
                });
            }
        };
        let outcome = self.cleanup_infobases_unchecked()?;
        if !outcome.remaining.is_empty() {
            return Ok(AppExitCode::Infra);
        }
        self.release_reservation()?;
        self.record.lifecycle = RunLifecycle::Terminal {
            exit,
            retained: false,
        };
        self.persist()?;
        Ok(exit)
    }

    /// Finalizes a run left in-progress after its owner released the run lease,
    /// then removes only its registered transient payloads.
    pub fn cleanup_abandoned_run(&mut self) -> Result<AppExitCode, RunStoreError> {
        if self.record.blocks_graph_cleanup() || self.record.graph_recovery.is_some() {
            return Err(RunStoreError::GraphRecoveryRequired);
        }
        if self.preserve_pending_workspace()? {
            return Ok(AppExitCode::Infra);
        }
        if matches!(
            self.record.lifecycle,
            RunLifecycle::Running | RunLifecycle::CleanupPending
        ) {
            let requested = self.record.terminal_exit.unwrap_or(AppExitCode::Cancelled);
            self.finish_with_retention(requested, true)?;
        }
        self.cleanup_retained_run()
    }

    pub fn mark_cleanup_pending(&mut self, code: &str, message: &str) -> Result<(), RunStoreError> {
        self.ensure_running("mark cleanup pending")?;
        self.record.errors.push(self.issue(None, code, message));
        self.record.lifecycle = RunLifecycle::CleanupPending;
        self.persist()
    }

    pub(crate) fn defer_graph_cleanup(&mut self, exit: AppExitCode) -> Result<(), RunStoreError> {
        self.ensure_running("defer graph cleanup")?;
        let exit = merge_exit(
            self.cumulative_outcome(),
            merge_exit(exit, AppExitCode::Infra),
        );
        self.record.graph_recovery = Some(Box::new(GraphRecovery {
            exit,
            report: None,
            cleanup: None,
            result_sha256: None,
            result_staging: None,
            reconciled_containers: BTreeSet::new(),
            initial_handoff: None,
            reconciliation: None,
            publication_checkpoint: None,
        }));
        self.record.cumulative_exit = Some(exit);
        self.mark_cleanup_pending(
            "graph.cleanup-uncertain",
            "worker resources require reconciliation",
        )
    }

    pub(crate) fn graph_recovery(&self) -> Option<&GraphRecovery> {
        self.record.graph_recovery.as_deref()
    }

    pub(crate) fn graph_cleanup_was_interrupted(&self) -> bool {
        self.record.graph_recovery.is_none() && self.record.blocks_graph_cleanup()
    }

    pub fn lifecycle_name(&self) -> &'static str {
        match self.record.lifecycle {
            RunLifecycle::Running => "running",
            RunLifecycle::CleanupPending => "cleanup-pending",
            RunLifecycle::Terminalizing { .. } => "terminalizing",
            RunLifecycle::Terminal { .. } => "terminal",
        }
    }

    pub fn reconcile(build_root: &Path) -> Result<ReconcileReport, RunStoreError> {
        if !build_root.join("v8-ci").exists() {
            return Ok(ReconcileReport::default());
        }
        let (runs_path, runs) = managed_runs(build_root, false)?;
        Self::reconcile_open(&runs_path, &runs)
    }

    pub fn clean_managed(
        policy: &ContinuationPolicy,
        options: &CleanOptions,
    ) -> Result<CleanReport, RunStoreError> {
        Self::clean_managed_with_scan(policy, options, &read_directories_streaming)
    }

    fn clean_managed_with_scan(
        policy: &ContinuationPolicy,
        options: &CleanOptions,
        scan: &dyn Fn(&Path) -> Result<Vec<PathBuf>, RunStoreError>,
    ) -> Result<CleanReport, RunStoreError> {
        if options.run_id.is_some()
            && (options.root_id.is_none()
                || options
                    .run_id
                    .as_deref()
                    .is_some_and(|id| Uuid::parse_str(id).is_err()))
        {
            return Err(invalid_managed_identity(
                "clean with run_id requires root_id and valid UUID",
            ));
        }
        if !policy.is_enabled() {
            return Err(invalid_managed_identity(
                "continuation policy is disabled",
            ));
        }
        policy
            .validate()
            .map_err(|_| invalid_managed_identity("continuation policy validation failed"))?;
        let roots = match options.root_id.as_deref() {
            Some(id) => vec![(
                id.to_owned(),
                policy
                    .managed_state_roots
                    .get(id)
                    .ok_or_else(|| invalid_managed_identity("unknown root_id in policy"))?,
            )],
            None => policy
                .managed_state_roots
                .iter()
                .map(|(id, root)| (id.clone(), root))
                .collect(),
        };
        let mut report = CleanReport::default();
        for (root_id, configured) in roots {
            match fs::symlink_metadata(configured) {
                Err(source) if source.kind() == io::ErrorKind::NotFound => continue,
                Err(_) => {
                    report.record_failure(configured, "inspect managed state root");
                    continue;
                }
                Ok(_) => {}
            }
            if reject_absolute_reparse_chain(configured).is_err() {
                report.record_failure(configured, "validate managed state root");
                continue;
            }
            let root = match configured.canonicalize() {
                Ok(root) => root,
                Err(_) => {
                    report.record_failure(configured, "canonicalize managed state root");
                    continue;
                }
            };
            let projects = match scan(&root) {
                Ok(projects) => projects,
                Err(_) => {
                    report.record_failure(&root, "scan managed state root");
                    continue;
                }
            };
            for project in projects {
                // SSH submissions use a different layout and their own retention worker.
                // Managed continuation project keys are SHA-256 identities, never "direct".
                if project.file_name().is_some_and(|name| name == "direct") {
                    continue;
                }
                let pipelines = match scan(&project) {
                    Ok(value) => value,
                    Err(_) => {
                        report.record_failure(&project, "scan project");
                        continue;
                    }
                };
                for pipeline in pipelines {
                    let runs = match selected_clean_runs(&pipeline, options.run_id.as_deref(), scan)
                    {
                        Ok(value) => value,
                        Err(_) => {
                            report.record_failure(&pipeline, "scan pipeline");
                            continue;
                        }
                    };
                    for run in runs {
                        report.examined += 1;
                        let Some(run_id) =
                            run.file_name().and_then(|v| v.to_str()).map(str::to_owned)
                        else {
                            report.skipped += 1;
                            continue;
                        };
                        if Uuid::parse_str(&run_id).is_err() {
                            report.skipped += 1;
                            continue;
                        }
                        let pipeline_dir =
                            match Dir::open_ambient_dir(&pipeline, ambient_authority()) {
                                Ok(dir) => dir,
                                Err(_) => {
                                    report.record_failure(&run, "inspect or clean run");
                                    continue;
                                }
                            };
                        let Some(lease) = (match acquire_clean_lease(
                            &pipeline_dir,
                            &pipeline,
                            &run_id,
                            options.dry_run,
                        ) {
                            Ok(value) => value,
                            Err(_) => {
                                report.record_failure(&run, "acquire run lease");
                                continue;
                            }
                        }) else {
                            report.skipped += 1;
                            continue;
                        };
                        let decision = clean_candidate(
                            &policy.runner_instance_id,
                            &project,
                            &pipeline,
                            &run,
                            &run_id,
                            &pipeline_dir,
                            options,
                        );
                        let (bytes, eligible) = match decision {
                            Ok(value) => value,
                            Err(_) => {
                                report.record_failure(&run, "inspect or clean run");
                                drop(lease);
                                continue;
                            }
                        };
                        if !eligible {
                            report.skipped += 1;
                            drop(lease);
                            continue;
                        }
                        report.candidate_logical_bytes =
                            report.candidate_logical_bytes.saturating_add(bytes);
                        if options.dry_run {
                            report.actions.push(CleanAction {
                                path: run.clone(),
                                root_id: root_id.clone(),
                                run_id,
                                candidate_logical_bytes: bytes,
                                outcome: CleanActionOutcome::WouldRemove,
                            });
                            drop(lease);
                            continue;
                        }
                        if release_abandoned_reservation(policy, &run).is_err() {
                            report.record_failure(&run, "inspect or clean run");
                            drop(lease);
                            continue;
                        }
                        let index_dir = match pipeline_dir.open_dir_nofollow(INVOCATION_INDEX_DIR) {
                            Ok(dir) => Some(dir),
                            Err(source) if source.kind() == io::ErrorKind::NotFound => None,
                            Err(_) => {
                                report.record_failure(&run, "inspect or clean run");
                                drop(lease);
                                continue;
                            }
                        };
                        if let Some(index_dir) = index_dir
                            && let Err(source) = index_dir.remove_file(format!("{run_id}.json"))
                            && source.kind() != io::ErrorKind::NotFound
                        {
                            report.record_failure(&run, "inspect or clean run");
                            drop(lease);
                            continue;
                        }
                        if remove_payload_confined(
                            &pipeline_dir,
                            &pipeline,
                            Path::new(&run_id),
                            true,
                        )
                        .is_err()
                        {
                            report.record_failure(&run, "inspect or clean run");
                            drop(lease);
                            continue;
                        }
                        drop(lease);
                        if let Ok(leases) = pipeline_dir.open_dir_nofollow(LEASES_DIR) {
                            let _ = leases.remove_file(format!("{run_id}.lock"));
                        }
                        report.removed += 1;
                        report.removed_logical_bytes =
                            report.removed_logical_bytes.saturating_add(bytes);
                        report.actions.push(CleanAction {
                            path: run.clone(),
                            root_id: root_id.clone(),
                            run_id,
                            candidate_logical_bytes: bytes,
                            outcome: CleanActionOutcome::Removed,
                        });
                    }
                    if !options.dry_run
                        && options.run_id.is_none()
                        && !has_uuid_run_directory(&pipeline)
                    {
                        remove_empty_dir(&pipeline.join(INVOCATION_INDEX_DIR));
                        remove_empty_dir(&pipeline.join(LEASES_DIR));
                        remove_empty_dir(&pipeline);
                    }
                }
                if !options.dry_run && options.run_id.is_none() {
                    remove_empty_dir(&project);
                }
            }
        }
        Ok(report)
    }

    pub fn clean_local(
        build_root: &Path,
        options: &CleanOptions,
    ) -> Result<CleanReport, RunStoreError> {
        if options.run_id.is_some()
            && (options.root_id.as_deref() != Some("local")
                || options
                    .run_id
                    .as_deref()
                    .is_some_and(|id| Uuid::parse_str(id).is_err()))
        {
            return Err(invalid_managed_identity(
                "local clean with run_id requires root_id=local and valid UUID",
            ));
        }
        if !build_root.exists() || !build_root.join("v8-ci").exists() {
            return Ok(CleanReport::default());
        }
        let (runs_path, runs) = managed_runs(build_root, false)?;
        let mut report = CleanReport::default();
        for run in selected_clean_runs(
            &runs_path,
            options.run_id.as_deref(),
            &read_directories_streaming,
        )? {
            report.examined += 1;
            let Some(run_id) = run.file_name().and_then(|value| value.to_str()) else {
                report.skipped += 1;
                continue;
            };
            if Uuid::parse_str(run_id).is_err() {
                report.skipped += 1;
                continue;
            }
            let Some(lease) = (match acquire_clean_lease(&runs, &runs_path, run_id, options.dry_run)
            {
                Ok(value) => value,
                Err(_) => {
                    report.record_failure(&run, "inspect or clean run");
                    continue;
                }
            }) else {
                report.skipped += 1;
                continue;
            };
            let (bytes, eligible) = match local_clean_candidate(
                &run,
                options.completed_before_unix_ms,
                options.run_id.is_some(),
            ) {
                Ok(value) => value,
                Err(_) => {
                    report.record_failure(&run, "inspect or clean run");
                    drop(lease);
                    continue;
                }
            };
            if !eligible {
                report.skipped += 1;
                drop(lease);
                continue;
            }
            report.candidate_logical_bytes = report.candidate_logical_bytes.saturating_add(bytes);
            if options.dry_run {
                report.actions.push(CleanAction {
                    path: run.clone(),
                    root_id: "local".to_owned(),
                    run_id: run_id.to_owned(),
                    candidate_logical_bytes: bytes,
                    outcome: CleanActionOutcome::WouldRemove,
                });
                drop(lease);
                continue;
            }
            if remove_payload_confined(&runs, &runs_path, Path::new(run_id), true).is_err() {
                report.record_failure(&run, "inspect or clean run");
                drop(lease);
                continue;
            }
            drop(lease);
            if let Ok(leases) = runs.open_dir_nofollow(LEASES_DIR) {
                let _ = leases.remove_file(format!("{run_id}.lock"));
            }
            report.removed += 1;
            report.removed_logical_bytes = report.removed_logical_bytes.saturating_add(bytes);
            report.actions.push(CleanAction {
                path: run.clone(),
                root_id: "local".to_owned(),
                run_id: run_id.to_owned(),
                candidate_logical_bytes: bytes,
                outcome: CleanActionOutcome::Removed,
            });
        }
        Ok(report)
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
                pending_attempt_reasons: BTreeMap::new(),
                _lease: lease,
                managed: None,
                #[cfg(test)]
                fail_after_publication: false,
                #[cfg(test)]
                fail_before_publication: false,
            };
            if store.recover_publication().is_err() {
                report.failed += 1;
                continue;
            }
            if (store.record.blocks_graph_cleanup() || store.record.graph_recovery.is_some())
                && !matches!(store.record.lifecycle, RunLifecycle::Terminal { .. })
            {
                report.active += 1;
                continue;
            }
            if store.preserve_pending_workspace()? {
                report.failed += 1;
                continue;
            }
            let retained_exit = match store.record.lifecycle {
                RunLifecycle::Terminalizing { requested, retain }
                    if retain || store.record.cleanup_intent == CleanupIntent::NotSelected =>
                {
                    Some(requested)
                }
                RunLifecycle::Running | RunLifecycle::CleanupPending
                    if store.record.cleanup_intent == CleanupIntent::NotSelected =>
                {
                    Some(AppExitCode::Infra)
                }
                RunLifecycle::Running
                | RunLifecycle::Terminalizing { .. }
                | RunLifecycle::CleanupPending
                    if store.has_server_ownership() =>
                {
                    Some(AppExitCode::Infra)
                }
                _ => None,
            };
            if let Some(requested) = retained_exit {
                let requested = store.workspace_exit(requested);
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
                RunLifecycle::CleanupPending
                | RunLifecycle::Terminalizing { retain: false, .. } => true,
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
                RunLifecycle::Running | RunLifecycle::CleanupPending => AppExitCode::Infra,
            };
            let requested = store.workspace_exit(requested);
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
    pub(crate) fn is_available(runs_path: &Path, run_id: &str) -> Result<bool, RunStoreError> {
        let runs = Dir::open_ambient_dir(runs_path, ambient_authority())
            .map_err(|error| io_error("pin preflight lease root", runs_path, error))?;
        let leases = match runs.open_dir_nofollow(LEASES_DIR) {
            Ok(dir) => dir,
            Err(error) if error.kind() == io::ErrorKind::NotFound => return Ok(true),
            Err(error) => return Err(io_error("open preflight leases", runs_path, error)),
        };
        let path = format!("{run_id}.lock");
        let mut options = CapOpenOptions::new();
        options.read(true).follow(FollowSymlinks::No);
        let file = match leases.open_with(&path, &options) {
            Ok(file) => file.into_std(),
            Err(error) if error.kind() == io::ErrorKind::NotFound => return Ok(true),
            Err(error) => return Err(io_error("read preflight lease", path, error)),
        };
        match fs2::FileExt::try_lock_exclusive(&file) {
            Ok(()) => {
                fs2::FileExt::unlock(&file)
                    .map_err(|error| io_error("release preflight lease check", path, error))?;
                Ok(true)
            }
            Err(error) if error.kind() == io::ErrorKind::WouldBlock => Ok(false),
            Err(error) => Err(io_error("check preflight lease", path, error)),
        }
    }

    #[cfg(windows)]
    pub(crate) fn is_available(runs_path: &Path, run_id: &str) -> Result<bool, RunStoreError> {
        use std::os::windows::ffi::OsStrExt;
        use std::os::windows::io::{FromRawHandle, OwnedHandle};
        use windows_sys::Win32::Foundation::{
            ERROR_FILE_NOT_FOUND, WAIT_ABANDONED, WAIT_OBJECT_0, WAIT_TIMEOUT,
        };
        use windows_sys::Win32::System::Threading::{
            MUTEX_MODIFY_STATE, OpenMutexW, ReleaseMutex, SYNCHRONIZATION_SYNCHRONIZE,
            WaitForSingleObject,
        };
        let identity = windows_run_lease_identity(runs_path, run_id);
        if windows_held_leases()
            .lock()
            .map_err(|_| {
                io_error(
                    "check run lease registry",
                    run_id,
                    io::Error::other("lease registry poisoned"),
                )
            })?
            .contains(&identity)
        {
            return Ok(false);
        }
        let name = std::ffi::OsString::from(format!("Local\\v8-ci-{identity}"))
            .encode_wide()
            .chain([0])
            .collect::<Vec<_>>();
        let handle = unsafe {
            OpenMutexW(
                SYNCHRONIZATION_SYNCHRONIZE | MUTEX_MODIFY_STATE,
                0,
                name.as_ptr(),
            )
        };
        if handle.is_null() {
            let error = io::Error::last_os_error();
            return if error.raw_os_error() == Some(ERROR_FILE_NOT_FOUND as i32) {
                Ok(true)
            } else {
                Err(io_error("open existing run lease", run_id, error))
            };
        }
        let _handle = unsafe { OwnedHandle::from_raw_handle(handle) };
        match unsafe { WaitForSingleObject(handle, 0) } {
            WAIT_OBJECT_0 | WAIT_ABANDONED => {
                if unsafe { ReleaseMutex(handle) } == 0 {
                    return Err(io_error(
                        "release preflight lease check",
                        run_id,
                        io::Error::last_os_error(),
                    ));
                }
                Ok(true)
            }
            WAIT_TIMEOUT => Ok(false),
            _ => Err(io_error(
                "check existing run lease",
                run_id,
                io::Error::last_os_error(),
            )),
        }
    }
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

        let identity = windows_run_lease_identity(runs_path, run_id);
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
fn windows_run_lease_identity(runs_path: &Path, run_id: &str) -> String {
    let mut hasher = Sha256::new();
    hasher.update(runs_path.to_string_lossy().to_lowercase().as_bytes());
    hasher.update([0]);
    hasher.update(run_id.as_bytes());
    format!("{:x}", hasher.finalize())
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

#[derive(Clone, Copy, Debug, Eq, PartialEq, Serialize, Deserialize)]
pub struct TestStatistics {
    pub total: u32,
    pub passed: u32,
    pub failed: u32,
    pub skipped: u32,
    pub errors: u32,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
pub struct VaGroupExecution {
    pub attempt: u32,
    pub database: String,
    pub container: Option<String>,
    pub empty_selection: bool,
}

pub type NotificationStepRecord = (
    String,
    StepState,
    u128,
    Option<TestStatistics>,
    Option<crate::domain::VaGroup>,
);

const fn is_zero_u32(value: &u32) -> bool {
    *value == 0
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
pub struct ExternalPublicationIntent {
    pub provider: String,
    pub operation_id: String,
    pub request_sha256: String,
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
            Self::IbcmdData => {
                if path == Path::new("ibcmd-data") {
                    return true;
                }
                let parts = path.components().collect::<Vec<_>>();
                matches!(parts.as_slice(), [steps, _, attempt, private, work, data]
                    if steps.as_os_str() == "steps"
                        && attempt.as_os_str().to_str().and_then(|value| value.strip_prefix("attempt-"))
                            .and_then(|value| value.parse::<u32>().ok()).is_some_and(|value| value > 0)
                        && private.as_os_str() == "private"
                        && work.as_os_str() == "runner-work"
                        && data.as_os_str() == "ibcmd-data")
            }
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
    CleanupPending,
    Terminalizing {
        requested: AppExitCode,
        retain: bool,
    },
    Terminal {
        exit: AppExitCode,
        retained: bool,
    },
}

#[derive(Clone, Debug, Default, Eq, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "kebab-case")]
enum CleanupIntent {
    #[default]
    Selected,
    NotSelected,
}

#[derive(Clone, Debug, Default, Serialize, Deserialize)]
struct RunRecord {
    #[serde(default, skip_serializing_if = "BTreeMap::is_empty")]
    gateway_decisions: BTreeMap<String, crate::domain::GatewayDecision>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    final_segment_without_export: Option<u64>,
    #[serde(default, skip_serializing_if = "BTreeMap::is_empty")]
    handoff_manifests: BTreeMap<u64, String>,
    #[serde(default, skip_serializing_if = "BTreeMap::is_empty")]
    handoff_targets: BTreeMap<u64, StepId>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    graph_recovery: Option<Box<GraphRecovery>>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    cleanup_blockers: Vec<recovery::CleanupBlocker>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    container_observations: Vec<ContainerObservation>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    release_extensions: Option<Vec<String>>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    prepared_release_project: Option<serde_yaml::Value>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    cleanup_server_target: Option<ownership::CleanupServerTarget>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    cleanup_access: Option<crate::config::CanonicalConfigSnapshot>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    selection: Option<crate::domain::SelectionMetadata>,
    #[serde(default)]
    cleanup_intent: CleanupIntent,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    prepare_workspace: Option<crate::executor::docker_prepare::PrepareWorkspaceRecord>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    docker_identity: Option<crate::executor::DockerIdentity>,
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
    #[serde(default, skip_serializing_if = "BTreeMap::is_empty")]
    test_statistics: BTreeMap<String, TestStatistics>,
    #[serde(default, skip_serializing_if = "BTreeMap::is_empty")]
    va_group_executions: BTreeMap<String, Vec<VaGroupExecution>>,
    #[serde(default, skip_serializing_if = "BTreeSet::is_empty")]
    va_unsafe_groups: BTreeSet<String>,
    #[serde(default)]
    errors: Vec<RunMessage>,
    #[serde(default)]
    warnings: Vec<RunMessage>,
    #[serde(default)]
    plan_written: bool,
    #[serde(default, skip_serializing_if = "BTreeMap::is_empty")]
    stage_logs: BTreeMap<String, StageLogMetadata>,
    #[serde(default, skip_serializing_if = "BTreeMap::is_empty")]
    external_log_import_offsets: BTreeMap<String, u64>,
    #[serde(default, skip_serializing_if = "BTreeMap::is_empty")]
    pending_external_log_imports: BTreeMap<String, PendingExternalLogImport>,
    #[serde(default, skip_serializing_if = "String::is_empty")]
    external_log_marker_nonce: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    runner_identity: Option<PersistedRunnerIdentity>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    modern_runner: Option<PersistedModernRunner>,
    states: BTreeMap<String, StepState>,
    artifacts: BTreeMap<String, ArtifactMetadata>,
    database_payloads: Vec<DatabasePayload>,
    cleanup: Option<CleanupOutcome>,
    terminal_exit: Option<AppExitCode>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    cumulative_exit: Option<AppExitCode>,
    lifecycle: RunLifecycle,
    publication: Option<PublicationIntent>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    external_publication: Option<ExternalPublicationIntent>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    notification_intent: Option<ExternalPublicationIntent>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    notification_message: Option<String>,
    #[serde(default, skip_serializing_if = "Vec::is_empty")]
    notification_attachment_manifest: Vec<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    notification_bundle: Option<uuid::Uuid>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    notification_stage: Option<String>,
    #[serde(default, skip_serializing_if = "is_zero_u32")]
    notification_acknowledged_batches: u32,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    notification_in_flight_batch: Option<u32>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    publication_failure: Option<PublicationFailure>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    reservation: Option<PersistedReservation>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    server_resources: Option<ownership::OwnedServerResources>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    server_barrier: Option<ServerBarrierIntent>,
    #[serde(default, skip_serializing_if = "BTreeMap::is_empty")]
    server_group_barriers: BTreeMap<String, ServerBarrierIntent>,
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
struct PendingExternalLogImport {
    step_id: String,
    log_offset: u64,
    source_end: u64,
}

#[derive(Clone, Copy, Debug, Eq, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "kebab-case")]
pub enum ServerBarrierPhase {
    Intent,
    Denied,
    Quiesced,
    Exported,
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
pub struct ServerBarrierIntent {
    pub reference: String,
    pub destination: PathBuf,
    pub phase: ServerBarrierPhase,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
struct PersistedReservation {
    profile: String,
    resource: ReservationResource,
    #[serde(default)]
    released: bool,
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

#[derive(Deserialize)]
struct NotificationPlan {
    nodes: Vec<NotificationPlanNode>,
}

#[derive(Deserialize)]
struct NotificationPlanNode {
    id: StepId,
    ordinal: crate::domain::StepOrdinal,
    #[serde(default)]
    step: Option<NotificationPlanStep>,
    #[serde(default)]
    va_group: Option<crate::domain::VaGroup>,
}

#[derive(Deserialize)]
struct NotificationPlanStep {
    kind: Option<crate::config::StepKind>,
}

fn attempt_reason_key(step: &str) -> &str {
    match step.split('/').next().unwrap_or(step) {
        "va" => "v8.test.va",
        "yaxunit" => "v8.test.yaxunit",
        identity => identity,
    }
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

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
struct PersistedModernRunner {
    version: semver::Version,
    image_id: Option<String>,
    binary_sha256: Option<String>,
}

impl PersistedModernRunner {
    fn from_identity(identity: &RunnerIdentity) -> Result<Option<Self>, RunStoreError> {
        if crate::executor::runner_contract(&identity.version) != Some(crate::executor::RunnerContract::Modern) {
            return Ok(None);
        }
        let binary_sha256 = identity.executable.as_ref().map(|path| {
            let mut file = File::open(path).map_err(|error| io_error("open runner binary", path, error))?;
            let mut hasher = Sha256::new();
            io::copy(&mut file, &mut hasher).map_err(|error| io_error("hash runner binary", path, error))?;
            Ok::<_, RunStoreError>(format!("{:x}", hasher.finalize()))
        }).transpose()?;
        if binary_sha256.is_none() && identity.image_id.is_none() {
            return Err(RunStoreError::RunnerChanged);
        }
        Ok(Some(Self {
            version: identity.version.clone(), image_id: identity.image_id.clone(), binary_sha256,
        }))
    }
}

#[derive(Debug, thiserror::Error)]
pub enum RunStoreError {
    #[error("invalid persisted gateway decision for {step}")]
    InvalidGatewayDecision { step: StepId },
    #[error("the graph was interrupted before cleanup-pending was saved; automatic recovery is unavailable and resources were retained")]
    GraphCleanupInterrupted,
    #[error("use managed continuation to recover this graph before deleting its resources")]
    GraphRecoveryRequired,
    #[error(
        "v8-runner changed since the run was saved; select the original Linux image or runner binary"
    )]
    RunnerChanged,
    #[error("frozen syntax input is too large or its SHA-256 does not match")]
    InvalidSyntaxInput,
    #[error("Docker prepare workspace still requires export/cleanup")]
    PendingPrepareWorkspace,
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
    #[error("unknown stage log for step {step}")]
    UnknownStageLog { step: StepId },
    #[error("stage log does not match the persisted plan for step {step}")]
    StageLogPlanMismatch { step: StepId },
    #[error("stage log filename collision for step {step}")]
    StageLogNameCollision { step: StepId },
    #[error("invalid stage log lifecycle for step {step}")]
    InvalidStageLogLifecycle { step: StepId },
    #[error("stage log is not a safe regular file: {path}")]
    InvalidStageLogFile { path: PathBuf },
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
    #[error("managed run identity, context or integrity check failed: {reason}")]
    InvalidManagedIdentity { reason: &'static str },
    #[error("durable prepared-resource reservation is missing, foreign or ambiguous")]
    InvalidReservation,
    #[error("{source}")]
    Reservation {
        reference: String,
        #[source]
        source: ReservationError,
    },
    #[error("durable continuation generation is stale, active or ambiguous")]
    InvalidGeneration,
    #[error("durable server session barrier is missing, stale or ambiguous")]
    InvalidServerBarrier,
    #[error("test statistics are inconsistent or belong to a non-test step")]
    InvalidTestStatistics,
    #[error("durable external publication intent is missing, stale or ambiguous")]
    InvalidExternalPublication,
}

impl RunStoreError {
    fn reservation(resource: &ReservationResource, source: ReservationError) -> Self {
        match resource {
            ReservationResource::Server { reference, .. } => Self::Reservation {
                reference: reference.clone(),
                source,
            },
            ReservationResource::File { .. } => Self::InvalidReservation,
        }
    }
}

fn io_error(operation: &'static str, path: impl AsRef<Path>, source: io::Error) -> RunStoreError {
    RunStoreError::Io {
        operation,
        path: path.as_ref().to_path_buf(),
        source,
    }
}

fn merge_exit(first: AppExitCode, second: AppExitCode) -> AppExitCode {
    let rank = |exit| match exit {
        AppExitCode::Success => 0,
        AppExitCode::Test => 1,
        AppExitCode::Config => 2,
        AppExitCode::Infra => 3,
        AppExitCode::Cancelled => 4,
    };
    if rank(first) >= rank(second) {
        first
    } else {
        second
    }
}

const fn invalid_managed_identity(reason: &'static str) -> RunStoreError {
    RunStoreError::InvalidManagedIdentity { reason }
}

fn ci_context_mismatch_reason(field: &'static str) -> &'static str {
    match field {
        "provider" => "ci_context.provider mismatch",
        "project" => "ci_context.project mismatch",
        "pipeline_id" => "ci_context.pipeline_id mismatch",
        "pipeline_number" => "ci_context.pipeline_number mismatch",
        "commit_sha" => "ci_context.commit_sha mismatch",
        "ref_name" => "ci_context.ref_name mismatch",
        "ref_kind" => "ci_context.ref_kind mismatch",
        "source" => "ci_context.source mismatch",
        "actor" => "ci_context.actor mismatch",
        "pipeline_url" => "ci_context.pipeline_url mismatch",
        _ => "ci_context mismatch",
    }
}

fn run_identity_mismatch_reason(persisted: &RunIdentity, expected: &RunIdentity) -> &'static str {
    if persisted.project != expected.project {
        "identity.project mismatch with expected"
    } else if persisted.pipeline_id != expected.pipeline_id {
        "identity.pipeline_id mismatch with expected"
    } else if persisted.commit_sha != expected.commit_sha {
        "identity.commit_sha mismatch with expected"
    } else if persisted.runner_instance_id != expected.runner_instance_id {
        "identity.runner_instance_id mismatch with expected"
    } else if persisted.run_id != expected.run_id {
        "identity.run_id mismatch with expected"
    } else if persisted.ci_context_sha256 != expected.ci_context_sha256 {
        "identity.ci_context_sha256 mismatch with expected"
    } else if persisted.config_fingerprint != expected.config_fingerprint {
        "identity.config_fingerprint mismatch with expected"
    } else if persisted.plan_sha256 != expected.plan_sha256 {
        "identity.plan_sha256 mismatch with expected"
    } else if persisted.binary != expected.binary {
        "identity.binary mismatch with expected"
    } else {
        "identity mismatch with expected"
    }
}

fn provisional_identity_mismatch_reason(
    persisted: &ProvisionalInvocationIdentity,
    expected: &ProvisionalInvocationIdentity,
) -> &'static str {
    if persisted.project != expected.project {
        "provisional identity.project mismatch with expected"
    } else if persisted.pipeline_id != expected.pipeline_id {
        "provisional identity.pipeline_id mismatch with expected"
    } else if persisted.commit_sha != expected.commit_sha {
        "provisional identity.commit_sha mismatch with expected"
    } else if persisted.runner_instance_id != expected.runner_instance_id {
        "provisional identity.runner_instance_id mismatch with expected"
    } else if persisted.run_id != expected.run_id {
        "provisional identity.run_id mismatch with expected"
    } else if persisted.ci_context_sha256 != expected.ci_context_sha256 {
        "provisional identity.ci_context_sha256 mismatch with expected"
    } else if persisted.binary != expected.binary {
        "provisional identity.binary mismatch with expected"
    } else if persisted.config_fingerprint != expected.config_fingerprint
        || persisted.plan_sha256 != expected.plan_sha256
    {
        "provisional identity binding mismatch with expected"
    } else {
        "provisional identity mismatch with expected"
    }
}

fn verify_persisted_ci_context(
    dir: &Dir,
    context: &CiContext,
    expected_sha256: &str,
) -> Result<(), RunStoreError> {
    context
        .validate()
        .map_err(|_| invalid_managed_identity("incoming ci_context validation failed"))?;
    let persisted_context: CiContext = read_json(dir, Path::new(CI_CONTEXT_FILE))?;
    let persisted_hash = context_sha256(&persisted_context)
        .map_err(|_| invalid_managed_identity("persisted ci_context validation failed"))?;
    if persisted_hash != expected_sha256 {
        return Err(invalid_managed_identity(
            "ci_context_sha256 integrity mismatch",
        ));
    }
    if let Some(field) = persisted_context.pipeline_mismatch_field(context) {
        return Err(invalid_managed_identity(ci_context_mismatch_reason(field)));
    }
    Ok(())
}

fn ensure_preflight_lease_available(root: &Path, run_id: &str) -> Result<(), RunStoreError> {
    let pipeline = root
        .parent()
        .ok_or_else(|| invalid_managed_identity("managed run path has no pipeline directory"))?;
    if !RunLease::is_available(pipeline, run_id)? {
        return Err(RunStoreError::LeaseBusy {
            run_id: run_id.to_owned(),
        });
    }
    Ok(())
}

fn read_provisional_contents(
    dir: &Dir,
    policy: &ContinuationPolicy,
    locator: &ManagedRunLocator,
    expected: &ProvisionalInvocationIdentity,
    context: &CiContext,
) -> Result<(ProvisionalInvocationIdentity, RunRecord), RunStoreError> {
    if expected.config_fingerprint.is_some() || expected.plan_sha256.is_some() {
        return Err(invalid_managed_identity(
            "provisional identity unexpectedly bound to config or plan",
        ));
    }
    verify_persisted_ci_context(dir, context, &expected.ci_context_sha256)?;
    let identity: ProvisionalInvocationIdentity = read_json(dir, Path::new(IDENTITY_FILE))?;
    let indexed: ProvisionalInvocationIdentity = read_managed_index(policy, locator)?;
    if &identity != expected {
        return Err(invalid_managed_identity(provisional_identity_mismatch_reason(
            &identity, expected,
        )));
    }
    if indexed != identity {
        return Err(invalid_managed_identity(
            "provisional invocation index differs from identity.json",
        ));
    }
    if identity.project != context.project {
        return Err(invalid_managed_identity(
            "provisional identity.project mismatch with ci_context",
        ));
    }
    if identity.pipeline_id != context.pipeline_id {
        return Err(invalid_managed_identity(
            "provisional identity.pipeline_id mismatch with ci_context",
        ));
    }
    if identity.commit_sha != context.commit_sha {
        return Err(invalid_managed_identity(
            "provisional identity.commit_sha mismatch with ci_context",
        ));
    }
    if identity.runner_instance_id != policy.runner_instance_id {
        return Err(invalid_managed_identity(
            "provisional identity.runner_instance_id mismatch with policy",
        ));
    }
    if identity.run_id != locator.run_id {
        return Err(invalid_managed_identity(
            "provisional identity.run_id mismatch with locator",
        ));
    }
    let record: RunRecord = read_json(dir, Path::new(RUN_FILE))?;
    Ok((identity, record))
}

fn read_managed_contents(
    dir: &Dir,
    policy: &ContinuationPolicy,
    locator: &ManagedRunLocator,
    expected: &RunIdentity,
    context: &CiContext,
) -> Result<(RunIdentity, Plan, CanonicalConfigSnapshot, RunRecord), RunStoreError> {
    verify_persisted_ci_context(dir, context, &expected.ci_context_sha256)?;
    let identity: RunIdentity = read_json(dir, Path::new(IDENTITY_FILE))?;
    let indexed: RunIdentity = read_managed_index(policy, locator)?;
    if &identity != expected {
        return Err(invalid_managed_identity(run_identity_mismatch_reason(
            &identity, expected,
        )));
    }
    if indexed != identity {
        return Err(invalid_managed_identity(
            "invocation index differs from identity.json",
        ));
    }
    if identity.project != context.project {
        return Err(invalid_managed_identity(
            "identity.project mismatch with ci_context",
        ));
    }
    if identity.pipeline_id != context.pipeline_id {
        return Err(invalid_managed_identity(
            "identity.pipeline_id mismatch with ci_context",
        ));
    }
    if identity.commit_sha != context.commit_sha {
        return Err(invalid_managed_identity(
            "identity.commit_sha mismatch with ci_context",
        ));
    }
    if identity.runner_instance_id != policy.runner_instance_id {
        return Err(invalid_managed_identity(
            "identity.runner_instance_id mismatch with policy",
        ));
    }
    if identity.run_id != locator.run_id {
        return Err(invalid_managed_identity(
            "identity.run_id mismatch with locator",
        ));
    }
    let executable_file = dir
        .open(EXECUTABLE_PLAN_FILE)
        .map_err(|source| io_error("open executable plan", EXECUTABLE_PLAN_FILE, source))?;
    let mut executable_bytes = Vec::new();
    executable_file
        .take(ExecutablePlanSnapshot::MAX_BYTES_FOR_STORE + 1)
        .read_to_end(&mut executable_bytes)
        .map_err(|source| io_error("read executable plan", EXECUTABLE_PLAN_FILE, source))?;
    let executable = ExecutablePlanSnapshot::decode_strict(&executable_bytes)
        .map_err(|_| invalid_managed_identity("executable-plan.json decode failed"))?;
    let semantic_bytes = serde_json::to_vec(&executable)?;
    if format!("{:x}", Sha256::digest(semantic_bytes)) != identity.plan_sha256 {
        return Err(invalid_managed_identity(
            "executable-plan.json sha256 mismatch",
        ));
    }
    let plan = executable
        .into_plan()
        .map_err(|_| invalid_managed_identity("executable-plan.json conversion failed"))?;
    let public_plan: serde_json::Value = read_json(dir, Path::new(PLAN_FILE))?;
    if public_plan != serde_json::to_value(&plan)? {
        return Err(invalid_managed_identity(
            "plan.json differs from executable-plan.json",
        ));
    }
    let config: CanonicalConfigSnapshot = read_json(dir, Path::new(CONFIG_SNAPSHOT_FILE))?;
    if config.fingerprint() != identity.config_fingerprint {
        return Err(invalid_managed_identity(
            "config.snapshot.json fingerprint mismatch",
        ));
    }
    let record: RunRecord = read_json(dir, Path::new(RUN_FILE))?;
    Ok((identity, plan, config, record))
}

fn managed_state_directory(
    policy: &ContinuationPolicy,
    locator: &ManagedRunLocator,
    create: bool,
) -> Result<(PathBuf, Dir, Dir), RunStoreError> {
    policy
        .validate()
        .map_err(|_| invalid_managed_identity("continuation policy validation failed"))?;
    let configured_root = policy
        .managed_state_roots
        .get(&locator.managed_root_id)
        .ok_or_else(|| invalid_managed_identity("unknown managed_root_id in policy"))?;
    reject_absolute_reparse_chain(configured_root)?;
    let root = configured_root
        .canonicalize()
        .map_err(|source| io_error("canonicalize managed state root", configured_root, source))?;
    let relative = safe_relative(&locator.relative_path())?;
    if relative.components().count() != 3 {
        return Err(invalid_managed_identity(
            "managed run locator relative path has unexpected depth",
        ));
    }
    let root_dir = Dir::open_ambient_dir(&root, ambient_authority())
        .map_err(|source| io_error("pin managed state root", &root, source))?;
    let project = open_or_create_directory(
        &root_dir,
        Path::new(&locator.project_key),
        create,
        "project state directory",
    )?;
    let project_path = root.join(&locator.project_key);
    let pipeline = open_or_create_directory(
        &project,
        Path::new(&locator.pipeline_id),
        create,
        "pipeline state directory",
    )?;
    let pipeline_path = project_path.join(&locator.pipeline_id);
    if create {
        pipeline
            .create_dir(&locator.run_id)
            .map_err(|source| io_error("create managed run directory", &locator.run_id, source))?;
    }
    let run = pipeline
        .open_dir_nofollow(&locator.run_id)
        .map_err(|source| io_error("pin managed run directory", &locator.run_id, source))?;
    Ok((pipeline_path.join(&locator.run_id), run, pipeline))
}

fn managed_run_directory(
    policy: &ContinuationPolicy,
    locator: &ManagedRunLocator,
    create: bool,
) -> Result<(PathBuf, Dir, RunLease), RunStoreError> {
    let (root, run, pipeline) = managed_state_directory(policy, locator, create)?;
    let pipeline_path = root
        .parent()
        .ok_or_else(|| invalid_managed_identity("managed run path has no pipeline directory"))?;
    let leases = open_leases(&pipeline, pipeline_path)?;
    let lease = RunLease::acquire(&leases, pipeline_path, &locator.run_id)?.ok_or_else(|| {
        RunStoreError::LeaseBusy {
            run_id: locator.run_id.clone(),
        }
    })?;
    Ok((root, run, lease))
}

fn write_managed_index_for_binding(
    run_root: &Path,
    locator: &ManagedRunLocator,
    identity: &impl Serialize,
) -> Result<(), RunStoreError> {
    let pipeline_path = run_root
        .parent()
        .ok_or_else(|| invalid_managed_identity("managed run path has no pipeline directory"))?;
    reject_absolute_reparse_chain(pipeline_path)?;
    let pipeline = Dir::open_ambient_dir(pipeline_path, ambient_authority())
        .map_err(|source| io_error("pin managed pipeline index", pipeline_path, source))?;
    let index = open_or_create_directory(
        &pipeline,
        Path::new(INVOCATION_INDEX_DIR),
        true,
        "invocation index directory",
    )?;
    let index_path = pipeline_path.join(INVOCATION_INDEX_DIR);
    let file = PathBuf::from(format!("{}.json", locator.run_id));
    atomic_json(&index, &index_path, &file, identity)
}

fn read_managed_index<T: DeserializeOwned>(
    policy: &ContinuationPolicy,
    locator: &ManagedRunLocator,
) -> Result<T, RunStoreError> {
    let configured_root = policy
        .managed_state_roots
        .get(&locator.managed_root_id)
        .ok_or_else(|| invalid_managed_identity("unknown managed_root_id in policy"))?;
    reject_absolute_reparse_chain(configured_root)?;
    let pipeline_path = configured_root
        .canonicalize()
        .map_err(|source| io_error("canonicalize managed state root", configured_root, source))?
        .join(&locator.project_key)
        .join(&locator.pipeline_id);
    reject_absolute_reparse_chain(&pipeline_path)?;
    let pipeline = Dir::open_ambient_dir(&pipeline_path, ambient_authority())
        .map_err(|source| io_error("pin managed pipeline index", &pipeline_path, source))?;
    let index = pipeline
        .open_dir_nofollow(INVOCATION_INDEX_DIR)
        .map_err(|source| io_error("open invocation index", INVOCATION_INDEX_DIR, source))?;
    read_json(&index, &PathBuf::from(format!("{}.json", locator.run_id)))
}

fn open_or_create_directory(
    parent: &Dir,
    name: &Path,
    create: bool,
    operation: &'static str,
) -> Result<Dir, RunStoreError> {
    match parent.open_dir_nofollow(name) {
        Ok(dir) => Ok(dir),
        Err(source) if create && source.kind() == io::ErrorKind::NotFound => {
            parent
                .create_dir(name)
                .map_err(|source| io_error(operation, name, source))?;
            parent
                .open_dir_nofollow(name)
                .map_err(|source| io_error(operation, name, source))
        }
        Err(source) => Err(io_error(operation, name, source)),
    }
}

pub(crate) fn reject_absolute_reparse_chain(path: &Path) -> Result<(), RunStoreError> {
    if !path.is_absolute() {
        return Err(RunStoreError::PathEscape {
            path: path.to_path_buf(),
        });
    }
    let mut current = PathBuf::new();
    for component in path.components() {
        current.push(component);
        if current.parent().is_none() {
            continue;
        }
        let metadata = fs::symlink_metadata(&current)
            .map_err(|source| io_error("inspect managed state path", &current, source))?;
        if metadata.file_type().is_symlink() || windows_reparse_metadata(&metadata) {
            return Err(RunStoreError::ReparsePoint { path: current });
        }
    }
    Ok(())
}

fn bounded_directories(root: &Path) -> Result<Vec<PathBuf>, RunStoreError> {
    reject_absolute_reparse_chain(root)?;
    let entries = fs::read_dir(root)
        .map_err(|source| io_error("enumerate managed directories", root, source))?
        .take(1_025)
        .collect::<Result<Vec<_>, _>>()
        .map_err(|source| io_error("read managed directories", root, source))?;
    if entries.len() > 1_024 {
        return Err(invalid_managed_identity(
            "managed directory exceeds entry limit",
        ));
    }
    entries
        .into_iter()
        .filter_map(|entry| match entry.file_type() {
            Ok(kind) if kind.is_dir() && !kind.is_symlink() => Some(Ok(entry.path())),
            Ok(_) => None,
            Err(source) => Some(Err(io_error(
                "inspect managed directory",
                entry.path(),
                source,
            ))),
        })
        .collect()
}

enum CleanLease {
    Preview,
    Owned { _lease: RunLease },
}

fn acquire_clean_lease(
    runs: &Dir,
    path: &Path,
    id: &str,
    dry_run: bool,
) -> Result<Option<CleanLease>, RunStoreError> {
    if dry_run {
        return Ok(RunLease::is_available(path, id)?.then_some(CleanLease::Preview));
    }
    let leases = open_leases(runs, path)?;
    Ok(RunLease::acquire(&leases, path, id)?.map(|lease| CleanLease::Owned { _lease: lease }))
}

fn read_directories_streaming(root: &Path) -> Result<Vec<PathBuf>, RunStoreError> {
    reject_absolute_reparse_chain(root)?;
    fs::read_dir(root)
        .map_err(|source| io_error("enumerate managed directories", root, source))?
        .map(|entry| {
            let entry =
                entry.map_err(|source| io_error("read managed directory entry", root, source))?;
            let kind = entry
                .file_type()
                .map_err(|source| io_error("inspect managed directory", entry.path(), source))?;
            if kind.is_dir()
                && !kind.is_symlink()
                && !windows_reparse_metadata(&entry.metadata().map_err(|source| {
                    io_error("inspect managed directory", entry.path(), source)
                })?)
            {
                Ok(Some(entry.path()))
            } else {
                Ok(None)
            }
        })
        .filter_map(Result::transpose)
        .collect()
}

fn selected_clean_runs(
    root: &Path,
    run_id: Option<&str>,
    scan: &dyn Fn(&Path) -> Result<Vec<PathBuf>, RunStoreError>,
) -> Result<Vec<PathBuf>, RunStoreError> {
    let Some(run_id) = run_id else {
        return scan(root);
    };
    let target = root.join(run_id);
    match fs::symlink_metadata(&target) {
        Ok(_) => Ok(vec![target]),
        Err(error) if error.kind() == io::ErrorKind::NotFound => Ok(Vec::new()),
        Err(error) => Err(io_error("inspect selected clean run", target, error)),
    }
}

fn clean_candidate(
    expected_runner_id: &str,
    project: &Path,
    pipeline: &Path,
    run: &Path,
    run_id: &str,
    pipeline_dir: &Dir,
    options: &CleanOptions,
) -> Result<(u64, bool), RunStoreError> {
    reject_absolute_reparse_chain(run)?;
    let eligible = if options.run_id.is_some() {
        clean_record_is_eligible(run, None)?
    } else {
        managed_clean_record_is_eligible(run, options.completed_before_unix_ms)?
    };
    if !eligible {
        return Ok((0, false));
    }
    let identity_bytes = fs::read(run.join(IDENTITY_FILE))
        .map_err(|source| io_error("read clean identity", run, source))?;
    let identity_value: serde_json::Value = serde_json::from_slice(&identity_bytes)?;
    let (identity_run_id, runner_instance_id, pipeline_id, project_identity) =
        if let Ok(identity) = serde_json::from_value::<RunIdentity>(identity_value.clone()) {
            (
                identity.run_id,
                identity.runner_instance_id,
                identity.pipeline_id,
                identity.project,
            )
        } else {
            let identity: ProvisionalInvocationIdentity =
                serde_json::from_value(identity_value.clone())?;
            if identity.config_fingerprint.is_some() || identity.plan_sha256.is_some() {
                return Err(invalid_managed_identity(
                    "provisional clean candidate unexpectedly bound to config or plan",
                ));
            }
            (
                identity.run_id,
                identity.runner_instance_id,
                identity.pipeline_id,
                identity.project,
            )
        };
    if identity_run_id != run_id
        || runner_instance_id != expected_runner_id
        || pipeline.file_name().and_then(|v| v.to_str()) != Some(pipeline_id.as_str())
    {
        return Ok((0, false));
    }
    let project_key = project
        .file_name()
        .and_then(|v| v.to_str())
        .unwrap_or_default();
    let expected_project = format!("{:x}", Sha256::digest(project_identity.as_str().as_bytes()));
    if project_key != expected_project {
        return Ok((0, false));
    }
    let index_dir = match pipeline_dir.open_dir_nofollow(INVOCATION_INDEX_DIR) {
        Ok(dir) => Some(dir),
        Err(source) if source.kind() == io::ErrorKind::NotFound => None,
        Err(source) => return Err(io_error("open clean index", INVOCATION_INDEX_DIR, source)),
    };
    if let Some(index_dir) = index_dir {
        let index_name = PathBuf::from(format!("{run_id}.json"));
        let mut options = CapOpenOptions::new();
        options.read(true).follow(FollowSymlinks::No);
        let index_file = match index_dir.open_with(&index_name, &options) {
            Ok(file) => Some(file),
            Err(source) if source.kind() == io::ErrorKind::NotFound => None,
            Err(source) => return Err(io_error("read clean index", &index_name, source)),
        };
        if let Some(index_file) = index_file {
            let index_value: serde_json::Value = serde_json::from_reader(index_file)?;
            if index_value != identity_value {
                return Ok((0, false));
            }
        }
    }
    Ok((logical_size_nofollow(run)?, true))
}

fn local_clean_candidate(
    run: &Path,
    completed_before_unix_ms: u128,
    exact: bool,
) -> Result<(u64, bool), RunStoreError> {
    reject_absolute_reparse_chain(run)?;
    if !clean_record_is_eligible(
        run,
        if exact {
            None
        } else {
            Some(completed_before_unix_ms)
        },
    )? {
        return Ok((0, false));
    }
    Ok((logical_size_nofollow(run)?, true))
}

fn clean_record_is_eligible(
    run: &Path,
    completed_before_unix_ms: Option<u128>,
) -> Result<bool, RunStoreError> {
    let dir = Dir::open_ambient_dir(run, ambient_authority())
        .map_err(|source| io_error("open Sonar cleanup record directory", run, source))?;
    if sonar_resources_pending(&dir) {
        return Ok(false);
    }
    let record: RunRecord = serde_json::from_slice(
        &fs::read(run.join(RUN_FILE))
            .map_err(|source| io_error("read clean run record", run, source))?,
    )?;
    if record
        .prepare_workspace
        .as_ref()
        .is_some_and(|workspace| workspace.is_pending())
    {
        return Ok(false);
    }

    let eligible_lifecycle = matches!(
        record.lifecycle,
        RunLifecycle::Terminal {
            retained: false,
            ..
        }
    );
    let eligible_cleanup = record
        .cleanup
        .as_ref()
        .is_some_and(|cleanup| cleanup.remaining.is_empty() && record.database_payloads.is_empty());
    let Some(completed) = record.started_unix_ms.checked_add(record.duration_ms) else {
        return Ok(false);
    };
    let eligible_age = completed_before_unix_ms
        .is_none_or(|cutoff| record.started_unix_ms > 0 && completed < cutoff);
    Ok(eligible_lifecycle && eligible_cleanup && eligible_age)
}

fn managed_clean_record_is_eligible(
    run: &Path,
    completed_before_unix_ms: u128,
) -> Result<bool, RunStoreError> {
    let dir = Dir::open_ambient_dir(run, ambient_authority())
        .map_err(|source| io_error("open Sonar cleanup record directory", run, source))?;
    if sonar_resources_pending(&dir) {
        return Ok(false);
    }
    let record: RunRecord = serde_json::from_slice(
        &fs::read(run.join(RUN_FILE))
            .map_err(|source| io_error("read clean run record", run, source))?,
    )?;
    if record
        .prepare_workspace
        .as_ref()
        .is_some_and(|workspace| workspace.is_pending())
    {
        return Ok(false);
    }

    if matches!(
        record.lifecycle,
        RunLifecycle::Running | RunLifecycle::CleanupPending
    ) {
        if record.blocks_graph_cleanup() || record.graph_recovery.is_some() {
            return Ok(false);
        }
        return Ok(record.started_unix_ms > 0
            && record.started_unix_ms < completed_before_unix_ms
            && record.server_barrier.is_none()
            && record.server_group_barriers.is_empty());
    }
    clean_record_is_eligible(run, Some(completed_before_unix_ms))
}

fn release_abandoned_reservation(
    policy: &ContinuationPolicy,
    run: &Path,
) -> Result<(), RunStoreError> {
    let mut record: RunRecord = serde_json::from_slice(
        &fs::read(run.join(RUN_FILE))
            .map_err(|source| io_error("read clean run record", run, source))?,
    )?;
    if !matches!(
        record.lifecycle,
        RunLifecycle::Running | RunLifecycle::CleanupPending
    ) {
        return Ok(());
    }
    let Some(reservation) = record
        .reservation
        .as_mut()
        .filter(|reservation| !reservation.released)
    else {
        return Ok(());
    };
    let identity: RunIdentity = serde_json::from_slice(
        &fs::read(run.join(IDENTITY_FILE))
            .map_err(|source| io_error("read clean identity", run, source))?,
    )?;
    ReservationStore::open(&policy.durable_lock_root)
        .and_then(|store| {
            store.release(
                &reservation.resource,
                &ReservationIdentity::Managed { run: identity },
            )
        })
        .map_err(|_| RunStoreError::InvalidReservation)?;
    reservation.released = true;
    let dir = Dir::open_ambient_dir(run, ambient_authority())
        .map_err(|source| io_error("open clean run", run, source))?;
    atomic_json(&dir, run, Path::new(RUN_FILE), &record)
}

fn logical_size_nofollow(path: &Path) -> Result<u64, RunStoreError> {
    let metadata = fs::symlink_metadata(path)
        .map_err(|source| io_error("inspect clean path", path, source))?;
    if metadata.file_type().is_symlink() || windows_reparse_metadata(&metadata) {
        return Err(RunStoreError::ReparsePoint {
            path: path.to_path_buf(),
        });
    }
    if metadata.is_file() {
        return Ok(metadata.len());
    }
    let mut total: u64 = 0;
    for entry in
        fs::read_dir(path).map_err(|source| io_error("enumerate clean path", path, source))?
    {
        total = total.saturating_add(logical_size_nofollow(
            &entry
                .map_err(|source| io_error("read clean path", path, source))?
                .path(),
        )?);
    }
    Ok(total)
}

fn remove_empty_dir(path: &Path) {
    if fs::read_dir(path).is_ok_and(|mut entries| entries.next().is_none()) {
        let _ = fs::remove_dir(path);
    }
}

fn has_uuid_run_directory(pipeline: &Path) -> bool {
    fs::read_dir(pipeline).is_ok_and(|entries| {
        entries.filter_map(Result::ok).any(|entry| {
            entry
                .file_type()
                .is_ok_and(|kind| kind.is_dir() && !kind.is_symlink())
                && entry
                    .file_name()
                    .to_str()
                    .is_some_and(|name| Uuid::parse_str(name).is_ok())
        })
    })
}

#[cfg(windows)]
fn windows_reparse_metadata(metadata: &fs::Metadata) -> bool {
    use std::os::windows::fs::MetadataExt;
    use windows_sys::Win32::Storage::FileSystem::FILE_ATTRIBUTE_REPARSE_POINT;
    metadata.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0
}

#[cfg(not(windows))]
fn windows_reparse_metadata(_: &fs::Metadata) -> bool {
    false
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
            if let Err(source) = runs.create_dir(LEASES_DIR)
                && source.kind() != io::ErrorKind::AlreadyExists
            {
                return Err(io_error("create lease directory", LEASES_DIR, source));
            }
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

#[derive(Clone, Debug, Eq, PartialEq)]
enum ExternalImportMarkerKind {
    Begin,
    End,
}

#[derive(Clone, Debug, Eq, PartialEq)]
struct ExternalImportMarker {
    kind: ExternalImportMarkerKind,
    identity: String,
    start: u64,
    end: u64,
    sha256: String,
}

fn parse_external_import_marker(line: &str, expected_nonce: &str) -> Option<ExternalImportMarker> {
    let (timestamp, payload) = line.split_once(" [ФАЙЛ] ")?;
    chrono::DateTime::parse_from_rfc3339(timestamp).ok()?;
    let (kind, rest) = if let Some(rest) = payload.strip_prefix("BEGIN ") {
        (ExternalImportMarkerKind::Begin, rest)
    } else {
        (ExternalImportMarkerKind::End, payload.strip_prefix("END ")?)
    };
    let rest = rest.strip_prefix("nonce=")?;
    let (nonce, rest) = rest.split_once("; id=")?;
    if nonce != expected_nonce {
        return None;
    }
    let (identity, rest) = rest.split_once("; range=")?;
    let (range, sha256) = rest.split_once("; sha256=")?;
    let (start, end) = range.split_once("..")?;
    if identity.is_empty()
        || sha256.len() != 64
        || !sha256.bytes().all(|byte| byte.is_ascii_hexdigit())
    {
        return None;
    }
    Some(ExternalImportMarker {
        kind,
        identity: identity.to_owned(),
        start: start.parse().ok()?,
        end: end.parse().ok()?,
        sha256: sha256.to_owned(),
    })
}

fn stage_log_filename(step: &str) -> String {
    let stem = step
        .bytes()
        .map(|byte| {
            if byte.is_ascii_alphanumeric() || matches!(byte, b'_' | b'-') {
                char::from(byte.to_ascii_lowercase())
            } else {
                '_'
            }
        })
        .collect::<String>();
    format!("{stem}.log")
}

fn ensure_safe_stage_log_file(
    dir: &Dir,
    root: &Path,
    relative: &Path,
    create: bool,
) -> Result<(), RunStoreError> {
    let relative = safe_relative(relative)?;
    if relative.components().count() != 1
        || relative.extension().and_then(|value| value.to_str()) != Some("log")
    {
        return Err(RunStoreError::InvalidStageLogFile { path: relative });
    }
    let absolute = root.join(&relative);
    match fs::symlink_metadata(&absolute) {
        Ok(metadata)
            if metadata.is_file()
                && !metadata.file_type().is_symlink()
                && !windows_reparse_metadata(&metadata) => {}
        Ok(_) => return Err(RunStoreError::InvalidStageLogFile { path: relative }),
        Err(source) if source.kind() == io::ErrorKind::NotFound && create => {
            let mut options = CapOpenOptions::new();
            options
                .write(true)
                .append(true)
                .create_new(true)
                .follow(FollowSymlinks::No);
            let file = dir
                .open_with(&relative, &options)
                .map_err(|source| io_error("create stage log", &relative, source))?;
            file.sync_all()
                .map_err(|source| io_error("sync stage log", &relative, source))?;
        }
        Err(source) if source.kind() == io::ErrorKind::NotFound => {
            return Err(RunStoreError::InvalidStageLogFile { path: relative });
        }
        Err(source) => return Err(io_error("inspect stage log", &relative, source)),
    }
    Ok(())
}

fn create_stage_log_exclusive(dir: &Dir, relative: &Path) -> Result<(), RunStoreError> {
    let mut options = CapOpenOptions::new();
    options
        .write(true)
        .append(true)
        .create_new(true)
        .follow(FollowSymlinks::No);
    let file = dir
        .open_with(relative, &options)
        .map_err(|source| io_error("create stage log", relative, source))?;
    file.sync_all()
        .map_err(|source| io_error("sync stage log", relative, source))
}

#[cfg(unix)]
fn file_has_multiple_links(file: &File) -> io::Result<bool> {
    use std::os::unix::fs::MetadataExt;
    Ok(file.metadata()?.nlink() > 1)
}

#[cfg(windows)]
fn file_has_multiple_links(file: &File) -> io::Result<bool> {
    use std::mem::zeroed;
    use std::os::windows::io::AsRawHandle;
    use windows_sys::Win32::Foundation::HANDLE;
    use windows_sys::Win32::Storage::FileSystem::{
        BY_HANDLE_FILE_INFORMATION, GetFileInformationByHandle,
    };
    let mut information: BY_HANDLE_FILE_INFORMATION = unsafe { zeroed() };
    let success =
        unsafe { GetFileInformationByHandle(file.as_raw_handle() as HANDLE, &mut information) };
    if success == 0 {
        return Err(io::Error::last_os_error());
    }
    Ok(information.nNumberOfLinks > 1)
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

fn sonar_resources_pending(dir: &Dir) -> bool {
    let path = Path::new("sonar-resources.json");
    let metadata = match dir.symlink_metadata(path) {
        Ok(metadata) => metadata,
        Err(error) if error.kind() == io::ErrorKind::NotFound => return false,
        Err(_) => return true,
    };
    if !metadata.is_file() || metadata.len() > 65536 {
        return true;
    }
    read_json::<crate::executor::sonar::SonarResourceRecord>(dir, path).map_or(true, |record| {
        record.validate().is_err() || record.cleanup != "clean" || record.phase != "finished"
    })
}

fn read_json<T: DeserializeOwned>(dir: &Dir, path: &Path) -> Result<T, RunStoreError> {
    let mut options = CapOpenOptions::new();
    options.read(true).follow(FollowSymlinks::No);
    let file = dir
        .open_with(path, &options)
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
    use windows_sys::Win32::System::WindowsProgramming::FILE_RENAME_FLAG_REPLACE_IF_EXISTS;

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
        // POSIX replacement reproducibly leaves a target that rejects later replacements
        // on Windows when JSON content changes. Normal replacement preserves atomic
        // visibility and reports a sharing violation while a reader holds the old file.
        (*info).Anonymous.Flags = FILE_RENAME_FLAG_REPLACE_IF_EXISTS;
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
            // Normal replacement can return ACCESS_DENIED while a delete-sharing
            // GUI reader holds the destination. Keep retries bounded for real ACL errors.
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
    #[test]
    fn sonar_link_requires_success_and_intact_registered_result() {
        use crate::steps::sonar::{SonarResult, publish_sonar_artifacts};
        let temp = tempfile::tempdir().unwrap();
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        let result: SonarResult = serde_json::from_value(serde_json::json!({
            "status": "submitted", "submission": {
                "dashboard_url": "http://sonar:9000/dashboard?id=test",
                "ce_task_id": "task", "ce_task_url": "http://sonar:9000/api/ce/task?id=task"
            }, "input_manifest_sha256": "a".repeat(64), "attempt": 1
        }))
        .unwrap();
        publish_sonar_artifacts(&mut store, &result, None, "", &RedactionSet::default()).unwrap();
        store
            .record
            .states
            .insert("sonar.scan".into(), StepState::Ready);
        assert!(store.sonar_result().unwrap().is_none());
        store
            .record
            .states
            .insert("sonar.scan".into(), StepState::Succeeded);
        assert!(
            store
                .sonar_result()
                .unwrap()
                .unwrap()
                .submission()
                .is_some()
        );
        fs::write(
            store.root().join("results/sonar/sonar.scan/result.json"),
            "{}",
        )
        .unwrap();
        assert!(store.sonar_result().is_err());
    }

    #[test]
    fn sonar_uncertain_resources_block_finish_and_history_removal() {
        let temp = tempfile::tempdir().unwrap();
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        let path = store.root().join("sonar-resources.json");
        let nonce = uuid::Uuid::new_v4().to_string();
        let record = serde_json::json!({
            "schema": 1, "context": "scanner", "endpoint": "unix:///var/run/docker.sock",
            "image_id": "sha256:test", "nonce": nonce, "containers": [], "volumes": [],
            "phase": "scan", "cleanup": "uncertain"
        });
        fs::write(&path, serde_json::to_vec(&record).unwrap()).unwrap();
        assert_eq!(
            store
                .finish_with_retention(AppExitCode::Success, false)
                .unwrap(),
            AppExitCode::Infra
        );
        assert_eq!(store.lifecycle_name(), "cleanup-pending");
        assert!(!clean_record_is_eligible(store.root(), None).unwrap());
        assert!(!managed_clean_record_is_eligible(store.root(), u128::MAX).unwrap());
        let mut clean = record;
        clean["cleanup"] = "clean".into();
        clean["phase"] = "finished".into();
        fs::write(&path, serde_json::to_vec(&clean).unwrap()).unwrap();
        store.cleanup_abandoned_run().unwrap();
        assert!(clean_record_is_eligible(store.root(), None).unwrap());
    }

    #[test]
    fn clean_preview_preserves_empty_managed_directories() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("state");
        let pipeline = root.join("project/pipeline");
        let index = pipeline.join(INVOCATION_INDEX_DIR);
        std::fs::create_dir_all(&index).unwrap();
        let policy = ContinuationPolicy {
            managed_state_roots: BTreeMap::from([("default".into(), root.clone())]),
            ci_export_roots: vec![temp.path().join("exports")],
            trusted_tool_roots: vec![temp.path().join("tools")],
            runner_instance_id: "test-runner".into(),
            durable_lock_root: temp.path().join("locks"),
            process_lease: std::time::Duration::from_secs(30),
            max_handoff_bytes: 1048576,
            max_handoff_files: 64,
            max_handoff_file_bytes: 524288,
        };
        let report = RunStore::clean_managed(
            &policy,
            &CleanOptions {
                run_id: None,
                completed_before_unix_ms: u128::MAX,
                root_id: None,
                dry_run: true,
            },
        )
        .unwrap();
        assert_eq!(report.failed, 0);
        assert!(index.exists());
        assert!(!pipeline.join(LEASES_DIR).exists());
        assert!(!temp.path().join("locks").exists());
    }

    #[test]
    fn managed_cleanup_leaves_direct_ssh_submissions_to_their_retention_worker() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("state");
        let run_id = Uuid::new_v4().to_string();
        let run = root.join("direct/project").join(&run_id);
        fs::create_dir_all(&run).unwrap();
        let run = run.canonicalize().unwrap();
        let policy = ContinuationPolicy {
            managed_state_roots: BTreeMap::from([("default".into(), root)]),
            ci_export_roots: vec![temp.path().join("exports")],
            trusted_tool_roots: vec![temp.path().join("tools")],
            runner_instance_id: "test-runner".into(),
            durable_lock_root: temp.path().join("locks"),
            process_lease: std::time::Duration::from_secs(30),
            max_handoff_bytes: 1048576,
            max_handoff_files: 64,
            max_handoff_file_bytes: 524288,
        };
        for dry_run in [true, false] {
            fs::write(run.join("submission.json"), "{interrupted upload").unwrap();
            let report = RunStore::clean_managed(
                &policy,
                &CleanOptions {
                    run_id: None,
                    completed_before_unix_ms: u128::MAX,
                    root_id: None,
                    dry_run,
                },
            )
            .unwrap();
            assert_eq!(report.failed, 0);
            assert_eq!(report.examined, 0);
            assert_eq!(report.removed, 0);
            assert!(run.join("submission.json").is_file());
            assert!(!run.parent().unwrap().join(LEASES_DIR).exists());
            fs::remove_file(run.join("submission.json")).unwrap();
            let report = RunStore::clean_managed(
                &policy,
                &CleanOptions {
                    run_id: None,
                    completed_before_unix_ms: u128::MAX,
                    root_id: None,
                    dry_run,
                },
            )
            .unwrap();
            assert_eq!(report.failed, 0);
            assert!(run.exists());
        }
        let managed = policy.managed_state_roots["default"]
            .join("a".repeat(64))
            .join("pipeline")
            .join(Uuid::new_v4().to_string());
        fs::create_dir_all(&managed).unwrap();
        fs::write(managed.join("run.json"), "{invalid run").unwrap();
        let report = RunStore::clean_managed(
            &policy,
            &CleanOptions {
                run_id: None,
                completed_before_unix_ms: u128::MAX,
                root_id: None,
                dry_run: true,
            },
        )
        .unwrap();
        assert_eq!(report.failed, 1);
        assert!(managed.exists());
    }
    #[test]
    fn scan_error_disables_delete_preview() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().join("state");
        let project = root.join("project");
        std::fs::create_dir_all(&project).unwrap();
        let policy = ContinuationPolicy {
            managed_state_roots: BTreeMap::from([("default".into(), root.clone())]),
            runner_instance_id: "test-runner".into(),
            ci_export_roots: vec![temp.path().join("exports")],
            trusted_tool_roots: vec![temp.path().join("tools")],
            durable_lock_root: temp.path().join("locks"),
            process_lease: std::time::Duration::from_secs(30),
            max_handoff_bytes: 1048576,
            max_handoff_files: 64,
            max_handoff_file_bytes: 524288,
        };
        let options = CleanOptions {
            run_id: None,
            completed_before_unix_ms: u128::MAX,
            root_id: None,
            dry_run: true,
        };
        let scan = |path: &Path| {
            if path == project.canonicalize().unwrap() {
                Err(io_error(
                    "enumerate test directory",
                    path,
                    io::Error::new(io::ErrorKind::PermissionDenied, "injected scan failure"),
                ))
            } else {
                read_directories_streaming(path)
            }
        };
        let report = RunStore::clean_managed_with_scan(&policy, &options, &scan).unwrap();
        let wire = crate::clean_report::CleanJsonReport::from_report(&report, true, 1.0, vec![]);
        assert!(!wire.complete);
        assert!(wire.counters.failed > 0);
        assert!(
            wire.diagnostics
                .iter()
                .any(|diagnostic| diagnostic.path == project.canonicalize().unwrap())
        );
        assert!(project.exists());
        assert!(!root.join(".leases").exists());
    }
    #[test]
    fn preflight_lease_probe_does_not_create_a_lease_or_claim_an_active_run() {
        let temp = tempfile::tempdir().unwrap();
        let store =
            super::RunStore::create(temp.path(), crate::config::RedactionSet::default()).unwrap();
        let runs = store.root().parent().unwrap().to_owned();
        let id = store
            .root()
            .file_name()
            .unwrap()
            .to_str()
            .unwrap()
            .to_owned();
        assert!(!super::RunLease::is_available(&runs, &id).unwrap());
        let child = std::process::Command::new(std::env::current_exe().unwrap())
            .args([
                "--exact",
                "run_store::tests::preflight_lease_child_helper",
                "--nocapture",
            ])
            .env("V8_CI_PREFLIGHT_LEASE_ROOT", &runs)
            .env("V8_CI_PREFLIGHT_LEASE_ID", &id)
            .output()
            .unwrap();
        assert!(
            child.status.success(),
            "{}",
            String::from_utf8_lossy(&child.stdout)
        );
        let before = std::fs::read_dir(runs.join(".leases")).unwrap().count();
        assert!(super::RunLease::is_available(&runs, "nonexistent-preflight-run").unwrap());
        assert_eq!(
            std::fs::read_dir(runs.join(".leases")).unwrap().count(),
            before
        );
        drop(store);
        assert!(super::RunLease::is_available(&runs, &id).unwrap());
    }
    #[test]
    fn preflight_lease_child_helper() {
        let Ok(root) = std::env::var("V8_CI_PREFLIGHT_LEASE_ROOT") else {
            return;
        };
        let id = std::env::var("V8_CI_PREFLIGHT_LEASE_ID").unwrap();
        assert!(!super::RunLease::is_available(std::path::Path::new(&root), &id).unwrap());
    }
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
    fn windows_json_update_survives_gui_reader() {
        use std::os::windows::fs::OpenOptionsExt;
        let temp = tempdir().unwrap();
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        let reader = fs::OpenOptions::new()
            .read(true)
            .share_mode(7)
            .open(store.root().join("run.json"))
            .unwrap();
        let release = std::thread::spawn(move || {
            std::thread::sleep(Duration::from_millis(100));
            drop(reader);
        });
        store.record.version += 1;
        let result = store.persist();
        release.join().unwrap();
        result.expect("GUI reader must not fail a run state update");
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
                Err(io::Error::from_raw_os_error(32))
            },
            |_| {},
        );
        assert_eq!(attempts, 13);
        assert_eq!(result.expect_err("bounded retry").raw_os_error(), Some(32));

        let mut attempts = 0;
        windows_retry_rename(
            || {
                attempts += 1;
                if attempts < 9 {
                    Err(io::Error::from_raw_os_error(32))
                } else {
                    Ok(())
                }
            },
            |_| {},
        )
        .expect("transient sharing violation can outlive the shortest backoff");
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
                    Err(io::Error::from_raw_os_error(32))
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

    #[cfg(windows)]
    #[test]
    #[ignore = "Windows replacement differential; preserves failure evidence"]
    fn windows_native_temporary_creation_differential() {
        for capability_creation in [false, true] {
            let temp = tempdir().expect("temporary fixture");
            let mut store = RunStore::create(temp.path(), RedactionSet::default()).expect("store");
            for iteration in 0..20000 {
                let temporary = PathBuf::from(format!(".run.json.{}.tmp", Uuid::new_v4()));
                store.record.version += 1;
                let file = if capability_creation {
                    let mut options = CapOpenOptions::new();
                    options.write(true).create_new(true);
                    store
                        .dir
                        .open_with(&temporary, &options)
                        .expect("capability create")
                        .into_std()
                } else {
                    fs::OpenOptions::new()
                        .write(true)
                        .create_new(true)
                        .open(store.root.join(&temporary))
                        .expect("native create")
                };
                let mut writer = BufWriter::new(file);
                serde_json::to_writer_pretty(&mut writer, &store.record).expect("serialize");
                writer.flush().expect("flush");
                writer.get_ref().sync_all().expect("sync");
                drop(writer);
                if let Err(error) =
                    windows_atomic_replace(&store.dir, &store.root, &temporary, Path::new(RUN_FILE))
                {
                    let run = store.root.clone();
                    let evidence = temp.keep();
                    panic!(
                        "capability_creation={capability_creation}; iteration={iteration}; evidence={}; run={}; source={}; error={error}",
                        evidence.display(),
                        run.display(),
                        temporary.display()
                    );
                }
            }
            eprintln!("capability_creation={capability_creation}; passed=20000");
        }
    }
}
