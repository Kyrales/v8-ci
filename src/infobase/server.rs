use super::lock::{
    self, DatabaseLockKey, DatabaseLockLease, LockAccessMode, LockError, LockOwner,
};
use super::{
    InfobaseError, InfobaseProvider, PreparedInfobase, ResourceLease, ServerInfobase,
    StagedInfobase,
};
use crate::config::{
    Credentials, DatabaseAssignments, HostPolicy, InfobaseSource, LockConfig, LockMode, SeedLocator,
};
use crate::run_store::{
    ArtifactDestination, DatabasePayloadKind, RunStore, RunStoreAccess, ServerBarrierPhase,
};
use async_trait::async_trait;
use std::fs;
#[cfg(feature = "acceptance-fault-injection")]
use std::io::Write;
use std::path::{Component, Path, PathBuf};
use std::sync::Arc;
use thiserror::Error;
use tokio_util::sync::CancellationToken;
use uuid::Uuid;

impl From<LockMode> for LockAccessMode {
    fn from(mode: LockMode) -> Self {
        match mode {
            LockMode::Shared => Self::Shared,
            LockMode::Local => Self::Private,
        }
    }
}

#[cfg(feature = "acceptance-fault-injection")]
pub fn acceptance_control_paths(
    control_root: &Path,
    run_id: &str,
    phase: &str,
) -> Result<(PathBuf, PathBuf), ServerProviderError> {
    if !control_root.is_absolute()
        || Uuid::parse_str(run_id).is_err()
        || phase.is_empty()
        || phase.contains(['/', '\\'])
        || !matches!(phase, "intent" | "denied" | "quiesced" | "exported")
    {
        return Err(ServerProviderError::AcceptanceControl(
            "invalid control path".into(),
        ));
    }
    let metadata = fs::symlink_metadata(control_root)?;
    if !metadata.is_dir() || metadata.file_type().is_symlink() || is_reparse(&metadata) {
        return Err(ServerProviderError::AcceptanceControl(
            "control root must be a regular directory".into(),
        ));
    }
    let run_root = control_root.join(run_id);
    match fs::symlink_metadata(&run_root) {
        Ok(metadata)
            if metadata.is_dir()
                && !metadata.file_type().is_symlink()
                && !is_reparse(&metadata) => {}
        Ok(_) => {
            return Err(ServerProviderError::AcceptanceControl(
                "control run root must be a regular directory".into(),
            ));
        }
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => {
            return Err(ServerProviderError::AcceptanceControl(
                "control run root is missing".into(),
            ));
        }
        Err(error) => return Err(error.into()),
    }
    Ok((
        run_root.join(format!("{phase}.paused")),
        run_root.join(format!("{phase}.release")),
    ))
}

#[cfg(feature = "acceptance-fault-injection")]
async fn acceptance_pause_after_barrier(
    store: &RunStore,
    phase: ServerBarrierPhase,
    cancellation: &CancellationToken,
) -> Result<(), ServerProviderError> {
    let wanted = match std::env::var("V8_CI_ACCEPTANCE_PAUSE_AFTER_SERVER_BARRIER") {
        Ok(value) if !value.is_empty() => value,
        _ => return Ok(()),
    };
    let phase_name = match phase {
        ServerBarrierPhase::Intent => "intent",
        ServerBarrierPhase::Denied => "denied",
        ServerBarrierPhase::Quiesced => "quiesced",
        ServerBarrierPhase::Exported => "exported",
    };
    if wanted != phase_name {
        return Ok(());
    }
    let control_root = std::env::var_os("V8_CI_ACCEPTANCE_CONTROL_ROOT")
        .ok_or_else(|| ServerProviderError::AcceptanceControl("control root is missing".into()))?;
    let run_id = store
        .identity()
        .map(|identity| identity.run_id.as_str())
        .or_else(|| store.locator().map(|locator| locator.run_id.as_str()))
        .or_else(|| store.root().file_name().and_then(|value| value.to_str()))
        .ok_or_else(|| {
            ServerProviderError::AcceptanceControl("managed run id is missing".into())
        })?;
    if std::env::var("V8_CI_ACCEPTANCE_RUN_ID").is_ok_and(|target| target != run_id) {
        return Ok(());
    }
    acceptance_pause_for_run(Path::new(&control_root), run_id, phase_name, cancellation).await
}

#[cfg(feature = "acceptance-fault-injection")]
#[doc(hidden)]
pub async fn acceptance_pause_for_test(
    control_root: &Path,
    run_id: &str,
    phase: &str,
    cancellation: &CancellationToken,
) -> Result<(), ServerProviderError> {
    acceptance_pause_for_run(control_root, run_id, phase, cancellation).await
}

#[cfg(feature = "acceptance-fault-injection")]
async fn acceptance_pause_for_run(
    control_root: &Path,
    run_id: &str,
    phase: &str,
    cancellation: &CancellationToken,
) -> Result<(), ServerProviderError> {
    acceptance_pause_for_run_with_timeout(
        control_root,
        run_id,
        phase,
        cancellation,
        std::time::Duration::from_secs(600),
    )
    .await
}

