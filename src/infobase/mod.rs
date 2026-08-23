pub mod bsp;
pub mod designer;
pub mod file;

use crate::config::InfobaseSource;
use crate::run_store::{DatabasePayload, RunStore, RunStoreError};
use async_trait::async_trait;
use std::path::{Path, PathBuf};
use std::sync::Arc;
use thiserror::Error;
use tokio_util::sync::CancellationToken;

#[derive(Clone, Debug)]
pub struct ResourceLease {
    payloads: Arc<[DatabasePayload]>,
}

impl ResourceLease {
    pub fn new(payloads: Vec<DatabasePayload>) -> Self {
        Self {
            payloads: payloads.into(),
        }
    }

    pub fn payloads(&self) -> &[DatabasePayload] {
        &self.payloads
    }

    pub fn with(&self, payload: DatabasePayload) -> Self {
        let mut payloads = self.payloads.to_vec();
        payloads.push(payload);
        Self::new(payloads)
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
    lease: ResourceLease,
}

impl ServerInfobase {
    pub fn placeholder(reference: String, lease: ResourceLease) -> Self {
        Self { reference, lease }
    }

    pub fn reference(&self) -> &str {
        &self.reference
    }

    pub fn lease(&self) -> &ResourceLease {
        &self.lease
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
    async fn stage(
        &self,
        store: &mut RunStore,
        source: &InfobaseSource,
        cancellation: CancellationToken,
    ) -> Result<StagedInfobase, InfobaseError>;

    fn publish_prepared(
        &self,
        store: &mut RunStore,
        staged: StagedInfobase,
    ) -> Result<PreparedInfobase, InfobaseError>;

    fn materialize_for_test(
        &self,
        store: &mut RunStore,
        prepared: &PreparedInfobase,
        identity: &str,
    ) -> Result<PreparedInfobase, InfobaseError>;
}

#[derive(Debug, Error)]
pub enum InfobaseError {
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
}
