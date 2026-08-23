pub mod cli;
pub mod config;
pub mod domain;
pub mod executor;
pub mod infobase;
pub mod integrations;
pub mod metrics;
pub mod planner;
pub mod process;
pub mod run_store;
pub mod runner;
pub mod scheduler;
pub mod steps;

use async_trait::async_trait;
use cli::{Cli, Command};
use config::{
    load_config, resolve_config, validate_static, EnvError, EnvSource, HostPolicy, InfobaseConfig,
    InfobaseSource, SeedLocator, Selection, StepKind,
};
use domain::AppExitCode;
use executor::{ExecutionId, ExecutorCommand, ExecutorContext, ExecutorLayout};
use planner::Planner;
use process::{ProcessError, ProcessSensitivity, ProcessStatus, SystemProcessPort};
use run_store::{DatabasePayloadKind, RunStore};
use scheduler::{Scheduler, StepExecutionOutcome, StepExecutor};
use std::collections::BTreeMap;
use std::error::Error;
use std::ffi::OsString;
use std::fmt::{self, Display, Formatter};

#[derive(Debug)]
pub enum AppError {
    Config(String),
    Unavailable(String),
    Cancelled(String),
}

impl AppError {
    pub const fn exit_code(&self) -> AppExitCode {
        match self {
            Self::Config(_) => AppExitCode::Config,
            Self::Unavailable(_) => AppExitCode::Infra,
            Self::Cancelled(_) => AppExitCode::Cancelled,
        }
    }
}

impl Display for AppError {
    fn fmt(&self, formatter: &mut Formatter<'_>) -> fmt::Result {
        match self {
            Self::Config(message) | Self::Unavailable(message) | Self::Cancelled(message) => {
                formatter.write_str(message)
            }
        }
    }
}

impl Error for AppError {}

pub async fn run_cli(cli: Cli) -> Result<AppExitCode, AppError> {
    run_cli_with_cancellation(cli, tokio_util::sync::CancellationToken::new()).await
}

pub async fn run_cli_with_cancellation(
    cli: Cli,
    cancellation: tokio_util::sync::CancellationToken,
) -> Result<AppExitCode, AppError> {
    let (profile, requested_pipeline) = match &cli.command {
        Command::Validate { profile } => (profile.clone(), None),
        Command::Plan { pipeline, profile } => (profile.clone(), Some(pipeline.clone())),
        Command::Run {
            pipeline, profile, ..
        } => (profile.clone(), pipeline.clone()),
    };
    let raw = load_config(&cli.config, &ProcessEnv).map_err(config_error)?;
    let policy = load_policy(cli.policy.as_deref())?;
    let config = resolve_config(raw, Selection { profile }, &policy).map_err(config_error)?;
    validate_static(&config).map_err(config_error)?;
    let pipeline = match requested_pipeline.or_else(|| config.default_pipeline.clone()) {
        Some(pipeline) if config.pipeline(&pipeline).is_some() => pipeline,
        Some(pipeline) => {
            return Err(AppError::Config(format!(
                "pipeline {pipeline} does not exist"
            )))
        }
        None => {
            return Err(AppError::Config(
                "no pipeline was selected and no default_pipeline is configured".to_owned(),
            ))
        }
    };

    match cli.command {
        Command::Plan { .. } => {
            let plan = Planner::build(&config, &pipeline)
                .map_err(|error| AppError::Config(error.to_string()))?;
            println!(
                "{}",
                serde_json::to_string_pretty(&plan)
                    .map_err(|error| AppError::Unavailable(error.to_string()))?
            );
            Ok(AppExitCode::Success)
        }
        Command::Validate { .. } => {
            let process = SystemProcessPort::new();
            let project_root = config
                .project
                .parent()
                .unwrap_or_else(|| std::path::Path::new("."))
                .to_path_buf();
            let context = ExecutorContext::prepare(
                config.executor.clone(),
                config.policy.clone(),
                ExecutorLayout {
                    project_root: project_root.clone(),
                    run_root: project_root,
                    docker_executable: executable_from_env("V8_CI_DOCKER", "docker"),
                    runner_executable: executable_from_env("V8_CI_RUNNER", "v8-runner"),
                    run_id: "validate".to_owned(),
                },
                &process,
                cancellation.clone(),
            )
            .await
            .map_err(|error| AppError::Unavailable(error.to_string()))?;
            config::validate_runtime(&config, context.runtime_probe(), cancellation)
                .await
                .map_err(config_error)?;
            Ok(AppExitCode::Success)
        }
        Command::Run {
            keep_failed_infobase,
            ..
        } => {
            run_pipeline(
                &cli.config,
                &config,
                &pipeline,
                keep_failed_infobase,
                cancellation,
            )
            .await
        }
    }
}

