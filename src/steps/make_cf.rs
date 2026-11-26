use crate::ci_context::RefKind;
use crate::config::RedactionSet;
use crate::executor::{ExecutionId, ExecutorCommand, ExecutorContext, ExecutorError};
use crate::process::{ProcessError, ProcessLogContext, ProcessSensitivity, ProcessStatus};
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
use std::path::{Path, PathBuf};
use std::time::Duration;
use thiserror::Error;
use tokio_util::sync::CancellationToken;
use uuid::Uuid;

#[derive(Clone, Debug, Eq, PartialEq)]
pub struct CfNamingContext {
    pub project: String,
    pub ref_kind: RefKind,
    pub ref_name: String,
}

pub fn resolve_cf_naming_context(
    store: &RunStore,
    project_path: &Path,
    gitflic_project: Option<&str>,
) -> Result<CfNamingContext, MakeCfError> {
    let ci_context = store.ci_context()?;
    let project = ci_context
        .as_ref()
        .and_then(|context| context.project.as_str().rsplit('/').next())
        .or_else(|| {
            gitflic_project
                .and_then(|project| project.rsplit('/').next())
                .filter(|project| !project.is_empty())
        })
        .or_else(|| {
            project_path
                .parent()
                .and_then(Path::file_name)
                .and_then(|value| value.to_str())
        })
        .unwrap_or("project")
        .to_ascii_lowercase();
    let (ref_kind, ref_name) = ci_context
        .map(|context| (context.ref_kind, context.ref_name))
        .unwrap_or_else(|| {
            std::env::var("CI_COMMIT_TAG")
                .ok()
                .filter(|value| !value.is_empty())
                .map_or((RefKind::Branch, "local".to_owned()), |tag| {
                    (RefKind::Tag, tag)
                })
        });
    Ok(CfNamingContext {
        project,
        ref_kind,
        ref_name,
    })
}

pub fn release_cf_name(context: &CfNamingContext) -> Result<String, MakeCfError> {
    if !safe_name_part(&context.project) {
        return Err(MakeCfError::InvalidArchiveName);
    }
    let name = match context.ref_kind {
        RefKind::Branch => format!("{}_snap.cf", context.project),
        RefKind::Tag => {
            let version = context
                .ref_name
                .strip_prefix(['v', 'V'])
                .unwrap_or(&context.ref_name);
            let components = version.split(['.', '_']).collect::<Vec<_>>();
            if components.len() != 4
                || components
                    .iter()
                    .any(|part| part.is_empty() || !part.bytes().all(|byte| byte.is_ascii_digit()))
            {
                return Err(MakeCfError::InvalidArchiveName);
            }
            format!("{}.cf", components.join("_"))
        }
    };
    validate_cf_name(&name)?;
    Ok(name)
}

pub fn cf_checksum_contents(sha256: &str, cf_name: &str) -> Result<Vec<u8>, MakeCfError> {
    validate_cf_name(cf_name)?;
    if sha256.len() != 64
        || !sha256
            .bytes()
            .all(|byte| byte.is_ascii_digit() || matches!(byte, b'a'..=b'f'))
    {
        return Err(MakeCfError::InvalidChecksum);
    }
    Ok(format!("{sha256}  {cf_name}\n").into_bytes())
}

fn safe_name_part(value: &str) -> bool {
    !value.is_empty()
        && value
            .bytes()
            .all(|byte| byte.is_ascii_alphanumeric() || matches!(byte, b'.' | b'_' | b'-'))
}

fn validate_cf_name(value: &str) -> Result<(), MakeCfError> {
    if value.len() > 248
        || !value.ends_with(".cf")
        || !safe_name_part(value)
        || format!("{value}.sha256").len() > 255
    {
        return Err(MakeCfError::InvalidArchiveName);
    }
    Ok(())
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
    pub checksum: ArtifactMetadata,
}

pub fn publish_cf_artifacts(
    store: &mut RunStore,
    staged_cf: &Path,
    cf_name: &str,
) -> Result<CfArtifact, MakeCfError> {
    validate_cf_name(cf_name)?;
    let file_metadata = fs::symlink_metadata(staged_cf).map_err(MakeCfError::Io)?;
    if !file_metadata.is_file() || file_metadata.file_type().is_symlink() {
        return Err(MakeCfError::InvalidArtifact(staged_cf.to_path_buf()));
    }
    let metadata = store.publish_artifact(
        staged_cf,
        &ArtifactDestination::new(PathBuf::from("results").join(cf_name))?,
    )?;
    let checksum_contents = cf_checksum_contents(&metadata.sha256, cf_name)?;
    let checksum_dir = store
        .root()
        .join("staging/cf-checksum")
        .join(Uuid::new_v4().to_string());
    fs::create_dir_all(&checksum_dir).map_err(MakeCfError::Io)?;
    let checksum_name = format!("{cf_name}.sha256");
    let staged_checksum = checksum_dir.join(&checksum_name);
    fs::write(&staged_checksum, checksum_contents).map_err(MakeCfError::Io)?;
    let checksum = store.publish_artifact(
        &staged_checksum,
        &ArtifactDestination::new(PathBuf::from("results").join(checksum_name))?,
    )?;
    Ok(CfArtifact { metadata, checksum })
}

