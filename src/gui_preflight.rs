use crate::{AppError, config, continuation, executor, planner::Planner, process::ProcessPort};
use std::path::{Path, PathBuf};
use tokio_util::sync::CancellationToken;

#[derive(Clone, Debug)]
pub struct StagedPreflightRequest {
    pub config_path: PathBuf,
    pub policy_path: Option<PathBuf>,
    pub profile: Option<String>,
    pub pipeline: Option<String>,
    pub context: Option<PathBuf>,
    pub ci_context: Option<crate::ci_context::CiContext>,
    pub boundary: crate::cli::SegmentBoundary,
    pub handoff_in: Option<PathBuf>,
    pub handoff_out: Option<PathBuf>,
    pub docker_context: Option<String>,
    pub expected_image_id: Option<String>,
    pub expected_endpoint: Option<String>,
}

pub async fn validate_staged(
    request: StagedPreflightRequest,
    port: &dyn ProcessPort,
    cancellation: CancellationToken,
) -> Result<(), AppError> {
    if cancellation.is_cancelled() {
        return Err(AppError::Cancelled("preflight cancelled".into()));
    }
    let policy = crate::load_policy(request.policy_path.as_deref())?;
    let continuation = policy.continuation();
    continuation
        .validate()
        .map_err(|error| AppError::Config(error.to_string()))?;
    if !continuation.is_enabled() {
        return Err(AppError::Config(
            "staged preflight requires continuation policy".into(),
        ));
    }
    // Check existing roots without creating directories, leases or a run UUID.
    for root in continuation
        .managed_state_roots
        .values()
        .chain(continuation.ci_export_roots.iter())
        .chain(continuation.trusted_tool_roots.iter())
        .chain(std::iter::once(&continuation.durable_lock_root))
    {
        checked_directory(root)?;
    }
    let context = match (request.context.as_deref(), request.ci_context.clone()) {
        (Some(path), None) => crate::read_ci_context(path)?,
        (None, Some(context)) => context,
        _ => {
            return Err(AppError::Config(
                "exactly one CI context source is required".into(),
            ));
        }
    };
    context
        .validate()
        .map_err(|error| AppError::Config(error.to_string()))?;
    let current_binary =
        std::env::current_exe().map_err(|error| AppError::Unavailable(error.to_string()))?;
    continuation::verify_trusted_binary(&current_binary, continuation)
        .map_err(|error| AppError::Unavailable(error.to_string()))?;
    if let Some(input) = request.handoff_in.as_deref() {
        // Full authoritative state validation is shared with continuation below.
        continuation::HandoffImporter::inspect_manifest(continuation, input)
            .map_err(|error| AppError::Config(format!("handoff input: {error}")))?;
        return validate_continuation(&request, &policy, &context, port, cancellation).await;
    }
    validate_new_output(&request, continuation)?;
    if request.handoff_out.is_none() && request.boundary.is_cleanup() {
        return validate_indexed_cleanup(&request, &policy, &context, port, cancellation).await;
    }
    let raw = config::load_config(&request.config_path, &crate::ManagedCiEnv::new(context))
        .map_err(crate::config_error)?;
    let pipeline = request
        .pipeline
        .clone()
        .or_else(|| raw.default_pipeline().map(str::to_owned))
        .ok_or_else(|| AppError::Config("staged preflight requires a pipeline".into()))?;
    let selection = config::Selection {
        profile: request.profile.clone(),
        pipeline: Some(pipeline.clone()),
    };
    let snapshot = raw
        .canonical_snapshot(&selection)
        .map_err(|error| AppError::Config(error.to_string()))?;
    crate::emit_selection_banner(
        snapshot.selected_profile.as_deref(),
        Some(&snapshot.selected_pipeline),
    );
    let config = crate::resolve_segment_config(raw, selection, &policy, &request.boundary)?;
    config::validate_static(&config).map_err(crate::config_error)?;
    crate::runner::effective::validate_project_inputs(&config.project, &snapshot.project_root)
        .map_err(|error| AppError::Config(format!("ProjectBound inputs: {error}")))?;
    let canonical_project_root = snapshot
        .project_root
        .canonicalize()
        .map_err(|error| AppError::Config(error.to_string()))?;
    for resource in snapshot.resources.values() {
        if let config::ResourceProvenance::ProjectBound { canonical_path } = resource {
            let path = canonical_path
                .canonicalize()
                .map_err(|error| AppError::Config(error.to_string()))?;
            if !path.starts_with(&canonical_project_root) {
                return Err(AppError::Config("external ProjectBound path".into()));
            }
        }
    }
    let plan =
        Planner::build(&config, &pipeline).map_err(|error| AppError::Config(error.to_string()))?;
    request
        .boundary
        .prefix(&plan)
        .map_err(|error| AppError::Config(error.to_string()))?;
    validate_executor(
        &request,
        &config,
        &snapshot.project_root,
        port,
        cancellation,
    )
    .await
}

