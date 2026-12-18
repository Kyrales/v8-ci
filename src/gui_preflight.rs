use crate::{AppError, config, continuation, executor, planner::Planner, process::ProcessPort};
use std::path::{Path, PathBuf};
use tokio_util::sync::CancellationToken;

#[derive(Clone, Debug)]
pub struct StagedPreflightRequest {
    pub execution_image: Option<String>,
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
    pub sonar_options: Option<executor::DockerExecutionOptions>,
}

pub async fn validate_staged(
    request: StagedPreflightRequest,
    port: &dyn ProcessPort,
    cancellation: CancellationToken,
) -> Result<(), AppError> {
    if request.execution_image.is_some()
        && (request.handoff_in.is_some()
            || request.handoff_out.is_none() && request.boundary.is_cleanup())
    {
        return Err(AppError::Config(
            "execution-image cannot override a continuation or cleanup handoff".into(),
        ));
    }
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
    let mut raw = config::load_config(&request.config_path, &crate::ManagedCiEnv::new(context))
        .map_err(crate::config_error)?;
    raw.override_execution_image(request.execution_image.as_deref())
        .map_err(AppError::Config)?;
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
    if config.requires_runner() {
        crate::runner::effective::validate_project_inputs(&config.project, &snapshot.project_root)
            .map_err(|error| AppError::Config(format!("ProjectBound inputs: {error}")))?;
    }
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
    crate::resolve_release_extensions(&config, &plan, None)?;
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

pub(crate) async fn validate_sonar(
    config: &config::ResolvedConfig,
    options: &executor::DockerExecutionOptions,
    project_root: &Path,
    port: &dyn ProcessPort,
    cancellation: CancellationToken,
) -> Result<(), AppError> {
    if let Some(sonar) = &config.sonar {
        let executable = crate::process::resolve_executable(&crate::executable_from_env(
            "V8_CI_DOCKER",
            "docker",
        ))
        .map_err(|error| AppError::Unavailable(error.to_string()))?;
        let context = sonar
            .scanner
            .context
            .as_deref()
            .or(options.context.as_deref());
        let expected_endpoint = if sonar
            .scanner
            .context
            .as_deref()
            .is_some_and(|selected| Some(selected) != options.context.as_deref())
        {
            None
        } else {
            options.expected_endpoint.as_deref()
        };
        let expected_image_id = if sonar
            .scanner
            .context
            .as_deref()
            .is_some_and(|selected| Some(selected) != options.context.as_deref())
        {
            None
        } else {
            options.expected_image_id.as_deref()
        };
        executor::resolve_docker_identity(
            port,
            &executable,
            project_root,
            context,
            &sonar.scanner.image,
            expected_image_id,
            expected_endpoint,
            cancellation.clone(),
        )
        .await
        .map_err(crate::executor_bootstrap_error)?;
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
    let fallback = crate::sonar_options_from_docker(Some(&executor::DockerExecutionOptions {
        context: request.docker_context.clone(),
        expected_endpoint: request.expected_endpoint.clone(),
        expected_image_id: None,
    }));
    validate_sonar(
        config,
        request.sonar_options.as_ref().unwrap_or(&fallback),
        project_root,
        port,
        cancellation.clone(),
    )
    .await?;
    if config.sonar.is_some() && !config.requires_runner() {
        return Ok(());
    }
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
            if config.sonar.is_none()
                && (request.docker_context.is_some()
                    || request.expected_image_id.is_some()
                    || request.expected_endpoint.is_some())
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
    crate::steps::sonar::validate_continuation_checkout(&prefix, &inspected.states)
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
        if request.handoff_out.is_some() || prefix.nodes.len() != inspected.plan.nodes().len() {
            validate_new_output(request, policy.continuation())?;
        }
        inspected
            .plan
            .validate_continuation_delta(
                &prefix,
                &crate::continuation_completions(&inspected.plan, &inspected.states),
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

#[cfg(test)]
mod sonar_tests {
    use super::*;
    use crate::{
        config::{EnvError, EnvSource, HostPolicy, Selection},
        process::{ProcessError, ProcessOutput, ProcessRequest},
    };
    use std::sync::Mutex;
    #[tokio::test]
    async fn execution_image_rejected_for_staged_continuation_and_indexed_cleanup() {
        for handoff in [None, Some(PathBuf::from("handoff"))] {
            let request = StagedPreflightRequest {
                execution_image: Some("local/project:new".into()),
                config_path: PathBuf::from("unused"),
                policy_path: None,
                profile: None,
                pipeline: None,
                context: None,
                ci_context: None,
                boundary: crate::cli::SegmentBoundary::Through("v8.cleanup".into()),
                handoff_in: handoff,
                handoff_out: None,
                docker_context: None,
                expected_image_id: None,
                expected_endpoint: None,
                sonar_options: None,
            };
            let error = validate_staged(
                request,
                &crate::process::SystemProcessPort::new(),
                CancellationToken::new(),
            )
            .await
            .unwrap_err();
            assert!(error.to_string().contains("execution-image"));
        }
    }
    #[derive(Clone)]
    struct Environment;
    impl EnvSource for Environment {
        fn get(&self, name: &str) -> Result<Option<String>, EnvError> {
            Ok((name == "SONAR_TOKEN").then(|| "private-token".into()))
        }
        fn clone_box(&self) -> Box<dyn EnvSource> {
            Box::new(self.clone())
        }
    }
    #[derive(Default)]
    struct ScannerProbe(Mutex<Vec<ProcessRequest>>);
    #[async_trait::async_trait]
    impl ProcessPort for ScannerProbe {
        async fn run(
            &self,
            request: ProcessRequest,
            _: CancellationToken,
        ) -> Result<ProcessOutput, ProcessError> {
            let image = request.args.iter().any(|arg| arg == "image");
            assert!(
                request
                    .args
                    .iter()
                    .any(|arg| arg == "context" || arg == "image"),
                "unexpected 1C probe"
            );
            self.0.lock().unwrap().push(request);
            let mut output = ProcessOutput::exited(0);
            output.stdout.text = if image {
                "sha256:scanner"
            } else {
                "ssh://scanner"
            }
            .into();
            Ok(output)
        }
    }
    #[tokio::test]
    async fn sonar_only_preflight_uses_scanner_context_without_1c_probe() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path();
        for explicit in [false, true] {
            std::fs::write(
                root.join("sonar-project.properties"),
                "sonar.projectKey=test\n",
            )
            .unwrap();
            let context = if explicit {
                "    context: scanner-C\n"
            } else {
                ""
            };
            std::fs::write(root.join("v8ci.yaml"), format!("version: 2\ndefault_pipeline: scan\npipelines: {{scan: [sonar.scan]}}\nsonar:\n  server_url: http://sonar:9000\n  scanner:\n{context}    image: scanner@sha256:{}\n", "a".repeat(64))).unwrap();
            let mut policy = HostPolicy::deny_all();
            policy.mount_roots.push(root.to_owned());
            policy.allowed_env.insert("SONAR_TOKEN".into());
            let config = config::resolve_config(
                config::load_config(&root.join("v8ci.yaml"), &Environment).unwrap(),
                Selection::default(),
                &policy,
            )
            .unwrap();
            let request = StagedPreflightRequest {
                execution_image: None,
                config_path: root.join("v8ci.yaml"),
                policy_path: None,
                profile: None,
                pipeline: Some("scan".into()),
                context: None,
                ci_context: None,
                boundary: crate::cli::SegmentBoundary::Through("sonar.scan".into()),
                handoff_in: None,
                handoff_out: None,
                docker_context: Some("scanner-A".into()),
                expected_image_id: Some("sha256:1c-image".into()),
                sonar_options: None,
                expected_endpoint: Some(
                    if explicit {
                        "ssh://1c"
                    } else {
                        "ssh://scanner"
                    }
                    .into(),
                ),
            };
            let probe = ScannerProbe::default();
            validate_executor(&request, &config, root, &probe, CancellationToken::new())
                .await
                .unwrap();
            {
                let calls = probe.0.lock().unwrap();
                assert_eq!(calls.len(), 2);
                assert!(calls.iter().all(|r| {
                    r.args
                        .iter()
                        .any(|arg| arg == if explicit { "scanner-C" } else { "scanner-A" })
                }));
                assert!(
                    calls[1]
                        .args
                        .last()
                        .unwrap()
                        .to_string_lossy()
                        .starts_with("scanner@sha256:")
                );
            }
            for (endpoint, image_id) in [
                ("ssh://scanner", "sha256:changed-scanner"),
                ("ssh://changed", "sha256:scanner"),
            ] {
                let mut changed = request.clone();
                changed.sonar_options = Some(executor::DockerExecutionOptions {
                    context: Some(if explicit { "scanner-C" } else { "scanner-A" }.into()),
                    expected_endpoint: Some(endpoint.into()),
                    expected_image_id: Some(image_id.into()),
                });
                assert!(
                    validate_executor(
                        &changed,
                        &config,
                        root,
                        &ScannerProbe::default(),
                        CancellationToken::new()
                    )
                    .await
                    .is_err()
                );
            }
        }
    }
}