#[cfg(feature = "acceptance-fault-injection")]
async fn acceptance_pause_for_run_with_timeout(
    control_root: &Path,
    run_id: &str,
    phase: &str,
    cancellation: &CancellationToken,
    timeout: std::time::Duration,
) -> Result<(), ServerProviderError> {
    let (paused, release) = acceptance_control_paths(control_root, run_id, phase)?;
    let parent = paused.parent().ok_or_else(|| {
        ServerProviderError::AcceptanceControl("control run root is missing".into())
    })?;
    if !parent.is_dir() {
        return Err(ServerProviderError::AcceptanceControl(
            "control run root is missing".into(),
        ));
    }
    let mut ack = fs::OpenOptions::new()
        .write(true)
        .create_new(true)
        .open(&paused)?;
    ack.write_all(b"paused\n")?;
    ack.sync_all()?;
    let deadline = tokio::time::Instant::now() + timeout;
    loop {
        if cancellation.is_cancelled() {
            return Err(ServerProviderError::Cancelled);
        }
        if tokio::time::Instant::now() >= deadline {
            return Err(ServerProviderError::AcceptanceControl(
                "acceptance pause timed out".into(),
            ));
        }
        match fs::symlink_metadata(&release) {
            Ok(metadata)
                if metadata.is_file()
                    && !metadata.file_type().is_symlink()
                    && !is_reparse(&metadata) =>
            {
                return Ok(());
            }
            Ok(_) => {
                return Err(ServerProviderError::AcceptanceControl(
                    "release marker must be a regular file".into(),
                ));
            }
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => {}
            Err(error) => return Err(error.into()),
        }
        tokio::time::sleep(std::time::Duration::from_millis(250)).await;
    }
}

#[cfg(windows)]
fn is_reparse(metadata: &fs::Metadata) -> bool {
    use std::os::windows::fs::MetadataExt;
    metadata.file_attributes() & 0x400 != 0
}

#[cfg(not(windows))]
fn is_reparse(metadata: &fs::Metadata) -> bool {
    let _ = metadata;
    false
}

#[cfg(not(feature = "acceptance-fault-injection"))]
async fn acceptance_pause_after_barrier(
    _store: &RunStore,
    _phase: ServerBarrierPhase,
    _cancellation: &CancellationToken,
) -> Result<(), ServerProviderError> {
    Ok(())
}

pub struct ServerProviderConfig {
    pub cluster_endpoint: String,
    pub assignments: DatabaseAssignments,
    pub locks: LockConfig,
    pub policy: HostPolicy,
    pub shared_lock_semantics_attested: bool,
    pub cluster_auth: Option<Credentials>,
    pub run_id: String,
    pub host: String,
}

#[derive(Clone, Debug, Eq, PartialEq)]
pub struct RefProbe {
    pub reference: String,
    pub protected: bool,
}

#[async_trait]
pub trait ServerOperations: Send + Sync {
    fn lifecycle_event(&self, _event: &'static str) {}

    async fn probe_ref(
        &self,
        reference: &str,
        cancellation: CancellationToken,
    ) -> Result<RefProbe, ServerOperationError>;
    async fn deny_sessions(
        &self,
        reference: &str,
        cancellation: CancellationToken,
    ) -> Result<(), ServerOperationError>;
    async fn terminate_sessions(
        &self,
        reference: &str,
        cancellation: CancellationToken,
    ) -> Result<(), ServerOperationError>;
    async fn active_sessions(
        &self,
        reference: &str,
        cancellation: CancellationToken,
    ) -> Result<usize, ServerOperationError>;
    async fn allow_sessions(&self, reference: &str) -> Result<(), ServerOperationError>;
    async fn restore(
        &self,
        reference: &str,
        dump: &SeedLocator,
        cancellation: CancellationToken,
    ) -> Result<(), ServerOperationError>;
    async fn dump(
        &self,
        reference: &str,
        destination: &Path,
        cancellation: CancellationToken,
    ) -> Result<(), ServerOperationError>;
    async fn export_cf(
        &self,
        reference: &str,
        destination: &Path,
        cancellation: CancellationToken,
    ) -> Result<(), ServerOperationError>;
    async fn export_cfe(
        &self,
        _reference: &str,
        _destination: &Path,
        _extension: &str,
        _cancellation: CancellationToken,
    ) -> Result<(), ServerOperationError> {
        Err(ServerOperationError::Failed {
            message: "server CFE export is unavailable".to_owned(),
        })
    }
}

pub struct ServerProvider<'operations> {
    config: ServerProviderConfig,
    operations: Arc<dyn ServerOperations + 'operations>,
    lease_operations: Option<Arc<dyn ServerOperations>>,
}

impl ServerProvider<'static> {
    pub fn new(
        config: ServerProviderConfig,
        operations: Arc<dyn ServerOperations>,
    ) -> Result<Self, ServerProviderError> {
        Self::construct(config, operations.clone(), Some(operations))
    }
}

impl<'operations> ServerProvider<'operations> {
    pub fn new_borrowed(
        config: ServerProviderConfig,
        operations: Arc<dyn ServerOperations + 'operations>,
    ) -> Result<Self, ServerProviderError> {
        Self::construct(config, operations, None)
    }

    fn construct(
        mut config: ServerProviderConfig,
        operations: Arc<dyn ServerOperations + 'operations>,
        lease_operations: Option<Arc<dyn ServerOperations>>,
    ) -> Result<Self, ServerProviderError> {
        validate(&config)?;
        config.cluster_endpoint =
            DatabaseLockKey::new(&config.cluster_endpoint, &config.assignments.prepare)?
                .normalized_endpoint()
                .to_owned();
        config.assignments.prepare = config.assignments.prepare.trim().to_owned();
        config.assignments.yaxunit = config.assignments.yaxunit.trim().to_owned();
        config.assignments.va = config.assignments.va.trim().to_owned();
        Ok(Self {
            config,
            operations,
            lease_operations,
        })
    }