fn validate_new_output(
    request: &StagedPreflightRequest,
    policy: &config::ContinuationPolicy,
) -> Result<(), AppError> {
    if let Some(output) = request.handoff_out.as_deref() {
        continuation::validate_handoff_output(policy, output)
            .map_err(|error| AppError::Config(format!("handoff output: {error}")))?;
    } else if !request.boundary.is_cleanup() {
        return Err(AppError::Config(
            "handoff output is required for a non-final segment".into(),
        ));
    }
    Ok(())
}

fn checked_directory(path: &Path) -> Result<(), AppError> {
    if !path.is_absolute() {
        return Err(AppError::Config("preflight root must be absolute".into()));
    }
    let mut current = PathBuf::new();
    for part in path.components() {
        current.push(part);
        if current.parent().is_none() {
            continue;
        }
        let meta = std::fs::symlink_metadata(&current)
            .map_err(|error| AppError::Config(error.to_string()))?;
        #[cfg(windows)]
        let reparse = {
            use std::os::windows::fs::MetadataExt;
            meta.file_attributes() & 0x400 != 0
        };
        #[cfg(not(windows))]
        let reparse = false;
        if meta.file_type().is_symlink() || reparse || !meta.is_dir() {
            return Err(AppError::Config(
                "preflight root is not a regular directory".into(),
            ));
        }
    }
    Ok(())
}

async fn validate_executor(
    request: &StagedPreflightRequest,
    config: &config::ResolvedConfig,
    project_root: &Path,
    port: &dyn ProcessPort,
    cancellation: CancellationToken,
) -> Result<(), AppError> {
    match &config.executor {
        config::ExecutorConfig::Docker(docker) => {
            let executable = crate::process::resolve_executable(&crate::executable_from_env(
                "V8_CI_DOCKER",
                "docker",
            ))
            .map_err(|error| AppError::Unavailable(error.to_string()))?;
            executor::resolve_docker_identity(
                port,
                &executable,
                project_root,
                request.docker_context.as_deref(),
                &docker.image,
                request.expected_image_id.as_deref(),
                request.expected_endpoint.as_deref(),
                cancellation,
            )
            .await
            .map_err(crate::executor_bootstrap_error)?;
        }
        config::ExecutorConfig::Local(local) => {
            if request.docker_context.is_some()
                || request.expected_image_id.is_some()
                || request.expected_endpoint.is_some()
            {
                return Err(AppError::Config(
                    "Docker execution options require a Docker executor".into(),
                ));
            }
            executor::LocalExecutor::prepare(
                local.clone(),
                config.policy.clone(),
                executor::ExecutorLayout {
                    project_root: project_root.to_owned(),
                    run_root: project_root.to_owned(),
                    docker_executable: PathBuf::from("docker"),
                    runner_executable: crate::executable_from_env("V8_CI_RUNNER", "v8-runner"),
                    run_id: "preflight".into(),
                },
                port,
                cancellation,
            )
            .await
            .map_err(crate::executor_bootstrap_error)?;
        }
    }
    Ok(())
}

