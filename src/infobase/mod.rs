pub mod bsp;
pub mod designer;
pub mod docker_file;
pub mod file;
pub mod lock;
pub mod server;

use crate::config::{InfobaseSource, SeedLocator};
use crate::run_store::{DatabasePayload, RunStore, RunStoreError};
use async_trait::async_trait;
use std::any::Any;
use std::fmt::{self, Debug, Formatter};
use std::path::{Path, PathBuf};
use std::sync::Arc;
use thiserror::Error;
use tokio_util::sync::CancellationToken;
mod consumer;
pub(crate) use consumer::ConsumerIdentity;

pub const INFOBASE_CORRUPTED: &str = "server.infobase.corrupted";

#[derive(Clone, Debug, Eq, PartialEq, Error)]
#[error(
    "[server.infobase.corrupted] infobase \"{reference}\" on \"{server}\" is corrupted; {operation} exited with {exit_code}: {diagnostic}"
)]
pub struct InfobaseCorruption {
    pub server: String,
    pub reference: String,
    pub operation: &'static str,
    pub exit_code: i32,
    pub diagnostic: String,
}

trait HeldResource: Any + Send + Sync {
    fn as_any(&self) -> &dyn Any;
}

impl<T: Any + Send + Sync> HeldResource for T {
    fn as_any(&self) -> &dyn Any {
        self
    }
}

#[derive(Clone)]
pub struct ResourceLease {
    payloads: Arc<[DatabasePayload]>,
    held: Option<Arc<dyn HeldResource>>,
}

impl ResourceLease {
    pub fn new(payloads: Vec<DatabasePayload>) -> Self {
        Self {
            payloads: payloads.into(),
            held: None,
        }
    }

    pub fn payloads(&self) -> &[DatabasePayload] {
        &self.payloads
    }

    pub fn with(&self, payload: DatabasePayload) -> Self {
        let mut payloads = self.payloads.to_vec();
        payloads.push(payload);
        Self {
            payloads: payloads.into(),
            held: self.held.clone(),
        }
    }

    pub(crate) fn holding<T: Send + Sync + 'static>(resource: T) -> Self {
        Self {
            payloads: Arc::new([]),
            held: Some(Arc::new(resource)),
        }
    }

    pub(crate) fn held<T: 'static>(&self) -> Option<&T> {
        self.held.as_deref()?.as_any().downcast_ref()
    }
}

impl Debug for ResourceLease {
    fn fmt(&self, formatter: &mut Formatter<'_>) -> fmt::Result {
        formatter
            .debug_struct("ResourceLease")
            .field("payloads", &self.payloads)
            .field("holds_external_resource", &self.held.is_some())
            .finish()
    }
}

#[derive(Clone, Debug)]
pub struct FileInfobase {
    database: PathBuf,
    lease: ResourceLease,
}

impl FileInfobase {
    pub fn new(database: PathBuf, lease: ResourceLease) -> Self {
        Self { database, lease }
    }

    pub fn database(&self) -> &Path {
        &self.database
    }

    pub fn lease(&self) -> &ResourceLease {
        &self.lease
    }
}

#[derive(Clone, Debug)]
pub struct ServerInfobase {
    reference: String,
    database_name: String,
    snapshot: Option<SeedLocator>,
    lease: ResourceLease,
}

impl ServerInfobase {
    pub fn new(
        reference: String,
        database_name: String,
        snapshot: Option<SeedLocator>,
        lease: ResourceLease,
    ) -> Self {
        Self {
            reference,
            database_name,
            snapshot,
            lease,
        }
    }

    pub fn reference(&self) -> &str {
        &self.reference
    }

    pub fn lease(&self) -> &ResourceLease {
        &self.lease
    }

    pub fn database_name(&self) -> &str {
        &self.database_name
    }

    pub fn snapshot(&self) -> Option<&SeedLocator> {
        self.snapshot.as_ref()
    }
}

#[derive(Clone, Debug)]
pub enum StagedInfobase {
    File(FileInfobase),
    Server(ServerInfobase),
}

#[derive(Clone, Debug)]
pub enum PreparedInfobase {
    File(FileInfobase),
    Server(ServerInfobase),
}

