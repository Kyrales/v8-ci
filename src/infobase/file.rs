use super::{
    FileInfobase, InfobaseError, InfobaseProvider, PreparedInfobase, ResourceLease, StagedInfobase,
};
use crate::config::{InfobaseSource, SeedLocator};
use crate::run_store::{ArtifactDestination, DatabasePayloadKind, RunStore, RunStoreAccess};
use async_trait::async_trait;
use camino::Utf8PathBuf;
use std::fs;
use std::path::{Path, PathBuf};
use std::sync::Arc;
use tokio::sync::Semaphore;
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

pub struct FileInfobaseProvider<'operations> {
    scope: FileExecutionScope,
    operations: Arc<dyn SeedOperations + 'operations>,
    copy_slots: Arc<Semaphore>,
}

impl<'operations> FileInfobaseProvider<'operations> {
    pub fn new(
        scope: FileExecutionScope,
        operations: Arc<dyn SeedOperations + 'operations>,
    ) -> Self {
        Self {
            scope,
            operations,
            copy_slots: Arc::new(Semaphore::new(1)),
        }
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
impl InfobaseProvider for FileInfobaseProvider<'_> {
    fn hydrate_prepared(
        &self,
        store: &RunStore,
    ) -> Result<Option<PreparedInfobase>, InfobaseError> {
        let Some((database, payload)) = store.prepared_file_payload()? else {
            return Ok(None);
        };
        Ok(Some(PreparedInfobase::File(FileInfobase::new(
            database,
            ResourceLease::new(vec![payload]),
        ))))
    }

    async fn stage(
        &self,
        store: &mut RunStore,
        source: &InfobaseSource,
        cancellation: CancellationToken,
    ) -> Result<StagedInfobase, InfobaseError> {
        self.stage_shared(&mut RunStoreAccess::new(store), source, cancellation)
            .await
    }

    async fn stage_shared(
        &self,
        store: &mut RunStoreAccess<'_>,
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
        let payload = store.with(|store| {
            store.allocate_file_infobase(DatabasePayloadKind::StagingOneCd, &database)
        })?;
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
        store.with(|store| store.verify_file_infobase(&database))?;
        Ok(StagedInfobase::File(FileInfobase::new(
            database,
            ResourceLease::new(vec![payload]),
        )))
    }

    async fn publish_prepared(
        &self,
        store: &mut RunStore,
        staged: StagedInfobase,
        cancellation: CancellationToken,
    ) -> Result<PreparedInfobase, InfobaseError> {
        self.publish_prepared_shared(&mut RunStoreAccess::new(store), staged, cancellation)
            .await
    }

    async fn publish_prepared_shared(
        &self,
        store: &mut RunStoreAccess<'_>,
        staged: StagedInfobase,
        cancellation: CancellationToken,
    ) -> Result<PreparedInfobase, InfobaseError> {
        Self::ensure_active(&cancellation)?;
        let StagedInfobase::File(staged) = staged else {
            return Err(InfobaseError::WrongProvider);
        };
        let destination = ArtifactDestination::new("prepared/1Cv8.1CD")?;
        store.with(|store| store.publish_artifact(staged.database(), &destination))?;
        let database = store.root().join(destination.relative());
        let payload = store
            .with(|store| store.register_infobase(DatabasePayloadKind::PreparedOneCd, &database))?;
        Ok(PreparedInfobase::File(FileInfobase::new(
            database,
            ResourceLease::new(vec![payload]),
        )))
    }

    async fn materialize_for_test(
        &self,
        store: &mut RunStore,
        prepared: &PreparedInfobase,
        identity: &str,
        cancellation: CancellationToken,
    ) -> Result<PreparedInfobase, InfobaseError> {
        self.materialize_for_test_shared(
            &mut RunStoreAccess::new(store),
            prepared,
            identity,
            cancellation,
        )
        .await
    }

    async fn materialize_for_test_shared(
        &self,
        store: &mut RunStoreAccess<'_>,
        prepared: &PreparedInfobase,
        identity: &str,
        cancellation: CancellationToken,
    ) -> Result<PreparedInfobase, InfobaseError> {
        Self::ensure_active(&cancellation)?;
        let Some(identity_path) = safe_test_identity(identity) else {
            return Err(InfobaseError::InvalidTestIdentity {
                identity: identity.to_owned(),
            });
        };
        let PreparedInfobase::File(prepared) = prepared else {
            return Err(InfobaseError::WrongProvider);
        };
        let copy_permit = tokio::select! {
            biased;
            _ = cancellation.cancelled() => return Err(InfobaseError::Cancelled),
            permit = self.copy_slots.clone().acquire_owned() => {
                permit.expect("infobase copy semaphore is never closed")
            }
        };
        let directory = store
            .root()
            .join("steps")
            .join(identity_path)
            .join("infobase");
        let database = directory.join("1Cv8.1CD");
        let payload = store.with(|store| {
            store.allocate_file_infobase(DatabasePayloadKind::StepInfobase, &database)
        })?;
        let source = prepared.database().to_path_buf();
        let destination = database.clone();
        // Keep the slot occupied until the physical copy finishes, even if its waiter is dropped.
        tokio::task::spawn_blocking(move || {
            let _copy_permit = copy_permit;
            fs::copy(source, destination)
        })
        .await
        .map_err(std::io::Error::other)??;
        Self::ensure_active(&cancellation)?;
        store.with(|store| store.verify_file_infobase(&database))?;
        Ok(PreparedInfobase::File(FileInfobase::new(
            database,
            prepared.lease().with(payload),
        )))
    }
}

fn safe_test_identity(identity: &str) -> Option<PathBuf> {
    super::ConsumerIdentity::parse(identity)?;
    use std::path::Component;

    let components = Path::new(identity).components().collect::<Vec<_>>();
    if components.is_empty() || components.len() > 2 {
        return None;
    }
    let segments = components
        .iter()
        .map(|component| match component {
            Component::Normal(segment) => segment.to_str(),
            _ => None,
        })
        .collect::<Option<Vec<_>>>()?;
    if !segments.iter().all(|segment| {
        !segment.is_empty()
            && segment.chars().all(|character| {
                character.is_ascii_alphanumeric() || matches!(character, '-' | '_' | '.')
            })
    }) {
        return None;
    }
    if segments.len() == 2 {
        let attempt = segments[1].strip_prefix("attempt-")?;
        attempt.parse::<u32>().ok().filter(|value| *value > 0)?;
    }
    Some(components.iter().collect())
}
