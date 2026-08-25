use crate::config::RedactionSet;
use crate::executor::{ExecutionId, ExecutorCommand, ExecutorContext, ExecutorError};
use crate::process::{ProcessError, ProcessSensitivity, ProcessStatus};
use crate::run_store::{
    ArtifactDestination, ArtifactMetadata, DatabasePayloadKind, RunStore, RunStoreError,
};
use crate::runner::{CommandOutcome, EffectiveConfigGuard, RunnerClient, RunnerClientError};
use serde::{Deserialize, Serialize};
use std::collections::BTreeMap;
use std::ffi::OsString;
use std::fs;
use std::path::{Path, PathBuf};
use std::time::Duration;
use thiserror::Error;
use tokio_util::sync::CancellationToken;
use uuid::Uuid;

#[derive(Clone, Copy, Debug, Eq, PartialEq, Serialize, Deserialize)]
pub enum CfBuilder {
    Designer,
    Ibcmd,
}

#[derive(Clone, Copy, Debug, Eq, PartialEq, Serialize, Deserialize)]
pub enum ProjectFormat {
    Designer,
    Edt,
}

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub struct ProjectMatrix {
    format: ProjectFormat,
    builder: CfBuilder,
}

impl ProjectMatrix {
    pub const fn designer(builder: CfBuilder) -> Self {
        Self {
            format: ProjectFormat::Designer,
            builder,
        }
    }
    pub const fn edt(builder: CfBuilder) -> Self {
        Self {
            format: ProjectFormat::Edt,
            builder,
        }
    }
    pub const fn strategy(self) -> Result<CfStrategy, MakeCfError> {
        match (self.format, self.builder) {
            (ProjectFormat::Designer, CfBuilder::Designer) => Ok(CfStrategy::RunnerMake),
            (_, CfBuilder::Ibcmd) => Ok(CfStrategy::RunnerBuildThenIbcmd),
            (ProjectFormat::Edt, CfBuilder::Designer) => Err(MakeCfError::UnsupportedMatrix),
        }
    }
}

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum CfStrategy {
    RunnerMake,
    RunnerBuildThenIbcmd,
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
pub struct CfArtifact {
    pub metadata: ArtifactMetadata,
}

pub struct MakeCfStep<'executor, 'context> {
    executor: &'executor ExecutorContext<'context>,
    ibcmd: PathBuf,
    redactions: RedactionSet,
    timeout: Duration,
}

impl<'executor, 'context> MakeCfStep<'executor, 'context> {
    pub fn new(
        executor: &'executor ExecutorContext<'context>,
        ibcmd: PathBuf,
        redactions: RedactionSet,
    ) -> Self {
        Self {
            executor,
            ibcmd,
            redactions,
            timeout: Duration::from_secs(300),
        }
    }

    pub fn with_timeout(mut self, timeout: Duration) -> Self {
        self.timeout = timeout;
        self
    }

    pub fn ibcmd_save_argv(
        artifact: &Path,
        data: &Path,
        database: &Path,
    ) -> Result<Vec<OsString>, MakeCfError> {
        if !executor_absolute(artifact)
            || !executor_absolute(data)
            || !executor_absolute(database)
            || artifact.extension().and_then(|value| value.to_str()) != Some("cf")
        {
            return Err(MakeCfError::InvalidArtifact(artifact.to_path_buf()));
        }
        Ok(vec![
            OsString::from("infobase"),
            OsString::from("config"),
            OsString::from("save"),
            OsString::from(format!("--data={}", data.display())),
            OsString::from(format!("--db-path={}", database.display())),
            artifact.as_os_str().to_owned(),
        ])
    }

    pub async fn execute(
        &self,
        store: &mut RunStore,
        matrix: ProjectMatrix,
        database: &Path,
        config: EffectiveConfigGuard,
        cancellation: CancellationToken,
    ) -> Result<CfArtifact, MakeCfError> {
        let strategy = matrix.strategy()?;
        let staged_dir = store
            .root()
            .join("staging/cf")
            .join(Uuid::new_v4().to_string());
        fs::create_dir_all(&staged_dir).map_err(MakeCfError::Io)?;
        let artifact = staged_dir.join("release.cf");
        let data = store.root().join("ibcmd-data");
        fs::create_dir_all(&data).map_err(MakeCfError::Io)?;
        store.register_infobase(DatabasePayloadKind::IbcmdData, &data)?;
        let mapped_dir = self.executor.map_path(&staged_dir)?;
        let mapped_artifact = match self.executor {
            ExecutorContext::Local(_) => PathBuf::from(mapped_dir.as_str()).join("release.cf"),
            ExecutorContext::Docker(_) => PathBuf::from(format!(
                "{}/release.cf",
                mapped_dir.as_str().trim_end_matches('/')
            )),
        };
        let mapped_data = self.executor.map_path(&data)?;
        let database_dir = database
            .parent()
            .ok_or_else(|| MakeCfError::InvalidArtifact(database.to_path_buf()))?;
        let mapped_database = self.executor.map_path(database_dir)?;
        let outcome = match strategy {
            CfStrategy::RunnerMake => {
                RunnerClient::new(self.executor, store, self.redactions.clone())
                    .with_timeout(self.timeout)
                    .make(
                        "make-cf",
                        config,
                        &[
                            OsString::from("--output"),
                            mapped_artifact.as_os_str().to_owned(),
                        ],
                        cancellation,
                    )
                    .await?
            }
            CfStrategy::RunnerBuildThenIbcmd => {
                let built = RunnerClient::new(self.executor, store, self.redactions.clone())
                    .with_timeout(self.timeout)
                    .build("make-cf-build", config, cancellation.clone())
                    .await?;
                if built != CommandOutcome::Succeeded {
                    built
                } else {
                    self.save_with_ibcmd(
                        &mapped_artifact,
                        mapped_data.as_std_path(),
                        mapped_database.as_std_path(),
                        &staged_dir,
                        cancellation,
                    )
                    .await?
                }
            }
        };
        if outcome != CommandOutcome::Succeeded {
            return Err(MakeCfError::Command(outcome));
        }
        let metadata = fs::symlink_metadata(&artifact).map_err(MakeCfError::Io)?;
        if !metadata.is_file() || metadata.file_type().is_symlink() {
            return Err(MakeCfError::InvalidArtifact(artifact));
        }
        let destination = ArtifactDestination::new("results/release.cf")?;
        let metadata = store.publish_artifact(&artifact, &destination)?;
        Ok(CfArtifact { metadata })
    }

    async fn save_with_ibcmd(
        &self,
        artifact: &Path,
        data: &Path,
        database: &Path,
        cwd: &Path,
        cancellation: CancellationToken,
    ) -> Result<CommandOutcome, MakeCfError> {
        let output = self
            .executor
            .run(
                ExecutorCommand {
                    executable: self.ibcmd.clone(),
                    args: Self::ibcmd_save_argv(artifact, data, database)?,
                    cwd: cwd.to_path_buf(),
                    env: BTreeMap::new(),
                    timeout: self.timeout,
                    sensitivity: ProcessSensitivity::sensitive(self.redactions.clone()),
                    id: ExecutionId::new("make-cf-ibcmd", 0),
                },
                cancellation,
            )
            .await;
        match output {
            Ok(output) if output.status == ProcessStatus::Exited(0) => {
                Ok(CommandOutcome::Succeeded)
            }
            Ok(_) => Ok(CommandOutcome::InfraFailed),
            Err(ExecutorError::Process(ProcessError::Cancelled)) => Ok(CommandOutcome::Cancelled),
            Err(error) => Err(error.into()),
        }
    }
}

fn executor_absolute(path: &Path) -> bool {
    path.is_absolute()
        || path
            .to_str()
            .is_some_and(|value| value.starts_with('/') && !value.contains('\\'))
}

#[derive(Debug, Error)]
pub enum MakeCfError {
    #[error("unsupported source format/builder matrix")]
    UnsupportedMatrix,
    #[error("invalid confined CF artifact path: {0}")]
    InvalidArtifact(PathBuf),
    #[error("CF command failed: {0:?}")]
    Command(CommandOutcome),
    #[error(transparent)]
    Runner(#[from] RunnerClientError),
    #[error(transparent)]
    Executor(#[from] ExecutorError),
    #[error(transparent)]
    Store(#[from] RunStoreError),
    #[error("CF artifact I/O failed: {0}")]
    Io(std::io::Error),
}