pub fn validated_cf_artifact(
    store: &RunStore,
    cf_name: &str,
) -> Result<Option<CfArtifact>, MakeCfError> {
    validate_cf_name(cf_name)?;
    let cf_relative = format!("results/{cf_name}");
    let checksum_relative = format!("{cf_relative}.sha256");
    let metadata = store.artifact_metadata(&cf_relative);
    let checksum = store.artifact_metadata(&checksum_relative);
    let (metadata, checksum) = match (metadata, checksum) {
        (None, None) => return Ok(None),
        (Some(metadata), Some(checksum)) => (metadata, checksum),
        _ => return Err(MakeCfError::InvalidChecksum),
    };
    store
        .registered_artifact_path(&metadata.relative_path)?
        .ok_or(MakeCfError::InvalidChecksum)?;
    let checksum_path = store
        .registered_artifact_path(&checksum.relative_path)?
        .ok_or(MakeCfError::InvalidChecksum)?;
    let expected = cf_checksum_contents(&metadata.sha256, cf_name)?;
    if checksum.size > expected.len() as u64 {
        return Err(MakeCfError::InvalidChecksum);
    }
    let actual = fs::read(checksum_path).map_err(MakeCfError::Io)?;
    if actual != expected {
        return Err(MakeCfError::InvalidChecksum);
    }
    Ok(Some(CfArtifact { metadata, checksum }))
}

pub fn restore_cf_artifact(
    store: &mut RunStore,
    cf_name: &str,
) -> Result<Option<CfArtifact>, MakeCfError> {
    if let Some(artifact) = validated_cf_artifact(store, cf_name)? {
        return Ok(Some(artifact));
    }
    let Some(legacy_cf) = store.registered_artifact_path("results/release.cf")? else {
        return Ok(None);
    };
    let staging_dir = store
        .root()
        .join("staging/legacy-cf-adapter")
        .join(Uuid::new_v4().to_string());
    fs::create_dir_all(&staging_dir).map_err(MakeCfError::Io)?;
    let staged_cf = staging_dir.join(cf_name);
    fs::copy(legacy_cf, &staged_cf).map_err(MakeCfError::Io)?;
    publish_cf_artifacts(store, &staged_cf, cf_name).map(Some)
}

pub struct MakeCfStep<'executor, 'context> {
    executor: &'executor ExecutorContext<'context>,
    ibcmd: PathBuf,
    redactions: RedactionSet,
    timeout: Duration,
    credentials: Option<AssignedCredentials>,
    log: Option<ProcessLogContext>,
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
            log: None,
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

    pub fn with_log(mut self, log: ProcessLogContext) -> Self {
        self.log = Some(log);
        self
    }

    pub fn ibcmd_save_argv(
        artifact: &Path,
        data: &Path,
        database: &Path,
        credentials: Option<&AssignedCredentials>,
    ) -> Result<Vec<OsString>, MakeCfError> {
        Self::ibcmd_export_argv(artifact, data, database, credentials, None)
    }

