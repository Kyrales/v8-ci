use super::lock::{self, DatabaseLockKey, DatabaseLockLease, LockError, LockOwner};
use super::{
    InfobaseError, InfobaseProvider, PreparedInfobase, ResourceLease, ServerInfobase,
    StagedInfobase,
};
use crate::config::{
    Credentials, DatabaseAssignments, HostPolicy, InfobaseSource, LockConfig, LockMode, SeedLocator,
};
use crate::run_store::{ArtifactDestination, DatabasePayloadKind, RunStore};
use async_trait::async_trait;
use std::fs;
use std::path::{Path, PathBuf};
use std::sync::Arc;
use thiserror::Error;
use tokio_util::sync::CancellationToken;
use uuid::Uuid;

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
        let InfobaseSource::DumpDt(dump) = source else {
            return Err(ServerProviderError::DumpRequired);
        };
        let database = &self.config.assignments.prepare;
        let lease = self.acquire(store, database, &cancellation)?;
        lease.lock.mark_dirty("prepare restore incomplete")?;
        let reference = self.reference(database);
        self.restore_locked(&lease, &reference, dump, cancellation)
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
        self.dump_locked(lease, server.reference(), &staging, cancellation)
            .await?;
        let destination = ArtifactDestination::new("prepared/prepared.dt")?;
        store.publish_artifact(&staging, &destination)?;
        let snapshot = store.root().join(destination.relative());
        store.register_infobase(DatabasePayloadKind::PreparedDump, &snapshot)?;
        lease.lock.clear_dirty()?;
        Ok(PreparedInfobase::Server(ServerInfobase::new(
            server.reference().to_owned(),
            server.database_name().to_owned(),
            Some(SeedLocator::Host(snapshot)),
            server.lease().clone(),
        )))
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
        let database = match identity.split('/').next() {
            Some("yaxunit") => &self.config.assignments.yaxunit,
            Some("va") => &self.config.assignments.va,
            _ => return Err(ServerProviderError::InvalidConsumer(identity.to_owned())),
        };
        let dump = prepared
            .snapshot()
            .ok_or(ServerProviderError::MissingSnapshot)?;
        let lease = self.acquire(store, database, &cancellation)?;
        lease.lock.mark_dirty("consumer restore incomplete")?;
        let reference = self.reference(database);
        self.restore_locked(&lease, &reference, dump, cancellation)
            .await?;
        lease.lock.clear_dirty()?;
        Ok(PreparedInfobase::Server(ServerInfobase::new(
            reference,
            database.clone(),
            None,
            ResourceLease::holding(lease),
        )))
    }

    fn acquire(
        &self,
        store: &RunStore,
        database: &str,
        cancellation: &CancellationToken,
    ) -> Result<ObservedLease, ServerProviderError> {
        let root = match self.config.locks.mode {
            LockMode::Shared => self.config.locks.root.clone(),
            LockMode::Local => store.root().join("diagnostics/server-locks"),
        };
        let key = DatabaseLockKey::new(&self.config.cluster_endpoint, database)?;
        let lock = lock::acquire_cancellable(
            &root,
            &key,
            &LockOwner {
                run_id: self.config.run_id.clone(),
                host: self.config.host.clone(),
            },
            self.config.locks.timeout,
            cancellation,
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
        lease: &ObservedLease,
        reference: &str,
        dump: &SeedLocator,
        cancellation: CancellationToken,
    ) -> Result<(), ServerProviderError> {
        self.probe(reference, cancellation.clone()).await?;
        let mut denied = false;
        let result = async {
            ensure_active(&cancellation)?;
            self.operations
                .deny_sessions(reference, cancellation.clone())
                .await?;
            denied = true;
            self.quiesce(reference, cancellation.clone()).await?;
            self.operations
                .restore(reference, dump, cancellation.clone())
                .await?;
            ensure_active(&cancellation)
        }
        .await;
        finish_session_barrier(&*self.operations, reference, denied, result).await?;
        let _ = lease;
        Ok(())
    }

    async fn dump_locked(
        &self,
        _lease: &ObservedLease,
        reference: &str,
        destination: &Path,
        cancellation: CancellationToken,
    ) -> Result<(), ServerProviderError> {
        let mut denied = false;
        let result = async {
            ensure_active(&cancellation)?;
            self.operations
                .deny_sessions(reference, cancellation.clone())
                .await?;
            denied = true;
            self.quiesce(reference, cancellation.clone()).await?;
            self.operations
                .dump(reference, destination, cancellation.clone())
                .await?;
            ensure_active(&cancellation)
        }
        .await;
        finish_session_barrier(&*self.operations, reference, denied, result).await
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

#[async_trait]
impl InfobaseProvider for ServerProvider<'_> {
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

async fn finish_session_barrier(
    operations: &dyn ServerOperations,
    reference: &str,
    denied: bool,
    result: Result<(), ServerProviderError>,
) -> Result<(), ServerProviderError> {
    if denied {
        let cleanup = operations.allow_sessions(reference).await;
        match (result, cleanup) {
            (Err(primary), Err(cleanup)) => {
                return Err(ServerProviderError::SessionBarrier {
                    primary: Box::new(primary),
                    cleanup,
                });
            }
            (Err(error), Ok(())) => return Err(error),
            (Ok(()), Err(error)) => return Err(error.into()),
            (Ok(()), Ok(())) => {}
        }
    } else {
        result?;
    }
    Ok(())
}

fn validate(config: &ServerProviderConfig) -> Result<(), ServerProviderError> {
    let normalized = [
        config.assignments.prepare.trim().to_ascii_lowercase(),
        config.assignments.yaxunit.trim().to_ascii_lowercase(),
        config.assignments.va.trim().to_ascii_lowercase(),
    ];
    if normalized.iter().any(String::is_empty) {
        return Err(ServerProviderError::InvalidAssignment);
    }
    let unique = normalized.iter().collect::<std::collections::BTreeSet<_>>();
    if unique.len() != 3 {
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
        let root = config.locks.root.canonicalize()?;
        let approved = config
            .policy
            .approved_shared_lock_roots
            .iter()
            .filter_map(|path| path.canonicalize().ok())
            .any(|path| path == root);
        if !approved {
            return Err(ServerProviderError::UnapprovedLockRoot(root));
        }
        lock::verify_exclusive_semantics(&root)?;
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
    match error {
        ServerProviderError::Cancelled => InfobaseError::Cancelled,
        error => InfobaseError::Server {
            message: error.to_string(),
        },
    }
}

#[derive(Debug, Error)]
pub enum ServerOperationError {
    #[error("server operation failed: {message}")]
    Failed { message: String },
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
    #[error("wrong infobase provider")]
    WrongProvider,
    #[error("server operation was cancelled")]
    Cancelled,
    #[error(
        "primary server operation failed: {primary}; allow-sessions cleanup failed: {cleanup}"
    )]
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
