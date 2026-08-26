pub mod cli;
mod composition;
pub mod config;
pub mod domain;
pub mod executor;
pub mod infobase;
pub mod integrations;
pub mod metrics;
pub mod planner;
pub mod process;
pub mod progress;
pub mod run_store;
pub mod runner;
pub mod scheduler;
pub mod steps;

use cli::{Cli, Command};
use config::{
    EnvError, EnvSource, HostPolicy, Selection, load_config, resolve_config, validate_static,
};
use domain::AppExitCode;
use executor::{ExecutorContext, ExecutorLayout};
use planner::Planner;
use process::{ProcessError, SystemProcessPort};
use progress::{ProgressLevel, ProgressReporter, format_duration};
use run_store::RunStore;
use scheduler::Scheduler;
use std::error::Error;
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
    let profile = match &cli.command {
        Command::Validate { profile }
        | Command::Plan { profile, .. }
        | Command::Run { profile, .. } => profile.clone(),
    };
    let raw = load_config(&cli.config, &ProcessEnv).map_err(config_error)?;
    let policy = load_policy(cli.policy.as_deref())?;
    let config = resolve_config(raw, Selection { profile }, &policy).map_err(config_error)?;
    validate_static(&config).map_err(config_error)?;

    match cli.command {
        Command::Plan { pipeline, .. } => {
            let pipeline = resolve_pipeline(&config, Some(pipeline))?;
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
            let validation_root = ValidationRoot::create()?;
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
                    run_root: validation_root.path().to_path_buf(),
                    docker_executable: executable_from_env("V8_CI_DOCKER", "docker"),
                    runner_executable: executable_from_env("V8_CI_RUNNER", "v8-runner"),
                    run_id: "validate".to_owned(),
                },
                &process,
                cancellation.clone(),
            )
            .await
            .map_err(|error| AppError::Unavailable(error.to_string()))?;
            composition::validate_runtime(&config, &context, cancellation)
                .await
                .map_err(config_error)?;
            Ok(AppExitCode::Success)
        }
        Command::Run {
            pipeline,
            keep_failed_infobase,
            ..
        } => {
            let pipeline = resolve_pipeline(&config, pipeline)?;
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

struct ValidationRoot(std::path::PathBuf);

impl ValidationRoot {
    fn create() -> Result<Self, AppError> {
        let path = std::env::temp_dir().join(format!("v8-ci-validate-{}", uuid::Uuid::new_v4()));
        std::fs::create_dir(&path).map_err(|error| {
            AppError::Unavailable(format!("cannot create private validation root: {error}"))
        })?;
        Ok(Self(path))
    }

    fn path(&self) -> &std::path::Path {
        &self.0
    }
}

impl Drop for ValidationRoot {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.0);
    }
}