    pub(crate) fn ibcmd_export_argv(
        artifact: &Path,
        data: &Path,
        database: &Path,
        credentials: Option<&AssignedCredentials>,
        extension: Option<&str>,
    ) -> Result<Vec<OsString>, MakeCfError> {
        if !executor_absolute(artifact)
            || !executor_absolute(data)
            || !executor_absolute(database)
            || artifact.extension().and_then(|value| value.to_str())
                != Some(if extension.is_some() { "cfe" } else { "cf" })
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
        if let Some(extension) = extension {
            args.extend([OsString::from("--extension"), OsString::from(extension)]);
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
        cf_name: &str,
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
                    .with_optional_log(self.log.clone())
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
                    .with_optional_log(self.log.clone())
                    .with_timeout(self.timeout)
                    .push("make-cf-push", config, cancellation.clone())
                    .await?;
                if built != CommandOutcome::Succeeded {
                    built
                } else {
                    self.save_with_ibcmd(
                        &mapped_artifact,
                        mapped_data.as_std_path(),
                        mapped_database.as_std_path(),
                        &staged_dir,
                        None,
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
        publish_cf_artifacts(store, &artifact, cf_name)
    }

    pub async fn execute_prepared_file(
        &self,
        store: &mut RunStore,
        database: &Path,
        cancellation: CancellationToken,
        cf_name: &str,
    ) -> Result<CfArtifact, MakeCfError> {
        store.verify_file_infobase(database)?;
        let staged_dir = store
            .root()
            .join("staging/cf")
            .join(Uuid::new_v4().to_string());
        fs::create_dir_all(&staged_dir).map_err(MakeCfError::Io)?;
        let artifact = staged_dir.join("release.cf");
        self.export_file(store, database, &artifact, None, cancellation)
            .await?;
        publish_cf_artifacts(store, &artifact, cf_name)
    }

    pub(crate) async fn export_file(
        &self,
        store: &mut RunStore,
        database: &Path,
        artifact: &Path,
        extension: Option<&str>,
        cancellation: CancellationToken,
    ) -> Result<(), MakeCfError> {
        store.verify_file_infobase(database)?;
        let data = store.root().join("ibcmd-data");
        fs::create_dir_all(&data).map_err(MakeCfError::Io)?;
        store.register_infobase(DatabasePayloadKind::IbcmdData, &data)?;
        let staged_dir = artifact
            .parent()
            .ok_or_else(|| MakeCfError::InvalidArtifact(artifact.to_path_buf()))?;
        let mapped_artifact = self.executor.map_path(artifact)?;
        let mapped_data = self.executor.map_path(&data)?;
        let database_dir = database
            .parent()
            .ok_or_else(|| MakeCfError::InvalidArtifact(database.to_path_buf()))?;
        let mapped_database = self.executor.map_path(database_dir)?;
        let outcome = self
            .save_with_ibcmd(
                mapped_artifact.as_std_path(),
                mapped_data.as_std_path(),
                mapped_database.as_std_path(),
                staged_dir,
                extension,
                cancellation,
            )
            .await?;
        if outcome != CommandOutcome::Succeeded {
            return Err(MakeCfError::Command(outcome));
        }
        let metadata = fs::symlink_metadata(artifact).map_err(MakeCfError::Io)?;
        if !metadata.is_file() || metadata.file_type().is_symlink() {
            return Err(MakeCfError::InvalidArtifact(artifact.to_path_buf()));
        }
        Ok(())
    }

    pub(crate) async fn initialize_extension_database(
        &self,
        store: &mut RunStore,
        database: &Path,
        cancellation: CancellationToken,
    ) -> Result<(), MakeCfError> {
        let data = store.root().join("ibcmd-data");
        fs::create_dir_all(&data).map_err(MakeCfError::Io)?;
        store.register_infobase(DatabasePayloadKind::IbcmdData, &data)?;
        let directory = database
            .parent()
            .ok_or_else(|| MakeCfError::InvalidArtifact(database.to_path_buf()))?;
        let mapped_data = self.executor.map_path(&data)?;
        let mapped_database = self.executor.map_path(directory)?;
        let output = self
            .executor
            .run(
                ExecutorCommand {
                    executable: self.ibcmd.clone(),
                    args: [
                        OsString::from("infobase"),
                        OsString::from(format!("--data={mapped_data}")),
                        OsString::from(format!("--db-path={mapped_database}")),
                        OsString::from("create"),
                    ]
                    .into(),
                    cwd: directory.to_path_buf(),
                    env: BTreeMap::new(),
                    timeout: self.timeout,
                    sensitivity: ProcessSensitivity::sensitive(self.redactions.clone()),
                    id: ExecutionId::new("make-cfe-create-ibcmd", 0),
                    log: self.log.clone(),
                },
                cancellation,
            )
            .await?;
        if output.status != ProcessStatus::Exited(0) {
            return Err(MakeCfError::Command(CommandOutcome::InfraFailed));
        }
        store.verify_file_infobase(database)?;
        Ok(())
    }

    async fn save_with_ibcmd(
        &self,
        artifact: &Path,
        data: &Path,
        database: &Path,
        cwd: &Path,
        extension: Option<&str>,
        cancellation: CancellationToken,
    ) -> Result<CommandOutcome, MakeCfError> {
        let output = self
            .executor
            .run(
                ExecutorCommand {
                    executable: self.ibcmd.clone(),
                    args: Self::ibcmd_export_argv(
                        artifact,
                        data,
                        database,
                        self.credentials.as_ref(),
                        extension,
                    )?,
                    cwd: cwd.to_path_buf(),
                    env: BTreeMap::new(),
                    timeout: self.timeout,
                    sensitivity: ProcessSensitivity::sensitive(self.redactions.clone()),
                    id: ExecutionId::new("make-cf-ibcmd", 0),
                    log: self.log.clone(),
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
    #[error("invalid canonical CF file name")]
    InvalidArchiveName,
    #[error("invalid CF checksum")]
    InvalidChecksum,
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
