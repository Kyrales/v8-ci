pub mod ci_context;
pub mod clean_report;
mod cleanup_recovery;
pub mod cli;
mod composition;
pub mod config;
pub mod continuation;
pub mod diagnostics;
mod va_diagnostics;
pub mod domain;
pub mod executor;
pub mod gui_preflight;
pub mod gui_protocol;
pub mod infobase;
pub mod integrations;
pub mod metrics;
pub mod planner;
pub mod process;
pub mod progress;
pub mod run_store;
pub mod runner;
pub mod scheduler;
pub mod stage_log;
pub mod steps;
mod user_storage;

use cli::{CiContextSource, Cli, Command, SegmentBoundary};
use config::{
    EnvError, EnvSource, HostPolicy, Selection, load_config, resolve_config, validate_static,
};
use domain::AppExitCode;
use executor::{ExecutorContext, ExecutorLayout};
use planner::Planner;
use process::{ProcessError, SystemProcessPort};
use progress::{ProgressLevel, ProgressReporter, format_duration};
use run_store::{CleanReport, RunStore};
use scheduler::Scheduler;
use std::error::Error;
use std::fmt::{self, Display, Formatter};

const ABANDONED_RUN_RETENTION: std::time::Duration = std::time::Duration::from_secs(24 * 60 * 60);

pub(crate) fn emit_selection_banner(profile: Option<&str>, pipeline: Option<&str>) {
    eprintln!(
        "v8-ci version {}, profile {}, pipeline {}",
        env!("CARGO_PKG_VERSION"),
        profile.unwrap_or("default"),
        pipeline.unwrap_or("none")
    );
}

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
    // Clap propagates global values after subcommand conflict checks.
    if matches!(cli.command, Command::Clean { json: true, .. })
        && (cli.gui_events || cli.gui_control)
    {
        return Err(AppError::Config(
            "clean --json conflicts with --gui-events and --gui-control".into(),
        ));
    }
    let events = cli.gui_events;
    gui_protocol::invocation(events, async move {
        if cli.gui_control
            && matches!(
                cli.command,
                Command::Validate { .. }
                    | Command::Run { .. }
                    | Command::Continue { .. }
                    | Command::Cleanup { .. }
            )
        {
            gui_protocol::spawn_stdin_control(cancellation.clone())
                .map_err(|_| AppError::Unavailable("cannot start GUI control channel".into()))?;
        }
        // Keep the large composition future on the heap: the event scope
        // must not multiply its stack footprint on Windows' small main stack.
        Box::pin(run_cli_inner(cli, cancellation)).await
    })
    .await
}

fn executor_bootstrap_error(error: executor::ExecutorError) -> AppError {
    match error {
        executor::ExecutorError::Process(ProcessError::Cancelled) => {
            AppError::Cancelled("executor preparation cancellation requested".into())
        }
        other => AppError::Unavailable(other.to_string()),
    }
}

async fn run_cli_inner(
    cli: Cli,
    cancellation: tokio_util::sync::CancellationToken,
) -> Result<AppExitCode, AppError> {
    if cancellation.is_cancelled() {
        return Err(AppError::Cancelled(
            "invocation cancellation requested".into(),
        ));
    }
    if matches!(cli.command, Command::AllureCheck) {
        return integrations::allure::check_connection(cancellation).await;
    }
    let docker_options = cli.docker_options();
    if cli.execution_image.is_some()
        && !matches!(
            cli.command,
            Command::Run { .. } | Command::Validate { .. } | Command::Plan { .. }
        )
    {
        return Err(AppError::Config(
            "execution-image is only supported for fresh run, validate and plan".into(),
        ));
    }
    let sonar_options = cli.sonar_options();
    let managed_sonar_image = cli.managed_sonar_image().map_err(AppError::Config)?;
    let draft_plan = matches!(&cli.command, Command::Plan { draft_stdin: true, .. });
    if draft_plan && (managed_sonar_image.is_some() || cli.gui_control || cli.gui_events) {
        return Err(AppError::Config(
            "--draft-stdin is only supported for offline planning without GUI protocol flags or a managed scanner".into(),
        ));
    }
    if matches!(cli.command, Command::Run { .. }) {
        clear_gitlab_sonar_reports_before_run(&cli.config)?;
    }
    let policy = load_policy(cli.policy.as_deref())?;
    if let Command::Validate {
        staged: true,
        through,
        before,
        profile,
        pipeline,
        context,
        ci_context,
        handoff_in,
        handoff_out,
        ..
    } = &cli.command
    {
        let boundary = SegmentBoundary::from_options(through.as_deref(), before.as_deref())
            .ok_or_else(|| {
                AppError::Config("staged validation requires a segment boundary".into())
            })?;
        let (context, _) = resolve_ci_context(context.as_deref(), *ci_context)?;
        gui_preflight::validate_staged(
            gui_preflight::StagedPreflightRequest {
                config_path: cli.config.clone(),
                execution_image: cli.execution_image.clone(),
                policy_path: cli.policy.clone(),
                profile: profile.clone(),
                pipeline: pipeline.clone(),
                context: None,
                ci_context: Some(context),
                boundary,
                handoff_in: handoff_in.clone(),
                handoff_out: handoff_out.clone(),
                docker_context: docker_options.context,
                expected_image_id: docker_options.expected_image_id,
                expected_endpoint: docker_options.expected_endpoint,
                sonar_options: Some(sonar_options),
            },
            &SystemProcessPort::new(),
            cancellation,
        )
        .await?;
        eprintln!("[v8-ci] [INFO] Validation: staged preflight passed");
        return Ok(AppExitCode::Success);
    }
    if let Command::Cleanup {
        run_id,
        root_id,
        local,
        ..
    } = &cli.command
    {
        if *local {
            return cleanup_local_workspace(
                &cli.config,
                &policy,
                run_id,
                &docker_options,
                cancellation,
            )
            .await;
        }
        return cleanup_managed_run(
            &policy,
            run_id,
            root_id.as_deref(),
            &docker_options,
            cancellation,
        )
        .await;
    }
    if let Command::Clean {
        run_id,
        local,
        json,
        older_than,
        root_id,
        dry_run,
    } = &cli.command
    {
        return clean_state(
            &cli.config,
            &policy,
            CleanCommandOptions {
                older_than: *older_than,
                root_id: root_id.clone(),
                run_id: run_id.clone(),
                local: *local,
                dry_run: *dry_run,
                json: *json,
            },
        );
    }
    if let Command::AllureProjectJournal { project, action } = &cli.command {
        let result = integrations::allure::project_journal(&policy, project, action, &cancellation)
            .await
            .map_err(cleanup_recovery::unavailable)?;
        if let Some(result) = result {
            emit_plan_json(&result)?;
        }
        return Ok(AppExitCode::Success);
    }
    if let Command::ReconcileAllure {
        run_id,
        operation,
        phase,
        outcome,
        report_url,
        context,
        ci_context,
    } = &cli.command
    {
        let (context, _) = resolve_ci_context(context.as_deref(), *ci_context)?;
        let candidate =
            RunStore::locate_indexed_candidate(policy.continuation(), &context, Some(run_id))
                .map_err(cleanup_recovery::unavailable)?;
        let run_store::CleanupCandidate::Bound { locator, identity } = candidate else {
            return Err(cleanup_recovery::unavailable(
                "Allure reconciliation requires a bound CI run",
            ));
        };
        verify_current_continuation_binary(policy.continuation(), &identity.binary)?;
        let (mut store, _, snapshot) = RunStore::open_managed(
            policy.continuation(),
            &locator,
            &identity,
            &context,
            config::RedactionSet::default(),
        )
        .map_err(cleanup_recovery::unavailable)?;
        cleanup_recovery::reconcile_allure(
            &mut store,
            &snapshot,
            &policy,
            &context,
            *operation,
            phase,
            *outcome,
            report_url.as_deref(),
        )?;
        return Ok(AppExitCode::Success);
    }
    if let Command::Continue {
        handoff,
        handoff_out,
        context,
        ci_context,
        through,
        ..
    } = &cli.command
    {
        let (context, context_source) = resolve_ci_context(context.as_deref(), *ci_context)?;
        return continue_pipeline(
            &policy,
            handoff.as_deref(),
            handoff_out.as_deref(),
            context,
            context_source,
            through,
            &docker_options,
            cancellation,
        )
        .await;
    }
    if let Command::Run {
        pipeline,
        profile,
        keep_failed_infobase: _,
        through,
        before,
        context,
        ci_context,
        handoff_out: Some(handoff_out),
        ..
    } = &cli.command
    {
        let boundary = SegmentBoundary::from_options(through.as_deref(), before.as_deref())
            .ok_or_else(|| AppError::Config("segmented run requires a segment boundary".into()))?;
        let (context, context_source) = resolve_ci_context(context.as_deref(), *ci_context)?;
        return run_initial_segment_from_cli(
            &cli.config,
            &policy,
            pipeline.clone(),
            profile.clone(),
            context,
            context_source,
            &boundary,
            handoff_out,
            &docker_options,
            &sonar_options,
            cli.execution_image.as_deref(),
            cancellation,
        )
        .await;
    }
    let profile = match &cli.command {
        Command::Validate { profile, .. }
        | Command::Plan { profile, .. }
        | Command::Run { profile, .. } => profile.clone(),
        Command::AllureCheck
        | Command::ReconcileAllure { .. }
        | Command::AllureProjectJournal { .. }
        | Command::Continue { .. }
        | Command::Cleanup { .. }
        | Command::Clean { .. } => {
            unreachable!("managed command returned before config loading")
        }
    };
    let mut raw = if draft_plan {
        use std::io::Read;
        const MAX_DRAFT_BYTES: u64 = 16 * 1024 * 1024;
        let mut text = String::new();
        std::io::stdin().lock().take(MAX_DRAFT_BYTES + 1).read_to_string(&mut text)
            .map_err(|_| AppError::Config("cannot read the UTF-8 YAML draft from stdin".into()))?;
        if text.len() as u64 > MAX_DRAFT_BYTES {
            return Err(AppError::Config("YAML draft exceeds 16 MiB".into()));
        }
        config::load_config_text(&cli.config, &text, &ProcessEnv)
    } else {
        load_config(&cli.config, &ProcessEnv)
    }
    .map_err(config_error)?;
    if let Some(image) = managed_sonar_image {
        // Check the managed tag once, then freeze its immutable daemon ID for this invocation.
        let executable =
            process::resolve_executable(&executable_from_env("V8_CI_DOCKER", "docker"))
                .map_err(|error| AppError::Unavailable(error.to_string()))?;
        let identity = executor::resolve_docker_identity(
            &SystemProcessPort::new(),
            &executable,
            cli.config
                .parent()
                .filter(|path| !path.as_os_str().is_empty())
                .unwrap_or(std::path::Path::new(".")),
            sonar_options.context.as_deref(),
            image,
            sonar_options.expected_image_id.as_deref(),
            sonar_options.expected_endpoint.as_deref(),
            cancellation.clone(),
        )
        .await
        .map_err(executor_bootstrap_error)?;
        let sonar = match &mut raw {
            config::RawConfig::V1(config) => &mut config.sonar,
            config::RawConfig::V2(config) => &mut config.sonar,
        }
        .as_mut()
        .ok_or_else(|| {
            AppError::Config("managed Sonar Scanner requires sonar configuration".into())
        })?;
        sonar.scanner.image = image.to_owned();
        sonar.scanner.context = sonar_options.context.clone();
        sonar.managed_image = Some(identity.image_id);
    }
    raw.override_execution_image(cli.execution_image.as_deref())
        .map_err(AppError::Config)?;
    let selected_pipeline = match &cli.command {
        Command::Validate { pipeline, .. } => pipeline.clone(),
        Command::Plan { pipeline, .. } => Some(pipeline.clone()),
        Command::Run { pipeline, .. } => pipeline
            .clone()
            .or_else(|| raw.default_pipeline().map(str::to_owned)),
        Command::AllureCheck
        | Command::ReconcileAllure { .. }
        | Command::AllureProjectJournal { .. }
        | Command::Continue { .. }
        | Command::Cleanup { .. }
        | Command::Clean { .. } => {
            unreachable!("managed command returned before config loading")
        }
    };
    let request = Selection {
        profile,
        pipeline: selected_pipeline.clone(),
    };
    let only_stage = match &cli.command {
        Command::Plan { only_stage, .. }
        | Command::Validate { only_stage, .. }
        | Command::Run { only_stage, .. } => only_stage,
        _ => unreachable!("managed commands returned before loading config"),
    };
    let selected = (!only_stage.is_empty()).then(|| domain::StageSelection {
        ids: only_stage.iter().map(domain::StepId::new).collect(),
    });
    let catalog_only = matches!(
        &cli.command,
        Command::Plan {
            catalog_only: true,
            ..
        }
    );
    let structure = if matches!(&cli.command, Command::Plan { .. }) || selected.is_some() {
        let structure = if selected.is_some() || catalog_only {
            config::selection_structure(&raw, &request)
        } else {
            config::validate_structure(&raw, &request)
        };
        Some(structure.map_err(config_error)?)
    } else {
        None
    };
    let catalog = structure
        .as_ref()
        .map(Planner::catalog)
        .transpose()
        .map_err(|error| AppError::Config(error.to_string()))?;
    if catalog_only {
        let catalog = catalog.as_ref().expect("catalog request builds structure");
        let nodes = catalog.nodes.iter().map(|node| serde_json::json!({
            "id": node.id, "ordinal": node.ordinal, "pipeline_ordinal": node.pipeline_ordinal,
            "step": node.step, "va_group": node.va_group, "database_reference": node.database_reference,
            "dependencies": node.edges.iter().map(|edge| &edge.dependency).collect::<Vec<_>>()
        })).collect::<Vec<_>>();
        let json = serde_json::json!({ "catalog_only": true, "selection_catalog": catalog, "nodes": nodes });
        emit_plan_json(&json)?;
        return Ok(AppExitCode::Success);
    }
    let cleanup_access = if matches!(&cli.command, Command::Run { .. }) {
        raw.cleanup_snapshot(&request).ok()
    } else {
        None
    };
    let config = if let Some(selected) = &selected {
        config::resolve_config_for_selection(
            raw,
            request,
            catalog.as_ref().expect("selector builds catalog"),
            selected,
            &policy,
        )
    } else {
        resolve_config(raw, request, &policy)
    }
    .map_err(config_error)?;
    emit_selection_banner(
        config.selected_profile.as_deref(),
        selected_pipeline
            .as_deref()
            .or(config.default_pipeline.as_deref()),
    );
    validate_static(&config).map_err(config_error)?;
    match cli.command {
        Command::Plan { pipeline, .. } => {
            let pipeline = resolve_pipeline(&config, Some(pipeline))?;
            let plan = Planner::build(&config, &pipeline)
                .map_err(|error| AppError::Config(error.to_string()))?;
            if draft_plan {
                emit_plan_json(&serde_json::json!({
                    "draft_plan_built": true,
                    "parallel_limit_exceeded": plan.has_wave_over_parallel_limit()
                }))?;
                return Ok(AppExitCode::Success);
            }
            let mut json = serde_json::to_value(&plan)
                .map_err(|error| AppError::Unavailable(error.to_string()))?;
            let fallback_catalog;
            let catalog = match catalog.as_ref() {
                Some(catalog) => catalog,
                None => {
                    fallback_catalog = Planner::catalog_for_plan(&plan);
                    &fallback_catalog
                }
            };
            json["selection_catalog"] = serde_json::to_value(catalog)
                .map_err(|error| AppError::Unavailable(error.to_string()))?;
            json["selection"] = serde_json::json!({ "mode": if selected.is_some() { "subset" } else { "full" }, "ids": selected.as_ref().map(|selection| selection.ids.clone()).unwrap_or_else(|| catalog.nodes.iter().filter(|node| node.selectable).map(|node| node.id.clone()).collect()), "catalog_fingerprint": catalog.fingerprint });
            emit_plan_json(&json)?;
            Ok(AppExitCode::Success)
        }
        Command::Validate { pipeline, .. } => {
            let plans = if pipeline.is_some() || config.default_pipeline.is_some() {
                vec![
                    Planner::build(&config, &resolve_pipeline(&config, pipeline)?)
                        .map_err(|error| AppError::Config(error.to_string()))?,
                ]
            } else {
                config
                    .pipelines
                    .keys()
                    .map(|name| {
                        Planner::build(&config, name)
                            .map_err(|error| AppError::Config(error.to_string()))
                    })
                    .collect::<Result<Vec<_>, _>>()?
            };
            for plan in &plans {
                resolve_release_extensions(&config, plan, None)?;
            }
            eprintln!("[v8-ci] [INFO] Validation: static configuration passed");
            if !policy.continuation().trusted_tool_roots.is_empty() {
                let executable = std::env::current_exe().map_err(|error| {
                    AppError::Unavailable(format!("cannot resolve current binary: {error}"))
                })?;
                continuation::verify_trusted_binary(&executable, policy.continuation())
                    .map_err(|error| AppError::Unavailable(error.to_string()))?;
            }
            let process = SystemProcessPort::new();
            let mut validation_root = ValidationRoot::create()?;
            let project_root = config
                .project
                .parent()
                .unwrap_or_else(|| std::path::Path::new("."))
                .to_path_buf();
            gui_preflight::validate_sonar(
                &config,
                &sonar_options,
                &project_root,
                &process,
                cancellation.clone(),
            )
            .await?;
            let context = ExecutorContext::prepare_scoped(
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
                docker_options
                    .is_requested()
                    .then(|| docker_options.clone())
                    .filter(|_| config.sonar.is_none() || matches!(config.executor, config::ExecutorConfig::Docker(_))),
                runner_requirement(&config),
            )
            .await
            .map_err(|error| {
                if matches!(error, executor::ExecutorError::CleanupAfterFailure { .. }) {
                    validation_root.preserve();
                    eprintln!("[v8-ci] [WARN] Cleanup could not be confirmed; retained validation root: {}", validation_root.path().display());
                }
                executor_bootstrap_error(error)
            })?;
            if config.requires_runner() {
                eprintln!(
                    "[v8-ci] [INFO] Validation: runtime checks started; v8-runner version {}",
                    context.identity().version
                );
            }
            let mut used_base_config = false;
            for plan in &plans {
                let effective = config.for_plan(plan);
                if matches!(effective, std::borrow::Cow::Borrowed(_)) {
                    if used_base_config {
                        continue;
                    }
                    used_base_config = true;
                }
                composition::validate_runtime(&effective, &context, cancellation.clone())
                    .await
                    .map_err(|error| {
                    if config_error_needs_retention(&error) {
                        validation_root.preserve();
                        eprintln!("[v8-ci] [WARN] Cleanup could not be confirmed; retained validation root: {}", validation_root.path().display());
                    }
                    config_error(error)
                })?;
            }
            eprintln!("[v8-ci] [INFO] Validation: runtime checks passed");
            Ok(AppExitCode::Success)
        }
        Command::Run {
            pipeline,
            keep_failed_infobase,
            through,
            context,
            ci_context,
            handoff_out,
            ..
        } => {
            let pipeline = resolve_pipeline(&config, pipeline)?;
            debug_assert!(
                through.is_none()
                    && context.is_none()
                    && ci_context.is_none()
                    && handoff_out.is_none()
            );
            run_pipeline(
                &cli.config,
                &config,
                &pipeline,
                cleanup_access,
                keep_failed_infobase,
                &docker_options,
                &sonar_options,
                cancellation,
            )
            .await
        }
        Command::AllureCheck
        | Command::ReconcileAllure { .. }
        | Command::AllureProjectJournal { .. }
        | Command::Continue { .. }
        | Command::Cleanup { .. }
        | Command::Clean { .. } => {
            unreachable!("managed command returned before config loading")
        }
    }
}

