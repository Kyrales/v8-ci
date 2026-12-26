mod docker;
pub mod docker_prepare;
mod local;
pub mod sonar;

pub use docker::{
    DockerExecutionOptions, DockerExecutor, DockerIdentity, resolve_docker_identity,
    verify_docker_endpoint,
};
pub use local::LocalExecutor;

use crate::config::{
    ConfigError, DockerExecutorConfig, ExecutorConfig, HostPolicy, RuntimeProbe, RuntimeVersion,
    SeedLocator, ServerInfobaseConfig,
};
use crate::process::{
    ProcessError, ProcessOutput, ProcessPort, ProcessRequest, ProcessSensitivity, ProcessStatus,
    resolve_executable,
};
use crate::runner::{
    RunnerCommand,
    envelope::{Envelope, VersionData},
    validate_common,
};
use async_trait::async_trait;
use camino::{Utf8Path, Utf8PathBuf};
use semver::Version;
use std::collections::BTreeMap;
use std::ffi::OsString;
use std::path::{Path, PathBuf};
use std::time::Duration;
use thiserror::Error;
use tokio_util::sync::CancellationToken;

pub const PROJECT_CONTAINER_ROOT: &str = "/workspace";
pub const RUN_CONTAINER_ROOT: &str = "/v8-ci-run";
pub const SUPPORTED_RUNNER_VERSIONS: &str = "0.11.2, 0.11.3, or a compatible build of 0.19.14 and newer";
const MAINTENANCE_CODE_ENV: &str = "V8TR_MAINTENANCE_CODE";

#[derive(Clone, Copy, PartialEq, Eq)]
pub(crate) enum RunnerContract {
    Legacy,
    Modern,
}

pub(crate) fn runner_contract(version: &Version) -> Option<RunnerContract> {
    if !version.pre.is_empty() {
        return None;
    }
    match (version.major, version.minor, version.patch) {
        (0, 11, 2 | 3) => Some(RunnerContract::Legacy),
        release if release >= (0, 19, 14) => Some(RunnerContract::Modern),
        _ => None,
    }
}

pub(crate) fn supports_runner_version(version: &Version) -> bool {
    runner_contract(version).is_some()
}

const MODERN_RUNNER_MARKERS: &[&str] = &["V8TR_MAINTENANCE_CODE", "restore-pending", "retain-junit"];

fn modern_runner_receipt() -> ExecutorError {
    ExecutorError::InvalidVersionEnvelope {
        message: "v8-runner binary lacks the maintenance and retained JUnit contract required by v8-ci".into(),
    }
}

#[cfg(test)]
#[test]
fn modern_runner_contract_starts_at_01914() {
    for (version, mode) in [
        ("0.11.2", Some(RunnerContract::Legacy)),
        ("0.11.3", Some(RunnerContract::Legacy)),
        ("0.19.13", None),
        ("0.19.14-rc.1", None),
        ("0.19.14", Some(RunnerContract::Modern)),
        ("0.19.15", Some(RunnerContract::Modern)),
        ("1.0.0", Some(RunnerContract::Modern)),
    ] {
        assert!(runner_contract(&Version::parse(version).unwrap()) == mode, "{version}");
    }
}
#[derive(Clone, Debug)]
pub struct ExecutorLayout {
    pub project_root: PathBuf,
    pub run_root: PathBuf,
    pub docker_executable: PathBuf,
    pub runner_executable: PathBuf,
    pub run_id: String,
}

#[derive(Clone, Debug, Eq, PartialEq)]
pub struct RunnerVersionEnvelope {
    pub name: String,
    pub version: Version,
}

#[derive(Clone, Debug, Eq, PartialEq)]
pub struct RunnerIdentity {
    pub executable: Option<PathBuf>,
    pub image_id: Option<String>,
    pub version: Version,
}

#[derive(Clone, Debug)]
pub struct ExecutionId {
    step: String,
    attempt: u32,
    container_nonce: Option<uuid::Uuid>,
}

impl ExecutionId {
    pub fn new(step: impl Into<String>, attempt: u32) -> Self {
        Self {
            step: sanitize(&step.into()),
            attempt,
            container_nonce: None,
        }
    }