    pub fn validate(&self) -> Result<(), ServerProviderError> {
        validate(&self.config)
    }

    pub async fn restore_prepare(
        &self,
        store: &mut RunStore,
        source: &InfobaseSource,
        cancellation: CancellationToken,
    ) -> Result<StagedInfobase, ServerProviderError> {
        self.restore_prepare_shared(&mut RunStoreAccess::new(store), source, cancellation)
            .await
    }

    pub async fn restore_prepare_shared(
        &self,
        store: &mut RunStoreAccess<'_>,
        source: &InfobaseSource,
        cancellation: CancellationToken,
    ) -> Result<StagedInfobase, ServerProviderError> {
        let InfobaseSource::DumpDt(dump) = source else {
            return Err(ServerProviderError::DumpRequired);
        };
        let database = &self.config.assignments.prepare;
        let lease = store.with(|store| self.acquire(store, database, &cancellation))?;
        lease.lock.mark_dirty("prepare restore incomplete")?;
        let reference = self.reference(database);
        self.restore_locked_shared(store, &lease, &reference, dump, cancellation)
            .await?;
        Ok(StagedInfobase::Server(ServerInfobase::new(
            reference,
            database.clone(),
            None,
            ResourceLease::holding(lease),
        )))
    }

    pub async fn snapshot_prepared(
        &self,
        store: &mut RunStore,
        staged: StagedInfobase,
        cancellation: CancellationToken,
    ) -> Result<PreparedInfobase, ServerProviderError> {
        self.snapshot_prepared_shared(&mut RunStoreAccess::new(store), staged, cancellation)
            .await
    }

    pub async fn snapshot_prepared_shared(
        &self,
        store: &mut RunStoreAccess<'_>,
        staged: StagedInfobase,
        cancellation: CancellationToken,
    ) -> Result<PreparedInfobase, ServerProviderError> {
        let StagedInfobase::Server(server) = staged else {
            return Err(ServerProviderError::WrongProvider);
        };
        let lease = server_lease(&server)?;
        let staging = store
            .root()
            .join("staging/server")
            .join(Uuid::new_v4().to_string())
            .join("prepared.dt");
        if let Some(parent) = staging.parent() {
            fs::create_dir_all(parent)?;
        }
        self.dump_locked_shared(store, lease, server.reference(), &staging, cancellation)
            .await?;
        let destination = ArtifactDestination::new("prepared/prepared.dt")?;
        store.with(|store| store.publish_artifact(&staging, &destination))?;
        let snapshot = store.root().join(destination.relative());
        store
            .with(|store| store.register_infobase(DatabasePayloadKind::PreparedDump, &snapshot))?;
        lease.lock.clear_dirty()?;
        Ok(PreparedInfobase::Server(ServerInfobase::new(
            server.reference().to_owned(),
            server.database_name().to_owned(),
            Some(SeedLocator::Host(snapshot)),
            server.lease().clone(),
        )))
    }

    fn consumer_database(&self, identity: &str) -> Result<(String, String), ServerProviderError> {
        let consumer = super::ConsumerIdentity::parse(identity)
            .ok_or_else(|| ServerProviderError::InvalidConsumer(identity.into()))?;
        let database = match consumer.kind {
            crate::config::StepKind::Syntax => self.config.assignments.syntax.as_deref(),
            crate::config::StepKind::Yaxunit => Some(self.config.assignments.yaxunit.as_str()),
            crate::config::StepKind::Va => {
                let names = self.config.assignments.va_names();
                names
                    .get(if names.len() == 1 {
                        0
                    } else {
                        consumer
                            .va_index
                            .ok_or_else(|| ServerProviderError::InvalidConsumer(identity.into()))?
                    })
                    .copied()
            }
            _ => None,
        }
        .filter(|name| !name.trim().is_empty())
        .ok_or_else(|| ServerProviderError::InvalidConsumer(identity.into()))?;
        Ok((consumer.stage, database.to_owned()))
    }

    pub async fn restore_consumer(
        &self,
        store: &mut RunStore,
        prepared: &PreparedInfobase,
        identity: &str,
        cancellation: CancellationToken,
    ) -> Result<PreparedInfobase, ServerProviderError> {
        let PreparedInfobase::Server(prepared) = prepared else {
            return Err(ServerProviderError::WrongProvider);
        };
        let (_, database) = self.consumer_database(identity)?;
        let dump = prepared
            .snapshot()
            .ok_or(ServerProviderError::MissingSnapshot)?;
        let lease = self.acquire(store, &database, &cancellation)?;
        lease.lock.mark_dirty("consumer restore incomplete")?;
        let reference = self.reference(&database);
        self.restore_locked(store, &lease, &reference, dump, cancellation)
            .await?;
        lease.lock.clear_dirty()?;
        Ok(PreparedInfobase::Server(ServerInfobase::new(
            reference,
            database,
            None,
            ResourceLease::holding(lease),
        )))
    }