async fn validate_indexed_cleanup(
    request: &StagedPreflightRequest,
    policy: &config::HostPolicy,
    context: &crate::ci_context::CiContext,
    port: &dyn ProcessPort,
    cancellation: CancellationToken,
) -> Result<(), AppError> {
    let candidate = crate::RunStore::locate_cleanup_candidate(policy.continuation(), context)
        .map_err(|error| AppError::Unavailable(format!("cleanup preflight: {error}")))?;
    let (locator, identity) = match candidate {
        crate::run_store::CleanupCandidate::Provisional { locator, identity } => {
            crate::verify_current_continuation_binary(policy.continuation(), &identity.binary)?;
            // Provisional cleanup only releases confined local payloads; no
            // executor/daemon exists before binding an executable plan.
            return crate::RunStore::inspect_provisional_cleanup(
                policy.continuation(),
                &locator,
                &identity,
                context,
            )
            .map_err(|error| AppError::Unavailable(format!("cleanup preflight: {error}")));
        }
        crate::run_store::CleanupCandidate::Bound { locator, identity } => (locator, identity),
    };
    crate::verify_current_continuation_binary(policy.continuation(), &identity.binary)?;
    let inspected =
        crate::RunStore::inspect_managed(policy.continuation(), &locator, &identity, context)
            .map_err(|error| AppError::Unavailable(format!("cleanup preflight: {error}")))?;
    crate::emit_selection_banner(
        inspected.snapshot.selected_profile.as_deref(),
        Some(&inspected.snapshot.selected_pipeline),
    );
    let raw = inspected
        .snapshot
        .rehydrate(Box::new(crate::ManagedCiEnv::new(context.clone())))
        .map_err(|error| AppError::Config(error.to_string()))?;
    let config = config::resolve_config_for_segment(
        raw,
        config::Selection {
            profile: inspected.snapshot.selected_profile.clone(),
            pipeline: Some(inspected.snapshot.selected_pipeline.clone()),
        },
        &[],
        policy,
    )
    .map_err(crate::config_error)?;
    let options = executor::DockerExecutionOptions {
        context: request.docker_context.clone(),
        expected_image_id: request.expected_image_id.clone(),
        expected_endpoint: request.expected_endpoint.clone(),
    };
    if matches!(config.executor, config::ExecutorConfig::Docker(_)) {
        let pinned = options
            .pin_cleanup(
                inspected
                    .docker_identity
                    .as_ref()
                    .or(inspected.snapshot.docker_identity.as_ref()),
            )
            .map_err(crate::executor_bootstrap_error)?;
        let executable = crate::process::resolve_executable(&crate::executable_from_env(
            "V8_CI_DOCKER",
            "docker",
        ))
        .map_err(|error| AppError::Unavailable(error.to_string()))?;
        let identity = executor::DockerIdentity {
            context: pinned.context.unwrap_or_default(),
            endpoint: pinned.expected_endpoint.unwrap_or_default(),
            image_id: pinned.expected_image_id.unwrap_or_default(),
        };
        executor::verify_docker_endpoint(
            &identity,
            port,
            &executable,
            &inspected.root,
            cancellation,
        )
        .await
        .map_err(crate::executor_bootstrap_error)?;
    } else if options.is_requested() {
        return Err(AppError::Config(
            "Docker execution options require a Docker executor".into(),
        ));
    }
    Ok(())
}

