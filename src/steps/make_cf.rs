use crate::ci_context::{CiContext, RefKind};
use crate::config::RedactionSet;
use crate::executor::{ExecutionId, ExecutorCommand, ExecutorContext, ExecutorError};
use crate::process::{ProcessError, ProcessSensitivity, ProcessStatus};
use crate::run_store::{
    ArtifactDestination, ArtifactMetadata, DatabasePayloadKind, RunStore, RunStoreError,
};
use crate::runner::{
    AssignedCredentials, CommandOutcome, EffectiveConfigGuard, RunnerClient, RunnerClientError,
};
use serde::{Deserialize, Serialize};
use std::collections::BTreeMap;
use std::ffi::OsString;
use std::fs;
use std::io::{Cursor, Write};
use std::path::{Path, PathBuf};
use std::time::Duration;
use thiserror::Error;
use tokio_util::sync::CancellationToken;
use uuid::Uuid;

pub fn release_archive_name(project: &str, context: &CiContext) -> Result<String, MakeCfError> {
    release_archive_name_for_ref(project, context.ref_kind, &context.ref_name)
}

pub fn release_archive_name_for_ref(
    project: &str,
    ref_kind: RefKind,
    ref_name: &str,
) -> Result<String, MakeCfError> {
    let valid = |value: &str| {
        !value.is_empty()
            && value.len() <= 255
            && value
                .bytes()
                .all(|byte| byte.is_ascii_alphanumeric() || matches!(byte, b'.' | b'_' | b'-'))
    };
    if !valid(project) {
        return Err(MakeCfError::InvalidArchiveName);
    }
    let suffix = match ref_kind {
        RefKind::Branch => "snapshot".to_owned(),
        RefKind::Tag if valid(ref_name) => ref_name.replace('.', "_"),
        RefKind::Tag => return Err(MakeCfError::InvalidArchiveName),
    };
    Ok(format!("{project}-{suffix}.cf.zip"))
}

pub fn deterministic_release_archive(cf: &[u8]) -> Result<Vec<u8>, MakeCfError> {
    let mut archive = zip::ZipWriter::new(Cursor::new(Vec::new()));
    let options = zip::write::SimpleFileOptions::default()
        .compression_method(zip::CompressionMethod::Stored)
        .last_modified_time(zip::DateTime::default())
        .unix_permissions(0o644);
    archive.start_file("release.cf", options)?;
    archive.write_all(cf).map_err(MakeCfError::Io)?;
    Ok(archive.finish()?.into_inner())
}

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

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
pub struct ReleaseArchive {
    pub metadata: ArtifactMetadata,
    pub display_name: String,
}

pub fn publish_release_archive(
    store: &mut RunStore,
    cf: &CfArtifact,
    display_name: String,
) -> Result<ReleaseArchive, MakeCfError> {
    let cf_path = store
        .registered_artifact_path(&cf.metadata.relative_path)?
        .ok_or_else(|| MakeCfError::InvalidArtifact(PathBuf::from(&cf.metadata.relative_path)))?;
    let bytes = fs::read(cf_path).map_err(MakeCfError::Io)?;
    let archive = deterministic_release_archive(&bytes)?;
    let staged_dir = store
        .root()
        .join("staging/release-archive")
        .join(Uuid::new_v4().to_string());
    fs::create_dir_all(&staged_dir).map_err(MakeCfError::Io)?;
    let staged = staged_dir.join(&display_name);
    fs::write(&staged, archive).map_err(MakeCfError::Io)?;
    let destination = ArtifactDestination::new(PathBuf::from("results").join(&display_name))?;
    let metadata = store.publish_artifact(&staged, &destination)?;
    Ok(ReleaseArchive {
        metadata,
        display_name,
    })
}

pub struct MakeCfStep<'executor, 'context> {
    executor: &'executor ExecutorContext<'context>,
    ibcmd: PathBuf,
    redactions: RedactionSet,
    timeout: Duration,
    credentials: Option<AssignedCredentials>,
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
            credentials: None,
        }
    }

    pub fn with_timeout(mut self, timeout: Duration) -> Self {
        self.timeout = timeout;
        self
    }

    pub fn with_credentials(mut self, credentials: AssignedCredentials) -> Self {
        self.credentials = Some(credentials);
        self
    }

    pub fn ibcmd_save_argv(
        artifact: &Path,
        data: &Path,
        database: &Path,
        credentials: Option<&AssignedCredentials>,
    ) -> Result<Vec<OsString>, MakeCfError> {
        if !executor_absolute(artifact)
            || !executor_absolute(data)
            || !executor_absolute(database)
            || artifact.extension().and_then(|value| value.to_str()) != Some("cf")
        {
            return Err(MakeCfError::InvalidArtifact(artifact.to_path_buf()));
        }
        let mut args = vec![
            OsString::from("infobase"),
            OsString::from("config"),
            OsString::from("save"),
            OsString::from(format!("--data={}", data.display())),
            OsString::from(format!("--db-path={}", database.display())),
        ];
        if let Some(credentials) = credentials {
            if !credentials.user.is_empty() {
                args.push(OsString::from("--user"));
                args.push(OsString::from(&credentials.user));
            }
            if let Some(password) = credentials
                .password
                .as_deref()
                .filter(|value| !value.is_empty())
            {
                args.push(OsString::from("--password"));
                args.push(OsString::from(password));
            }
        }
        args.push(artifact.as_os_str().to_owned());
        Ok(args)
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

    pub async fn execute_prepared_file(
        &self,
        store: &mut RunStore,
        database: &Path,
        cancellation: CancellationToken,
    ) -> Result<CfArtifact, MakeCfError> {
        store.verify_file_infobase(database)?;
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
        let outcome = self
            .save_with_ibcmd(
                &mapped_artifact,
                mapped_data.as_std_path(),
                mapped_database.as_std_path(),
                &staged_dir,
                cancellation,
            )
            .await?;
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
                    args: Self::ibcmd_save_argv(
                        artifact,
                        data,
                        database,
                        self.credentials.as_ref(),
                    )?,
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
    #[error("invalid canonical release archive name")]
    InvalidArchiveName,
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
    #[error("release archive failed: {0}")]
    Zip(#[from] zip::result::ZipError),
}