    async fn restore_consumer_shared(
        &self,
        store: &mut RunStoreAccess<'_>,
        prepared: &PreparedInfobase,
        identity: &str,
        cancellation: CancellationToken,
    ) -> Result<PreparedInfobase, ServerProviderError> {
        let (group, database) = self.consumer_database(identity)?;
        let group = group.as_str();
        let database = database.as_str();
        let PreparedInfobase::Server(prepared) = prepared else {
            return Err(ServerProviderError::WrongProvider);
        };
        let dump = prepared
            .snapshot()
            .ok_or(ServerProviderError::MissingSnapshot)?;
        let lease = self
            .acquire_consumer_lock(store.root(), database, cancellation.clone())
            .await?;
        lease.lock.mark_dirty("consumer restore incomplete")?;
        let reference = self.reference(database);
        self.probe(&reference, cancellation.clone()).await?;
        let marker = store
            .root()
            .join("staging/cf")
            .join(group)
            .join("session-barrier.cf");
        store.with(|store| store.begin_consumer_server_barrier(group, &reference, &marker))?;
        let result = async {
            ensure_active(&cancellation)?;
            self.operations
                .deny_sessions(&reference, cancellation.clone())
                .await?;
            store.with(|store| {
                store.advance_consumer_server_barrier(group, ServerBarrierPhase::Denied)
            })?;
            self.quiesce(&reference, cancellation.clone()).await?;
            store.with(|store| {
                store.advance_consumer_server_barrier(group, ServerBarrierPhase::Quiesced)
            })?;
            self.operations
                .restore(&reference, dump, cancellation.clone())
                .await?;
            ensure_active(&cancellation)
        }
        .await;
        let cleanup = self.operations.allow_sessions(&reference).await;
        let uncertain = matches!(
            &result,
            Err(ServerProviderError::Operation(
                ServerOperationError::Uncertain { .. }
            ))
        );
        if cleanup.is_ok() && !uncertain {
            store.with(|store| store.clear_consumer_server_barrier(group))?;
        }
        combine_session_barrier(result, cleanup)?;
        lease.lock.clear_dirty()?;
        Ok(PreparedInfobase::Server(ServerInfobase::new(
            reference,
            database.to_owned(),
            None,
            ResourceLease::holding(lease),
        )))
    }

    pub async fn export_prepared_cf(
        &self,
        store: &mut RunStore,
        prepared: &PreparedInfobase,
        destination: &Path,
        cancellation: CancellationToken,
    ) -> Result<(), ServerProviderError> {
        self.export_prepared_configuration(store, prepared, destination, None, cancellation)
            .await
    }

    async fn export_prepared_configuration(
        &self,
        store: &mut RunStore,
        prepared: &PreparedInfobase,
        destination: &Path,
        extension: Option<&str>,
        cancellation: CancellationToken,
    ) -> Result<(), ServerProviderError> {
        let PreparedInfobase::Server(server) = prepared else {
            return Err(ServerProviderError::WrongProvider);
        };
        let _lease = server_lease(server)?;
        if store
            .server_barrier()
            .is_some_and(|pending| pending.destination.ends_with("session-barrier.cf"))
        {
            self.reconcile_server_barrier(store).await?;
        }
        if let Some(pending) = store.server_barrier().cloned() {
            let persisted_destination =
                validated_barrier_destination(store.root(), &pending.destination)?;
            if pending.reference != server.reference() || persisted_destination != destination {
                return Err(ServerProviderError::AmbiguousBarrier);
            }
            if pending.phase == ServerBarrierPhase::Exported {
                let metadata = fs::symlink_metadata(destination)?;
                if is_regular_no_follow(&metadata) {
                    self.operations.allow_sessions(&pending.reference).await?;
                    store.clear_server_barrier()?;
                    return Ok(());
                }
                return Err(ServerProviderError::AmbiguousBarrier);
            }
            self.operations.allow_sessions(&pending.reference).await?;
            store.clear_server_barrier()?;
            if destination.exists() {
                return Err(ServerProviderError::AmbiguousBarrier);
            }
        }
        if let Some(parent) = destination.parent() {
            fs::create_dir_all(parent)?;
        }
        store.begin_server_barrier(server.reference(), destination)?;
        let result = async {
            ensure_active(&cancellation)?;
            acceptance_pause_after_barrier(store, ServerBarrierPhase::Intent, &cancellation)
                .await?;
            self.operations
                .deny_sessions(server.reference(), cancellation.clone())
                .await?;
            store.advance_server_barrier(ServerBarrierPhase::Denied)?;
            acceptance_pause_after_barrier(store, ServerBarrierPhase::Denied, &cancellation)
                .await?;
            self.quiesce(server.reference(), cancellation.clone())
                .await?;
            store.advance_server_barrier(ServerBarrierPhase::Quiesced)?;
            acceptance_pause_after_barrier(store, ServerBarrierPhase::Quiesced, &cancellation)
                .await?;
            if let Some(extension) = extension {
                self.operations
                    .export_cfe(
                        server.reference(),
                        destination,
                        extension,
                        cancellation.clone(),
                    )
                    .await?;
            } else {
                self.operations
                    .export_cf(server.reference(), destination, cancellation.clone())
                    .await?;
            }
            ensure_active(&cancellation)?;
            let metadata = fs::symlink_metadata(destination)?;
            if !metadata.is_file() || metadata.file_type().is_symlink() {
                return Err(ServerProviderError::AmbiguousBarrier);
            }
            store.advance_server_barrier(ServerBarrierPhase::Exported)?;
            acceptance_pause_after_barrier(store, ServerBarrierPhase::Exported, &cancellation)
                .await?;
            Ok(())
        }
        .await;
        let cleanup = self.operations.allow_sessions(server.reference()).await;
        if cleanup.is_ok() {
            store.clear_server_barrier()?;
        }
        match (result, cleanup) {
            (Ok(()), Ok(())) => Ok(()),
            (Err(primary), Ok(())) => Err(primary),
            (Ok(()), Err(error)) => Err(error.into()),
            (Err(primary), Err(cleanup)) => Err(ServerProviderError::SessionBarrier {
                primary: Box::new(primary),
                cleanup,
            }),
        }
    }