#[derive(Clone, Copy)]
struct ProcessEnv;

impl EnvSource for ProcessEnv {
    fn get(&self, name: &str) -> Result<Option<String>, EnvError> {
        match std::env::var(name) {
            Ok(value) => Ok(Some(value)),
            Err(std::env::VarError::NotPresent) => Ok(None),
            Err(error) => Err(EnvError::new(error.to_string())),
        }
    }

    fn clone_box(&self) -> Box<dyn EnvSource> {
        Box::new(*self)
    }
}

fn load_policy(path: Option<&std::path::Path>) -> Result<HostPolicy, AppError> {
    match path {
        None => Ok(HostPolicy::deny_all()),
        Some(path) => {
            let text = std::fs::read_to_string(path).map_err(|error| {
                AppError::Config(format!(
                    "cannot read host policy {}: {error}",
                    path.display()
                ))
            })?;
            let raw: RawHostPolicy = serde_yaml::from_str(&text)
                .map_err(|error| AppError::Config(format!("invalid host policy: {error}")))?;
            let base = path.parent().unwrap_or_else(|| std::path::Path::new("."));
            let trusted_endpoint_origins = raw
                .trusted_endpoint_origins
                .into_iter()
                .map(|value| {
                    url::Url::parse(&value).map_err(|error| {
                        AppError::Config(format!("invalid trusted endpoint origin: {error}"))
                    })
                })
                .collect::<Result<_, _>>()?;
            Ok(HostPolicy {
                allowed_env: raw.allowed_env,
                mount_roots: raw
                    .mount_roots
                    .into_iter()
                    .map(|root| {
                        if root.is_absolute() {
                            root
                        } else {
                            base.join(root)
                        }
                    })
                    .collect(),
                trusted_endpoint_origins,
                trusted_pipeline: raw.trusted_pipeline,
                approved_shared_lock_roots: raw
                    .approved_shared_lock_roots
                    .into_iter()
                    .map(|root| {
                        if root.is_absolute() {
                            root
                        } else {
                            base.join(root)
                        }
                    })
                    .collect(),
            })
        }
    }
}

#[derive(serde::Deserialize)]
#[serde(deny_unknown_fields)]
struct RawHostPolicy {
    #[serde(default)]
    allowed_env: std::collections::BTreeSet<String>,
    #[serde(default)]
    mount_roots: Vec<std::path::PathBuf>,
    #[serde(default)]
    trusted_endpoint_origins: Vec<String>,
    #[serde(default)]
    trusted_pipeline: bool,
    #[serde(default)]
    approved_shared_lock_roots: std::collections::BTreeSet<std::path::PathBuf>,
}

fn config_error(error: config::ConfigError) -> AppError {
    match error {
        config::ConfigError::Cancelled => AppError::Cancelled(error.to_string()),
        config::ConfigError::RuntimeProbe { .. }
        | config::ConfigError::RuntimePathMissing { .. }
        | config::ConfigError::ServerRefMissing { .. } => AppError::Unavailable(error.to_string()),
        _ => AppError::Config(error.to_string()),
    }
}

fn executable_from_env(name: &str, fallback: &str) -> std::path::PathBuf {
    std::env::var_os(name)
        .map(std::path::PathBuf::from)
        .unwrap_or_else(|| std::path::PathBuf::from(fallback))
}