fn resolve_pipeline(
    config: &config::ResolvedConfig,
    requested: Option<String>,
) -> Result<String, AppError> {
    match requested.or_else(|| config.default_pipeline.clone()) {
        Some(pipeline) if config.pipeline(&pipeline).is_some() => Ok(pipeline),
        Some(pipeline) => Err(AppError::Config(format!(
            "pipeline {pipeline} does not exist"
        ))),
        None => Err(AppError::Config(
            "no pipeline was selected and no default_pipeline is configured".to_owned(),
        )),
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
    let run_id = store
        .root()
        .file_name()
        .and_then(|value| value.to_str())
        .unwrap_or("run")
        .to_owned();
    let progress = ProgressReporter::stderr(config.redactions.clone());
    let started = std::time::Instant::now();
    progress.emit(
        ProgressLevel::Info,
        format!(
            "Run started: {run_id}; version={}; profile={}",
            env!("CARGO_PKG_VERSION"),
            config.selected_profile.as_deref().unwrap_or("default")
        ),
    );
    store
        .write_profile(config.selected_profile.as_deref())
        .map_err(|error| AppError::Unavailable(error.to_string()))?;
    let result = async {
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
                run_id: run_id.clone(),
            },
            &process,
            cancellation.clone(),
        )
        .await
        {
            Ok(context) => context,
            Err(executor::ExecutorError::Process(ProcessError::Cancelled)) => {
                let _ = store.record_error(
                    None,
                    "preflight.cancelled",
                    "pipeline cancellation requested during executor preflight",
                );
                progress.emit(
                    ProgressLevel::Error,
                    "Preflight failed: cancellation requested",
                );
                return Err(AppError::Cancelled(
                    "pipeline cancellation requested".to_owned(),
                ));
            }
            Err(error) => {
                let message = error.to_string();
                progress.emit(
                    ProgressLevel::Error,
                    "Preflight failed: executor unavailable",
                );
                store
                    .record_error(None, "preflight.executor", &message)
                    .map_err(|audit| AppError::Unavailable(audit.to_string()))?;
                return Err(AppError::Unavailable(message));
            }
        };
        store
            .write_runner_identity(context.identity())
            .map_err(|error| AppError::Unavailable(error.to_string()))?;
        if let Err(error) =
            composition::validate_runtime(config, &context, cancellation.clone()).await
        {
            let message = error.to_string();
            progress.emit(ProgressLevel::Error, "Preflight failed: runtime validation");
            store
                .record_error(None, "preflight.runtime", &message)
                .map_err(|audit| AppError::Unavailable(audit.to_string()))?;
            return Err(config_error(error));
        }
        let plan = match Planner::build(config, pipeline) {
            Ok(plan) => plan,
            Err(error) => {
                let message = error.to_string();
                store
                    .record_error(None, "planner.build", &message)
                    .map_err(|audit| AppError::Unavailable(audit.to_string()))?;
                return Err(AppError::Config(message));
            }
        };
        let mut executor =
            match composition::PipelineStepExecutor::new(config, &context, run_id.clone()) {
                Ok(executor) => executor,
                Err(error) => {
                    let message = error.to_string();
                    store
                        .record_error(None, "composition.initialize", &message)
                        .map_err(|audit| AppError::Unavailable(audit.to_string()))?;
                    return Err(AppError::Unavailable(message));
                }
            };
        let summary = match Scheduler::new_with_progress(&mut store, cancellation, progress.clone())
            .run_serial(&plan, &mut executor)
            .await
        {
            Ok(summary) => summary,
            Err(error) => {
                let message = error.to_string();
                progress.emit(ProgressLevel::Error, "Scheduler failed");
                store
                    .record_error(None, "scheduler.run", &message)
                    .map_err(|audit| AppError::Unavailable(audit.to_string()))?;
                return Err(AppError::Unavailable(message));
            }
        };
        if let Err(error) = write_summary(&store, &summary) {
            let message = error.to_string();
            progress.emit(ProgressLevel::Error, "Finalization failed: summary write");
            store
                .record_error(None, "summary.write", &message)
                .map_err(|audit| AppError::Unavailable(audit.to_string()))?;
            return Err(AppError::Unavailable(message));
        }
        Ok(summary.exit_code())
    }
    .await;

    progress.emit(ProgressLevel::Info, "Finalization started");
    let completed = finish_pipeline(&mut store, result, keep_failed_infobase);
    if completed.is_ok() {
        progress.emit(ProgressLevel::Info, "Finalization completed");
    } else {
        progress.emit(ProgressLevel::Error, "Finalization failed");
    }
    let exit = completed
        .as_ref()
        .map_or_else(|error| error.exit_code(), |code| *code);
    progress.emit(
        if completed.is_ok() {
            ProgressLevel::Info
        } else {
            ProgressLevel::Error
        },
        format!(
            "Run completed: {run_id}; exit={}; duration={}",
            serde_json::to_string(&exit)
                .unwrap_or_else(|_| "infra".to_owned())
                .trim_matches('"'),
            format_duration(started.elapsed())
        ),
    );
    if let Ok(exit) = &completed {
        println!("{}", serde_json::json!({ "run_id": run_id, "exit": exit }));
    }
    completed
}

fn finish_pipeline(
    store: &mut RunStore,
    result: Result<AppExitCode, AppError>,
    keep_failed_infobase: bool,
) -> Result<AppExitCode, AppError> {
    let requested = result
        .as_ref()
        .map_or_else(AppError::exit_code, |code| *code);
    match store.finish(requested, keep_failed_infobase) {
        Ok(actual) if actual == requested => result,
        Ok(actual) => match result {
            Ok(_) => Ok(actual),
            Err(original) => Err(AppError::Unavailable(format!(
                "{original}; run finalization changed exit to {actual:?}"
            ))),
        },
        Err(finish_error) => {
            let _ = store.record_error(None, "finalization.finish", &finish_error.to_string());
            match result {
                Ok(_) => Err(AppError::Unavailable(format!(
                    "run finalization failed: {finish_error}"
                ))),
                Err(original) => Err(AppError::Unavailable(format!(
                    "{original}; run finalization failed: {finish_error}"
                ))),
            }
        }
    }
}

fn write_summary(store: &RunStore, summary: &scheduler::RunSummary) -> std::io::Result<()> {
    let results = store.root().join("results");
    std::fs::create_dir_all(&results)?;
    std::fs::write(
        results.join("summary.json"),
        serde_json::to_vec_pretty(&store.summary_value(summary.exit_code()))?,
    )?;
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn finalization_failure_is_infra_without_losing_original_error() {
        let temp = tempfile::tempdir().expect("build root");
        let mut store = RunStore::create(
            temp.path(),
            config::RedactionSet::from_secrets([config::SecretString::new("final-secret")]),
        )
        .expect("run store");
        store
            .finish(AppExitCode::Success, false)
            .expect("pre-finish store");

        let error = finish_pipeline(
            &mut store,
            Err(AppError::Config(
                "original configuration error final-secret".to_owned(),
            )),
            false,
        )
        .expect_err("second finish must fail");

        assert_eq!(error.exit_code(), AppExitCode::Infra);
        assert!(error.to_string().contains("original configuration error"));
        assert!(error.to_string().contains("run finalization failed"));
        let record: serde_json::Value = serde_json::from_slice(
            &std::fs::read(store.root().join("run.json")).expect("run record"),
        )
        .expect("run record JSON");
        assert_eq!(
            record["errors"].as_array().unwrap().last().unwrap()["code"],
            "finalization.finish"
        );
        assert!(!record.to_string().contains("final-secret"));
    }
}