    pub async fn reconcile_server_barrier(
        &self,
        store: &mut RunStore,
    ) -> Result<(), ServerProviderError> {
        self.reconcile_server_barrier_shared(&mut RunStoreAccess::new(store))
            .await
    }

    pub async fn reconcile_server_barrier_shared(
        &self,
        store: &mut RunStoreAccess<'_>,
    ) -> Result<(), ServerProviderError> {
        if let Some(pending) = store.with(|store| store.server_barrier().cloned()) {
            self.operations.allow_sessions(&pending.reference).await?;
            store.with(|store| store.clear_server_barrier())?;
        }
        let groups = store.with(|store| store.group_server_barriers().clone());
        for (group, pending) in groups {
            validated_barrier_destination(store.root(), &pending.destination)?;
            self.operations.allow_sessions(&pending.reference).await?;
            store.with(|store| store.clear_consumer_server_barrier(&group))?;
        }
        Ok(())
    }

    fn acquire(
        &self,
        store: &RunStore,
        database: &str,
        cancellation: &CancellationToken,
    ) -> Result<ObservedLease, ServerProviderError> {
        self.acquire_at(store.root(), database, cancellation)
    }

    fn lock_target(&self, run_root: &Path) -> (PathBuf, LockAccessMode) {
        let root = match self.config.locks.mode {
            LockMode::Shared => self.config.locks.root.clone(),
            LockMode::Local => run_root.join("diagnostics/server-locks"),
        };
        (root, LockAccessMode::from(self.config.locks.mode))
    }

    async fn acquire_consumer_lock(
        &self,
        run_root: &Path,
        database: &str,
        cancellation: CancellationToken,
    ) -> Result<ObservedLease, ServerProviderError> {
        let (root, access_mode) = self.lock_target(run_root);
        let key = DatabaseLockKey::new(&self.config.cluster_endpoint, database)?;
        let owner = LockOwner {
            run_id: self.config.run_id.clone(),
            host: self.config.host.clone(),
        };
        let timeout = self.config.locks.timeout;
        // Blocking filesystem lock waits must not stop polling sibling workers.
        let lock = tokio::task::spawn_blocking(move || {
            if access_mode == LockAccessMode::Shared {
                ensure_existing_shared_lock_dir(&root)?;
            }
            lock::acquire_with_mode(
                &root,
                &key,
                &owner,
                timeout,
                Some(&cancellation),
                access_mode,
            )
        })
        .await
        .map_err(|error| ServerProviderError::Io(std::io::Error::other(error.to_string())))?
        .map_err(|error| match error {
            LockError::Cancelled => ServerProviderError::Cancelled,
            error => ServerProviderError::Lock(error),
        })?;
        self.operations.lifecycle_event("lock");
        Ok(ObservedLease {
            lock,
            operations: self.lease_operations.clone(),
        })
    }

    fn acquire_at(
        &self,
        run_root: &Path,
        database: &str,
        cancellation: &CancellationToken,
    ) -> Result<ObservedLease, ServerProviderError> {
        let (root, access_mode) = self.lock_target(run_root);
        if access_mode == LockAccessMode::Shared {
            ensure_existing_shared_lock_dir(&root)?;
        }
        let key = DatabaseLockKey::new(&self.config.cluster_endpoint, database)?;
        let lock = lock::acquire_with_mode(
            &root,
            &key,
            &LockOwner {
                run_id: self.config.run_id.clone(),
                host: self.config.host.clone(),
            },
            self.config.locks.timeout,
            Some(cancellation),
            access_mode,
        )
        .map_err(|error| match error {
            LockError::Cancelled => ServerProviderError::Cancelled,
            error => ServerProviderError::Lock(error),
        })?;
        self.operations.lifecycle_event("lock");
        Ok(ObservedLease {
            lock,
            operations: self.lease_operations.clone(),
        })
    }

    async fn restore_locked(
        &self,
        store: &mut RunStore,
        lease: &ObservedLease,
        reference: &str,
        dump: &SeedLocator,
        cancellation: CancellationToken,
    ) -> Result<(), ServerProviderError> {
        self.restore_locked_shared(
            &mut RunStoreAccess::new(store),
            lease,
            reference,
            dump,
            cancellation,
        )
        .await
    }

    async fn restore_locked_shared(
        &self,
        store: &mut RunStoreAccess<'_>,
        lease: &ObservedLease,
        reference: &str,
        dump: &SeedLocator,
        cancellation: CancellationToken,
    ) -> Result<(), ServerProviderError> {
        self.reconcile_server_barrier_shared(store).await?;
        self.probe(reference, cancellation.clone()).await?;
        let marker = store.root().join("staging/cf/session-barrier.cf");
        store.with(|store| store.begin_server_barrier(reference, &marker))?;
        let result = async {
            ensure_active(&cancellation)?;
            self.operations
                .deny_sessions(reference, cancellation.clone())
                .await?;
            store.with(|store| store.advance_server_barrier(ServerBarrierPhase::Denied))?;
            self.quiesce(reference, cancellation.clone()).await?;
            store.with(|store| store.advance_server_barrier(ServerBarrierPhase::Quiesced))?;
            self.operations
                .restore(reference, dump, cancellation.clone())
                .await?;
            ensure_active(&cancellation)
        }
        .await;
        let cleanup = self.operations.allow_sessions(reference).await;
        if cleanup.is_ok() {
            store.with(|store| store.clear_server_barrier())?;
        }
        combine_session_barrier(result, cleanup)?;
        let _ = lease;
        Ok(())
    }