async fn run_pipeline(
    config_path: &std::path::Path,
    config: &config::ResolvedConfig,
    pipeline: &str,
    keep_failed_infobase: bool,
    cancellation: tokio_util::sync::CancellationToken,
) -> Result<AppExitCode, AppError> {
    let build_root = config_path
        .parent()
        .unwrap_or_else(|| std::path::Path::new("."))
        .join("build");
    let mut store = RunStore::create(&build_root, config.redactions.clone())
        .map_err(|error| AppError::Unavailable(error.to_string()))?;
    prepare_file_seed(&mut store, &config.infobase)?;
    let process = SystemProcessPort::new();
    let project_root = config
        .project
        .parent()
        .unwrap_or_else(|| std::path::Path::new("."))
        .to_path_buf();
    let context = match ExecutorContext::prepare(
        config.executor.clone(),
        config.policy.clone(),
        ExecutorLayout {
            project_root: project_root.clone(),
            run_root: store.root().to_path_buf(),
            docker_executable: executable_from_env("V8_CI_DOCKER", "docker"),
            runner_executable: executable_from_env("V8_CI_RUNNER", "v8-runner"),
            run_id: store
                .root()
                .file_name()
                .and_then(|value| value.to_str())
                .unwrap_or("run")
                .to_owned(),
        },
        &process,
        cancellation.clone(),
    )
    .await
    {
        Ok(context) => context,
        Err(executor::ExecutorError::Process(ProcessError::Cancelled)) => {
            let _ = store.finish(AppExitCode::Cancelled, false);
            return Err(AppError::Cancelled(
                "pipeline cancellation requested".to_owned(),
            ));
        }
        Err(error) => {
            let _ = store.finish(AppExitCode::Infra, keep_failed_infobase);
            return Err(AppError::Unavailable(error.to_string()));
        }
    };
    config::validate_runtime(config, context.runtime_probe(), cancellation.clone())
        .await
        .map_err(config_error)?;
    let plan =
        Planner::build(config, pipeline).map_err(|error| AppError::Config(error.to_string()))?;
    let executor = LocalPipelineExecutor {
        context: &context,
        project_root,
        run_root: store.root().to_path_buf(),
        redactions: config.redactions.clone(),
    };
    let summary = Scheduler::new(&mut store, cancellation)
        .run(&plan, &executor, 1)
        .await
        .map_err(|error| AppError::Unavailable(error.to_string()))?;
    remove_step_databases(store.root())
        .map_err(|error| AppError::Unavailable(error.to_string()))?;
    write_summary(store.root(), &summary, config)
        .map_err(|error| AppError::Unavailable(error.to_string()))?;
    store
        .finish(summary.exit_code(), keep_failed_infobase)
        .map_err(|error| AppError::Unavailable(error.to_string()))
}

fn prepare_file_seed(store: &mut RunStore, infobase: &InfobaseConfig) -> Result<(), AppError> {
    let InfobaseConfig::File(file) = infobase else {
        return Err(AppError::Unavailable(
            "server execution requires the opt-in server runtime".to_owned(),
        ));
    };
    let (source, relative, kind) = match &file.seed {
        InfobaseSource::Empty => (
            None,
            "prepared/1Cv8.1CD",
            DatabasePayloadKind::PreparedOneCd,
        ),
        InfobaseSource::File1Cd(SeedLocator::Host(path)) => (
            Some(path.as_path()),
            "prepared/1Cv8.1CD",
            DatabasePayloadKind::PreparedOneCd,
        ),
        InfobaseSource::DumpDt(SeedLocator::Host(path)) => (
            Some(path.as_path()),
            "prepared/prepared.dt",
            DatabasePayloadKind::PreparedDump,
        ),
        InfobaseSource::File1Cd(SeedLocator::Image(_))
        | InfobaseSource::DumpDt(SeedLocator::Image(_)) => {
            return Err(AppError::Unavailable(
                "image-scoped seeds require the Docker provider runtime".to_owned(),
            ))
        }
    };
    let destination = store.root().join(relative);
    std::fs::create_dir_all(destination.parent().unwrap_or_else(|| store.root()))
        .map_err(|error| AppError::Unavailable(error.to_string()))?;
    match source {
        Some(source) => {
            std::fs::copy(source, &destination)
                .map_err(|error| AppError::Unavailable(error.to_string()))?;
        }
        None => std::fs::write(&destination, [])
            .map_err(|error| AppError::Unavailable(error.to_string()))?,
    }
    store
        .register_infobase(kind, &destination)
        .map_err(|error| AppError::Unavailable(error.to_string()))?;
    Ok(())
}

struct LocalPipelineExecutor<'executor, 'context> {
    context: &'executor ExecutorContext<'context>,
    project_root: std::path::PathBuf,
    run_root: std::path::PathBuf,
    redactions: config::RedactionSet,
}