fn emit_plan_json(value: &serde_json::Value) -> Result<(), AppError> {
    let json = serde_json::to_string_pretty(value)
        .map_err(|error| AppError::Unavailable(error.to_string()))?;
    if gui_protocol::events_enabled() {
        eprintln!("{json}");
    } else {
        println!("{json}");
    }
    Ok(())
}

fn config_error_needs_retention(error: &config::ConfigError) -> bool {
    matches!(error, config::ConfigError::CleanupUncertain { .. })
}

struct ValidationRoot(std::path::PathBuf, bool);

impl ValidationRoot {
    fn create() -> Result<Self, AppError> {
        let parent = user_storage::directory("service/workspaces/validation").map_err(|error| {
            AppError::Unavailable(format!("cannot prepare validation storage: {error}"))
        })?;
        let path = parent.join(format!("v8-ci-validate-{}", uuid::Uuid::new_v4()));
        std::fs::create_dir(&path).map_err(|error| {
            AppError::Unavailable(format!("cannot create private validation root: {error}"))
        })?;
        Ok(Self(path, false))
    }

    fn path(&self) -> &std::path::Path {
        &self.0
    }

    fn preserve(&mut self) {
        self.1 = true;
    }
}

impl Drop for ValidationRoot {
    fn drop(&mut self) {
        if !self.1 {
            let _ = std::fs::remove_dir_all(&self.0);
        }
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

    fn allure_branch_context(&self) -> Option<(String, Option<String>)> {
        let branch = std::env::var("V8CI_ALLURE_AUTO_BRANCH").ok()?;
        if !integrations::allure::git::valid_branch(&branch) {
            return None;
        }
        Some((branch, std::env::var("V8CI_ALLURE_GIT_ORIGIN").ok()))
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
            let continuation = match raw.continuation {
                None => config::ContinuationPolicy::disabled(),
                Some(raw) => {
                    let policy = config::ContinuationPolicy {
                        managed_state_roots: raw
                            .managed_state_roots
                            .into_iter()
                            .map(|(id, root)| (id, resolve_policy_path(base, root)))
                            .collect(),
                        ci_export_roots: raw
                            .ci_export_roots
                            .into_iter()
                            .map(|root| resolve_policy_path(base, root))
                            .collect(),
                        durable_lock_root: resolve_policy_path(base, raw.durable_lock_root),
                        runner_instance_id: raw.runner_instance_id,
                        process_lease: config::parse_duration(&raw.process_lease)
                            .map_err(config_error)?,
                        max_handoff_bytes: raw.max_handoff_bytes,
                        max_handoff_files: raw.max_handoff_files,
                        max_handoff_file_bytes: raw.max_handoff_file_bytes,
                        trusted_tool_roots: raw
                            .trusted_tool_roots
                            .into_iter()
                            .map(|root| resolve_policy_path(base, root))
                            .collect(),
                    };
                    policy
                        .validate()
                        .map_err(|error| AppError::Config(error.to_string()))?;
                    policy
                }
            };
            let allure_recovery = raw
                .allure_recovery
                .map(|source| {
                    let service_url = url::Url::parse(&source.service_url).map_err(|_| {
                        AppError::Config("invalid Allure recovery service URL".into())
                    })?;
                    if !matches!(service_url.scheme(), "http" | "https")
                        || service_url.host().is_none()
                        || !service_url.username().is_empty()
                        || service_url.password().is_some()
                        || service_url.query().is_some()
                        || service_url.fragment().is_some()
                    {
                        return Err(AppError::Config(
                            "invalid Allure recovery service URL".into(),
                        ));
                    }
                    Ok(config::AllureRecoverySource {
                        service_url,
                        projects_root: std::path::absolute(resolve_policy_path(base, source.projects_root))
                            .map_err(|error| AppError::Config(format!("invalid Allure projects root: {error}")))?,
                        lock_root: resolve_policy_path(base, source.lock_root),
                    })
                })
                .transpose()?;
            Ok(HostPolicy {
                sonar_mounts: raw.sonar_mounts,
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
                allure_recovery,
                continuation,
            })
        }
    }
}

#[derive(serde::Deserialize)]
#[serde(deny_unknown_fields)]
struct RawHostPolicy {
    #[serde(default)]
    sonar_mounts: Vec<config::SonarMountGrant>,
    #[serde(default)]
    #[serde(rename = "resource_registry_root")]
    _removed_resource_registry: Option<serde::de::IgnoredAny>,
    #[serde(default)]
    allowed_env: std::collections::BTreeSet<String>,
    #[serde(default)]
    mount_roots: Vec<std::path::PathBuf>,
    #[serde(default)]
    approved_shared_lock_roots: std::collections::BTreeSet<std::path::PathBuf>,
    #[serde(default)]
    allure_recovery: Option<RawAllureRecoverySource>,
    #[serde(default)]
    continuation: Option<RawContinuationPolicy>,
}

#[derive(serde::Deserialize)]
#[serde(deny_unknown_fields)]
struct RawAllureRecoverySource {
    service_url: String,
    projects_root: std::path::PathBuf,
    lock_root: std::path::PathBuf,
}

#[derive(serde::Deserialize)]
#[serde(deny_unknown_fields)]
struct RawContinuationPolicy {
    managed_state_roots: std::collections::BTreeMap<String, std::path::PathBuf>,
    ci_export_roots: Vec<std::path::PathBuf>,
    durable_lock_root: std::path::PathBuf,
    runner_instance_id: String,
    process_lease: String,
    max_handoff_bytes: u64,
    max_handoff_files: u32,
    max_handoff_file_bytes: u64,
    trusted_tool_roots: Vec<std::path::PathBuf>,
}