    async fn dump_locked_shared(
        &self,
        store: &mut RunStoreAccess<'_>,
        _lease: &ObservedLease,
        reference: &str,
        destination: &Path,
        cancellation: CancellationToken,
    ) -> Result<(), ServerProviderError> {
        self.reconcile_server_barrier_shared(store).await?;
        let marker = store.root().join("staging/cf/session-barrier.cf");
        store.with(|store| store.begin_server_barrier(reference, &marker))?;
        let result = async {
            ensure_active(&cancellation)?;
            self.operations
                .deny_sessions(reference, cancellation.clone())
                .await?;
            store.with(|store| store.advance_server_barrier(ServerBarrierPhase::Denied))?;
            self.quiesce(reference, cancellation.clone()).await?;
            store.with(|store| store.advance_server_barrier(ServerBarrierPhase::Quiesced))?;
            self.operations
                .dump(reference, destination, cancellation.clone())
                .await?;
            ensure_active(&cancellation)
        }
        .await;
        let cleanup = self.operations.allow_sessions(reference).await;
        if cleanup.is_ok() {
            store.with(|store| store.clear_server_barrier())?;
        }
        combine_session_barrier(result, cleanup)
    }

    async fn probe(
        &self,
        reference: &str,
        cancellation: CancellationToken,
    ) -> Result<(), ServerProviderError> {
        ensure_active(&cancellation)?;
        let probe = self.operations.probe_ref(reference, cancellation).await?;
        if probe.reference != reference {
            return Err(ServerProviderError::MissingRef(reference.to_owned()));
        }
        if probe.protected && self.config.cluster_auth.is_none() {
            return Err(ServerProviderError::ClusterAuthRequired);
        }
        Ok(())
    }

    async fn quiesce(
        &self,
        reference: &str,
        cancellation: CancellationToken,
    ) -> Result<(), ServerProviderError> {
        self.operations
            .terminate_sessions(reference, cancellation.clone())
            .await?;
        ensure_active(&cancellation)?;
        let active = self
            .operations
            .active_sessions(reference, cancellation)
            .await?;
        if active == 0 {
            Ok(())
        } else {
            Err(ServerProviderError::StaleSessions { active })
        }
    }

    fn reference(&self, database: &str) -> String {
        format!("Srvr={};Ref={database}", self.config.cluster_endpoint)
    }
}

fn validated_barrier_destination(
    root: &Path,
    relative: &Path,
) -> Result<PathBuf, ServerProviderError> {
    if relative.as_os_str().is_empty()
        || relative.is_absolute()
        || relative
            .components()
            .any(|part| !matches!(part, Component::Normal(_) | Component::CurDir))
        || !(relative.starts_with("staging/cf")
            && relative.extension().is_some_and(|ext| ext == "cf")
            || relative.starts_with("staging/cfe")
                && relative.extension().is_some_and(|ext| ext == "cfe"))
    {
        return Err(ServerProviderError::AmbiguousBarrier);
    }
    let destination = root.join(relative);
    let mut current = root.to_path_buf();
    if let Some(parent) = relative.parent() {
        for component in parent.components() {
            current.push(component);
            match fs::symlink_metadata(&current) {
                Ok(metadata)
                    if !metadata.is_dir()
                        || metadata.file_type().is_symlink()
                        || is_reparse(&metadata) =>
                {
                    return Err(ServerProviderError::AmbiguousBarrier);
                }
                Ok(_) => {}
                Err(error) if error.kind() == std::io::ErrorKind::NotFound => {}
                Err(_) => return Err(ServerProviderError::AmbiguousBarrier),
            }
        }
    }
    Ok(destination)
}

fn is_regular_no_follow(metadata: &fs::Metadata) -> bool {
    metadata.is_file() && !metadata.file_type().is_symlink() && !is_reparse(metadata)
}