    pub(crate) fn recorded(step: &str, attempt: u32) -> Self {
        let mut id = Self::new(step, attempt);
        id.container_nonce = Some(uuid::Uuid::new_v4());
        id
    }

    pub fn step(&self) -> &str {
        &self.step
    }
}

#[derive(Clone)]
pub struct ExecutorCommand {
    pub executable: PathBuf,
    pub args: Vec<OsString>,
    pub cwd: PathBuf,
    pub env: BTreeMap<OsString, OsString>,
    pub timeout: Duration,
    pub sensitivity: ProcessSensitivity,
    pub id: ExecutionId,
    pub log: Option<crate::process::ProcessLogContext>,
}

pub enum ExecutorContext<'a> {
    Local(LocalExecutor<'a>),
    Docker(DockerExecutor<'a>),
}

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub(crate) enum RunnerRequirement {
    Required,
    NotRequired,
}

impl<'a> ExecutorContext<'a> {
    pub(crate) fn run_root(&self) -> &Path {
        match self {
            Self::Local(executor) => &executor.layout.run_root,
            Self::Docker(executor) => &executor.layout.run_root,
        }
    }
    pub async fn prepare(
        config: ExecutorConfig,
        policy: HostPolicy,
        layout: ExecutorLayout,
        port: &'a dyn ProcessPort,
        cancellation: CancellationToken,
    ) -> Result<Self, ExecutorError> {
        Self::prepare_with_options(config, policy, layout, port, cancellation, None).await
    }

    pub async fn prepare_with_options(
        config: ExecutorConfig,
        policy: HostPolicy,
        layout: ExecutorLayout,
        port: &'a dyn ProcessPort,
        cancellation: CancellationToken,
        options: Option<DockerExecutionOptions>,
    ) -> Result<Self, ExecutorError> {
        Self::prepare_scoped(
            config,
            policy,
            layout,
            port,
            cancellation,
            options,
            RunnerRequirement::Required,
        )
        .await
    }

    #[allow(clippy::too_many_arguments)]
    pub(crate) async fn prepare_scoped(
        config: ExecutorConfig,
        policy: HostPolicy,
        mut layout: ExecutorLayout,
        port: &'a dyn ProcessPort,
        cancellation: CancellationToken,
        options: Option<DockerExecutionOptions>,
        runner: RunnerRequirement,
    ) -> Result<Self, ExecutorError> {
        match config {
            ExecutorConfig::Local(config) => {
                if options
                    .as_ref()
                    .is_some_and(DockerExecutionOptions::is_requested)
                {
                    return Err(ExecutorError::DockerOptionsOnLocal);
                }
                if runner == RunnerRequirement::NotRequired {
                    return Ok(Self::Local(LocalExecutor::without_runner(
                        config, policy, layout, port,
                    )));
                }
                layout.runner_executable = resolve_executable(&layout.runner_executable)?;
                LocalExecutor::prepare(config, policy, layout, port, cancellation)
                    .await
                    .map(Self::Local)
            }
            ExecutorConfig::Docker(config) => {
                layout.docker_executable = resolve_executable(&layout.docker_executable)?;
                if runner == RunnerRequirement::NotRequired {
                    return DockerExecutor::prepare_without_runner(
                        config,
                        policy,
                        layout,
                        port,
                        cancellation,
                        options,
                    )
                    .await
                    .map(Self::Docker);
                }
                match options {
                    Some(options) => DockerExecutor::prepare_with_options(
                        config,
                        policy,
                        layout,
                        port,
                        cancellation,
                        options,
                    )
                    .await
                    .map(Self::Docker),
                    None => DockerExecutor::prepare(config, policy, layout, port, cancellation)
                        .await
                        .map(Self::Docker),
                }
            }
        }
    }

    pub fn identity(&self) -> &RunnerIdentity {
        match self {
            Self::Local(context) => context.identity(),
            Self::Docker(context) => context.identity(),
        }
    }

    pub(crate) fn recorded_container_name(&self, id: &ExecutionId) -> Option<String> {
        match self {
            Self::Local(_) => None,
            Self::Docker(context) => context.recorded_container_name(id),
        }
    }

    pub fn docker_identity(&self) -> Option<&DockerIdentity> {
        match self {
            Self::Local(_) => None,
            Self::Docker(context) => context.docker_identity(),
        }
    }

    pub fn map_path(&self, path: &Path) -> Result<Utf8PathBuf, ExecutorError> {
        match self {
            Self::Local(context) => context.map_path(path),
            Self::Docker(context) => context.map_path(path),
        }
    }

    pub fn map_locator(&self, locator: &SeedLocator) -> Result<Utf8PathBuf, ExecutorError> {
        match self {
            Self::Local(context) => context.map_locator(locator),
            Self::Docker(context) => context.map_locator(locator),
        }
    }

    pub async fn run(
        &self,
        command: ExecutorCommand,
        cancellation: CancellationToken,
    ) -> Result<ProcessOutput, ExecutorError> {
        match self {
            Self::Local(context) => context.run(command, cancellation).await,
            Self::Docker(context) => context.run(command, cancellation).await,
        }
    }

    pub(crate) async fn run_runner_maintenance(
        &self,
        mut command: ExecutorCommand,
        code: crate::config::SecretString,
        cancellation: CancellationToken,
    ) -> Result<ProcessOutput, ExecutorError> {
        command.executable = self.identity().executable.clone().unwrap_or_else(|| PathBuf::from("v8-runner"));
        match self {
            Self::Local(context) => context.run_with_code(command, Some(code), cancellation).await,
            Self::Docker(context) => context.run_with_code(command, Some(code), cancellation).await,
        }
    }

    pub(crate) fn uses_modern_runner(&self) -> bool {
        runner_contract(&self.identity().version) == Some(RunnerContract::Modern)
    }

    pub fn runtime_probe(&self) -> &dyn RuntimeProbe {
        self
    }

    pub(crate) fn host_process_port(&self) -> &dyn ProcessPort {
        match self {
            Self::Local(context) => context.port,
            Self::Docker(context) => context.port,
        }
    }

    pub(crate) fn layout(&self) -> &ExecutorLayout {
        match self {
            Self::Local(context) => &context.layout,
            Self::Docker(context) => &context.layout,
        }
    }

    pub fn probe_runner(&self) -> &RunnerIdentity {
        self.identity()
    }
}

#[async_trait]
impl RuntimeProbe for ExecutorContext<'_> {
    async fn runner_version(
        &self,
        _executor: &ExecutorConfig,
        cancellation: CancellationToken,
    ) -> Result<RuntimeVersion, ConfigError> {
        if cancellation.is_cancelled() {
            return Err(ConfigError::Cancelled);
        }
        Ok(RuntimeVersion {
            name: "v8-runner".to_owned(),
            version: self.identity().version.clone(),
        })
    }

    async fn server_ref_exists(
        &self,
        _config: &ServerInfobaseConfig,
        _reference: &str,
        cancellation: CancellationToken,
    ) -> Result<bool, ConfigError> {
        if cancellation.is_cancelled() {
            return Err(ConfigError::Cancelled);
        }
        Err(ConfigError::RuntimeProbe {
            message: "server Ref probing requires the server provider adapter".to_owned(),
        })
    }

    async fn image_path_exists(
        &self,
        _executor: &DockerExecutorConfig,
        path: &Utf8Path,
        cancellation: CancellationToken,
    ) -> Result<bool, ConfigError> {
        let Self::Docker(context) = self else {
            return Err(ConfigError::RuntimeProbe {
                message: "image path probe requires Docker executor".to_owned(),
            });
        };
        context
            .image_path_exists(path, cancellation)
            .await
            .map_err(config_probe_error)
    }
}