fn resolve_policy_path(base: &std::path::Path, path: std::path::PathBuf) -> std::path::PathBuf {
    if path.is_absolute() {
        path
    } else {
        base.join(path)
    }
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

fn read_ci_context(path: &std::path::Path) -> Result<ci_context::CiContext, AppError> {
    let bytes = std::fs::read(path).map_err(|error| {
        AppError::Config(format!(
            "cannot read CI context {}: {error}",
            path.display()
        ))
    })?;
    if bytes.len() > 64 * 1024 {
        return Err(AppError::Config("CI context exceeds 64 KiB".to_owned()));
    }
    let context: ci_context::CiContext = serde_json::from_slice(&bytes)
        .map_err(|error| AppError::Config(format!("invalid CI context JSON: {error}")))?;
    context
        .validate()
        .map_err(|error| AppError::Config(error.to_string()))?;
    Ok(context)
}

fn resolve_ci_context(
    path: Option<&std::path::Path>,
    source: Option<CiContextSource>,
) -> Result<(ci_context::CiContext, Option<CiContextSource>), AppError> {
    match (path, source) {
        (Some(path), None) => Ok((read_ci_context(path)?, None)),
        (None, Some(CiContextSource::Gitflic)) => {
            let context = ci_context::CiContext::from_gitflic(|name| std::env::var(name).ok())
                .map_err(|error| AppError::Config(error.to_string()))?;
            Ok((context, source))
        }
        (None, Some(CiContextSource::Gitlab)) => {
            let context = ci_context::CiContext::from_gitlab(|name| std::env::var(name).ok())
                .map_err(|error| AppError::Config(error.to_string()))?;
            Ok((context, source))
        }
        (None, None) => Err(AppError::Config(
            "one of --context or --ci-context is required".to_owned(),
        )),
        (Some(_), Some(_)) => Err(AppError::Config(
            "--context and --ci-context cannot be used together".to_owned(),
        )),
    }
}

fn verify_current_continuation_binary(
    policy: &config::ContinuationPolicy,
    expected: &continuation::TrustedBinaryIdentity,
) -> Result<(), AppError> {
    let executable = std::env::current_exe().map_err(|error| {
        AppError::Unavailable(format!("cannot resolve current binary: {error}"))
    })?;
    let actual = continuation::verify_trusted_binary(&executable, policy)
        .map_err(|error| AppError::Unavailable(error.to_string()))?;
    ensure_same_binary_identity(expected, &actual)
}

fn ensure_same_binary_identity(
    expected: &continuation::TrustedBinaryIdentity,
    actual: &continuation::TrustedBinaryIdentity,
) -> Result<(), AppError> {
    if expected == actual {
        Ok(())
    } else {
        Err(AppError::Unavailable(
            "continuation binary differs from the trusted invocation binary".to_owned(),
        ))
    }
}

#[derive(Clone)]
struct ManagedCiEnv {
    context: ci_context::CiContext,
}

impl ManagedCiEnv {
    fn new(context: ci_context::CiContext) -> Self {
        Self { context }
    }
}

impl EnvSource for ManagedCiEnv {
    fn get(&self, name: &str) -> Result<Option<String>, EnvError> {
        if name == "ALLURE_PROJECT_ID"
            && matches!(
                self.context.provider,
                ci_context::CiProvider::Gitflic | ci_context::CiProvider::Gitlab
            )
        {
            return Ok(Some(self.context.ref_slug()));
        }
        ProcessEnv.get(name)
    }

    fn clone_box(&self) -> Box<dyn EnvSource> {
        Box::new(self.clone())
    }

    fn allure_branch_context(&self) -> Option<(String, Option<String>)> {
        Some((
            self.context.ref_name.clone(),
            Some(integrations::allure::git::context_remote(&self.context)?),
        ))
    }
}

fn resolution_scope_through(kind: config::StepKind) -> Vec<config::StepKind> {
    use config::StepKind::{NotifySend, Prepare, ReleasePublish, ReportPublish};
    match kind {
        config::StepKind::SonarScan => vec![config::StepKind::SonarScan],
        Prepare | config::StepKind::Syntax | config::StepKind::Yaxunit | config::StepKind::Va => {
            vec![Prepare]
        }
        ReportPublish | config::StepKind::MakeCf | config::StepKind::MakeCfe => {
            vec![Prepare, ReportPublish]
        }
        ReleasePublish => vec![Prepare, ReportPublish, ReleasePublish],
        NotifySend | config::StepKind::Cleanup => {
            vec![Prepare, ReportPublish, ReleasePublish, NotifySend]
        }
    }
}

pub(crate) fn resolve_segment_config(
    raw: config::RawConfig,
    selection: Selection,
    policy: &HostPolicy,
    boundary: &SegmentBoundary,
) -> Result<config::ResolvedConfig, AppError> {
    let structure = config::validate_structure(&raw, &selection).map_err(config_error)?;
    let catalog = Planner::catalog(&structure).map_err(|error| AppError::Config(error.to_string()))?;
    let has_gateway = catalog.nodes.iter().any(|node| matches!(node.step, domain::StageDescriptor::Gateway(_)));
    let scope = match boundary {
        SegmentBoundary::Through(target) if !has_gateway && config::StepKind::from_identity(target).is_some() =>
            resolution_scope_through(config::StepKind::from_identity(target).expect("canonical frontier")),
        SegmentBoundary::Before(_) | SegmentBoundary::Through(_) => {
            // Select the prefix without resolving credentials for later publications.
            let structural_scope = if has_gateway &&
                !catalog.nodes.iter().any(|node| matches!(node.step, domain::StageDescriptor::BuiltIn { kind: config::StepKind::Prepare }))
                && catalog.nodes.iter().any(|node| matches!(node.step, domain::StageDescriptor::BuiltIn { kind: config::StepKind::SonarScan }))
            {
                &[config::StepKind::SonarScan][..]
            } else {
                &[config::StepKind::Prepare][..]
            };
            let structural = config::resolve_config_for_segment_plan(
                raw.clone(),
                selection.clone(),
                structural_scope,
                policy,
            )
            .map_err(config_error)?;
            let pipeline = resolve_pipeline(&structural, selection.pipeline.clone())?;
            let plan = Planner::build(&structural, &pipeline)
                .map_err(|error| AppError::Config(error.to_string()))?;
            let prefix = boundary
                .prefix(&plan)
                .map_err(|error| AppError::Config(error.to_string()))?;
            prefix
                .nodes
                .iter()
                .filter_map(|node| match node.payload() {
                    domain::StepPayload::BuiltIn { kind, .. } => Some(*kind),
                    _ => None,
                })
                .collect()
        }
    };
    config::resolve_config_for_segment(raw, selection, &scope, policy).map_err(config_error)
}

#[allow(clippy::too_many_arguments)]
async fn run_initial_segment_from_cli(
    config_path: &std::path::Path,
    policy: &HostPolicy,
    requested_pipeline: Option<String>,
    profile: Option<String>,
    ci_context: ci_context::CiContext,
    context_source: Option<CiContextSource>,
    boundary: &SegmentBoundary,
    handoff_out: &std::path::Path,
    docker_options: &executor::DockerExecutionOptions,
    sonar_options: &executor::DockerExecutionOptions,
    execution_image: Option<&str>,
    cancellation: tokio_util::sync::CancellationToken,
) -> Result<AppExitCode, AppError> {
    if cancellation.is_cancelled() {
        return Err(AppError::Cancelled(
            "invocation cancellation requested".into(),
        ));
    }
    let executable = std::env::current_exe().map_err(|error| {
        AppError::Unavailable(format!("cannot resolve current binary: {error}"))
    })?;
    let mut store = RunStore::bootstrap_invocation(
        &executable,
        policy.continuation(),
        managed_root_id(policy.continuation()),
        &ci_context,
        config::RedactionSet::default(),
    )
    .map_err(|error| AppError::Unavailable(error.to_string()))?;
    gui_protocol::notify_run_started(store.root())
        .map_err(|error| AppError::Unavailable(error.to_string()))?;
    let mut raw = match load_config(config_path, &ManagedCiEnv::new(ci_context.clone())) {
        Ok(raw) => raw,
        Err(error) => {
            let _ = store.mark_cleanup_pending("config.load", &error.to_string());
            return Err(config_error(error));
        }
    };
    raw.override_execution_image(execution_image)
        .map_err(AppError::Config)?;
    let pipeline = match requested_pipeline.or_else(|| raw.default_pipeline().map(str::to_owned)) {
        Some(pipeline) => pipeline,
        None => {
            let message = "segmented run requires a pipeline";
            let _ = store.mark_cleanup_pending("pipeline.missing", message);
            return Err(AppError::Config(message.to_owned()));
        }
    };
    let selection = Selection {
        profile,
        pipeline: Some(pipeline.clone()),
    };
    let mut snapshot = match raw.canonical_snapshot(&selection) {
        Ok(snapshot) => snapshot,
        Err(error) => {
            let _ = store.mark_cleanup_pending("config.snapshot", &error.to_string());
            return Err(AppError::Config(error.to_string()));
        }
    };
    let mut config = match resolve_segment_config(raw, selection, policy, boundary) {
        Ok(config) => config,
        Err(error) => {
            let _ = store.mark_cleanup_pending("config.resolve", &error.to_string());
            return Err(error);
        }
    };
    emit_selection_banner(config.selected_profile.as_deref(), Some(&pipeline));
    config.syntax.frozen_platform = snapshot.syntax_platform.clone();
    store.set_redactions(config.redactions.clone());
    if let Err(error) = validate_static(&config) {
        let _ = store.mark_cleanup_pending("config.validate", &error.to_string());
        return Err(config_error(error));
    }
    if let config::ExecutorConfig::Docker(docker) = &config.executor {
        let process = SystemProcessPort::new();
        let executable =
            process::resolve_executable(&executable_from_env("V8_CI_DOCKER", "docker"))
                .map_err(|error| AppError::Unavailable(error.to_string()))?;
        snapshot.docker_identity = Some(
            executor::resolve_docker_identity(
                &process,
                &executable,
                &snapshot.project_root,
                docker_options.context.as_deref(),
                &docker.image,
                docker_options.expected_image_id.as_deref(),
                docker_options.expected_endpoint.as_deref(),
                cancellation.clone(),
            )
            .await
            .map_err(executor_bootstrap_error)?,
        );
    } else if docker_options.is_requested() {
        return Err(AppError::Config(
            "Docker execution options require a Docker executor".into(),
        ));
    }
    let plan = match Planner::build(&config, &pipeline) {
        Ok(plan) => plan,
        Err(error) => {
            let _ = store.mark_cleanup_pending("planner.build", &error.to_string());
            return Err(AppError::Config(error.to_string()));
        }
    };
    let prefix = boundary
        .prefix(&plan)
        .map_err(|error| AppError::Config(error.to_string()))?;
    let target = prefix.target.clone();
    let executable_plan = domain::ExecutablePlanSnapshot::from_plan(&plan);
    let identity = store
        .bind_plan(&snapshot, &executable_plan, &plan)
        .map_err(|error| AppError::Unavailable(error.to_string()))?;
    let generation = store
        .initialize_generation()
        .map_err(|error| AppError::Unavailable(error.to_string()))?;
    let pinned_options =
        snapshot
            .docker_identity
            .as_ref()
            .map(|identity| executor::DockerExecutionOptions {
                context: Some(identity.context.clone()),
                expected_endpoint: Some(identity.endpoint.clone()),
                expected_image_id: Some(identity.image_id.clone()),
            });
    let summary = execute_managed_prefix(
        &mut store,
        &config,
        &plan,
        &prefix,
        false,
        pinned_options,
        Some(sonar_options.clone()),
        cancellation,
    )
    .await?;
    let cumulative = store
        .record_cumulative_outcome(summary.exit_code())
        .map_err(|error| AppError::Unavailable(error.to_string()))?;
    let outcomes = store
        .state_snapshot()
        .into_iter()
        .filter(|(_, state)| {
            !matches!(
                state,
                domain::StepState::Pending | domain::StepState::Ready | domain::StepState::Running
            )
        })
        .collect();
    let source_root = store.root().to_path_buf();
    let transferable = store.portable_artifact_paths();
    continuation::HandoffExporter::export_before_publish(
        policy.continuation(),
        &source_root,
        handoff_out,
        &identity,
        generation.generation,
        generation.nonce,
        target,
        outcomes,
        &transferable,
        &config.redactions,
        None,
        |manifest| {
            store
                .remember_initial_handoff(manifest, boundary.target())
                .map_err(|error| std::io::Error::other(error).into())
        },
    )
    .map_err(|error| AppError::Unavailable(error.to_string()))?;
    Ok(adapt_segment_exit(
        context_source,
        boundary.target(),
        cumulative,
    ))
}

fn managed_root_id(policy: &config::ContinuationPolicy) -> &str {
    policy
        .managed_state_roots
        .get_key_value("default")
        .map(|(id, _)| id.as_str())
        .or_else(|| {
            policy
                .managed_state_roots
                .get_key_value("primary")
                .map(|(id, _)| id.as_str())
        })
        .or_else(|| policy.managed_state_roots.keys().next().map(String::as_str))
        .unwrap_or("default")
}

#[allow(clippy::too_many_arguments)]
fn resumed_executor_config(
    configured: &config::ExecutorConfig,
    options: Option<&executor::DockerExecutionOptions>,
) -> config::ExecutorConfig {
    let mut configured = configured.clone();
    if let config::ExecutorConfig::Docker(docker) = &mut configured
        && let Some(image_id) = options.and_then(|options| options.expected_image_id.as_ref())
    {
        docker.image.clone_from(image_id);
    }
    configured
}

pub(crate) fn resolve_release_extensions(
    config: &config::ResolvedConfig,
    plan: &domain::Plan,
    executor: Option<&ExecutorContext<'_>>,
) -> Result<Option<Vec<String>>, AppError> {
    let Some(node) = plan
        .nodes()
        .iter()
        .find(|node| node.payload().built_in_kind() == Some(config::StepKind::MakeCfe))
    else {
        return Ok(None);
    };
    let layout = match executor {
        Some(executor) => runner::ProjectSourceLayout::for_executor(&config.project, executor),
        None => runner::ProjectSourceLayout::read(&config.project),
    };
    layout
        .and_then(|layout| layout.select_extensions(node.extensions()))
        .map(Some)
        .map_err(|error| AppError::Config(error.to_string()))
}

fn freeze_release_extensions(
    store: &mut RunStore,
    config: &config::ResolvedConfig,
    plan: &domain::Plan,
    executor: &ExecutorContext<'_>,
) -> Result<(), AppError> {
    if let Some(extensions) = resolve_release_extensions(config, plan, Some(executor))? {
        store
            .freeze_release_extensions(extensions)
            .map_err(|error| AppError::Unavailable(error.to_string()))?;
    }
    Ok(())
}

// Runner and scanner identities are deliberately independent at this boundary.
#[allow(clippy::too_many_arguments)]
async fn execute_managed_prefix(
    store: &mut RunStore,
    config: &config::ResolvedConfig,
    plan: &domain::Plan,
    prefix: &domain::PlanPrefix<'_>,
    continuation: bool,
    docker_options: Option<executor::DockerExecutionOptions>,
    sonar_options: Option<executor::DockerExecutionOptions>,
    cancellation: tokio_util::sync::CancellationToken,
) -> Result<scheduler::RunSummary, AppError> {
    if let Some(bytes) = config.syntax.exception_bytes() {
        store
            .freeze_syntax_exceptions(bytes)
            .map_err(|error| AppError::Unavailable(error.to_string()))?;
    }
    let effective = config.for_plan(plan);
    let config = effective.as_ref();
    let resources = composition::server_resources(config, plan);
    if !resources.is_empty() {
        store
            .record_server_resources(&resources)
            .map_err(|error| AppError::Unavailable(error.to_string()))?;
    }
    let process = SystemProcessPort::new();
    let project_root = config
        .project
        .parent()
        .unwrap_or_else(|| std::path::Path::new("."))
        .to_path_buf();
    let run_id = store
        .identity()
        .map(|identity| identity.run_id.clone())
        .ok_or_else(|| AppError::Unavailable("managed identity is not bound".to_owned()))?;
    let executor_config = if continuation {
        resumed_executor_config(&config.executor, docker_options.as_ref())
    } else {
        config.executor.clone()
    };
    let scanner_options =
        sonar_options.unwrap_or_else(|| sonar_options_from_docker(docker_options.as_ref()));
    let executor_context = ExecutorContext::prepare_scoped(
        executor_config,
        config.policy.clone(),
        ExecutorLayout {
            project_root,
            run_root: store.root().to_path_buf(),
            docker_executable: executable_from_env("V8_CI_DOCKER", "docker"),
            runner_executable: executable_from_env("V8_CI_RUNNER", "v8-runner"),
            run_id: run_id.clone(),
        },
        &process,
        cancellation.clone(),
        if config.sonar.is_some() && matches!(config.executor, config::ExecutorConfig::Local(_)) {
            None
        } else {
            docker_options
        },
        runner_requirement(config),
    )
    .await
    .map_err(executor_bootstrap_error)?;
    if config.requires_runner() {
        if continuation {
            store.verify_resumed_runner(executor_context.identity())
                .map_err(|error| AppError::Unavailable(error.to_string()))?;
        }
        eprintln!("v8-runner version {}", executor_context.identity().version);
        store
            .write_runner_identity(executor_context.identity())
            .map_err(|error| AppError::Unavailable(error.to_string()))?;
    }
    if let Some(identity) = executor_context.docker_identity() {
        store
            .write_docker_identity(identity)
            .map_err(|error| AppError::Unavailable(error.to_string()))?;
    }
    if !continuation {
        freeze_release_extensions(store, config, plan, &executor_context)?;
        if executor_context.uses_modern_runner()
            && matches!(config.infobase, config::InfobaseConfig::File(_))
            && plan.nodes().iter().any(|node| {
                matches!(node.payload(), domain::StepPayload::BuiltIn { kind, .. } if kind.is_release_builder())
            })
        {
            let project = runner::effective::prepared_release_project(&config.project)
                .map_err(|error| AppError::Config(error.to_string()))?;
            store.freeze_prepared_release_project(project)
                .map_err(|error| AppError::Unavailable(error.to_string()))?;
        }
        composition::validate_runtime(config, &executor_context, cancellation.clone())
            .await
            .map_err(config_error)?;
    }
    let mut executor = if continuation {
        composition::PipelineStepExecutor::new_continuation(
            config,
            &executor_context,
            run_id.clone(),
            store,
            plan,
        )
    } else {
        composition::PipelineStepExecutor::new(config, &executor_context, run_id.clone())
    }
    .map_err(|error| AppError::Unavailable(error.to_string()))?
    .with_sonar_options(scanner_options.clone());
    let progress = ProgressReporter::stderr(config.redactions.clone());
    let mut scheduler = Scheduler::new_with_progress(store, cancellation, progress);
    let result = if plan.execution().mode == config::PipelineExecutionMode::Graph {
        executor.enable_graph(plan);
        let checks = composition::GraphPipelineExecutor::new(config, &executor_context, run_id)
            .with_sonar_options(scanner_options);
        scheduler
            .run_graph(plan, Some(prefix), &checks, &mut executor)
            .await
    } else {
        scheduler
            .run_serial_prefix(plan, prefix, &mut executor)
            .await
    };
    result.map_err(|error| AppError::Unavailable(error.to_string()))
}

#[allow(clippy::too_many_arguments)]
async fn continue_pipeline(
    policy: &HostPolicy,
    handoff: Option<&std::path::Path>,
    handoff_out: Option<&std::path::Path>,
    context: ci_context::CiContext,
    context_source: Option<CiContextSource>,
    through: &str,
    docker_options: &executor::DockerExecutionOptions,
    cancellation: tokio_util::sync::CancellationToken,
) -> Result<AppExitCode, AppError> {
    let progress = ProgressReporter::stderr(config::RedactionSet::default());
    if handoff.is_none() && handoff_out.is_none() && through != config::StepKind::Cleanup.identity() {
        return Err(AppError::Config(
            "without --handoff, specify --handoff-out to re-export the first handoff or use v8.cleanup".to_owned(),
        ));
    }
    if handoff.is_none() {
        progress.emit(
            ProgressLevel::Info,
            "Continuation started: locating managed run",
        );
        let candidate = RunStore::locate_cleanup_candidate(policy.continuation(), &context)
            .map_err(|error| AppError::Unavailable(error.to_string()))?;
        if let run_store::CleanupCandidate::Provisional { locator, identity } = candidate {
            if handoff_out.is_some() {
                return Err(cleanup_recovery::unavailable(
                    "a provisional run has no first handoff to re-export",
                ));
            }
            progress.emit(ProgressLevel::Info, "Cleanup: provisional run located");
            verify_current_continuation_binary(policy.continuation(), &identity.binary)?;
            let mut store = RunStore::open_provisional(
                policy.continuation(),
                &locator,
                &identity,
                &context,
                config::RedactionSet::default(),
            )
            .map_err(|error| AppError::Unavailable(error.to_string()))?;
            gui_protocol::notify_run_started(store.root())
                .map_err(|error| AppError::Unavailable(error.to_string()))?;
            let cleanup = store
                .cleanup_infobases()
                .map_err(|error| AppError::Unavailable(error.to_string()))?;
            if !cleanup.remaining.is_empty() {
                return Err(AppError::Unavailable(
                    "provisional cleanup left managed database payloads".to_owned(),
                ));
            }
            progress.emit(
                ProgressLevel::Info,
                "Cleanup: provisional resources released",
            );
            let exit = store
                .finish(AppExitCode::Config, false)
                .map_err(|error| AppError::Unavailable(error.to_string()))?;
            drop(store);
            clean_stale_managed_runs(policy);
            return Ok(adapt_segment_exit(context_source, through, exit));
        }
        let run_store::CleanupCandidate::Bound { locator, identity } = candidate else {
            unreachable!("provisional candidate returned above")
        };
        progress.emit(ProgressLevel::Info, "Continuation: managed run located");
        verify_current_continuation_binary(policy.continuation(), &identity.binary)?;
        let (mut store, plan, snapshot) = RunStore::open_managed(
            policy.continuation(),
            &locator,
            &identity,
            &context,
            config::RedactionSet::default(),
        )
        .map_err(|error| AppError::Unavailable(error.to_string()))?;
        emit_selection_banner(
            snapshot.selected_profile.as_deref(),
            Some(&snapshot.selected_pipeline),
        );
        gui_protocol::notify_run_started(store.root())
            .map_err(|error| AppError::Unavailable(error.to_string()))?;
        if store.graph_cleanup_was_interrupted() {
            return Err(cleanup_recovery::unavailable(
                run_store::RunStoreError::GraphCleanupInterrupted,
            ));
        }
        if let Some(output) = handoff_out {
            if cancellation.is_cancelled() {
                return Err(AppError::Cancelled(
                    "invocation cancellation requested".into(),
                ));
            }
            let exit = cleanup_recovery::reexport_initial_handoff(
                &store,
                policy.continuation(),
                &identity,
                through,
                output,
            )?;
            return Ok(adapt_segment_exit(context_source, through, exit));
        }
        let cleanup = plan
            .nodes()
            .iter()
            .find(|node| node.payload().built_in_kind() == Some(config::StepKind::Cleanup))
            .ok_or_else(|| AppError::Config("В сохранённом плане отсутствует этап очистки".into()))?
            .id()
            .clone();
        if store.graph_recovery().is_some() {
            let generations = continuation::GenerationStore::open(store.root())
                .map_err(cleanup_recovery::unavailable)?;
            store.reopen_failed_final_segment(&generations).map_err(cleanup_recovery::unavailable)?;
            cleanup_recovery::check_indexed_cleanup(&store)?;
            let exit = Box::pin(cleanup_recovery::finish(
                &mut store,
                &plan,
                &snapshot,
                policy,
                &context,
                docker_options,
                &cleanup,
                cancellation,
            ))
            .await?;
            return Ok(adapt_segment_exit(context_source, through, exit));
        }
        reconcile_cleanup_external_state(
            &mut store,
            &plan,
            &snapshot,
            policy,
            &context,
            docker_options,
            cancellation.clone(),
        )
        .await?;
        progress.emit(ProgressLevel::Info, "Cleanup: external state reconciled");
        store
            .transition(&cleanup, domain::StepState::Ready)
            .and_then(|_| store.transition(&cleanup, domain::StepState::Running))
            .map_err(|error| AppError::Unavailable(error.to_string()))?;
        let enabled = snapshot
            .canonical
            .get("cleanup")
            .and_then(|value| value.get("enabled"))
            .and_then(serde_json::Value::as_bool)
            .unwrap_or(true);
        let outcome = if enabled {
            crate::steps::cleanup::execute(&mut store)
        } else {
            crate::steps::cleanup::retain(&store)
        };
        let (state, label) = match outcome {
            scheduler::StepExecutionOutcome::Succeeded => {
                (domain::StepState::Succeeded, "succeeded")
            }
            scheduler::StepExecutionOutcome::Cancelled => (
                domain::StepState::Cancelled {
                    reason: domain::StateReason::new(
                        domain::ReasonCode::Cancelled,
                        "cleanup cancelled",
                    ),
                },
                "cancelled",
            ),
            _ => (domain::StepState::InfraFailed, "infra-failed"),
        };
        store
            .record_attempt(&cleanup, 1, label, 0)
            .and_then(|_| store.transition(&cleanup, state))
            .map_err(|error| AppError::Unavailable(error.to_string()))?;
        let exit = domain::aggregate_exit(
            false,
            &store.state_snapshot().into_values().collect::<Vec<_>>(),
        );
        let exit = store
            .record_cumulative_outcome(exit)
            .map_err(|error| AppError::Unavailable(error.to_string()))?;
        let exit = store
            .finish_with_retention(exit, !enabled)
            .map_err(|error| AppError::Unavailable(error.to_string()))?;
        progress.emit(ProgressLevel::Info, "Cleanup: resources released");
        drop(store);
        clean_stale_managed_runs(policy);
        return Ok(adapt_segment_exit(context_source, through, exit));
    }
    let handoff = handoff.ok_or_else(|| {
        AppError::Unavailable(
            "exact indexed cleanup lookup is unavailable for an unbound invocation".to_owned(),
        )
    })?;
    let manifest = continuation::HandoffImporter::inspect_manifest(policy.continuation(), handoff)
        .map_err(|error| AppError::Unavailable(error.to_string()))?;
    let (locator, identity) = RunStore::locate_managed(
        policy.continuation(),
        &context,
        &manifest.run_id.to_string(),
    )
    .map_err(|error| AppError::Unavailable(error.to_string()))?;
    verify_current_continuation_binary(policy.continuation(), &identity.binary)?;
    let (mut store, plan, snapshot) = RunStore::open_managed(
        policy.continuation(),
        &locator,
        &identity,
        &context,
        config::RedactionSet::default(),
    )
    .map_err(|error| AppError::Unavailable(error.to_string()))?;
    emit_selection_banner(
        snapshot.selected_profile.as_deref(),
        Some(&snapshot.selected_pipeline),
    );
    gui_protocol::notify_run_started(store.root())
        .map_err(|error| AppError::Unavailable(error.to_string()))?;
    let generations = continuation::GenerationStore::open(store.root())
        .map_err(|error| AppError::Unavailable(error.to_string()))?;
    if store.graph_cleanup_was_interrupted() {
        return Err(cleanup_recovery::unavailable(
            run_store::RunStoreError::GraphCleanupInterrupted,
        ));
    }
    let imported =
        continuation::HandoffImporter::import(policy.continuation(), handoff, &identity, &plan)
            .map_err(|error| AppError::Unavailable(error.to_string()))?;
    validate_imported_handoff(&store, &imported, &snapshot)?;
    store
        .verify_handoff(imported.manifest())
        .map_err(cleanup_recovery::unavailable)?;
    store.reopen_failed_final_segment(&generations).map_err(cleanup_recovery::unavailable)?;
    let prefix = plan
        .prefix_through(&domain::StepId::new(through))
        .map_err(|error| AppError::Config(error.to_string()))?;
    let target = prefix.target.clone();
    let terminal_frontier = prefix.nodes.len() == plan.nodes().len();
    if store
        .handoff_target(imported.manifest().generation)
        .is_some_and(|expected| expected != &target)
    {
        return Err(cleanup_recovery::unavailable(
            "handoff generation is bound to another continuation target",
        ));
    }
    let graph_recovery = store.graph_recovery().is_some();
    let recovering_cleanup = graph_recovery
        && handoff_out.is_none()
        && plan
            .node(&target)
            .and_then(|node| node.payload().built_in_kind())
            == Some(config::StepKind::Cleanup);
    if !terminal_frontier && handoff_out.is_none() && !recovering_cleanup {
        return Err(AppError::Config(
            "--handoff-out is required before the final pipeline frontier".to_owned(),
        ));
    }
    if graph_recovery {
        cleanup_recovery::validate_target(
            &store,
            &plan,
            &prefix,
            imported.manifest(),
            handoff_out,
        )?;
        if let Some(output) = handoff_out {
            let generation = generations.record().map_err(cleanup_recovery::unavailable)?;
            if generation.state != continuation::GenerationState::HandoffPending || !output.exists() {
                continuation::validate_handoff_output(policy.continuation(), output)
                    .map_err(cleanup_recovery::unavailable)?;
            }
        }
    } else {
        let states = store.state_snapshot();
        let branches = store
            .completed_gateway_branches(&plan, &states)
            .map_err(cleanup_recovery::unavailable)?;
        let delta = continuation_delta(&prefix, &states, &branches);
        validate_continuation_inputs(&plan, &delta, &states)?;
    }
    // Reject a conflicting immutable image expectation before claiming the
    // generation, including export-only recovery. A rejected request must not
    // consume the handoff lease or delay a corrected invocation.
    if snapshot.docker_identity.is_some() || docker_options.expected_image_id.is_some() {
        docker_options
            .pin_continuation(snapshot.docker_identity.as_ref())
            .map_err(executor_bootstrap_error)?;
    }
    let now_unix_ms = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .unwrap_or_default()
        .as_millis();
    if recovering_cleanup {
        let current = generations
            .record()
            .map_err(cleanup_recovery::unavailable)?;
        if current.generation != imported.manifest().generation
            || current.nonce != imported.manifest().nonce
        {
            return Err(cleanup_recovery::unavailable("stale recovery handoff"));
        }
        cleanup_recovery::check_indexed_cleanup(&store)?;
        let exit = Box::pin(cleanup_recovery::finish(
            &mut store,
            &plan,
            &snapshot,
            policy,
            &context,
            docker_options,
            &target,
            cancellation,
        ))
        .await?;
        return Ok(adapt_segment_exit(context_source, through, exit));
    }
    let claim = generations
        .claim_or_recover(
            imported.manifest().generation,
            &imported.manifest().nonce,
            policy.continuation().process_lease,
            now_unix_ms,
        )
        .map_err(|error| AppError::Unavailable(error.to_string()))?;
    let lease = claim.lease;
    store
        .remember_handoff_target(lease.generation, &target)
        .map_err(cleanup_recovery::unavailable)?;
    if let continuation::RecoveryAction::ExportOnly {
        pending_export_sha256,
        ..
    } = claim.action
    {
        let expected_artifacts = recovery_export_artifacts(&store, policy.continuation())?;
        let actual = continuation_export_digest(&store, &target, expected_artifacts.as_deref())?;
        if actual != pending_export_sha256 {
            return Err(AppError::Unavailable(
                "pending handoff export differs from durable journal".to_owned(),
            ));
        }
        let output = handoff_out.ok_or_else(|| {
            AppError::Config("--handoff-out is required to recover pending export".to_owned())
        })?;
        let pending = generations
            .record()
            .map_err(|error| AppError::Unavailable(error.to_string()))?;
        let next_generation = lease
            .generation
            .checked_add(1)
            .ok_or_else(|| AppError::Unavailable("generation overflow".to_owned()))?;
        let next_nonce = pending
            .pending_next_nonce
            .clone()
            .ok_or_else(|| AppError::Unavailable("next handoff nonce is missing".to_owned()))?;
        let raw = snapshot
            .rehydrate(Box::new(ManagedCiEnv::new(context.clone())))
            .map_err(|error| AppError::Config(error.to_string()))?;
        let selection = Selection {
            profile: snapshot.selected_profile.clone(),
            pipeline: Some(snapshot.selected_pipeline.clone()),
        };
        let redactions = if store.graph_recovery().is_some()
            && plan.node(&target).and_then(|node| node.payload().built_in_kind())
                == Some(config::StepKind::ReportPublish)
        {
            config::resolve_report_export_redactions(raw, selection, policy).map_err(config_error)?
        } else {
            config::resolve_config_for_segment(raw, selection, &[], policy)
                .map_err(config_error)?
                .redactions
        };
        let outcomes = store
            .state_snapshot()
            .into_iter()
            .filter(|(_, state)| state.is_terminal())
            .collect();
        if output.exists() {
            let exported = continuation::HandoffImporter::import(
                policy.continuation(),
                output,
                &identity,
                &plan,
            )
            .map_err(|error| AppError::Unavailable(error.to_string()))?;
            validate_imported_handoff(&store, &exported, &snapshot)?;
            if exported.manifest().generation != next_generation
                || exported.manifest().nonce != next_nonce
                || exported.manifest().frontier != target
            {
                return Err(AppError::Unavailable(
                    "existing recovered handoff differs from pending export".to_owned(),
                ));
            }
            if store.has_handoff_manifest(next_generation) {
                store
                    .verify_handoff(exported.manifest())
                    .map_err(cleanup_recovery::unavailable)?;
            } else if store.graph_recovery().is_some() {
                return Err(cleanup_recovery::unavailable(
                    "existing recovery handoff has no recorded receipt",
                ));
            } else {
                let expected = match expected_artifacts {
                    Some(artifacts) => artifacts,
                    None => continuation::HandoffExporter::source_artifacts(
                        policy.continuation(),
                        store.root(),
                        &store.portable_artifact_paths(),
                    )
                    .map_err(cleanup_recovery::unavailable)?,
                };
                if exported.manifest().outcomes != outcomes
                    || exported.manifest().artifacts != expected
                {
                    return Err(cleanup_recovery::unavailable(
                        "existing handoff differs from its export source",
                    ));
                }
            }
            store
                .remember_handoff(exported.manifest())
                .map_err(cleanup_recovery::unavailable)?;
        } else {
            let source_root = store.root().to_path_buf();
            let transferable = store.portable_artifact_paths();
            continuation::HandoffExporter::export_before_publish(
                policy.continuation(),
                &source_root,
                output,
                &identity,
                next_generation,
                next_nonce.clone(),
                target,
                outcomes,
                &transferable,
                &redactions,
                expected_artifacts.as_deref(),
                |manifest| {
                    store
                        .remember_handoff(manifest)
                        .map_err(|error| std::io::Error::other(error).into())
                },
            )
            .map_err(cleanup_recovery::unavailable)?;
        }
        generations
            .complete_export(&lease)
            .map_err(|error| AppError::Unavailable(error.to_string()))?;
        return Ok(adapt_segment_exit(
            context_source,
            through,
            store.cumulative_outcome(),
        ));
    }

    if !graph_recovery {
        store
            .reconcile_stage_logs()
            .map_err(cleanup_recovery::unavailable)?;
        if matches!(
            claim.action,
            continuation::RecoveryAction::ResumeJournal { .. }
        ) {
            store
                .recover_interrupted_steps()
                .map_err(cleanup_recovery::unavailable)?;
        }
    }
    let states = store.state_snapshot();
    if matches!(
        claim.action,
        continuation::RecoveryAction::None | continuation::RecoveryAction::ResumeClaim { .. }
    ) {
        let cursor = states.values().filter(|state| state.is_terminal()).count() as u64;
        generations
            .mark_executing(&lease, cursor)
            .map_err(|error| AppError::Unavailable(error.to_string()))?;
    }

    let raw = snapshot
        .rehydrate(Box::new(ManagedCiEnv::new(context.clone())))
        .map_err(|error| AppError::Config(error.to_string()))?;
    let selection = Selection {
        profile: snapshot.selected_profile.clone(),
        pipeline: Some(snapshot.selected_pipeline.clone()),
    };
    if graph_recovery
        && plan
            .node(&target)
            .and_then(|node| node.payload().built_in_kind())
            == Some(config::StepKind::ReportPublish)
    {
        Box::pin(cleanup_recovery::with_heartbeat(
            &generations,
            &lease,
            policy,
            &cancellation,
            |token| {
                Box::pin(cleanup_recovery::report(
                    &mut store, &plan, &target, &snapshot, policy, &context, token,
                ))
            },
        ))
        .await?;
    }
    let cumulative = if graph_recovery {
        store.cumulative_outcome()
    } else {
        let branches = store
            .completed_gateway_branches(&plan, &states)
            .map_err(cleanup_recovery::unavailable)?;
        let segment_scope = continuation_config_scope(&continuation_delta(&prefix, &states, &branches));
        let mut config = config::resolve_config_for_segment(raw, selection, &segment_scope, policy)
            .map_err(config_error)?;
        let pinned_options = if matches!(&config.executor, config::ExecutorConfig::Docker(_)) {
            Some(
                docker_options
                    .pin_continuation(snapshot.docker_identity.as_ref())
                    .map_err(executor_bootstrap_error)?,
            )
        } else {
            docker_options
                .is_requested()
                .then(|| docker_options.clone())
        };
        config.project = store.root().join("v8project.yaml");
        store.set_redactions(config.redactions.clone());
        let heartbeat_period = std::cmp::max(
            policy.continuation().process_lease / 3,
            std::time::Duration::from_secs(1),
        );
        if terminal_frontier && handoff_out.is_none() {
            store.mark_final_segment_without_export(lease.generation).map_err(cleanup_recovery::unavailable)?;
        }
        let summary = {
            let execution_cancellation = cancellation.child_token();
            let mut execution = Box::pin(execute_managed_prefix(
                &mut store,
                &config,
                &plan,
                &prefix,
                true,
                pinned_options,
                None,
                execution_cancellation.clone(),
            ));
            let mut heartbeat = tokio::time::interval_at(
                tokio::time::Instant::now() + heartbeat_period,
                heartbeat_period,
            );
            loop {
                tokio::select! {
                    result = &mut execution => break result?,
                    _ = heartbeat.tick() => {
                        if let Err(error) = generations.renew(
                            &lease,
                            policy.continuation().process_lease,
                        ) {
                            execution_cancellation.cancel();
                            // Drain the active operation before dropping its process owner.
                            // A server restore may still be completing a critical write.
                            let _ = execution.await;
                            return Err(AppError::Unavailable(format!(
                                "cannot renew generation process lease: {error}"
                            )));
                        }
                    }
                }
            }
        };
        let cumulative = store
            .record_cumulative_outcome(summary.exit_code())
            .map_err(|error| AppError::Unavailable(error.to_string()))?;

        if terminal_frontier && handoff_out.is_none() {
            store.reopen_failed_final_segment(&generations).map_err(cleanup_recovery::unavailable)?;
            let exit = store
                .finish_with_retention(cumulative, !config.cleanup.enabled)
                .map_err(|error| AppError::Unavailable(error.to_string()))?;
            drop(store);
            clean_stale_managed_runs(policy);
            return Ok(adapt_segment_exit(context_source, through, exit));
        }
        cumulative
    };
    let output = handoff_out.ok_or_else(|| {
        AppError::Config("--handoff-out is required before the final pipeline frontier".to_owned())
    })?;
    let expected_artifacts = recovery_export_artifacts(&store, policy.continuation())?;
    let pending_digest = continuation_export_digest(&store, &target, expected_artifacts.as_deref())?;
    let pending = generations
        .mark_handoff_pending(&lease, pending_digest)
        .map_err(|error| AppError::Unavailable(error.to_string()))?;
    let next_generation = lease
        .generation
        .checked_add(1)
        .ok_or_else(|| AppError::Unavailable("generation overflow".to_owned()))?;
    let next_nonce = pending
        .pending_next_nonce
        .clone()
        .ok_or_else(|| AppError::Unavailable("next handoff nonce is missing".to_owned()))?;
    let outcomes = store
        .state_snapshot()
        .into_iter()
        .filter(|(_, state)| state.is_terminal())
        .collect();
    let source_root = store.root().to_path_buf();
    let transferable = store.portable_artifact_paths();
    let redactions = store.redactions();
    continuation::HandoffExporter::export_before_publish(
        policy.continuation(),
        &source_root,
        output,
        &identity,
        next_generation,
        next_nonce.clone(),
        target,
        outcomes,
        &transferable,
        &redactions,
        expected_artifacts.as_deref(),
        |manifest| {
            store
                .remember_handoff(manifest)
                .map_err(|error| std::io::Error::other(error).into())
        },
    )
    .map_err(|error| AppError::Unavailable(error.to_string()))?;
    let next = generations
        .complete_export(&lease)
        .map_err(|error| AppError::Unavailable(error.to_string()))?;
    if next.generation != next_generation || next.nonce != next_nonce {
        return Err(AppError::Unavailable(
            "exported handoff generation differs from durable state".to_owned(),
        ));
    }
    Ok(adapt_segment_exit(context_source, through, cumulative))
}

fn adapt_segment_exit(
    context_source: Option<CiContextSource>,
    through: &str,
    exit: AppExitCode,
) -> AppExitCode {
    if matches!(
        context_source,
        Some(CiContextSource::Gitflic | CiContextSource::Gitlab)
    ) && through == config::StepKind::Cleanup.identity()
        && exit == AppExitCode::Test
    {
        AppExitCode::Success
    } else {
        exit
    }
}

fn continuation_delta<'a>(
    prefix: &domain::PlanPrefix<'a>,
    states: &std::collections::BTreeMap<domain::StepId, domain::StepState>,
    branches: &std::collections::BTreeMap<domain::StepId, domain::GatewayBranch>,
) -> domain::PlanPrefix<'a> {
    let mut excluded = std::collections::BTreeSet::new();
    loop {
        let before = excluded.len();
        for &node in &prefix.nodes {
            if matches!(states.get(node.id()), None | Some(domain::StepState::Pending))
                && node.excluded_by_gateway(
                    |id| excluded.contains(id) || states.get(id).is_some_and(domain::StepState::is_terminal),
                    |id| branches.get(id).copied(),
                    |id| excluded.contains(id) || states.get(id).is_some_and(domain::StepState::skipped_by_gateway),
                )
            {
                excluded.insert(node.id().clone());
            }
        }
        if excluded.len() == before {
            break;
        }
    }
    let nodes = prefix.nodes.iter().copied()
        .filter(|node| !excluded.contains(node.id())
            && !states.get(node.id()).is_some_and(domain::StepState::is_terminal))
        .collect();
    domain::PlanPrefix { target: prefix.target, nodes }
}