#[async_trait]
pub trait InfobaseProvider: Send + Sync {
    fn hydrate_prepared(
        &self,
        _store: &RunStore,
    ) -> Result<Option<PreparedInfobase>, InfobaseError> {
        Ok(None)
    }

    async fn stage(
        &self,
        store: &mut RunStore,
        source: &InfobaseSource,
        cancellation: CancellationToken,
    ) -> Result<StagedInfobase, InfobaseError>;

    async fn publish_prepared(
        &self,
        store: &mut RunStore,
        staged: StagedInfobase,
        cancellation: CancellationToken,
    ) -> Result<PreparedInfobase, InfobaseError>;

    async fn stage_shared(
        &self,
        store: &mut crate::run_store::RunStoreAccess<'_>,
        source: &InfobaseSource,
        cancellation: CancellationToken,
    ) -> Result<StagedInfobase, InfobaseError> {
        self.stage(
            store.borrowed_store().ok_or(InfobaseError::WrongProvider)?,
            source,
            cancellation,
        )
        .await
    }

    async fn publish_prepared_shared(
        &self,
        store: &mut crate::run_store::RunStoreAccess<'_>,
        staged: StagedInfobase,
        cancellation: CancellationToken,
    ) -> Result<PreparedInfobase, InfobaseError> {
        self.publish_prepared(
            store.borrowed_store().ok_or(InfobaseError::WrongProvider)?,
            staged,
            cancellation,
        )
        .await
    }

    async fn reconcile_external_state_shared(
        &self,
        store: &mut crate::run_store::RunStoreAccess<'_>,
    ) -> Result<(), InfobaseError> {
        self.reconcile_external_state(store.borrowed_store().ok_or(InfobaseError::WrongProvider)?)
            .await
    }

    async fn materialize_for_test(
        &self,
        store: &mut RunStore,
        prepared: &PreparedInfobase,
        identity: &str,
        cancellation: CancellationToken,
    ) -> Result<PreparedInfobase, InfobaseError>;

    async fn materialize_for_test_shared(
        &self,
        store: &mut crate::run_store::RunStoreAccess<'_>,
        prepared: &PreparedInfobase,
        identity: &str,
        cancellation: CancellationToken,
    ) -> Result<PreparedInfobase, InfobaseError> {
        // Legacy adapters retain their sequential contract. Shared workers must
        // implement the store-free materialization boundary explicitly.
        let store = store.borrowed_store().ok_or(InfobaseError::WrongProvider)?;
        self.materialize_for_test(store, prepared, identity, cancellation)
            .await
    }

    async fn export_prepared_cf(
        &self,
        _store: &mut RunStore,
        _prepared: &PreparedInfobase,
        _destination: &Path,
        _cancellation: CancellationToken,
    ) -> Result<(), InfobaseError> {
        Err(InfobaseError::WrongProvider)
    }

    async fn reconcile_external_state(&self, _store: &mut RunStore) -> Result<(), InfobaseError> {
        Ok(())
    }

    async fn export_prepared_cfe(
        &self,
        _store: &mut RunStore,
        _prepared: &PreparedInfobase,
        _destination: &Path,
        _extension: &str,
        _cancellation: CancellationToken,
    ) -> Result<(), InfobaseError> {
        Err(InfobaseError::WrongProvider)
    }
}

#[derive(Debug, Error)]
pub enum InfobaseError {
    #[error("{context}")]
    ServerCorrupted {
        failure: InfobaseCorruption,
        context: String,
    },
    #[error(transparent)]
    Store(#[from] RunStoreError),
    #[error("infobase I/O failed: {0}")]
    Io(#[from] std::io::Error),
    #[error("image-scoped seed requires Docker executor")]
    ImageSeedOnLocal,
    #[error("seed operation failed: {message}")]
    SeedOperation { message: String },
    #[error("operation was cancelled")]
    Cancelled,
    #[error("file provider received a server infobase")]
    WrongProvider,
    #[error("invalid test identity: {identity}")]
    InvalidTestIdentity { identity: String },
    #[error("server provider failed: {message}")]
    Server { message: String },
}

impl InfobaseError {
    pub fn corruption(&self) -> Option<&InfobaseCorruption> {
        match self {
            Self::ServerCorrupted { failure, .. } => Some(failure),
            _ => None,
        }
    }
}