#[async_trait]
impl InfobaseProvider for ServerProvider<'_> {
    fn hydrate_prepared(
        &self,
        store: &RunStore,
    ) -> Result<Option<PreparedInfobase>, InfobaseError> {
        let Some(crate::continuation::ReservationResource::Server { reference, .. }) =
            store.reservation_resource()
        else {
            return Ok(None);
        };
        if reference != &self.config.assignments.prepare {
            return Err(infobase_error(ServerProviderError::AmbiguousBarrier));
        }
        if store
            .state_snapshot()
            .get(&crate::domain::StepId::new("v8.prepare"))
            != Some(&crate::domain::StepState::Succeeded)
        {
            return Ok(None);
        }
        let snapshot = store
            .prepared_dump_payload()?
            .ok_or_else(|| infobase_error(ServerProviderError::MissingSnapshot))?;
        let cancellation = CancellationToken::new();
        let lease = self
            .acquire(store, reference, &cancellation)
            .map_err(infobase_error)?;
        Ok(Some(PreparedInfobase::Server(ServerInfobase::new(
            self.reference(reference),
            reference.clone(),
            Some(SeedLocator::Host(snapshot)),
            ResourceLease::holding(lease),
        ))))
    }

    async fn stage(
        &self,
        store: &mut RunStore,
        source: &InfobaseSource,
        cancellation: CancellationToken,
    ) -> Result<StagedInfobase, InfobaseError> {
        self.restore_prepare(store, source, cancellation)
            .await
            .map_err(infobase_error)
    }

    async fn publish_prepared(
        &self,
        store: &mut RunStore,
        staged: StagedInfobase,
        cancellation: CancellationToken,
    ) -> Result<PreparedInfobase, InfobaseError> {
        self.snapshot_prepared(store, staged, cancellation)
            .await
            .map_err(infobase_error)
    }

    async fn stage_shared(
        &self,
        store: &mut RunStoreAccess<'_>,
        source: &InfobaseSource,
        cancellation: CancellationToken,
    ) -> Result<StagedInfobase, InfobaseError> {
        self.restore_prepare_shared(store, source, cancellation)
            .await
            .map_err(infobase_error)
    }
    async fn publish_prepared_shared(
        &self,
        store: &mut RunStoreAccess<'_>,
        staged: StagedInfobase,
        cancellation: CancellationToken,
    ) -> Result<PreparedInfobase, InfobaseError> {
        self.snapshot_prepared_shared(store, staged, cancellation)
            .await
            .map_err(infobase_error)
    }
    async fn reconcile_external_state_shared(
        &self,
        store: &mut RunStoreAccess<'_>,
    ) -> Result<(), InfobaseError> {
        self.reconcile_server_barrier_shared(store)
            .await
            .map_err(infobase_error)
    }

    async fn materialize_for_test(
        &self,
        store: &mut RunStore,
        prepared: &PreparedInfobase,
        identity: &str,
        cancellation: CancellationToken,
    ) -> Result<PreparedInfobase, InfobaseError> {
        self.restore_consumer(store, prepared, identity, cancellation)
            .await
            .map_err(infobase_error)
    }

    async fn materialize_for_test_shared(
        &self,
        store: &mut RunStoreAccess<'_>,
        prepared: &PreparedInfobase,
        identity: &str,
        cancellation: CancellationToken,
    ) -> Result<PreparedInfobase, InfobaseError> {
        if store.borrowed_store().is_none() || identity.starts_with("v8.test.va.") {
            self.restore_consumer_shared(store, prepared, identity, cancellation)
                .await
                .map_err(infobase_error)
        } else {
            let store = store.borrowed_store().ok_or(InfobaseError::WrongProvider)?;
            self.restore_consumer(store, prepared, identity, cancellation)
                .await
                .map_err(infobase_error)
        }
    }

    async fn export_prepared_cf(
        &self,
        store: &mut RunStore,
        prepared: &PreparedInfobase,
        destination: &Path,
        cancellation: CancellationToken,
    ) -> Result<(), InfobaseError> {
        ServerProvider::export_prepared_cf(self, store, prepared, destination, cancellation)
            .await
            .map_err(infobase_error)
    }

    async fn export_prepared_cfe(
        &self,
        store: &mut RunStore,
        prepared: &PreparedInfobase,
        destination: &Path,
        extension: &str,
        cancellation: CancellationToken,
    ) -> Result<(), InfobaseError> {
        self.export_prepared_configuration(
            store,
            prepared,
            destination,
            Some(extension),
            cancellation,
        )
        .await
        .map_err(infobase_error)
    }

    async fn reconcile_external_state(&self, store: &mut RunStore) -> Result<(), InfobaseError> {
        self.reconcile_server_barrier(store)
            .await
            .map_err(infobase_error)
    }
}

struct ObservedLease {
    lock: DatabaseLockLease,
    operations: Option<Arc<dyn ServerOperations>>,
}

impl Drop for ObservedLease {
    fn drop(&mut self) {
        let _ = self.lock.unlock();
        if let Some(operations) = &self.operations {
            operations.lifecycle_event("unlock");
        }
    }
}

fn server_lease(server: &ServerInfobase) -> Result<&ObservedLease, ServerProviderError> {
    server
        .lease()
        .held::<ObservedLease>()
        .ok_or(ServerProviderError::MissingLease)
}

fn combine_session_barrier(
    result: Result<(), ServerProviderError>,
    cleanup: Result<(), ServerOperationError>,
) -> Result<(), ServerProviderError> {
    match (result, cleanup) {
        (Err(primary), Err(cleanup)) => Err(ServerProviderError::SessionBarrier {
            primary: Box::new(primary),
            cleanup,
        }),
        (Err(error), Ok(())) => Err(error),
        (Ok(()), Err(error)) => Err(error.into()),
        (Ok(()), Ok(())) => Ok(()),
    }
}