fn continuation_config_scope(delta: &domain::PlanPrefix<'_>) -> Vec<config::StepKind> {
    delta.nodes.iter().filter_map(|node| node.payload().built_in_kind()).collect()
}

fn validate_continuation_inputs(
    plan: &domain::Plan,
    delta: &domain::PlanPrefix<'_>,
    states: &std::collections::BTreeMap<domain::StepId, domain::StepState>,
) -> Result<(), AppError> {
    steps::sonar::validate_continuation_checkout(delta, states)
        .map_err(|error| AppError::Config(error.to_string()))?;
    plan.validate_continuation_delta(delta, &continuation_completions(plan, states))
        .map_err(|error| AppError::Config(error.to_string()))
}

fn continuation_completions(
    plan: &domain::Plan,
    states: &std::collections::BTreeMap<domain::StepId, domain::StepState>,
) -> Vec<domain::Completion> {
    states
        .iter()
        .filter_map(|(id, state)| match state {
            domain::StepState::Succeeded if plan.node(id).and_then(|node| node.payload().built_in_kind())
                .is_some_and(config::StepKind::is_release_builder) => {
                Some(domain::Completion::artifact_succeeded(id.clone()))
            }
            domain::StepState::Succeeded => Some(domain::Completion::succeeded(id.clone())),
            state if state.skipped_by_gateway() => Some(domain::Completion::GatewaySkipped(id.clone())),
            state if state.is_terminal() => Some(domain::Completion::terminal(id.clone())),
            _ => None,
        })
        .collect()
}

