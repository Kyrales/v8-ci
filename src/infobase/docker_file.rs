//! File preparation whose logical RunStore paths exist in a Docker volume until export.
use super::file::{FileExecutionScope, FileInfobaseProvider, SeedOperations};
use super::{
    FileInfobase, InfobaseError, InfobaseProvider, PreparedInfobase, ResourceLease, StagedInfobase,
};
use crate::config::{InfobaseSource, RedactionSet, SeedLocator};
use crate::executor::docker_prepare::DockerPrepareWorkspace;
use crate::executor::{ExecutionId, ExecutorCommand, ExecutorContext};
use crate::process::{ProcessSensitivity, ProcessStatus};
use crate::run_store::{DatabasePayloadKind, RunStore, RunStoreAccess};
use async_trait::async_trait;
use std::{collections::BTreeMap, ffi::OsString, path::Path, sync::Arc, time::Duration};
use tokio_util::sync::CancellationToken;

pub struct DockerFileInfobaseProvider<'a, 'context> {
    pub executor: &'a ExecutorContext<'context>,
    pub workspace: &'a DockerPrepareWorkspace,
    pub operations: Arc<dyn SeedOperations + 'a>,
    pub project_root: &'a Path,
    pub redactions: RedactionSet,
}

impl DockerFileInfobaseProvider<'_, '_> {
    async fn command(
        &self,
        executable: &str,
        args: Vec<OsString>,
        cancellation: CancellationToken,
    ) -> Result<(), InfobaseError> {
        let output = self
            .executor
            .run(
                ExecutorCommand {
                    executable: executable.into(),
                    args,
                    cwd: self.project_root.to_path_buf(),
                    env: BTreeMap::new(),
                    timeout: Duration::from_secs(600),
                    sensitivity: ProcessSensitivity::sensitive(self.redactions.clone()),
                    id: ExecutionId::new("prepare-file-volume", 0),
                    log: self.workspace.process_log().map(|mut log| {
                        log.process_id = "docker:prepare-file-volume".into();
                        log.command = executable.into();
                        log
                    }),
                },
                cancellation,
            )
            .await
            .map_err(|error| InfobaseError::SeedOperation {
                message: error.to_string(),
            })?;
        if output.status != ProcessStatus::Exited(0) {
            return Err(InfobaseError::SeedOperation {
                message: format!("volume file operation failed: {:?}", output.status),
            });
        }
        Ok(())
    }
}

#[async_trait]
impl InfobaseProvider for DockerFileInfobaseProvider<'_, '_> {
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
        if cancellation.is_cancelled() {
            return Err(InfobaseError::Cancelled);
        }
        let database = store
            .root()
            .join("staging/prepare")
            .join(uuid::Uuid::new_v4().to_string())
            .join("1Cv8.1CD");
        let payload = store.with(|store| {
            store.allocate_file_infobase(DatabasePayloadKind::StagingOneCd, &database)
        })?;
        let mapped =
            self.executor
                .map_path(&database)
                .map_err(|error| InfobaseError::SeedOperation {
                    message: error.to_string(),
                })?;
        let parent = mapped.parent().ok_or(InfobaseError::WrongProvider)?;
        self.command(
            "mkdir",
            vec!["-p".into(), "--".into(), parent.as_str().into()],
            cancellation.clone(),
        )
        .await?;
        match source {
            InfobaseSource::Empty => {
                self.operations
                    .initialize_empty(&database, cancellation.clone())
                    .await
            }
            InfobaseSource::DumpDt(locator) => {
                self.operations
                    .restore_dump(locator, &database, cancellation.clone())
                    .await
            }
            InfobaseSource::File1Cd(locator) => {
                let seed = match locator {
                    SeedLocator::Host(path) => self.executor.map_path(path),
                    SeedLocator::Image(path) => Ok(path.clone()),
                }
                .map_err(|error| InfobaseError::SeedOperation {
                    message: error.to_string(),
                })?;
                self.command(
                    "cp",
                    vec!["--".into(), seed.as_str().into(), mapped.as_str().into()],
                    cancellation.clone(),
                )
                .await
                .map_err(|error| error.to_string())
            }
        }
        .map_err(|message| InfobaseError::SeedOperation { message })?;
        self.command(
            "/bin/bash",
            vec![
                "-eu".into(),
                "-c".into(),
                "test -f \"$1\" && test ! -L \"$1\" && test \"$(stat -c %h -- \"$1\")\" = 1".into(),
                "verify-base".into(),
                mapped.as_str().into(),
            ],
            cancellation,
        )
        .await?;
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
        let StagedInfobase::File(file) = &staged else {
            return Err(InfobaseError::WrongProvider);
        };
        let ExecutorContext::Docker(executor) = self.executor else {
            return Err(InfobaseError::WrongProvider);
        };
        self.workspace
            .export_database(executor, file.database(), cancellation.clone())
            .await
            .map_err(|error| InfobaseError::SeedOperation {
                message: error.to_string(),
            })?;
        if cancellation.is_cancelled() {
            return Err(InfobaseError::Cancelled);
        }
        store.with(|store| store.verify_file_infobase(file.database()))?;
        FileInfobaseProvider::new(FileExecutionScope::Docker, self.operations.clone())
            .publish_prepared_shared(store, staged, cancellation)
            .await
    }

    async fn materialize_for_test(
        &self,
        _store: &mut RunStore,
        _prepared: &PreparedInfobase,
        _identity: &str,
        _cancellation: CancellationToken,
    ) -> Result<PreparedInfobase, InfobaseError> {
        // The scoped provider is never installed in the test pipeline.
        Err(InfobaseError::WrongProvider)
    }
}