fn validate(config: &ServerProviderConfig) -> Result<(), ServerProviderError> {
    let names = [
        config.assignments.prepare.trim(),
        config.assignments.yaxunit.trim(),
    ]
    .into_iter()
    .chain(config.assignments.va_names())
    .collect::<Vec<_>>();
    if names.iter().any(|name| name.is_empty()) {
        return Err(ServerProviderError::InvalidAssignment);
    }
    if config.assignments.validate_names().is_err() {
        return Err(ServerProviderError::AssignmentCollision);
    }
    DatabaseLockKey::new(&config.cluster_endpoint, &config.assignments.prepare)?;
    if config.locks.timeout.is_zero() {
        return Err(ServerProviderError::InvalidLockTimeout);
    }
    if config.locks.mode == LockMode::Shared {
        if !config.shared_lock_semantics_attested {
            return Err(ServerProviderError::UnverifiedSharedSemantics);
        }
        #[cfg(unix)]
        if !config.locks.root.is_absolute() {
            return Err(LockError::Io {
                operation: "validate shared lock root",
                path: config.locks.root.clone(),
                source: std::io::Error::new(
                    std::io::ErrorKind::InvalidInput,
                    "shared lock root must be an absolute path",
                ),
            }
            .into());
        }
        ensure_existing_shared_lock_dir(&config.locks.root)?;
        let root = config
            .locks
            .root
            .canonicalize()
            .map_err(|source| LockError::Io {
                operation: "canonicalize shared lock root",
                path: config.locks.root.clone(),
                source,
            })?;
        let mut approved = false;
        for path in &config.policy.approved_shared_lock_roots {
            let canonical = path.canonicalize().map_err(|source| LockError::Io {
                operation: "canonicalize approved shared lock root",
                path: path.clone(),
                source,
            })?;
            if canonical == root {
                approved = true;
            }
        }
        if !approved {
            return Err(ServerProviderError::UnapprovedLockRoot(root));
        }
        lock::verify_exclusive_semantics_with_mode(&root, LockAccessMode::Shared)?;
    }
    Ok(())
}

fn ensure_existing_shared_lock_dir(root: &Path) -> Result<(), LockError> {
    let metadata = fs::symlink_metadata(root).map_err(|source| LockError::Io {
        operation: "inspect shared lock root",
        path: root.to_path_buf(),
        source,
    })?;
    if metadata.file_type().is_symlink() {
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
    Ok(())
}

fn ensure_active(cancellation: &CancellationToken) -> Result<(), ServerProviderError> {
    if cancellation.is_cancelled() {
        Err(ServerProviderError::Cancelled)
    } else {
        Ok(())
    }
}

fn infobase_error(error: ServerProviderError) -> InfobaseError {
    if let Some(failure) = error.corruption() {
        return InfobaseError::ServerCorrupted {
            failure: failure.clone(),
            context: error.to_string(),
        };
    }
    match error {
        ServerProviderError::Cancelled => InfobaseError::Cancelled,
        error => InfobaseError::Server {
            message: error.to_string(),
        },
    }
}

#[derive(Debug, Error)]
pub enum ServerOperationError {
    #[error(transparent)]
    InfobaseCorrupted { failure: super::InfobaseCorruption },
    #[error("server operation failed: {message}")]
    Failed { message: String },
    #[error("server operation cleanup is uncertain: {message}")]
    Uncertain { message: String },
    #[error("server operation timed out: {operation}")]
    Timeout { operation: &'static str },
    #[error("server operation was cancelled")]
    Cancelled,
}

#[derive(Debug, Error)]
pub enum ServerProviderError {
    #[error("server provider requires a .dt seed")]
    DumpRequired,
    #[error("assigned server database names must be non-empty")]
    InvalidAssignment,
    #[error("prepare, YAxUnit, and VA database assignments must be distinct")]
    AssignmentCollision,
    #[error("server lock timeout must be positive")]
    InvalidLockTimeout,
    #[error("shared lock semantics require administrative attestation")]
    UnverifiedSharedSemantics,
    #[error("shared lock root is not approved: {0}")]
    UnapprovedLockRoot(PathBuf),
    #[error("assigned database Ref is missing or ambiguous: {0}")]
    MissingRef(String),
    #[error("protected cluster requires configured cluster authentication")]
    ClusterAuthRequired,
    #[error("database still has {active} active sessions")]
    StaleSessions { active: usize },
    #[error("invalid server test consumer identity: {0}")]
    InvalidConsumer(String),
    #[error("prepared server infobase has no snapshot")]
    MissingSnapshot,
    #[error("prepared server infobase lost its database lock lease")]
    MissingLease,
    #[error("durable server session barrier cannot be reconciled unambiguously")]
    AmbiguousBarrier,
    #[error("wrong infobase provider")]
    WrongProvider,
    #[error("server operation was cancelled")]
    Cancelled,
    #[cfg(feature = "acceptance-fault-injection")]
    #[error("acceptance fault control failed: {0}")]
    AcceptanceControl(String),
    #[error("primary server operation failed: {primary}; allow-sessions cleanup failed: {cleanup}")]
    SessionBarrier {
        primary: Box<ServerProviderError>,
        cleanup: ServerOperationError,
    },
    #[error(transparent)]
    Operation(ServerOperationError),
    #[error(transparent)]
    Lock(#[from] LockError),
    #[error(transparent)]
    Store(#[from] crate::run_store::RunStoreError),
    #[error(transparent)]
    Io(#[from] std::io::Error),
}

impl From<ServerOperationError> for ServerProviderError {
    fn from(error: ServerOperationError) -> Self {
        match error {
            ServerOperationError::Cancelled => Self::Cancelled,
            error => Self::Operation(error),
        }
    }
}

impl ServerProviderError {
    pub fn corruption(&self) -> Option<&super::InfobaseCorruption> {
        match self {
            Self::Operation(ServerOperationError::InfobaseCorrupted { failure }) => Some(failure),
            Self::SessionBarrier { primary, .. } => primary.corruption(),
            _ => None,
        }
    }
}