fn validate_imported_handoff(
    store: &RunStore,
    imported: &continuation::ImportedHandoff,
    snapshot: &config::CanonicalConfigSnapshot,
) -> Result<(), AppError> {
    validate_handoff_state(imported, snapshot, &store.state_snapshot(), |path| {
        store.artifact_metadata(path)
    })
}

fn validate_handoff_state(
    imported: &continuation::ImportedHandoff,
    snapshot: &config::CanonicalConfigSnapshot,
    states: &std::collections::BTreeMap<domain::StepId, domain::StepState>,
    artifact_lookup: impl Fn(&str) -> Option<run_store::ArtifactMetadata>,
) -> Result<(), AppError> {
    if imported.manifest().docker_image_id.as_deref()
        != snapshot
            .docker_identity
            .as_ref()
            .map(|identity| identity.image_id.as_str())
    {
        return Err(AppError::Unavailable(
            "handoff Docker image differs from authoritative snapshot".into(),
        ));
    }
    if imported
        .manifest()
        .outcomes
        .iter()
        .any(|(id, state)| states.get(id) != Some(state))
    {
        return Err(AppError::Unavailable(
            "handoff outcomes differ from authoritative managed state".to_owned(),
        ));
    }
    for artifact in &imported.manifest().artifacts {
        let Some(relative) = artifact.path.to_str() else {
            return Err(AppError::Unavailable(
                "invalid handoff artifact path".to_owned(),
            ));
        };
        if matches!(relative, "run.json" | "plan.json" | "ci-context.json") {
            continue;
        }
        let expected = if relative == "inputs/syntax-exceptions.txt" {
            snapshot
                .syntax_exceptions
                .as_ref()
                .map(|frozen| run_store::ArtifactMetadata {
                    relative_path: relative.to_owned(),
                    size: frozen.content.len() as u64,
                    sha256: frozen.sha256.clone(),
                })
        } else {
            artifact_lookup(relative)
        }
        .ok_or_else(|| {
            AppError::Unavailable("handoff artifact is not registered in managed state".to_owned())
        })?;
        if expected.size != artifact.size || expected.sha256 != artifact.sha256 {
            return Err(AppError::Unavailable(
                "handoff artifact differs from authoritative registry".to_owned(),
            ));
        }
    }
    Ok(())
}