async fn validate_continuation(
    request: &StagedPreflightRequest,
    policy: &config::HostPolicy,
    context: &crate::ci_context::CiContext,
    port: &dyn ProcessPort,
    cancellation: CancellationToken,
) -> Result<(), AppError> {
    let unavailable = |error: &dyn std::fmt::Display| {
        AppError::Unavailable(format!("handoff preflight: {error}"))
    };
    let input = request
        .handoff_in
        .as_deref()
        .expect("continuation input checked");
    let manifest = continuation::HandoffImporter::inspect_manifest(policy.continuation(), input)
        .map_err(|error| unavailable(&error))?;
    let (locator, identity) = crate::RunStore::locate_managed(
        policy.continuation(),
        context,
        &manifest.run_id.to_string(),
    )
    .map_err(|error| unavailable(&error))?;
    crate::verify_current_continuation_binary(policy.continuation(), &identity.binary)?;
    let inspected =
        crate::RunStore::inspect_managed(policy.continuation(), &locator, &identity, context)
            .map_err(|error| unavailable(&error))?;
    crate::emit_selection_banner(
        inspected.snapshot.selected_profile.as_deref(),
        Some(&inspected.snapshot.selected_pipeline),
    );
    let imported = continuation::HandoffImporter::import(
        policy.continuation(),
        input,
        &identity,
        &inspected.plan,
    )
    .map_err(|error| unavailable(&error))?;
    crate::validate_handoff_state(&imported, &inspected.snapshot, &inspected.states, |path| {
        inspected.artifacts.get(path).cloned()
    })?;
    let now = std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map_err(|error| unavailable(&error))?
        .as_millis();
    let (record, recovery) = continuation::GenerationStore::open(&inspected.root)
        .and_then(|store| store.inspect_recovery(now))
        .map_err(|error| unavailable(&error))?;
    if record.generation != manifest.generation || record.nonce != manifest.nonce {
        return Err(AppError::Unavailable("handoff generation is stale".into()));
    }
    if request
        .profile
        .as_ref()
        .is_some_and(|profile| Some(profile) != inspected.snapshot.selected_profile.as_ref())
        || request
            .pipeline
            .as_ref()
            .is_some_and(|pipeline| pipeline != &inspected.snapshot.selected_pipeline)
    {
        return Err(AppError::Config(
            "continuation selection differs from saved snapshot".into(),
        ));
    }
    let prefix = request
        .boundary
        .prefix(&inspected.plan)
        .map_err(|error| AppError::Config(error.to_string()))?;
    if let continuation::RecoveryAction::ExportOnly {
        pending_export_sha256,
        ..
    } = recovery
    {
        if crate::continuation_state_digest(&inspected.states, prefix.target)?
            != pending_export_sha256
        {
            return Err(AppError::Unavailable(
                "pending handoff export differs from durable journal".into(),
            ));
        }
        let output = request.handoff_out.as_deref().ok_or_else(|| {
            AppError::Config("--handoff-out is required to recover pending export".into())
        })?;
        let next_generation = record
            .generation
            .checked_add(1)
            .ok_or_else(|| AppError::Unavailable("generation overflow".into()))?;
        let next_nonce = record
            .pending_next_nonce
            .as_deref()
            .ok_or_else(|| AppError::Unavailable("next handoff nonce is missing".into()))?;
        let raw = inspected
            .snapshot
            .rehydrate(Box::new(crate::ManagedCiEnv::new(context.clone())))
            .map_err(|error| AppError::Config(error.to_string()))?;
        let config = config::resolve_config_for_segment(
            raw,
            config::Selection {
                profile: inspected.snapshot.selected_profile.clone(),
                pipeline: Some(inspected.snapshot.selected_pipeline.clone()),
            },
            &[],
            policy,
        )
        .map_err(crate::config_error)?;
        if matches!(config.executor, config::ExecutorConfig::Docker(_)) {
            executor::DockerExecutionOptions {
                context: request.docker_context.clone(),
                expected_image_id: request.expected_image_id.clone(),
                expected_endpoint: request.expected_endpoint.clone(),
            }
            .pin_continuation(inspected.snapshot.docker_identity.as_ref())
            .map_err(crate::executor_bootstrap_error)?;
        }
        if output.exists() {
            let exported = continuation::HandoffImporter::import(
                policy.continuation(),
                output,
                &identity,
                &inspected.plan,
            )
            .map_err(|error| unavailable(&error))?;
            crate::validate_handoff_state(
                &exported,
                &inspected.snapshot,
                &inspected.states,
                |path| inspected.artifacts.get(path).cloned(),
            )?;
            if exported.manifest().generation != next_generation
                || exported.manifest().nonce != next_nonce
                || &exported.manifest().frontier != prefix.target
            {
                return Err(AppError::Unavailable(
                    "existing recovered handoff differs from pending export".into(),
                ));
            }
        } else {
            validate_new_output(request, policy.continuation())?;
        }
        return Ok(());
    } else {
        validate_new_output(request, policy.continuation())?;
        inspected
            .plan
            .validate_continuation_delta(
                &prefix,
                &crate::continuation_completions(&inspected.states),
            )
            .map_err(|error| AppError::Config(error.to_string()))?;
    }
    let scope = prefix
        .nodes
        .iter()
        .filter(|node| {
            !inspected
                .states
                .get(node.id())
                .is_some_and(crate::domain::StepState::is_terminal)
        })
        .filter_map(|node| match node.payload() {
            crate::domain::StepPayload::BuiltIn { kind, .. } => Some(*kind),
            _ => None,
        })
        .collect::<Vec<_>>();
    let raw = inspected
        .snapshot
        .rehydrate(Box::new(crate::ManagedCiEnv::new(context.clone())))
        .map_err(|error| AppError::Config(error.to_string()))?;
    let mut config = config::resolve_config_for_segment(
        raw,
        config::Selection {
            profile: inspected.snapshot.selected_profile.clone(),
            pipeline: Some(inspected.snapshot.selected_pipeline.clone()),
        },
        &scope,
        policy,
    )
    .map_err(crate::config_error)?;
    let mut request = request.clone();
    if let config::ExecutorConfig::Docker(docker) = &mut config.executor {
        let options = executor::DockerExecutionOptions {
            context: request.docker_context.clone(),
            expected_image_id: request.expected_image_id.clone(),
            expected_endpoint: request.expected_endpoint.clone(),
        }
        .pin_continuation(inspected.snapshot.docker_identity.as_ref())
        .map_err(crate::executor_bootstrap_error)?;
        request.expected_image_id = options.expected_image_id;
        docker.image = request
            .expected_image_id
            .clone()
            .expect("original image required");
    }
    validate_executor(&request, &config, &inspected.root, port, cancellation).await
}
