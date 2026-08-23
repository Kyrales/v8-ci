use super::{
    FileInfobase, InfobaseError, InfobaseProvider, PreparedInfobase, ResourceLease, StagedInfobase,
};
use crate::config::{InfobaseSource, SeedLocator};
use crate::run_store::{ArtifactDestination, DatabasePayloadKind, RunStore};
use async_trait::async_trait;
use camino::Utf8PathBuf;
use std::fs;
use std::path::Path;
use std::sync::Arc;
use tokio_util::sync::CancellationToken;
use uuid::Uuid;

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum FileExecutionScope {
    Local,
    Docker,
}

#[async_trait]
pub trait SeedOperations: Send + Sync {
    async fn initialize_empty(
        &self,
        target: &Path,
        cancellation: CancellationToken,
    ) -> Result<(), String>;

    async fn restore_dump(
        &self,
        source: &SeedLocator,
        target: &Path,
        cancellation: CancellationToken,
    ) -> Result<(), String>;

    async fn copy_image_onecd(
        &self,
        source: &Utf8PathBuf,
        target: &Path,
        cancellation: CancellationToken,
    ) -> Result<(), String>;
}

pub struct FileInfobaseProvider {
    scope: FileExecutionScope,
    operations: Arc<dyn SeedOperations>,
}

impl FileInfobaseProvider {
    pub fn new(scope: FileExecutionScope, operations: Arc<dyn SeedOperations>) -> Self {
        Self { scope, operations }
    }

    fn ensure_active(cancellation: &CancellationToken) -> Result<(), InfobaseError> {
        if cancellation.is_cancelled() {
            Err(InfobaseError::Cancelled)
        } else {
            Ok(())
        }
    }
}

#[async_trait]
impl InfobaseProvider for FileInfobaseProvider {
    async fn stage(
        &self,
        store: &mut RunStore,
        source: &InfobaseSource,
        cancellation: CancellationToken,
    ) -> Result<StagedInfobase, InfobaseError> {
        Self::ensure_active(&cancellation)?;
        if self.scope == FileExecutionScope::Local
            && matches!(
                source,
                InfobaseSource::File1Cd(SeedLocator::Image(_))
                    | InfobaseSource::DumpDt(SeedLocator::Image(_))
            )
        {
            return Err(InfobaseError::ImageSeedOnLocal);
        }
        let database = store
            .root()
            .join("staging/prepare")
            .join(Uuid::new_v4().to_string())
            .join("1Cv8.1CD");
        let parent = database
            .parent()
            .ok_or_else(|| InfobaseError::SeedOperation {
                message: "managed staging path has no parent".to_owned(),
            })?;
        fs::create_dir_all(parent)?;
        fs::File::create(&database)?;
        let payload = store.register_infobase(DatabasePayloadKind::StagingOneCd, &database)?;
        match source {
            InfobaseSource::Empty => self
                .operations
                .initialize_empty(&database, cancellation.clone())
                .await
                .map_err(|message| InfobaseError::SeedOperation { message })?,
            InfobaseSource::File1Cd(SeedLocator::Host(seed)) => {
                fs::copy(seed, &database)?;
            }
            InfobaseSource::DumpDt(locator @ SeedLocator::Host(_)) => self
                .operations
                .restore_dump(locator, &database, cancellation.clone())
                .await
                .map_err(|message| InfobaseError::SeedOperation { message })?,
            InfobaseSource::File1Cd(SeedLocator::Image(seed)) => {
                self.operations
                    .copy_image_onecd(seed, &database, cancellation.clone())
                    .await
                    .map_err(|message| InfobaseError::SeedOperation { message })?;
            }
            InfobaseSource::DumpDt(locator @ SeedLocator::Image(_)) => {
                self.operations
                    .restore_dump(locator, &database, cancellation.clone())
                    .await
                    .map_err(|message| InfobaseError::SeedOperation { message })?;
            }
        }
        Self::ensure_active(&cancellation)?;
        Ok(StagedInfobase::File(FileInfobase::new(
            database,
            ResourceLease::new(vec![payload]),
        )))
    }

    fn publish_prepared(
        &self,
        store: &mut RunStore,
        staged: StagedInfobase,
    ) -> Result<PreparedInfobase, InfobaseError> {
        let StagedInfobase::File(staged) = staged else {
            return Err(InfobaseError::WrongProvider);
        };
        let destination = ArtifactDestination::new("prepared/1Cv8.1CD")?;
        store.publish_artifact(staged.database(), &destination)?;
        let database = store.root().join(destination.relative());
        let payload = store.register_infobase(DatabasePayloadKind::PreparedOneCd, &database)?;
        Ok(PreparedInfobase::File(FileInfobase::new(
            database,
            ResourceLease::new(vec![payload]),
        )))
    }

    fn materialize_for_test(
        &self,
        store: &mut RunStore,
        prepared: &PreparedInfobase,
        identity: &str,
    ) -> Result<PreparedInfobase, InfobaseError> {
        if identity.is_empty()
            || !identity.chars().all(|character| {
                character.is_ascii_alphanumeric() || matches!(character, '-' | '_')
            })
        {
            return Err(InfobaseError::InvalidTestIdentity {
                identity: identity.to_owned(),
            });
        }
        let PreparedInfobase::File(prepared) = prepared else {
            return Err(InfobaseError::WrongProvider);
        };
        let directory = store.root().join("steps").join(identity).join("infobase");
        fs::create_dir_all(&directory)?;
        let payload = store.register_infobase(DatabasePayloadKind::StepInfobase, &directory)?;
        let database = directory.join("1Cv8.1CD");
        fs::copy(prepared.database(), &database)?;
        Ok(PreparedInfobase::File(FileInfobase::new(
            database,
            prepared.lease().with(payload),
        )))
    }
}