fn recovery_export_artifacts(
    store: &RunStore,
    policy: &config::ContinuationPolicy,
) -> Result<Option<Vec<continuation::HandoffArtifact>>, AppError> {
    store
        .graph_recovery()
        .map(|_| {
            continuation::HandoffExporter::source_artifacts(
                policy,
                store.root(),
                &store.portable_artifact_paths(),
            )
            .map_err(cleanup_recovery::unavailable)
        })
        .transpose()
}

fn continuation_export_digest(
    store: &RunStore,
    frontier: &domain::StepId,
    artifacts: Option<&[continuation::HandoffArtifact]>,
) -> Result<String, AppError> {
    if let Some(recovery) = store.graph_recovery() {
        use sha2::{Digest, Sha256};
        let artifacts = artifacts
            .ok_or_else(|| cleanup_recovery::unavailable("missing recovery export artifacts"))?;
        let bytes = serde_json::to_vec(&(frontier, recovery, artifacts))
            .map_err(cleanup_recovery::unavailable)?;
        return Ok(format!("{:x}", Sha256::digest(bytes)));
    }
    continuation_state_digest(&store.state_snapshot(), frontier)
}

fn continuation_state_digest(
    states: &std::collections::BTreeMap<domain::StepId, domain::StepState>,
    frontier: &domain::StepId,
) -> Result<String, AppError> {
    use sha2::{Digest, Sha256};
    let bytes = serde_json::to_vec(&(states, frontier))
        .map_err(|error| AppError::Unavailable(error.to_string()))?;
    Ok(format!("{:x}", Sha256::digest(bytes)))
}

async fn cleanup_local_workspace(
    config_path: &std::path::Path,
    policy: &HostPolicy,
    run_id: &str,
    docker_options: &executor::DockerExecutionOptions,
    cancellation: tokio_util::sync::CancellationToken,
) -> Result<AppExitCode, AppError> {
    let build_root = std::path::absolute(
        config_path
            .parent()
            .unwrap_or_else(|| std::path::Path::new("."))
            .join("build"),
    )
    .map_err(|error| AppError::Unavailable(error.to_string()))?;
    let mut store = RunStore::open_local_workspace(&build_root, run_id)
        .map_err(|error| AppError::Unavailable(error.to_string()))?;
    reconcile_sonar_cleanup(&store).await?;
    if let Some(exit) = store.cleaned_exit() {
        return Ok(exit);
    }
    if store.prepare_workspace().is_none() {
        let resources = store.server_resource_references();
        if !resources.is_empty() {
            store
                .verify_server_resources()
                .map_err(|error| AppError::Unavailable(error.to_string()))?;
            let raw = if let Some(access) = store.cleanup_access() {
                access.rehydrate(Box::new(ProcessEnv))
            } else {
                // Older/literal-credential runs use current access settings.
                // The saved cluster is verified before any session probe, and
                // only saved database references are inspected below.
                load_config(config_path, &ProcessEnv)
                    .map_err(config_error)?
                    .cleanup_config(&Selection {
                        profile: store.selected_profile(),
                        pipeline: None,
                    })
            }
            .map_err(|error| AppError::Config(error.to_string()))?;
            let mut config =
                config::resolve_config_for_segment(raw, Selection::default(), &[], policy)
                    .map_err(config_error)?;
            if store.cleanup_access().is_none() {
                store.restore_cleanup_server_target(&mut config)
                    .map_err(|_| AppError::Unavailable(
                        "Не подтверждены исходные настройки подключения или способ выполнения. Ресурсы сохранены".into()
                    ))?;
            }
            config.project = store.root().join("v8project.yaml");
            store.set_redactions(config.redactions.clone());
            let pinned = if matches!(&config.executor, config::ExecutorConfig::Docker(_)) {
                Some(
                    docker_options
                        .pin_cleanup(store.docker_identity())
                        .map_err(executor_bootstrap_error)?,
                )
            } else {
                None
            };
            let process = SystemProcessPort::new();
            let executor = ExecutorContext::prepare_scoped(
                resumed_executor_config(&config.executor, pinned.as_ref()),
                config.policy.clone(),
                ExecutorLayout {
                    project_root: store.root().to_owned(),
                    run_root: store.root().to_owned(),
                    docker_executable: executable_from_env("V8_CI_DOCKER", "docker"),
                    runner_executable: executable_from_env("V8_CI_RUNNER", "v8-runner"),
                    run_id: run_id.into(),
                },
                &process,
                cancellation.clone(),
                pinned,
                if store.requires_modern_runner() {
                    executor::RunnerRequirement::Required
                } else {
                    executor::RunnerRequirement::NotRequired
                },
            )
            .await
            .map_err(executor_bootstrap_error)?;
            if store.requires_modern_runner() {
                store.verify_resumed_runner(executor.identity())
                    .map_err(|error| AppError::Unavailable(error.to_string()))?;
            }
            composition::verify_retained_server_consumers(
                &config,
                &executor,
                &mut store,
                &resources,
                cancellation.clone(),
            )
            .await
            .map_err(|error| AppError::Unavailable(error.to_string()))?;
        }
        if let Some(identity) = store.docker_identity() {
            docker_options
                .pin_cleanup(Some(identity))
                .map_err(executor_bootstrap_error)?;
            let executable =
                process::resolve_executable(&executable_from_env("V8_CI_DOCKER", "docker"))
                    .map_err(|error| AppError::Unavailable(error.to_string()))?;
            executor::verify_docker_endpoint(
                identity,
                &SystemProcessPort::new(),
                &executable,
                store.root(),
                cancellation.clone(),
            )
            .await
            .map_err(executor_bootstrap_error)?;
        }
        if cancellation.is_cancelled() {
            return Err(AppError::Cancelled("Очистка отменена".into()));
        }
        gui_protocol::notify_run_started(store.root())
            .map_err(|error| AppError::Unavailable(error.to_string()))?;
        return store
            .cleanup_abandoned_run()
            .map_err(|error| AppError::Unavailable(error.to_string()));
    }
    // Resolve the original profile's secrets before exporting diagnostic content.
    // If configuration or credentials are unavailable, leave the volume pending.
    let (raw, request) = if let Some(access) = store.cleanup_access() {
        (
            access
                .rehydrate(Box::new(ProcessEnv))
                .map_err(|error| AppError::Config(error.to_string()))?,
            Selection::default(),
        )
    } else {
        (
            load_config(config_path, &ProcessEnv).map_err(config_error)?,
            Selection {
                profile: store.selected_profile(),
                pipeline: None,
            },
        )
    };
    let config = config::resolve_config(raw, request, policy).map_err(config_error)?;
    store.set_redactions(config.redactions);
    let saved = &store
        .prepare_workspace()
        .expect("validated local workspace")
        .docker_identity;
    let pinned = docker_options
        .pin_cleanup(Some(saved))
        .map_err(executor_bootstrap_error)?;
    let process = SystemProcessPort::new();
    let executor = executor::DockerExecutor::prepare_workspace_cleanup(
        saved.clone(),
        policy.clone(),
        ExecutorLayout {
            project_root: store.root().to_owned(),
            run_root: store.root().to_owned(),
            docker_executable: executable_from_env("V8_CI_DOCKER", "docker"),
            runner_executable: executable_from_env("V8_CI_RUNNER", "v8-runner"),
            run_id: run_id.into(),
        },
        &process,
        cancellation.clone(),
        pinned,
    )
    .await
    .map_err(executor_bootstrap_error)?;
    gui_protocol::notify_run_started(store.root())
        .map_err(|error| AppError::Unavailable(error.to_string()))?;
    executor::docker_prepare::DockerPrepareWorkspace::reconcile(&executor, &mut store)
        .await
        .map_err(executor_bootstrap_error)?;
    if cancellation.is_cancelled() {
        return Err(AppError::Cancelled("cleanup cancellation requested".into()));
    }
    store
        .cleanup_abandoned_run()
        .map_err(|error| AppError::Unavailable(error.to_string()))
}

async fn reconcile_sonar_cleanup(store: &RunStore) -> Result<(), AppError> {
    if !store.sonar_cleanup_pending() {
        return Ok(());
    }
    let docker_executable =
        process::resolve_executable(&executable_from_env("V8_CI_DOCKER", "docker"))
            .map_err(|error| AppError::Unavailable(error.to_string()))?;
    let layout = executor::ExecutorLayout {
        project_root: store.root().to_owned(),
        run_root: store.root().to_owned(),
        run_id: store
            .root()
            .file_name()
            .unwrap_or_default()
            .to_string_lossy()
            .into_owned(),
        docker_executable,
        runner_executable: std::path::PathBuf::new(),
    };
    executor::sonar::SonarDockerExecutor::new(&SystemProcessPort::new())
        .reconcile_sonar_resources(&layout, &store.root().join("sonar-resources.json"))
        .await
        .map_err(|error| AppError::Unavailable(error.to_string()))
}