fn config_probe_error(error: ExecutorError) -> ConfigError {
    match error {
        ExecutorError::Process(ProcessError::Cancelled) => ConfigError::Cancelled,
        e @ ExecutorError::CleanupAfterFailure { .. } => ConfigError::CleanupUncertain {
            message: e.to_string(),
        },
        error => ConfigError::RuntimeProbe {
            message: error.to_string(),
        },
    }
}

#[derive(Debug, Error)]
pub enum ExecutorError {
    #[error("could not record Docker container ownership for cleanup: {0}")]
    CleanupObservation(String),
    #[error("Docker prepare workspace: {0}")]
    PrepareWorkspace(String),
    #[error("staged Docker continuation requires its original immutable image identity")]
    MissingDockerIdentity,
    #[error("Docker execution options require a Docker executor")]
    DockerOptionsOnLocal,
    #[error("container environment cannot override Docker client control variables (DOCKER_*)")]
    DockerControlEnvironment,
    #[error("Docker context or identity query is unavailable")]
    DockerContextUnavailable,
    #[error("docker context inspect timed out after {seconds} s while verifying the Docker endpoint")]
    DockerEndpointCheckTimeout { seconds: u64 },
    #[error("Docker image differs from the verified image ID")]
    DockerImageMismatch,
    #[error("Docker image {image} is unavailable in context {context}")]
    DockerImageUnavailable { image: String, context: String },
    #[error("Docker context endpoint differs from the verified endpoint")]
    DockerEndpointMismatch,
    #[error(transparent)]
    Process(#[from] ProcessError),
    #[error("executor path is outside configured mounts: {path}")]
    PathNotMapped { path: PathBuf },
    #[error("path is not valid UTF-8: {path}")]
    NonUtf8Path { path: PathBuf },
    #[error("image-scoped path cannot be used with local executor")]
    ImagePathOnLocal,
    #[error("mount source is outside host policy: {path}")]
    MountDenied { path: PathBuf },
    #[error("mount targets overlap: {first} and {second}")]
    OverlappingMountTarget {
        first: Utf8PathBuf,
        second: Utf8PathBuf,
    },
    #[error("container mount target must be an absolute normalized POSIX path: {path}")]
    InvalidContainerPath { path: Utf8PathBuf },
    #[error("invalid or empty Docker image identity")]
    InvalidImageIdentity,
    #[error("invalid runner version envelope: {message}")]
    InvalidVersionEnvelope { message: String },
    #[error("runner probe exited unsuccessfully: {status:?}")]
    RunnerProbeFailed { status: ProcessStatus },
    #[error("Docker container {name} ownership could not be verified")]
    ContainerOwnershipMismatch { name: String },
    #[error("Docker container {name} survived bounded cleanup")]
    ContainerStillPresent { name: String },
    #[error("Docker container {name} cleanup is uncertain (creation may still be in progress)")]
    CleanupUncertain { name: String },
    #[error("{primary}; cleanup failed: {cleanup}")]
    CleanupAfterFailure {
        primary: Box<ExecutorError>,
        cleanup: Box<ExecutorError>,
    },
}

pub(crate) fn parse_version(
    output: &ProcessOutput,
) -> Result<RunnerVersionEnvelope, ExecutorError> {
    if output.status != ProcessStatus::Exited(0) {
        return Err(ExecutorError::RunnerProbeFailed {
            status: output.status,
        });
    }
    let message: Envelope<VersionData> =
        serde_json::from_str(&output.stdout.text).map_err(|error| {
            ExecutorError::InvalidVersionEnvelope {
                message: error.to_string(),
            }
        })?;
    validate_common(&message, RunnerCommand::Version, output.status).map_err(|error| {
        ExecutorError::InvalidVersionEnvelope {
            message: error.to_string(),
        }
    })?;
    if !message.ok || message.error.is_some() || message.data.name != "v8-runner" {
        return Err(ExecutorError::InvalidVersionEnvelope {
            message: "unexpected unsuccessful runner identity".to_owned(),
        });
    }
    let version = Version::parse(&message.data.version).map_err(|error| {
        ExecutorError::InvalidVersionEnvelope {
            message: error.to_string(),
        }
    })?;
    if !supports_runner_version(&version) {
        return Err(ExecutorError::InvalidVersionEnvelope {
            message: format!(
                "unsupported v8-runner version {version}; supported versions: {SUPPORTED_RUNNER_VERSIONS}"
            ),
        });
    }
    Ok(RunnerVersionEnvelope {
        name: message.data.name,
        version,
    })
}

pub(crate) fn process_request(
    executable: PathBuf,
    args: Vec<OsString>,
    cwd: PathBuf,
    env: BTreeMap<OsString, OsString>,
    timeout: Duration,
    sensitivity: ProcessSensitivity,
) -> ProcessRequest {
    ProcessRequest {
        executable,
        args,
        cwd,
        env,
        timeout,
        sensitivity,
        log: None,
    }
}

pub(crate) fn actual_process_log(
    mut log: Option<crate::process::ProcessLogContext>,
    process_id: impl Into<String>,
    executable: &Path,
    args: &[OsString],
) -> Option<crate::process::ProcessLogContext> {
    if let Some(context) = &mut log {
        context.process_id = process_id.into();
        context.command = std::iter::once(executable.as_os_str())
            .chain(args.iter().map(OsString::as_os_str))
            .map(|part| part.to_string_lossy())
            .collect::<Vec<_>>()
            .join(" ");
    }
    log
}

pub(crate) fn filtered_env(
    configured: &BTreeMap<String, crate::config::SecretString>,
    policy: &HostPolicy,
) -> BTreeMap<OsString, OsString> {
    configured
        .iter()
        .filter(|(name, _)| policy.allowed_env.contains(*name))
        .map(|(name, value)| (OsString::from(name), OsString::from(value.expose_secret())))
        .collect()
}

pub(crate) fn merge_filtered_env(
    mut base: BTreeMap<OsString, OsString>,
    requested: BTreeMap<OsString, OsString>,
    policy: &HostPolicy,
) -> BTreeMap<OsString, OsString> {
    base.extend(requested.into_iter().filter(|(name, _)| {
        name.to_str()
            .is_some_and(|name| policy.allowed_env.contains(name))
    }));
    base
}

pub(crate) fn with_env_redactions(
    sensitivity: ProcessSensitivity,
    configured: &BTreeMap<String, crate::config::SecretString>,
    requested: &BTreeMap<OsString, OsString>,
    policy: &HostPolicy,
) -> ProcessSensitivity {
    let (mut redactions, sensitive) = match sensitivity {
        ProcessSensitivity::Normal(redactions) => (redactions, false),
        ProcessSensitivity::Sensitive(redactions) => (redactions, true),
    };
    for (name, value) in configured {
        if policy.allowed_env.contains(name) {
            redactions.insert(value.clone());
        }
    }
    for (name, value) in requested {
        if name
            .to_str()
            .is_some_and(|name| policy.allowed_env.contains(name))
        {
            redactions.insert(crate::config::SecretString::new(
                value.to_string_lossy().into_owned(),
            ));
        }
    }
    if sensitive {
        ProcessSensitivity::sensitive(redactions)
    } else {
        ProcessSensitivity::normal(redactions)
    }
}

pub(crate) fn canonical(path: &Path) -> Result<PathBuf, ExecutorError> {
    let mut ancestor = path;
    let mut tail = Vec::new();
    while !ancestor.exists() {
        let name = ancestor
            .file_name()
            .ok_or_else(|| ExecutorError::PathNotMapped {
                path: path.to_path_buf(),
            })?;
        tail.push(name.to_owned());
        ancestor = ancestor
            .parent()
            .ok_or_else(|| ExecutorError::PathNotMapped {
                path: path.to_path_buf(),
            })?;
    }
    let mut resolved = ancestor
        .canonicalize()
        .map_err(|_| ExecutorError::PathNotMapped {
            path: path.to_path_buf(),
        })?;
    for component in tail.into_iter().rev() {
        resolved.push(component);
    }
    Ok(resolved)
}

pub(crate) fn utf8(path: PathBuf) -> Result<Utf8PathBuf, ExecutorError> {
    Utf8PathBuf::from_path_buf(path).map_err(|path| ExecutorError::NonUtf8Path { path })
}

pub(crate) fn sanitize(value: &str) -> String {
    let value: String = value
        .chars()
        .map(|character| {
            if character.is_ascii_alphanumeric() || matches!(character, '-' | '_') {
                character.to_ascii_lowercase()
            } else {
                '-'
            }
        })
        .collect();
    value.trim_matches('-').chars().take(32).collect::<String>()
}