#[async_trait]
impl StepExecutor for LocalPipelineExecutor<'_, '_> {
    async fn execute(
        &self,
        node: &domain::PlanNode,
        cancellation: tokio_util::sync::CancellationToken,
    ) -> StepExecutionOutcome {
        if cancellation.is_cancelled() {
            return StepExecutionOutcome::Cancelled;
        }
        if node.payload().built_in_kind() == Some(StepKind::Prepare) {
            return StepExecutionOutcome::Succeeded;
        }
        if matches!(
            node.payload().built_in_kind(),
            Some(StepKind::ReportPublish | StepKind::NotifySend)
        ) {
            return StepExecutionOutcome::Succeeded;
        }
        if matches!(
            node.payload().built_in_kind(),
            Some(StepKind::Yaxunit | StepKind::Va)
        ) && materialize_test_database(&self.run_root, node.id().as_str()).is_err()
        {
            return StepExecutionOutcome::InfraFailed;
        }
        let executable = self
            .context
            .identity()
            .executable
            .clone()
            .unwrap_or_else(|| executable_from_env("V8_CI_RUNNER", "v8-runner"));
        let result = self
            .context
            .run(
                ExecutorCommand {
                    executable,
                    args: vec![OsString::from(node.id().as_str())],
                    cwd: self.project_root.clone(),
                    env: BTreeMap::new(),
                    timeout: std::time::Duration::from_secs(300),
                    sensitivity: ProcessSensitivity::normal(self.redactions.clone()),
                    id: ExecutionId::new(node.id().as_str(), 0),
                },
                cancellation,
            )
            .await;
        match result {
            Ok(output) if output.status == ProcessStatus::Exited(0) => {
                StepExecutionOutcome::Succeeded
            }
            Ok(output)
                if output.status == ProcessStatus::Exited(1)
                    && node
                        .payload()
                        .built_in_kind()
                        .is_some_and(StepKind::is_test) =>
            {
                StepExecutionOutcome::TestFailed
            }
            Err(executor::ExecutorError::Process(ProcessError::Cancelled)) => {
                StepExecutionOutcome::Cancelled
            }
            Ok(_) | Err(_) => StepExecutionOutcome::InfraFailed,
        }
    }
}

fn materialize_test_database(root: &std::path::Path, id: &str) -> std::io::Result<()> {
    let source = root.join("prepared/1Cv8.1CD");
    if !source.exists() {
        return Ok(());
    }
    let safe = id.replace('.', "-");
    let destination = root.join("steps").join(safe).join("infobase/1Cv8.1CD");
    std::fs::create_dir_all(destination.parent().unwrap_or(root))?;
    std::fs::copy(source, destination)?;
    Ok(())
}

fn remove_step_databases(root: &std::path::Path) -> std::io::Result<()> {
    let steps = root.join("steps");
    if !steps.exists() {
        return Ok(());
    }
    for entry in std::fs::read_dir(steps)? {
        let infobase = entry?.path().join("infobase");
        if infobase.exists() {
            std::fs::remove_dir_all(infobase)?;
        }
    }
    Ok(())
}

fn write_summary(
    root: &std::path::Path,
    summary: &scheduler::RunSummary,
    config: &config::ResolvedConfig,
) -> std::io::Result<()> {
    let results = root.join("results");
    std::fs::create_dir_all(&results)?;
    std::fs::write(
        results.join("summary.json"),
        format!("{{\"exit\":\"{:?}\"}}", summary.exit_code()),
    )?;
    let mut modes = Vec::new();
    if let Some(allure) = &config.allure {
        modes.push(("allure", allure.publish_mode));
    }
    if let Some(gitflic) = &config.gitflic {
        modes.push(("gitflic", gitflic.publish_mode));
    }
    if let Some(telegram) = &config.telegram {
        modes.push(("telegram", telegram.publish_mode));
    }
    if !modes.is_empty() {
        let evidence = modes
            .into_iter()
            .map(|(name, mode)| format!("\"{name}\":\"{}\"", publish_mode_name(mode)))
            .collect::<Vec<_>>()
            .join(",");
        std::fs::write(
            results.join("publication-evidence.json"),
            format!("{{{evidence}}}"),
        )?;
    }
    Ok(())
}

fn publish_mode_name(mode: config::PublishMode) -> &'static str {
    match mode {
        config::PublishMode::Disabled => "disabled",
        config::PublishMode::DryRun => "dry-run",
        config::PublishMode::Live => "live",
    }
}