async fn cleanup_managed_run(
    policy: &HostPolicy,
    run_id: &str,
    root_id: Option<&str>,
    docker_options: &executor::DockerExecutionOptions,
    cancellation: tokio_util::sync::CancellationToken,
) -> Result<AppExitCode, AppError> {
    let progress = ProgressReporter::stderr(config::RedactionSet::default());
    progress.emit(
        ProgressLevel::Info,
        format!("Cleanup started: run={run_id}"),
    );
    let (locator, identity, context) =
        RunStore::locate_manual_cleanup(policy.continuation(), run_id, root_id)
            .map_err(|error| AppError::Unavailable(error.to_string()))?;
    let (mut store, plan, snapshot) = RunStore::open_managed(
        policy.continuation(),
        &locator,
        &identity,
        &context,
        config::RedactionSet::default(),
    )
    .map_err(|error| AppError::Unavailable(error.to_string()))?;
    if store.graph_cleanup_was_interrupted() {
        return Err(cleanup_recovery::unavailable(
            run_store::RunStoreError::GraphCleanupInterrupted,
        ));
    }
    if store.graph_recovery().is_some() {
        return Err(cleanup_recovery::unavailable(
            run_store::RunStoreError::GraphRecoveryRequired,
        ));
    }
    gui_protocol::notify_run_started(store.root())
        .map_err(|error| AppError::Unavailable(error.to_string()))?;
    reconcile_sonar_cleanup(&store).await?;
    reconcile_cleanup_external_state(
        &mut store,
        &plan,
        &snapshot,
        policy,
        &context,
        docker_options,
        cancellation.clone(),
    )
    .await?;
    if cancellation.is_cancelled() {
        return Err(AppError::Cancelled("cleanup cancellation requested".into()));
    }
    progress.emit(ProgressLevel::Info, "Cleanup: external state reconciled");
    let result = store
        .cleanup_abandoned_run()
        .map_err(|error| AppError::Unavailable(error.to_string()));
    if result.is_ok() {
        progress.emit(ProgressLevel::Info, "Cleanup: resources released");
    }
    result
}

fn clean_stale_managed_runs(policy: &HostPolicy) {
    let now = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .unwrap_or_default();
    let cutoff = now.saturating_sub(ABANDONED_RUN_RETENTION).as_millis();
    let options = run_store::CleanOptions {
        run_id: None,
        completed_before_unix_ms: cutoff,
        root_id: None,
        dry_run: false,
    };
    match RunStore::clean_managed(policy.continuation(), &options) {
        Ok(report) => eprintln!(
            "[v8-ci] [INFO] Cleanup sweep finished: examined={} removed={} skipped={} failed={} removed_logical_bytes={}",
            report.examined,
            report.removed,
            report.skipped,
            report.failed,
            report.removed_logical_bytes
        ),
        Err(error) => eprintln!("[v8-ci] [ERROR] Cleanup sweep failed: {error}"),
    }
}

struct CleanCommandOptions {
    older_than: std::time::Duration,
    root_id: Option<String>,
    run_id: Option<String>,
    local: bool,
    dry_run: bool,
    json: bool,
}

fn clean_state(
    config_path: &std::path::Path,
    policy: &HostPolicy,
    options: CleanCommandOptions,
) -> Result<AppExitCode, AppError> {
    let CleanCommandOptions {
        older_than,
        root_id,
        run_id,
        local,
        dry_run,
        json,
    } = options;
    let local_target = local;
    if root_id.is_some() && !local_target && !policy.continuation().is_enabled() {
        return Err(AppError::Config(
            "clean --root-id requires an enabled --policy continuation configuration".to_owned(),
        ));
    }
    if let Some(id) = root_id.as_deref()
        && !local_target
        && !policy.continuation().managed_state_roots.contains_key(id)
    {
        return Err(AppError::Config(format!(
            "clean root-id is not present in continuation policy: {id}"
        )));
    }
    let now = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map_err(|error| AppError::Unavailable(error.to_string()))?
        .as_millis();
    let cutoff = if run_id.is_some() {
        0
    } else {
        now.checked_sub(older_than.as_millis()).ok_or_else(|| {
            AppError::Config("clean retention exceeds current Unix time".to_owned())
        })?
    };
    let options = run_store::CleanOptions {
        run_id,
        completed_before_unix_ms: cutoff,
        root_id: if local { Some("local".into()) } else { root_id },
        dry_run,
    };
    let mut roots = Vec::new();
    let mut report = if options.root_id.is_none() || local_target {
        let build_root = std::path::absolute(
            config_path
                .parent()
                .unwrap_or_else(|| std::path::Path::new("."))
                .join("build"),
        )
        .map_err(|error| AppError::Unavailable(error.to_string()))?;
        roots.push(clean_report::CleanRoot {
            root_id: "local".into(),
            path: build_root.join("v8-ci"),
            kind: "local".into(),
        });
        RunStore::clean_local(&build_root, &options)
            .map_err(|error| AppError::Unavailable(error.to_string()))?
    } else {
        CleanReport::default()
    };
    if policy.continuation().is_enabled() && !local_target {
        for (id, path) in &policy.continuation().managed_state_roots {
            if options
                .root_id
                .as_ref()
                .is_none_or(|selected| selected == id)
            {
                roots.push(clean_report::CleanRoot {
                    root_id: id.clone(),
                    path: path.clone(),
                    kind: "managed".into(),
                });
            }
        }
        let managed = RunStore::clean_managed(policy.continuation(), &options)
            .map_err(|error| AppError::Unavailable(error.to_string()))?;
        merge_clean_reports(&mut report, managed);
    }
    if json {
        let wire = clean_report::CleanJsonReport::from_report(
            &report,
            dry_run,
            older_than.as_secs_f64(),
            roots,
        );
        clean_report::write_clean_report(&wire, std::io::stdout().lock())
            .map_err(|error| AppError::Unavailable(error.to_string()))?;
    }
    for action in &report.actions {
        eprintln!(
            "[v8-ci] [INFO] Clean {:?}: root={} run={} logical_bytes={}",
            action.outcome, action.root_id, action.run_id, action.candidate_logical_bytes
        );
    }
    eprintln!(
        "[v8-ci] [INFO] Clean finished: examined={} removed={} skipped={} failed={} candidate_logical_bytes={} removed_logical_bytes={} dry_run={dry_run}",
        report.examined,
        report.removed,
        report.skipped,
        report.failed,
        report.candidate_logical_bytes,
        report.removed_logical_bytes
    );
    if report.failed > 0 {
        Ok(AppExitCode::Infra)
    } else {
        Ok(AppExitCode::Success)
    }
}

fn merge_clean_reports(target: &mut CleanReport, source: CleanReport) {
    target.examined += source.examined;
    target.removed += source.removed;
    target.skipped += source.skipped;
    target.failed += source.failed;
    target.candidate_logical_bytes = target
        .candidate_logical_bytes
        .saturating_add(source.candidate_logical_bytes);
    target.removed_logical_bytes = target
        .removed_logical_bytes
        .saturating_add(source.removed_logical_bytes);
    target.actions.extend(source.actions);
    target.diagnostics.extend(source.diagnostics);
}

async fn reconcile_cleanup_external_state(
    store: &mut RunStore,
    plan: &domain::Plan,
    snapshot: &config::CanonicalConfigSnapshot,
    policy: &HostPolicy,
    context: &ci_context::CiContext,
    docker_options: &executor::DockerExecutionOptions,
    cancellation: tokio_util::sync::CancellationToken,
) -> Result<(), AppError> {
    reconcile_sonar_cleanup(store).await?;
    let raw = snapshot
        .rehydrate(Box::new(ManagedCiEnv::new(context.clone())))
        .map_err(|error| AppError::Config(error.to_string()))?;
    let selection = Selection {
        profile: snapshot.selected_profile.clone(),
        pipeline: Some(snapshot.selected_pipeline.clone()),
    };
    let pending_workspace = store
        .prepare_workspace()
        .is_some_and(|workspace| workspace.is_pending());
    let mut config = if pending_workspace {
        config::resolve_config(raw, selection, policy)
    } else {
        config::resolve_config_for_segment(raw, selection, &[], policy)
    }
    .map_err(config_error)?;
    let pinned_options = if matches!(&config.executor, config::ExecutorConfig::Docker(_)) {
        let pinned = docker_options
            .pin_cleanup(
                store
                    .docker_identity()
                    .or(snapshot.docker_identity.as_ref()),
            )
            .map_err(executor_bootstrap_error)?;
        let identity = executor::DockerIdentity {
            context: pinned.context.clone().unwrap_or_default(),
            endpoint: pinned.expected_endpoint.clone().unwrap_or_default(),
            image_id: pinned.expected_image_id.clone().unwrap_or_default(),
        };
        let executable =
            process::resolve_executable(&executable_from_env("V8_CI_DOCKER", "docker"))
                .map_err(|error| AppError::Unavailable(error.to_string()))?;
        executor::verify_docker_endpoint(
            &identity,
            &SystemProcessPort::new(),
            &executable,
            store.root(),
            cancellation.clone(),
        )
        .await
        .map_err(executor_bootstrap_error)?;
        Some(pinned)
    } else if docker_options.is_requested() {
        return Err(AppError::Config(
            "Docker execution options require a Docker executor".into(),
        ));
    } else {
        None
    };
    if matches!(&config.infobase, config::InfobaseConfig::File(_))
        && !store
            .prepare_workspace()
            .is_some_and(|workspace| workspace.is_pending())
    {
        return Ok(());
    }
    config.project = store.root().join("v8project.yaml");
    store.set_redactions(config.redactions.clone());
    let process = SystemProcessPort::new();
    let run_id = store
        .identity()
        .map(|identity| identity.run_id.clone())
        .ok_or_else(|| AppError::Unavailable("managed identity is not bound".to_owned()))?;
    let executor = ExecutorContext::prepare_with_options(
        resumed_executor_config(&config.executor, pinned_options.as_ref()),
        config.policy.clone(),
        ExecutorLayout {
            project_root: snapshot.project_root.clone(),
            run_root: store.root().to_path_buf(),
            docker_executable: executable_from_env("V8_CI_DOCKER", "docker"),
            runner_executable: executable_from_env("V8_CI_RUNNER", "v8-runner"),
            run_id: run_id.clone(),
        },
        &process,
        cancellation,
        pinned_options,
    )
    .await
    .map_err(executor_bootstrap_error)?;
    let config = config.for_plan(plan);
    let mut pipeline = composition::PipelineStepExecutor::new(&config, &executor, run_id)
        .map_err(|error| AppError::Unavailable(error.to_string()))?;
    pipeline
        .reconcile_cleanup_external_state(store)
        .await
        .map_err(|error| AppError::Unavailable(error.to_string()))
}

// Keep independent runner/scanner identities explicit alongside run policy.
#[allow(clippy::too_many_arguments)]
async fn run_pipeline(
    config_path: &std::path::Path,
    config: &config::ResolvedConfig,
    pipeline: &str,
    cleanup_access: Option<config::CanonicalConfigSnapshot>,
    keep_failed_infobase: bool,
    docker_options: &executor::DockerExecutionOptions,
    sonar_options: &executor::DockerExecutionOptions,
    cancellation: tokio_util::sync::CancellationToken,
) -> Result<AppExitCode, AppError> {
    if cancellation.is_cancelled() {
        return Err(AppError::Cancelled(
            "invocation cancellation requested".into(),
        ));
    }
    let plan =
        Planner::build(config, pipeline).map_err(|error| AppError::Config(error.to_string()))?;
    let effective = config.for_plan(&plan);
    let config = effective.as_ref();
    let build_root = config_path
        .parent()
        .unwrap_or_else(|| std::path::Path::new("."))
        .join("build");
    let mut store = RunStore::create(&build_root, config.redactions.clone())
        .map_err(|error| AppError::Unavailable(error.to_string()))?;
    store
        .set_execution_intent(&plan)
        .map_err(|error| AppError::Unavailable(error.to_string()))?;
    store
        .set_cleanup_access(cleanup_access, config)
        .map_err(|error| AppError::Unavailable(error.to_string()))?;
    if let Some(bytes) = config.syntax.exception_bytes() {
        store
            .freeze_syntax_exceptions(bytes)
            .map_err(|error| AppError::Unavailable(error.to_string()))?;
    }
    gui_protocol::notify_run_started(store.root())
        .map_err(|error| AppError::Unavailable(error.to_string()))?;
    let run_id = store
        .root()
        .file_name()
        .and_then(|value| value.to_str())
        .unwrap_or("run")
        .to_owned();
    let progress = ProgressReporter::stderr(config.redactions.clone());
    let started = std::time::Instant::now();
    store
        .write_profile(config.selected_profile.as_deref())
        .map_err(|error| AppError::Unavailable(error.to_string()))?;
    let result = async {
        let resources = composition::server_resources(config, &plan);
        if !resources.is_empty() {
            store
                .record_server_resources(&resources)
                .map_err(|error| AppError::Unavailable(error.to_string()))?;
        }

        let process = SystemProcessPort::new();
        let project_root = config
            .project
            .parent()
            .unwrap_or_else(|| std::path::Path::new("."))
            .to_path_buf();
        let context = match ExecutorContext::prepare_scoped(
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
            (docker_options.is_requested()
                || crate::executor::docker_prepare::should_use_workspace(
                    cfg!(windows),
                    matches!(config.executor, config::ExecutorConfig::Docker(_)),
                    matches!(config.infobase, config::InfobaseConfig::File(_)),
                ))
            .then(|| docker_options.clone())
            .filter(|_| {
                config.sonar.is_none()
                    || matches!(config.executor, config::ExecutorConfig::Docker(_))
            }),
            runner_requirement(config),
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
        if config.requires_runner() {
            eprintln!("v8-runner version {}", context.identity().version);
            store
                .write_runner_identity(context.identity())
                .map_err(|error| AppError::Unavailable(error.to_string()))?;
        }
        progress.emit(
            ProgressLevel::Info,
            format!(
                "Run started: {run_id}; version={}; profile={}",
                env!("CARGO_PKG_VERSION"),
                config.selected_profile.as_deref().unwrap_or("default")
            ),
        );
        if let Some(identity) = context.docker_identity() {
            store
                .write_docker_identity(identity)
                .map_err(|error| AppError::Unavailable(error.to_string()))?;
        }
        freeze_release_extensions(&mut store, config, &plan, &context)?;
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
        let mut executor =
            match composition::PipelineStepExecutor::new(config, &context, run_id.clone()) {
                Ok(executor) => executor.with_sonar_options(sonar_options.clone()),
                Err(error) => {
                    let message = error.to_string();
                    store
                        .record_error(None, "composition.initialize", &message)
                        .map_err(|audit| AppError::Unavailable(audit.to_string()))?;
                    return Err(AppError::Unavailable(message));
                }
            };
        let mut scheduler =
            Scheduler::new_with_progress(&mut store, cancellation, progress.clone());
        let result = if plan.execution().mode == config::PipelineExecutionMode::Graph {
            executor.enable_graph(&plan);
            let checks = composition::GraphPipelineExecutor::new(config, &context, run_id.clone())
                .with_sonar_options(sonar_options.clone());
            scheduler
                .run_graph(&plan, None, &checks, &mut executor)
                .await
        } else {
            scheduler.run_serial(&plan, &mut executor).await
        };
        let summary = match result {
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
    let completed = finish_pipeline(
        &mut store,
        result,
        keep_failed_infobase,
        !config.cleanup.enabled
            || config
                .execution_scope
                .as_ref()
                .is_some_and(|scope| !scope.kinds.contains(&config::StepKind::Cleanup)),
    );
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
    if let Ok(exit) = &completed
        && !gui_protocol::events_enabled()
    {
        let mut result = serde_json::json!({ "run_id": run_id, "exit": exit });
        if let Ok(Some(sonar)) = store.sonar_result() {
            result["sonarqube"] =
                serde_json::to_value(sonar).map_err(|e| AppError::Unavailable(e.to_string()))?;
        }
        println!("{result}");
    }
    completed
}

fn runner_requirement(config: &config::ResolvedConfig) -> executor::RunnerRequirement {
    if config.requires_runner() {
        executor::RunnerRequirement::Required
    } else {
        executor::RunnerRequirement::NotRequired
    }
}

fn sonar_options_from_docker(
    options: Option<&executor::DockerExecutionOptions>,
) -> executor::DockerExecutionOptions {
    executor::DockerExecutionOptions {
        context: options.and_then(|o| o.context.clone()),
        expected_endpoint: options.and_then(|o| o.expected_endpoint.clone()),
        expected_image_id: None,
    }
}

fn clear_gitlab_sonar_reports_before_run(config_path: &std::path::Path) -> Result<(), AppError> {
    if std::env::var("GITLAB_CI").as_deref() != Ok("true") {
        return Ok(());
    }
    let Some(root) = std::env::var_os("CI_PROJECT_DIR").map(std::path::PathBuf::from) else {
        return Ok(());
    };
    let canonical_root = root
        .canonicalize()
        .map_err(|e| AppError::Config(e.to_string()))?;
    let config = config_path
        .canonicalize()
        .map_err(|e| AppError::Config(e.to_string()))?;
    if !config.starts_with(&canonical_root) {
        return Err(AppError::Config(
            "GitLab config is outside CI_PROJECT_DIR".into(),
        ));
    }
    let export = root.join("build/sonar");
    if export.exists() {
        steps::sonar::GitLabSonarExport::new(&root, &export)
            .and_then(|export| export.clear())
            .map_err(|e| AppError::Unavailable(e.to_string()))?;
    }
    Ok(())
}

fn finish_pipeline(
    store: &mut RunStore,
    result: Result<AppExitCode, AppError>,
    keep_failed_infobase: bool,
    force_retention: bool,
) -> Result<AppExitCode, AppError> {
    let requested = result
        .as_ref()
        .map_or_else(AppError::exit_code, |code| *code);
    match store.finish_with_retention(
        requested,
        force_retention || (keep_failed_infobase && requested != AppExitCode::Success),
    ) {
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
    #[test]
    fn continuation_scope_keeps_joined_and_undecided_gateway_targets() {
        use super::config::StepKind;
        use super::domain::{Dependency, GatewayBranch, PlanNode, PlanPrefix, StepId, StepOrdinal, StepPayload, StepState};
        use std::collections::BTreeMap;

        let gate = StepId::new("gate");
        let target = |kind: StepKind, ordinal, via| {
            PlanNode::new(
                StepId::new(kind.identity()),
                StepOrdinal::new(ordinal),
                StepPayload::BuiltIn { kind, timeout: None, retry: 0 },
                vec![Dependency::Gateway { controller: gate.clone(), branch: GatewayBranch::No, via }],
            )
        };
        let sonar = target(StepKind::SonarScan, 0, vec![]);
        let unit = target(StepKind::Yaxunit, 1, vec![StepId::new("opposite-check")]);
        let prefix = PlanPrefix { target: unit.id(), nodes: vec![&sonar, &unit] };

        let delta = super::continuation_delta(&prefix, &BTreeMap::new(), &BTreeMap::new());
        assert_eq!(super::continuation_config_scope(&delta), [StepKind::SonarScan, StepKind::Yaxunit]);

        let states = BTreeMap::from([(gate.clone(), StepState::Succeeded)]);
        let branches = BTreeMap::from([(gate, GatewayBranch::Yes)]);
        let delta = super::continuation_delta(&prefix, &states, &branches);
        assert_eq!(super::continuation_config_scope(&delta), [StepKind::Yaxunit]);
        assert!(super::steps::sonar::validate_continuation_checkout(&delta, &states).is_ok());
    }

    #[test]
    fn gateway_segment_resolves_sonar_token_only_inside_the_boundary() {
        let raw: config::RawConfig = serde_yaml::from_str(r#"
version: 2
default_pipeline: ci
pipelines:
  ci:
    steps:
      - {id: first, step: exec, command: example}
      - {id: scan, step: sonar.scan, needs: [first]}
      - {id: route, step: gateway, phase: result, needs: [scan], then: [message]}
      - {id: message, step: notify.send}
"#).unwrap();
        let resolve = |target: &str| super::resolve_segment_config(
            raw.clone(), Selection::default(), &HostPolicy::deny_all(), &SegmentBoundary::Through(target.into()),
        );
        assert!(resolve("first").unwrap().sonar.is_none());
        assert!(resolve("scan").unwrap_err().to_string().contains("sonar configuration is required"));
    }

    #[test]
    fn managed_segment_refuses_incomplete_or_duplicate_database_assignments() {
        for (names, expected) in [
            (",second", "stage first: database is missing"),
            ("same,SAME", "stage second: database is already assigned to stage first"),
        ] {
            let raw = serde_yaml::from_str(&format!(r#"
version: 2
default_pipeline: ci
infobase:
  type: server
  seed: base.dt
  server: localhost
  user: Admin
  dbms: {{kind: postgresql, server: localhost, user: postgres, password: '${{PG_PASSWORD}}'}}
  databases: {{prepare: prep_db, va: '{names}'}}
  locks: {{root: locks}}
pipelines:
  ci:
    steps:
      - {{id: prep, step: v8.prepare}}
      - {{id: first, step: v8.test.va, needs: [prep]}}
      - {{id: second, step: v8.test.va, needs: [prep]}}
"#)).unwrap();
            let result = super::resolve_segment_config(
                raw,
                super::Selection::default(),
                &super::HostPolicy::deny_all(),
                &super::SegmentBoundary::Through("v8.prepare".into()),
            );
            let error = result.unwrap_err().to_string();
            assert!(error.contains(expected), "{error}");
        }
    }

    #[test]
    fn validation_root_is_retained_only_when_cleanup_is_uncertain() {
        let root = super::ValidationRoot::create().unwrap();
        let path = root.path().to_owned();
        drop(root);
        assert!(!path.exists());

        let mut root = super::ValidationRoot::create().unwrap();
        let path = root.path().to_owned();
        root.preserve();
        drop(root);
        assert!(path.exists());
        std::fs::remove_dir_all(path).unwrap();
    }
    #[test]
    fn resumed_docker_uses_saved_id_instead_of_retagged_reference() {
        let configured = config::ExecutorConfig::Docker(config::DockerExecutorConfig {
            image: "registry.example/app:latest".into(),
            env: Default::default(),
            extra_hosts: Default::default(),
            mounts: vec![],
        });
        let options = executor::DockerExecutionOptions {
            expected_image_id: Some("sha256:original".into()),
            ..Default::default()
        };
        let resumed = resumed_executor_config(&configured, Some(&options));
        let config::ExecutorConfig::Docker(docker) = resumed else {
            panic!("Docker config")
        };
        assert_eq!(docker.image, "sha256:original");
        let config::ExecutorConfig::Docker(original) = configured else {
            panic!("Docker config")
        };
        assert_eq!(original.image, "registry.example/app:latest");
    }
    #[test]
    fn executor_bootstrap_cancellation_keeps_cancelled_exit() {
        let error = super::executor_bootstrap_error(super::executor::ExecutorError::Process(
            super::ProcessError::Cancelled,
        ));
        assert_eq!(error.exit_code(), super::AppExitCode::Cancelled);
        let error =
            super::executor_bootstrap_error(super::executor::ExecutorError::InvalidImageIdentity);
        assert_eq!(error.exit_code(), super::AppExitCode::Infra);
    }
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

    #[test]
    fn host_policy_loads_bounded_continuation_roots_relative_to_policy() {
        let temp = tempfile::tempdir().expect("policy directory");
        let path = temp.path().join("host-policy.yaml");
        std::fs::write(
            &path,
            "continuation:\n  managed_state_roots: { primary: state }\n  ci_export_roots: [exports]\n  durable_lock_root: locks\n  runner_instance_id: runner-1\n  process_lease: 30s\n  max_handoff_bytes: 1048576\n  max_handoff_files: 32\n  max_handoff_file_bytes: 524288\n  trusted_tool_roots: [tools]\n",
        )
        .expect("write policy");

        let loaded = load_policy(Some(&path)).expect("load policy");
        assert!(loaded.continuation().is_enabled());
        assert_eq!(
            loaded.continuation().managed_state_roots["primary"],
            temp.path().join("state")
        );
    }

    #[test]
    fn gitlab_cleanup_matches_gitflic_exit_mapping() {
        for exit in [
            AppExitCode::Success,
            AppExitCode::Test,
            AppExitCode::Config,
            AppExitCode::Infra,
            AppExitCode::Cancelled,
        ] {
            assert_eq!(
                adapt_segment_exit(Some(CiContextSource::Gitlab), "v8.cleanup", exit),
                adapt_segment_exit(Some(CiContextSource::Gitflic), "v8.cleanup", exit),
            );
            assert_eq!(
                adapt_segment_exit(Some(CiContextSource::Gitlab), "report.publish", exit),
                exit,
            );
        }
    }

    #[test]
    fn gitflic_cleanup_maps_only_test_exit_to_process_success() {
        assert_eq!(
            adapt_segment_exit(
                Some(cli::CiContextSource::Gitflic),
                config::StepKind::Cleanup.identity(),
                AppExitCode::Test,
            ),
            AppExitCode::Success
        );
        for exit in [
            AppExitCode::Success,
            AppExitCode::Config,
            AppExitCode::Infra,
            AppExitCode::Cancelled,
        ] {
            assert_eq!(
                adapt_segment_exit(
                    Some(cli::CiContextSource::Gitflic),
                    config::StepKind::Cleanup.identity(),
                    exit,
                ),
                exit
            );
        }
        assert_eq!(
            adapt_segment_exit(
                Some(cli::CiContextSource::Gitflic),
                config::StepKind::NotifySend.identity(),
                AppExitCode::Test,
            ),
            AppExitCode::Test
        );
        assert_eq!(
            adapt_segment_exit(
                None,
                config::StepKind::Cleanup.identity(),
                AppExitCode::Test
            ),
            AppExitCode::Test
        );
    }

    #[test]
    fn continuation_rejects_a_different_trusted_binary_identity() {
        let expected = continuation::TrustedBinaryIdentity {
            product: "v8-ci".to_owned(),
            version: semver::Version::parse("0.1.5").unwrap(),
            sha256: "a".repeat(64),
            canonical_path: std::path::PathBuf::from("/tools/v8-ci"),
        };
        let mut actual = expected.clone();
        actual.sha256 = "b".repeat(64);

        assert!(ensure_same_binary_identity(&expected, &expected).is_ok());
        assert!(ensure_same_binary_identity(&expected, &actual).is_err());
    }
}
