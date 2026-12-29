use super::*;
use crate::infobase::lock::{
    LockAccessMode, inspect_shared_lock_dir, inspect_shared_protocol_files,
    verify_exclusive_semantics_with_mode,
};
use camino::{Utf8Component, Utf8Path, Utf8PathBuf};
use std::collections::{BTreeMap, BTreeSet};
use std::future::Future;
use std::path::{Component, Path, PathBuf};
use std::time::Duration;
use tokio_util::sync::CancellationToken;
use url::Url;

pub fn resolve_config(
    raw: RawConfig,
    request: Selection,
    policy: &HostPolicy,
) -> Result<ResolvedConfig, ConfigError> {
    resolve_config_with_scope(raw, request, None, None, policy, true)
}

/// Resolves provider credentials and prepare-only inputs consumed by the segment.
/// Other configuration is still resolved normally so the returned value remains
/// a complete execution configuration.
pub fn resolve_config_for_segment(
    raw: RawConfig,
    request: Selection,
    segment_steps: &[StepKind],
    policy: &HostPolicy,
) -> Result<ResolvedConfig, ConfigError> {
    resolve_config_with_scope(raw, request, Some(segment_steps), None, policy, true)
}

pub(crate) fn resolve_config_for_segment_plan(
    raw: RawConfig,
    request: Selection,
    segment_steps: &[StepKind],
    policy: &HostPolicy,
) -> Result<ResolvedConfig, ConfigError> {
    resolve_config_with_scope(raw, request, Some(segment_steps), None, policy, false)
}

pub fn resolve_config_for_selection(
    raw: RawConfig,
    request: Selection,
    catalog: &crate::domain::SelectionCatalog,
    selected: &crate::domain::StageSelection,
    policy: &HostPolicy,
) -> Result<ResolvedConfig, ConfigError> {
    let structure = selection_structure(&raw, &request)?;
    let actual = crate::planner::Planner::catalog(&structure).map_err(|error| {
        ConfigError::InvalidGraphInput {
            step: structure.pipeline.clone(),
            required: error.to_string(),
        }
    })?;
    if catalog.fingerprint != actual.fingerprint
        || serde_json::to_value(&catalog.nodes).ok() != serde_json::to_value(&actual.nodes).ok()
    {
        return Err(ConfigError::InvalidGraphInput {
            step: structure.pipeline,
            required: "Каталог этапов устарел. Повторите проверку".into(),
        });
    }
    catalog
        .validate(selected)
        .map_err(|error| ConfigError::InvalidGraphInput {
            step: structure.pipeline.clone(),
            required: error.to_string(),
        })?;
    if structure.databases.is_some() {
        validate_stage_databases(catalog, Some(selected))?;
    }
    let mut positions = BTreeSet::new();
    let mut kinds = BTreeSet::new();
    for (position, node) in catalog
        .nodes
        .iter()
        .filter(|node| node.selectable)
        .enumerate()
    {
        if selected.ids.contains(&node.id) {
            positions.insert(position);
            if let crate::domain::StageDescriptor::BuiltIn { kind } = node.step {
                kinds.insert(kind);
            }
        }
    }
    let scope = ExecutionScope {
        selection: selected.clone(),
        catalog: catalog.clone(),
        positions,
        kinds: kinds.clone(),
        pipeline: structure.pipeline,
    };
    resolve_config_with_scope(
        raw,
        request,
        Some(&kinds.into_iter().collect::<Vec<_>>()),
        Some(scope),
        policy,
        true,
    )
}

fn resolve_config_with_scope(
    raw: RawConfig,
    request: Selection,
    segment_steps: Option<&[StepKind]>,
    scope: Option<ExecutionScope>,
    policy: &HostPolicy,
    resolve_sonar_credentials: bool,
) -> Result<ResolvedConfig, ConfigError> {
    let mut raw = raw.into_normalized();
    if scope
        .as_ref()
        .is_none_or(|scope| scope.kinds.contains(&StepKind::Syntax))
    {
        validate_syntax_settings(&mut raw.syntax, &raw.source_dir)?;
    } else {
        validate_syntax_modes(&raw.syntax)?;
    }
    if raw.scheduling.max_parallel == 0 {
        return Err(ConfigError::InvalidScheduling);
    }
    if raw.gitflic.is_some() && raw.gitlab.is_some() {
        return Err(ConfigError::InvalidIntegrationEndpoint {
            integration: "release.publish".into(),
            reason: "configure only one release provider: gitflic or gitlab".into(),
        });
    }
    let prepare_in_scope = segment_steps.is_none_or(|steps| steps.contains(&StepKind::Prepare));
    if let Some(name) = raw.default_pipeline.as_ref()
        && !raw.pipelines.contains_key(name)
    {
        return Err(ConfigError::UnknownDefaultPipeline { name: name.clone() });
    }

    let selected_profile = request.profile.or_else(|| raw.default_profile.clone());
    let profile = selected_profile
        .as_ref()
        .map(|name| {
            raw.profiles
                .get(name)
                .ok_or_else(|| ConfigError::UnknownProfile { name: name.clone() })
        })
        .transpose()?;
    let raw_executor = profile
        .and_then(|value| value.executor.as_ref())
        .or(raw.executor.as_ref());
    let raw_infobase = profile
        .and_then(|value| value.infobase.as_ref())
        .or(raw.infobase.as_ref());

    let selected_pipeline = request
        .pipeline
        .as_deref()
        .or(raw.default_pipeline.as_deref());
    let standalone_release = raw.version == 2
        && selected_pipeline
            .and_then(|pipeline| raw.pipelines.get(pipeline))
            .or_else(|| {
                (raw.pipelines.len() == 1)
                    .then(|| raw.pipelines.values().next())
                    .flatten()
            })
            .is_some_and(|steps| {
                let mut has_builder = false;
                for step in &steps.steps {
                    let name = match step {
                        RawStepSpec::Short(name) => name.as_str(),
                        RawStepSpec::Extended(step) => step.step.as_str(),
                    };
                    match StepKind::from_identity(name) {
                        Some(kind) if kind.is_release_builder() => has_builder = true,
                        Some(StepKind::ReleasePublish | StepKind::Cleanup) => {}
                        _ => return false,
                    }
                }
                has_builder
            });
    let selected_kinds = if let Some(kinds) = segment_steps {
        kinds.to_vec()
    } else {
        raw.pipelines
            .iter()
            .filter(|(name, _)| selected_pipeline.is_none_or(|selected| selected == name.as_str()))
            .flat_map(|(_, definition)| definition.steps.iter())
            .filter_map(|step| {
                let identity = match step {
                    RawStepSpec::Short(name) => name.as_str(),
                    RawStepSpec::Extended(step) => step.step.as_str(),
                };
                StepKind::from_identity(identity)
            })
            .collect::<Vec<_>>()
    };
    let uses_base = |kind: &StepKind| matches!(
        kind,
        StepKind::Prepare | StepKind::Syntax | StepKind::Yaxunit | StepKind::Va
            | StepKind::MakeCf | StepKind::MakeCfe
    );
    let analysis_continuation = segment_steps.is_some()
        && selected_pipeline.and_then(|pipeline| raw.pipelines.get(pipeline)).is_some_and(|definition| {
            let identities = definition.steps.iter().map(|step| match step {
                RawStepSpec::Short(name) => name.as_str(),
                RawStepSpec::Extended(step) => step.step.as_str(),
            }).collect::<BTreeSet<_>>();
            identities.contains("gateway") && identities.contains("sonar.scan")
                && !identities.iter().filter_map(|identity| StepKind::from_identity(identity)).any(|kind| uses_base(&kind))
        });
    let standalone_sonar = (selected_kinds.contains(&StepKind::SonarScan) || analysis_continuation)
        && !selected_kinds.iter().any(uses_base);
    let uses_infobase = scope.as_ref().map_or(!standalone_sonar, |scope| {
        scope.kinds.iter().any(uses_base)
    });
    let uses_executor = uses_infobase
        || scope.as_ref().map_or_else(
            || {
                raw.pipelines
                    .iter()
                    .filter(|(name, _)| selected_pipeline.is_none_or(|selected| selected == name.as_str()))
                    .flat_map(|(_, definition)| definition.steps.iter())
                    .any(|step| matches!(step, RawStepSpec::Extended(spec) if spec.step == "exec"))
            },
            |scope| {
                scope.catalog.nodes.iter().any(|node| {
                    node.step == crate::domain::StageDescriptor::Exec
                        && scope.selection.ids.contains(&node.id)
                })
            },
        );

    let mut redactions = RedactionSet::default();
    let executor = resolve_executor(
        raw_executor.filter(|_| uses_executor),
        &raw.source_dir,
        raw.env.as_ref(),
        policy,
        &mut redactions,
    )?;
    let infobase = if uses_infobase && !standalone_release {
        resolve_infobase(
            raw_infobase.ok_or(ConfigError::MissingInfobase)?,
            &executor,
            prepare_in_scope,
            &raw.source_dir,
            raw.env.as_ref(),
            policy,
            &mut redactions,
        )?
    } else {
        InfobaseConfig::File(FileInfobaseConfig {
            seed: InfobaseSource::Empty,
            user: None,
            password: None,
        })
    };
    let prepare = resolve_prepare(
        &raw.prepare,
        prepare_in_scope && !standalone_release,
        &raw.source_dir,
        raw.env.as_ref(),
        policy,
        &mut redactions,
    )?;
    if matches!(executor, ExecutorConfig::Local(_))
        && matches!(
            prepare.migration.close_epf.as_ref(),
            Some(SeedLocator::Image(_))
        )
    {
        return Err(ConfigError::ImageLocatorWithLocalExecutor);
    }
    let pipelines: BTreeMap<String, PipelineConfig> = raw
        .pipelines
        .iter()
        .filter(|(name, _)| scope.as_ref().is_none_or(|scope| *name == &scope.pipeline))
        .map(|(name, definition)| {
            let steps = &definition.steps;
            if let Some(scope) = &scope {
                let mut selected_steps = Vec::new();
                for (position, step) in steps.iter().enumerate() {
                    if scope.positions.contains(&position) {
                        selected_steps.extend(resolve_pipeline(std::slice::from_ref(step), definition.expanded, &raw.source_dir, raw.env.as_ref(), policy, &mut redactions)?.steps);
                    }
                }
                return Ok((name.clone(), PipelineConfig { execution_mode: if definition.expanded || steps.iter().any(|step| matches!(step, RawStepSpec::Extended(step) if step.needs.is_present())) { PipelineExecutionMode::Graph } else { PipelineExecutionMode::Legacy }, steps: selected_steps }));
            }
            resolve_pipeline(
                steps,
                definition.expanded,
                &raw.source_dir,
                raw.env.as_ref(),
                policy,
                &mut redactions,
            )
            .map(|pipeline| (name.clone(), pipeline))
        })
        .collect::<Result<_, _>>()?;
    if matches!(infobase, InfobaseConfig::Server(_)) && scope.is_none() && segment_steps.is_none() {
        let selected = request.pipeline.as_ref().or(raw.default_pipeline.as_ref());
        for name in pipelines.keys().filter(|name| selected.is_none_or(|selected| selected == *name)) {
            super::structure::validate_normalized_structure(&raw, &Selection {
                profile: selected_profile.clone(),
                pipeline: Some(name.clone()),
            })?;
        }
    }
    let allure = raw
        .allure
        .as_ref()
        .filter(|_| {
            provider_is_required(
                segment_steps,
                &pipelines,
                request.pipeline.as_deref(),
                StepKind::ReportPublish,
            )
        })
        .map(|value| {
            resolve_allure(
                value,
                &raw.source_dir,
                raw.env.as_ref(),
                policy,
                &mut redactions,
            )
        })
        .transpose()?;
    let gitflic = raw
        .gitflic
        .as_ref()
        .filter(|_| {
            provider_is_required(
                segment_steps,
                &pipelines,
                request.pipeline.as_deref(),
                StepKind::ReleasePublish,
            )
        })
        .map(|value| resolve_gitflic(value, raw.env.as_ref(), policy, &mut redactions))
        .transpose()?;
    let gitlab = raw
        .gitlab
        .as_ref()
        .filter(|_| {
            provider_is_required(
                segment_steps,
                &pipelines,
                request.pipeline.as_deref(),
                StepKind::ReleasePublish,
            )
        })
        .map(|value| resolve_gitlab(value, raw.env.as_ref(), policy, &mut redactions))
        .transpose()?;
    let telegram = raw
        .telegram
        .as_ref()
        .filter(|_| {
            provider_is_required(
                segment_steps,
                &pipelines,
                request.pipeline.as_deref(),
                StepKind::NotifySend,
            )
        })
        .map(|value| resolve_telegram(value, raw.env.as_ref(), policy, &mut redactions))
        .transpose()?;

    let providers = ResolvedProviders {
        report_publish: allure.clone(),
        release_publish: ReleasePublishProviders {
            gitflic: gitflic.clone(),
            gitlab: gitlab.clone(),
        },
        notify_send: NotifySendProviders {
            telegram: telegram.clone(),
        },
    };
    let sonar_required = pipelines.values().any(|pipeline| {
        pipeline.steps.iter().any(|step| {
            matches!(
                step,
                StepSpec::BuiltIn {
                    step: StepKind::SonarScan,
                    ..
                }
            )
        })
    }) && provider_is_required(
        segment_steps,
        &pipelines,
        request.pipeline.as_deref(),
        StepKind::SonarScan,
    );
    let sonar = if sonar_required && resolve_sonar_credentials {
        Some(
            raw.sonar
                .as_ref()
                .ok_or_else(|| ConfigError::InvalidIntegrationEndpoint {
                    integration: "sonar.scan".into(),
                    reason: "sonar configuration is required".into(),
                })?
                .resolve(&raw.source_dir, raw.env.as_ref(), policy, &mut redactions)?,
        )
    } else {
        None
    };
    // A scoped configuration contains only its selected pipeline. Keep its
    // default inside that view; the original default was validated above.
    let default_pipeline = scope
        .as_ref()
        .map(|scope| scope.pipeline.clone())
        .or(raw.default_pipeline);
    Ok(ResolvedConfig {
        runtime_requires_runner: uses_infobase,
        assignments_from_plan: false,
        sonar,
        execution_scope: scope,
        syntax: raw.syntax,
        scheduling: raw.scheduling,
        version: raw.version,
        project: resolve_path(
            &raw.source_dir,
            raw.project.as_deref().unwrap_or("v8project.yaml"),
        ),
        selected_profile,
        default_pipeline,
        executor,
        infobase,
        prepare,
        pipelines,
        expanded_pipelines: raw.pipelines.into_iter().filter(|(_, definition)| definition.expanded).collect(),
        allure,
        gitflic,
        gitlab,
        telegram,
        providers,
        notification: NotificationSettings {
            title: raw.notification.title,
            locale: raw.notification.locale,
            timezone: raw.notification.timezone,
        },
        cleanup: CleanupConfig {
            enabled: raw.cleanup.enabled,
            timeout: parse_duration(&raw.cleanup.timeout)?,
        },
        redactions,
        policy: policy.clone(),
    })
}

fn provider_is_required(
    segment_steps: Option<&[StepKind]>,
    pipelines: &BTreeMap<String, PipelineConfig>,
    selected: Option<&str>,
    kind: StepKind,
) -> bool {
    segment_steps.map_or_else(
        || selected_pipeline_uses(pipelines, selected, kind),
        |steps| steps.contains(&kind) && selected_pipeline_uses(pipelines, selected, kind),
    )
}

fn selected_pipeline_uses(
    pipelines: &BTreeMap<String, PipelineConfig>,
    selected: Option<&str>,
    kind: StepKind,
) -> bool {
    selected.is_none_or(|name| {
        pipelines.get(name).is_some_and(|pipeline| {
            pipeline
                .steps
                .iter()
                .any(|step| matches!(step, StepSpec::BuiltIn { step, .. } if *step == kind))
        })
    })
}

fn resolve_executor(
    raw: Option<&RawExecutorConfig>,
    source_dir: &Path,
    env: &dyn EnvSource,
    policy: &HostPolicy,
    redactions: &mut RedactionSet,
) -> Result<ExecutorConfig, ConfigError> {
    match raw {
        None => Ok(ExecutorConfig::Local(LocalExecutorConfig {
            env: BTreeMap::new(),
        })),
        Some(RawExecutorConfig::Local { env: names }) => {
            Ok(ExecutorConfig::Local(LocalExecutorConfig {
                env: resolve_allowed_env(names, env, policy, redactions)?,
            }))
        }
        Some(RawExecutorConfig::Docker {
            image,
            env: names,
            extra_hosts,
            mounts,
        }) => {
            let allowed_roots = canonicalize_policy_paths(&policy.mount_roots, "mount root")?;
            let mounts = mounts
                .iter()
                .map(|mount| {
                    if !is_absolute_posix(&mount.target) {
                        return Err(ConfigError::InvalidImagePath {
                            path: mount.target.to_string(),
                        });
                    }
                    let source = canonicalize_requested_path(
                        &resolve_path(source_dir, &mount.source),
                        "mount source",
                    )?;
                    let allowed = allowed_roots.iter().any(|root| source.starts_with(root));
                    if !allowed {
                        return Err(ConfigError::MountDenied { path: source });
                    }
                    Ok(MountRequest {
                        source,
                        target: mount.target.clone(),
                        read_only: mount.read_only,
                    })
                })
                .collect::<Result<Vec<_>, _>>()?;
            reject_overlapping_targets(&mounts)?;
            Ok(ExecutorConfig::Docker(DockerExecutorConfig {
                image: interpolate(image, env, policy)?,
                env: resolve_allowed_env(names, env, policy, redactions)?,
                extra_hosts: resolve_extra_hosts(extra_hosts, env, policy)?,
                mounts,
            }))
        }
    }
}

fn resolve_extra_hosts(
    hosts: &BTreeMap<String, String>,
    env: &dyn EnvSource,
    policy: &HostPolicy,
) -> Result<BTreeMap<String, String>, ConfigError> {
    hosts
        .iter()
        .map(|(host, address)| {
            let host = interpolate(host, env, policy)?;
            let address = interpolate(address, env, policy)?;
            let valid_host = !host.is_empty()
                && host.len() <= 253
                && host.split('.').all(|label| {
                    !label.is_empty()
                        && label.len() <= 63
                        && !label.starts_with('-')
                        && !label.ends_with('-')
                        && label
                            .bytes()
                            .all(|byte| byte.is_ascii_alphanumeric() || byte == b'-')
                });
            if !valid_host || address.parse::<std::net::IpAddr>().is_err() {
                return Err(ConfigError::InvalidHostMapping { host, address });
            }
            Ok((host, address))
        })
        .collect()
}

fn resolve_allowed_env(
    names: &[String],
    env: &dyn EnvSource,
    policy: &HostPolicy,
    redactions: &mut RedactionSet,
) -> Result<BTreeMap<String, SecretString>, ConfigError> {
    if let Some(name) = names
        .iter()
        .find(|name| !policy.allowed_env.contains(*name))
    {
        return Err(ConfigError::EnvNotAllowed { name: name.clone() });
    }
    names
        .iter()
        .map(|name| {
            let value = env
                .get(name)
                .map_err(|error| ConfigError::EnvAccess {
                    name: name.clone(),
                    message: error.to_string(),
                })?
                .ok_or_else(|| ConfigError::MissingEnv { name: name.clone() })?;
            let secret = SecretString::new(value);
            redactions.insert(secret.clone());
            Ok((name.clone(), secret))
        })
        .collect()
}

fn resolve_infobase(
    raw: &RawInfobaseConfig,
    executor: &ExecutorConfig,
    prepare_in_scope: bool,
    source_dir: &Path,
    env: &dyn EnvSource,
    policy: &HostPolicy,
    redactions: &mut RedactionSet,
) -> Result<InfobaseConfig, ConfigError> {
    match raw {
        RawInfobaseConfig::File {
            seed,
            user,
            password,
        } => {
            let seed = if prepare_in_scope {
                match seed {
                    None => InfobaseSource::Empty,
                    Some(value) => resolve_seed(value, source_dir, env, policy)?,
                }
            } else {
                InfobaseSource::Empty
            };
            reject_local_image_seed(executor, &seed)?;
            Ok(InfobaseConfig::File(FileInfobaseConfig {
                seed,
                user: user
                    .as_ref()
                    .map(|value| interpolate(value, env, policy))
                    .transpose()?,
                password: password
                    .as_ref()
                    .map(|value| {
                        resolve_secret(value, "infobase.password", env, policy, redactions)
                    })
                    .transpose()?,
            }))
        }
        RawInfobaseConfig::Server {
            seed,
            server,
            cluster_host,
            ras_port,
            user,
            password,
            dbms,
            cluster_auth,
            databases,
            locks,
        } => {
            let seed = if prepare_in_scope {
                resolve_seed(seed, source_dir, env, policy)?
            } else {
                InfobaseSource::Empty
            };
            if prepare_in_scope && !matches!(seed, InfobaseSource::DumpDt(_)) {
                return Err(ConfigError::ServerSeedMustBeDump);
            }
            reject_local_image_seed(executor, &seed)?;
            Ok(InfobaseConfig::Server(ServerInfobaseConfig {
                seed,
                server: interpolate(server, env, policy)?,
                cluster_host: cluster_host
                    .as_ref()
                    .map(|value| interpolate(value, env, policy))
                    .transpose()?,
                ras_port: *ras_port,
                user: interpolate(user, env, policy)?,
                password: password
                    .as_ref()
                    .map(|value| {
                        resolve_secret(value, "infobase.password", env, policy, redactions)
                    })
                    .transpose()?,
                dbms: DbmsConfig {
                    kind: dbms.kind,
                    server: interpolate(&dbms.server, env, policy)?,
                    user: interpolate(&dbms.user, env, policy)?,
                    password: resolve_secret(
                        &dbms.password,
                        "infobase.dbms.password",
                        env,
                        policy,
                        redactions,
                    )?,
                },
                cluster_auth: cluster_auth
                    .as_ref()
                    .map(|auth| {
                        Ok(Credentials {
                            user: interpolate(&auth.user, env, policy)?,
                            password: resolve_secret(
                                &auth.password,
                                "infobase.cluster_auth.password",
                                env,
                                policy,
                                redactions,
                            )?,
                        })
                    })
                    .transpose()?,
                databases: databases.clone(),
                locks: resolve_lock(locks, source_dir, env, policy)?,
            }))
        }
    }
}

fn reject_local_image_seed(
    executor: &ExecutorConfig,
    seed: &InfobaseSource,
) -> Result<(), ConfigError> {
    let image_seed = matches!(
        seed,
        InfobaseSource::File1Cd(SeedLocator::Image(_))
            | InfobaseSource::DumpDt(SeedLocator::Image(_))
    );
    if image_seed && matches!(executor, ExecutorConfig::Local(_)) {
        Err(ConfigError::ImageLocatorWithLocalExecutor)
    } else {
        Ok(())
    }
}

fn resolve_prepare(
    raw: &RawPrepareConfig,
    prepare_in_scope: bool,
    source_dir: &Path,
    env: &dyn EnvSource,
    policy: &HostPolicy,
    redactions: &mut RedactionSet,
) -> Result<PrepareConfig, ConfigError> {
    Ok(PrepareConfig {
        migration: MigrationConfig {
            close_epf: if prepare_in_scope {
                raw.migration
                    .close_epf
                    .as_ref()
                    .map(|value| resolve_locator(value, source_dir, env, policy))
                    .transpose()?
            } else {
                None
            },
            timeout: parse_duration(&raw.migration.timeout)?,
            use_hw_licenses: raw.migration.use_hw_licenses,
        },
        after: if prepare_in_scope {
            raw.after
                .iter()
                .map(|value| resolve_exec(value, source_dir, env, policy, redactions))
                .collect::<Result<_, _>>()?
        } else {
            Vec::new()
        },
    })
}

pub(crate) fn validate_syntax_settings(
    config: &mut SyntaxConfig,
    source_dir: &Path,
) -> Result<(), ConfigError> {
    validate_syntax_modes(config)?;
    freeze_syntax_exceptions(config, source_dir)
}

pub(super) fn validate_syntax_modes(config: &SyntaxConfig) -> Result<(), ConfigError> {
    const MODES: &[&str] = &[
        "config-log-integrity",
        "incorrect-references",
        "thin-client",
        "web-client",
        "mobile-client",
        "server",
        "external-connection",
        "external-connection-server",
        "mobile-app-client",
        "mobile-app-server",
        "thick-client-managed-application",
        "thick-client-server-managed-application",
        "thick-client-ordinary-application",
        "thick-client-server-ordinary-application",
        "mobile-client-digi-sign",
        "distributive-modules",
        "unreference-procedures",
        "handlers-existence",
        "empty-handlers",
        "extended-modules-check",
        "check-use-synchronous-calls",
        "check-use-modality",
        "unsupported-functional",
        "all-extensions",
    ];
    let invalid = |reason: String| ConfigError::InvalidSyntaxConfig { reason };
    if config.modes.is_empty()
        || config
            .modes
            .iter()
            .any(|mode| !MODES.contains(&mode.as_str()))
    {
        return Err(invalid(
            "modes must be a nonempty list of supported runner check flags".into(),
        ));
    }
    if config.modes.iter().any(|mode| {
        matches!(
            mode.as_str(),
            "check-use-synchronous-calls" | "check-use-modality"
        )
    }) && !config
        .modes
        .iter()
        .any(|mode| mode == "extended-modules-check")
    {
        return Err(invalid(
            "check-use-* modes require extended-modules-check".into(),
        ));
    }
    Ok(())
}

fn freeze_syntax_exceptions(
    config: &mut SyntaxConfig,
    source_dir: &Path,
) -> Result<(), ConfigError> {
    let invalid = |reason: String| ConfigError::InvalidSyntaxConfig { reason };
    if let Some(path) = &config.exception_file {
        if config.frozen_exceptions.is_some() {
            return Ok(());
        }
        let resolved = if path.is_absolute() {
            path.clone()
        } else {
            source_dir.join(path)
        };
        let path = std::fs::canonicalize(&resolved)
            .map_err(|error| invalid(format!("{}: {error}", resolved.display())))?;
        let root = std::fs::canonicalize(source_dir).map_err(|error| invalid(error.to_string()))?;
        if !path.starts_with(&root) {
            return Err(invalid("exception_file must be inside the project".into()));
        }
        use std::io::Read;
        let file = std::fs::File::open(&path).map_err(|error| invalid(error.to_string()))?;
        let mut bytes = Vec::new();
        file.take(4 * 1024 * 1024 + 1)
            .read_to_end(&mut bytes)
            .map_err(|error| invalid(error.to_string()))?;
        if bytes.len() > 4 * 1024 * 1024 || std::str::from_utf8(&bytes).is_err() {
            return Err(invalid(
                "exception_file must be UTF-8 and no larger than 4 MiB".into(),
            ));
        }
        config.exception_file = Some(path);
        config.frozen_exceptions = Some(bytes);
    }
    Ok(())
}

fn resolve_pipeline(
    raw: &[RawStepSpec],
    expanded: bool,
    source_dir: &Path,
    env: &dyn EnvSource,
    policy: &HostPolicy,
    redactions: &mut RedactionSet,
) -> Result<PipelineConfig, ConfigError> {
    parse_pipeline_form(raw, expanded, |spec| {
        resolve_exec(spec, source_dir, env, policy, redactions)
    })
}

pub(super) fn parse_pipeline_form<E>(
    raw: &[RawStepSpec],
    expanded: bool,
    mut exec: impl FnMut(&RawExecSpec) -> Result<E, ConfigError>,
) -> Result<PipelineConfig<E>, ConfigError> {
    let steps = raw
        .iter()
        .map(|spec| match spec {
            RawStepSpec::Short(step) => Ok(StepSpec::BuiltIn {
                needs: None,
                step: parse_step(step)?,
                timeout: None,
                retry: 0,
                va_selection: None,
                extensions: None,
            }),
            RawStepSpec::Extended(spec) if expanded && spec.step == "gateway" => {
                super::gateway::gateway_spec(spec).map(StepSpec::Gateway)
            }
            RawStepSpec::Extended(spec) if spec.step == "exec" => {
                if (!expanded && spec.needs.is_present())
                    || spec.retry.is_present()
                    || spec.tag.is_present()
                    || spec.untag.is_present()
                    || spec.extensions.is_present()
                {
                    return Err(ConfigError::InvalidStepFields {
                        step: spec.step.clone(),
                        fields: [
                            (spec.needs.is_present(), "needs"),
                            (spec.retry.is_present(), "retry"),
                            (spec.tag.is_present(), "tag"),
                            (spec.untag.is_present(), "untag"),
                            (spec.extensions.is_present(), "extensions"),
                        ]
                        .into_iter()
                        .filter(|(present, _)| *present)
                        .map(|(_, name)| name.to_owned())
                        .collect(),
                    });
                }
                let command = spec
                    .command
                    .value()
                    .ok_or_else(|| ConfigError::UnknownStep {
                        step: "exec without command".to_owned(),
                    })?;
                exec(&RawExecSpec {
                    command: command.clone(),
                    args: spec.args.value().cloned().unwrap_or_default(),
                    cwd: spec.cwd.value().cloned(),
                    env: spec.env.value().cloned().unwrap_or_default(),
                    timeout: spec.timeout.clone(),
                })
                .map(StepSpec::Exec)
            }
            RawStepSpec::Extended(spec) => {
                let invalid_fields = [
                    (spec.command.is_present(), "command"),
                    (spec.args.is_present(), "args"),
                    (spec.cwd.is_present(), "cwd"),
                    (spec.env.is_present(), "env"),
                ]
                .into_iter()
                .filter(|(present, _)| *present)
                .map(|(_, field)| field.to_owned())
                .collect::<Vec<_>>();
                if !invalid_fields.is_empty() {
                    return Err(ConfigError::InvalidStepFields {
                        step: spec.step.clone(),
                        fields: invalid_fields,
                    });
                }
                let step = parse_step(&spec.step)?;
                let extensions = match &spec.extensions {
                    Presence::Missing => None,
                    Presence::Value(names)
                        if step == StepKind::MakeCfe
                            && !names.is_empty()
                            && names.iter().all(|name| !name.trim().is_empty())
                            && names.iter().collect::<BTreeSet<_>>().len() == names.len() =>
                    {
                        Some(names.clone())
                    }
                    _ => {
                        return Err(ConfigError::InvalidStepFields {
                            step: spec.step.clone(),
                            fields: vec!["extensions".into()],
                        });
                    }
                };
                if step != StepKind::Va && (spec.tag.is_present() || spec.untag.is_present()) {
                    return Err(ConfigError::InvalidStepFields {
                        step: spec.step.clone(),
                        fields: [
                            (spec.tag.is_present(), "tag"),
                            (spec.untag.is_present(), "untag"),
                        ]
                        .into_iter()
                        .filter(|(present, _)| *present)
                        .map(|(_, name)| name.to_owned())
                        .collect(),
                    });
                }
                let va_selection = resolve_va_selection(spec)?;
                let retry = spec.retry.value().copied().unwrap_or_default();
                if retry > 0 && !step.is_test() {
                    return Err(ConfigError::InvalidRetry {
                        step: spec.step.clone(),
                    });
                }
                Ok(StepSpec::BuiltIn {
                    needs: match &spec.needs {
                        Presence::Missing => None,
                        Presence::Value(values) => Some(
                            values
                                .iter()
                                .map(|value| {
                                    if expanded {
                                        Ok(crate::domain::StepId::new(value))
                                    } else {
                                        parse_step(value).map(|_| crate::domain::StepId::new(value))
                                    }
                                })
                                .collect::<Result<_, _>>()?,
                        ),
                        Presence::Null => {
                            return Err(ConfigError::InvalidStepFields {
                                step: spec.step.clone(),
                                fields: vec!["needs: null".into()],
                            });
                        }
                    },
                    step,
                    timeout: spec
                        .timeout
                        .as_ref()
                        .map(|value| parse_duration(value))
                        .transpose()?,
                    retry,
                    va_selection,
                    extensions,
                })
            }
        })
        .collect::<Result<_, _>>()?;
    let execution_mode = if expanded || raw
        .iter()
        .any(|step| matches!(step, RawStepSpec::Extended(spec) if spec.needs.is_present()))
    {
        PipelineExecutionMode::Graph
    } else {
        PipelineExecutionMode::Legacy
    };
    let pipeline = PipelineConfig {
        steps,
        execution_mode,
    };
    if !expanded { validate_va_block(&pipeline)?; }
    Ok(pipeline)
}

fn resolve_va_selection(spec: &RawExtendedStep) -> Result<Option<VaStepSelection>, ConfigError> {
    fn tags(value: &Presence<String>, field: &'static str) -> Result<Vec<String>, ConfigError> {
        if matches!(value, Presence::Null) {
            return Err(ConfigError::InvalidVaTags {
                field,
                value: "null".into(),
            });
        }
        let Some(value) = value.value().filter(|value| !value.trim().is_empty()) else {
            return Ok(Vec::new());
        };
        let mut tags = Vec::new();
        for entry in value.split(',') {
            let tag = entry.trim().trim_start_matches('@');
            if tag.is_empty() || tag.chars().any(char::is_whitespace) || tag.contains('@') {
                return Err(ConfigError::InvalidVaTags {
                    field,
                    value: value.clone(),
                });
            }
            if !tags.iter().any(|existing| existing == tag) {
                tags.push(tag.to_owned());
            }
        }
        Ok(tags)
    }
    let tag = tags(&spec.tag, "tag")?;
    let mut untag = tags(&spec.untag, "untag")?;
    untag.retain(|value| !tag.contains(value));
    Ok((!tag.is_empty() || !untag.is_empty()).then_some(VaStepSelection { tag, untag }))
}

fn validate_va_block<E>(pipeline: &PipelineConfig<E>) -> Result<(), ConfigError> {
    let positions = pipeline
        .steps
        .iter()
        .enumerate()
        .filter_map(|(i, step)| {
            matches!(
                step,
                StepSpec::BuiltIn {
                    step: StepKind::Va,
                    ..
                }
            )
            .then_some(i)
        })
        .collect::<Vec<_>>();
    if let (Some(first), Some(last)) = (positions.first(), positions.last())
        && last - first + 1 != positions.len()
    {
        return Err(ConfigError::SplitVaBlock);
    }
    Ok(())
}

fn resolve_exec(
    raw: &RawExecSpec,
    source_dir: &Path,
    env: &dyn EnvSource,
    policy: &HostPolicy,
    redactions: &mut RedactionSet,
) -> Result<ExecSpec, ConfigError> {
    let cwd = raw
        .cwd
        .as_deref()
        .map(|value| resolve_path(source_dir, value))
        .unwrap_or_else(|| normalize_path(source_dir));
    Ok(ExecSpec {
        command: resolve_path(source_dir, &interpolate(&raw.command, env, policy)?),
        args: raw
            .args
            .iter()
            .map(|value| interpolate(value, env, policy))
            .collect::<Result<_, _>>()?,
        cwd,
        env: resolve_allowed_env(&raw.env, env, policy, redactions)?,
        timeout: raw
            .timeout
            .as_ref()
            .map(|value| parse_duration(value))
            .transpose()?,
    })
}

fn local_allure_branch(source_dir: &Path) -> Option<String> {
    for parent in source_dir.ancestors() {
        let git = parent.join(".git");
        if !git.exists() {
            continue;
        }
        let directory = if git.is_file() {
            std::fs::read_to_string(&git)
                .ok()
                .and_then(|line| line.trim().strip_prefix("gitdir: ").map(|p| parent.join(p)))
                .unwrap_or(git)
        } else {
            git
        };
        let head = std::fs::read_to_string(directory.join("HEAD")).unwrap_or_default();
        if let Some(branch) = head.trim().strip_prefix("ref: refs/heads/") {
            return Some(branch.to_owned());
        }
        break;
    }
    None
}

fn resolve_allure_auth(
    auth: Option<&RawAllureAuth>,
    env: &dyn EnvSource,
    policy: &HostPolicy,
    redactions: &mut RedactionSet,
) -> Result<Option<AllureAuth>, ConfigError> {
    Ok(if let Some(auth) = auth.filter(|auth| auth.enabled) {
        let mut credential = |value: &Option<String>, field: &str| {
            let missing = || ConfigError::InvalidIntegrationEndpoint {
                integration: "allure".into(),
                reason: format!("Не задано значение {field} для входа в Allure"),
            };
            let secret = resolve_secret(
                value.as_deref().ok_or_else(missing)?,
                field,
                env,
                policy,
                redactions,
            )?;
            if secret.expose_secret().trim().is_empty() {
                return Err(missing());
            }
            Ok(secret)
        };
        Some(AllureAuth {
            username: credential(&auth.username, "allure.auth.username")?,
            password: credential(&auth.password, "allure.auth.password")?,
        })
    } else {
        None
    })
}

pub(crate) fn resolve_report_export_redactions(
    raw: RawConfig,
    selection: Selection,
    policy: &HostPolicy,
) -> Result<RedactionSet, ConfigError> {
    let normalized = raw.clone().into_normalized();
    let mut redactions = resolve_config_for_segment(raw, selection, &[], policy)?.redactions;
    if let Some(allure) = &normalized.allure {
        resolve_allure_auth(allure.auth.as_ref(), normalized.env.as_ref(), policy, &mut redactions)?;
    }
    Ok(redactions)
}

fn resolve_allure(
    raw: &RawAllureConfig,
    source_dir: &Path,
    env: &dyn EnvSource,
    policy: &HostPolicy,
    redactions: &mut RedactionSet,
) -> Result<AllureConfig, ConfigError> {
    let service_url = parse_url(
        &interpolate(&raw.service_url, env, policy)?,
        "allure.service_url",
    )?;
    validate_publication("allure", &service_url)?;
    let auth = resolve_allure_auth(raw.auth.as_ref(), env, policy, redactions)?;
    let placeholder = raw.project_id == "${ALLURE_PROJECT_ID}";
    let mut branch_context = None;
    let supplied_context = env.allure_branch_context();
    let project_id = match interpolate(&raw.project_id, env, policy) {
        Err(ConfigError::MissingEnv { .. } | ConfigError::EnvNotAllowed { .. }) if placeholder => {
            branch_context = supplied_context
                .or_else(|| local_allure_branch(source_dir).map(|name| (name, None)));
            branch_context.as_ref().map_or_else(
                || "local".into(),
                |(name, _)| crate::ci_context::CiContext::slug_for_ref(name),
            )
        }
        Ok(value) if value.trim().is_empty() => {
            branch_context = local_allure_branch(source_dir).map(|name| (name, None));
            branch_context.as_ref().map_or_else(
                || "local".into(),
                |(name, _)| crate::ci_context::CiContext::slug_for_ref(name),
            )
        }
        Ok(value) if placeholder => {
            branch_context = supplied_context
                .filter(|(name, _)| crate::ci_context::CiContext::slug_for_ref(name) == value);
            value
        }
        result => result?,
    };
    Ok(AllureConfig {
        auth,
        branch_context,
        service_url,
        project_id,
        request_timeout: parse_duration(&raw.request_timeout)?,
        locks: match &raw.locks {
            Some(locks) if locks.root != "${ALLURE_LOCK_ROOT}" => {
                resolve_lock(locks, source_dir, env, policy)?
            }
            legacy => LockConfig {
                mode: LockMode::Local,
                root: crate::user_storage::path("service/allure-locks").map_err(|error| {
                    ConfigError::Io {
                        path: "service/allure-locks".into(),
                        message: error.to_string(),
                    }
                })?,
                timeout: parse_duration(legacy.as_ref().map_or("30s", |locks| &locks.timeout))?,
            },
        },
        publish_mode: raw.publish_mode,
    })
}

fn resolve_gitflic(
    raw: &RawGitFlicConfig,
    env: &dyn EnvSource,
    policy: &HostPolicy,
    redactions: &mut RedactionSet,
) -> Result<GitFlicConfig, ConfigError> {
    let api_url = parse_url(&interpolate(&raw.api_url, env, policy)?, "gitflic.api_url")?;
    validate_publication("gitflic", &api_url)?;
    if !(1..=100).contains(&raw.snapshot_retention) {
        return Err(ConfigError::InvalidIntegrationEndpoint {
            integration: "gitflic".into(),
            reason: "snapshot_retention must be between 1 and 100".into(),
        });
    }
    let token = resolve_secret(&raw.token, "gitflic.token", env, policy, redactions)?;
    let registry_token = match &raw.registry_token {
        Some(value) => resolve_secret(value, "gitflic.registry_token", env, policy, redactions)?,
        None => token.clone(),
    };
    Ok(GitFlicConfig {
        api_url,
        project: interpolate(&raw.project, env, policy)?,
        token,
        registry_token,
        connect_timeout: parse_duration(&raw.connect_timeout)?,
        request_timeout: parse_duration(&raw.request_timeout)?,
        publish_mode: raw.publish_mode,
        snapshot_retention: raw.snapshot_retention,
        insecure_skip_tls_verify: false,
    })
}

fn resolve_gitlab(
    raw: &RawGitLabConfig,
    env: &dyn EnvSource,
    policy: &HostPolicy,
    redactions: &mut RedactionSet,
) -> Result<GitLabConfig, ConfigError> {
    let api_url = parse_url(&interpolate(&raw.api_url, env, policy)?, "gitlab.api_url")?;
    validate_publication("gitlab", &api_url)?;
    if !(1..=100).contains(&raw.snapshot_retention) {
        return Err(ConfigError::InvalidIntegrationEndpoint {
            integration: "gitlab".into(),
            reason: "snapshot_retention must be between 1 and 100".into(),
        });
    }
    let token = resolve_secret(&raw.token, "gitlab.token", env, policy, redactions)?;
    let registry_token = match &raw.registry_token {
        Some(value) => resolve_secret(value, "gitlab.registry_token", env, policy, redactions)?,
        None => token.clone(),
    };
    Ok(GitLabConfig {
        api_url,
        project: interpolate(&raw.project, env, policy)?,
        token,
        registry_token,
        connect_timeout: parse_duration(&raw.connect_timeout)?,
        request_timeout: parse_duration(&raw.request_timeout)?,
        publish_mode: raw.publish_mode,
        snapshot_retention: raw.snapshot_retention,
        insecure_skip_tls_verify: raw.insecure_skip_tls_verify,
    })
}

fn resolve_telegram(
    raw: &RawTelegramConfig,
    env: &dyn EnvSource,
    policy: &HostPolicy,
    redactions: &mut RedactionSet,
) -> Result<TelegramConfig, ConfigError> {
    let api_url = parse_url(&interpolate(&raw.api_url, env, policy)?, "telegram.api_url")?;
    validate_publication("telegram", &api_url)?;
    Ok(TelegramConfig {
        api_url,
        chat_id: interpolate(&raw.chat_id, env, policy)?,
        token: resolve_secret(&raw.token, "telegram.token", env, policy, redactions)?,
        request_timeout: parse_duration(&raw.request_timeout)?,
        publish_mode: raw.publish_mode,
    })
}

fn validate_publication(integration: &str, url: &Url) -> Result<(), ConfigError> {
    validate_http_endpoint(url).map_err(|reason| ConfigError::InvalidIntegrationEndpoint {
        integration: integration.to_owned(),
        reason: reason.to_owned(),
    })
}

fn validate_http_endpoint(url: &Url) -> Result<(), &'static str> {
    if !matches!(url.scheme(), "http" | "https") {
        return Err("scheme must be HTTP or HTTPS");
    }
    if !url.username().is_empty() || url.password().is_some() {
        return Err("credentials are not allowed");
    }
    if url.fragment().is_some() {
        return Err("fragments are not allowed");
    }
    if url.query().is_some() {
        return Err("query parameters are not allowed in a base endpoint");
    }
    url.host_str().ok_or("host is required")?;
    url.port_or_known_default()
        .ok_or("effective port is required")?;
    if url.cannot_be_a_base() {
        return Err("URL must be a hierarchical base URL");
    }
    Ok(())
}

fn resolve_lock(
    raw: &RawLockConfig,
    source_dir: &Path,
    env: &dyn EnvSource,
    policy: &HostPolicy,
) -> Result<LockConfig, ConfigError> {
    let interpolated = interpolate(&raw.root, env, policy)?;
    if raw.mode == LockMode::Shared {
        reject_relative_shared_root_if_unix(Path::new(&interpolated))?;
    }
    let requested_root = resolve_path(source_dir, &interpolated);
    let root = if raw.mode == LockMode::Shared {
        validate_shared_lock_root(&requested_root, policy)?
    } else {
        requested_root
    };
    Ok(LockConfig {
        mode: raw.mode,
        root,
        timeout: parse_duration(&raw.timeout)?,
    })
}

fn parse_step(value: &str) -> Result<StepKind, ConfigError> {
    match value {
        "v8.syntax" => Ok(StepKind::Syntax),
        "v8.prepare" => Ok(StepKind::Prepare),
        "v8.test.yaxunit" => Ok(StepKind::Yaxunit),
        "v8.test.va" => Ok(StepKind::Va),
        "report.publish" => Ok(StepKind::ReportPublish),
        "v8.make.cf" => Ok(StepKind::MakeCf),
        "v8.make.cfe" => Ok(StepKind::MakeCfe),
        "release.publish" => Ok(StepKind::ReleasePublish),
        "notify.send" => Ok(StepKind::NotifySend),
        "v8.cleanup" => Ok(StepKind::Cleanup),
        "sonar.scan" => Ok(StepKind::SonarScan),
        _ => Err(ConfigError::UnknownStep {
            step: value.to_owned(),
        }),
    }
}

fn interpolate(
    value: &str,
    env: &dyn EnvSource,
    policy: &HostPolicy,
) -> Result<String, ConfigError> {
    interpolate_field(value, "configuration value", env, policy)
}

pub(super) fn interpolate_field(
    value: &str,
    field: &str,
    env: &dyn EnvSource,
    policy: &HostPolicy,
) -> Result<String, ConfigError> {
    if !value.contains("${") {
        return Ok(value.to_owned());
    }
    if !(value.starts_with("${") && value.ends_with('}') && value.matches("${").count() == 1) {
        return Err(ConfigError::InvalidInterpolation {
            field: field.to_owned(),
        });
    }
    let name = &value[2..value.len() - 1];
    let valid_name = !name.is_empty()
        && name
            .chars()
            .all(|character| character.is_ascii_alphanumeric() || character == '_')
        && !name.starts_with(|character: char| character.is_ascii_digit());
    if !valid_name {
        return Err(ConfigError::InvalidInterpolation {
            field: field.to_owned(),
        });
    }
    if !policy.allowed_env.contains(name) {
        return Err(ConfigError::EnvNotAllowed {
            name: name.to_owned(),
        });
    }
    env.get(name)
        .map_err(|error| ConfigError::EnvAccess {
            name: name.to_owned(),
            message: error.to_string(),
        })?
        .ok_or_else(|| ConfigError::MissingEnv {
            name: name.to_owned(),
        })
}

fn resolve_secret(
    value: &str,
    field: &str,
    env: &dyn EnvSource,
    policy: &HostPolicy,
    redactions: &mut RedactionSet,
) -> Result<SecretString, ConfigError> {
    let secret = SecretString::new(interpolate_field(value, field, env, policy)?);
    redactions.insert(secret.clone());
    Ok(secret)
}

pub fn parse_seed(value: &str) -> Result<SeedLocator, ConfigError> {
    if let Some(path) = value.strip_prefix("image:") {
        let path = Utf8PathBuf::from(path);
        if !is_absolute_posix(&path) {
            return Err(ConfigError::InvalidImagePath {
                path: path.to_string(),
            });
        }
        return Ok(SeedLocator::Image(path));
    }
    Ok(SeedLocator::Host(PathBuf::from(value)))
}

fn resolve_locator(
    value: &str,
    source_dir: &Path,
    env: &dyn EnvSource,
    policy: &HostPolicy,
) -> Result<SeedLocator, ConfigError> {
    match parse_seed(&interpolate(value, env, policy)?)? {
        SeedLocator::Image(path) => Ok(SeedLocator::Image(path)),
        SeedLocator::Host(path) => {
            let path = if path.is_absolute() {
                path
            } else {
                source_dir.join(path)
            };
            path.canonicalize().map(SeedLocator::Host).map_err(|error| {
                ConfigError::InvalidHostSeed {
                    path,
                    message: error.to_string(),
                }
            })
        }
    }
}

fn resolve_seed(
    value: &str,
    source_dir: &Path,
    env: &dyn EnvSource,
    policy: &HostPolicy,
) -> Result<InfobaseSource, ConfigError> {
    let locator = resolve_locator(value, source_dir, env, policy)?;
    let extension = match &locator {
        SeedLocator::Host(path) => path.extension().and_then(|value| value.to_str()),
        SeedLocator::Image(path) => path.extension(),
    }
    .unwrap_or_default();
    if extension.eq_ignore_ascii_case("1cd") {
        Ok(InfobaseSource::File1Cd(locator))
    } else if extension.eq_ignore_ascii_case("dt") {
        Ok(InfobaseSource::DumpDt(locator))
    } else {
        Err(ConfigError::InvalidHostSeed {
            path: PathBuf::from(value),
            message: "expected .1CD or .dt extension".to_owned(),
        })
    }
}

pub(crate) fn parse_duration(value: &str) -> Result<Duration, ConfigError> {
    let (number, multiplier) = if let Some(number) = value.strip_suffix("ms") {
        (number, 1_u64)
    } else if let Some(number) = value.strip_suffix('s') {
        (number, 1_000)
    } else if let Some(number) = value.strip_suffix('m') {
        (number, 60_000)
    } else if let Some(number) = value.strip_suffix('h') {
        (number, 3_600_000)
    } else {
        return Err(ConfigError::InvalidDuration {
            value: value.to_owned(),
        });
    };
    let number = number
        .parse::<u64>()
        .map_err(|_| ConfigError::InvalidDuration {
            value: value.to_owned(),
        })?;
    number
        .checked_mul(multiplier)
        .map(Duration::from_millis)
        .ok_or_else(|| ConfigError::InvalidDuration {
            value: value.to_owned(),
        })
}

fn parse_url(value: &str, field: &str) -> Result<Url, ConfigError> {
    Url::parse(value).map_err(|_| ConfigError::InvalidUrl {
        field: field.to_owned(),
    })
}

fn is_absolute_posix(path: &Utf8Path) -> bool {
    path.as_str().starts_with('/')
        && path
            .components()
            .all(|component| !matches!(component, Utf8Component::ParentDir))
}

fn reject_overlapping_targets(mounts: &[MountRequest]) -> Result<(), ConfigError> {
    for (index, first) in mounts.iter().enumerate() {
        for second in &mounts[index + 1..] {
            if first.target.starts_with(&second.target) || second.target.starts_with(&first.target)
            {
                return Err(ConfigError::OverlappingDockerTarget {
                    first: first.target.clone(),
                    second: second.target.clone(),
                });
            }
        }
    }
    Ok(())
}

fn resolve_path(base: &Path, value: &str) -> PathBuf {
    let path = Path::new(value);
    let absolute = if path.is_absolute() {
        path.to_path_buf()
    } else {
        base.join(path)
    };
    normalize_path(&absolute)
}

fn normalize_path(path: &Path) -> PathBuf {
    let mut normalized = PathBuf::new();
    for component in path.components() {
        match component {
            Component::CurDir => {}
            Component::ParentDir => {
                normalized.pop();
            }
            component => normalized.push(component.as_os_str()),
        }
    }
    normalized
}

fn canonicalize_policy_paths(
    paths: &[PathBuf],
    category: &str,
) -> Result<Vec<PathBuf>, ConfigError> {
    paths
        .iter()
        .map(|path| {
            canonicalize_path(path).map_err(|error| ConfigError::PolicyPathUnavailable {
                category: category.to_owned(),
                path: path.clone(),
                message: error.to_string(),
            })
        })
        .collect()
}

fn canonicalize_requested_path(path: &Path, category: &str) -> Result<PathBuf, ConfigError> {
    canonicalize_path(path).map_err(|error| ConfigError::HostPathUnavailable {
        category: category.to_owned(),
        path: path.to_path_buf(),
        message: error.to_string(),
    })
}

fn canonicalize_path(path: &Path) -> std::io::Result<PathBuf> {
    if path.as_os_str().is_empty() {
        Path::new(".").canonicalize()
    } else {
        path.canonicalize()
    }
}

pub fn validate_static(config: &ResolvedConfig) -> Result<(), ConfigError> {
    if let Some(name) = config.default_pipeline.as_ref()
        && !config.pipelines.contains_key(name)
    {
        return Err(ConfigError::UnknownDefaultPipeline { name: name.clone() });
    }
    match &config.executor {
        ExecutorConfig::Local(_) => {
            match &config.infobase {
                InfobaseConfig::File(file) => {
                    reject_local_image_seed(&config.executor, &file.seed)?
                }
                InfobaseConfig::Server(server) => {
                    reject_local_image_seed(&config.executor, &server.seed)?
                }
            }
            if matches!(
                config.prepare.migration.close_epf.as_ref(),
                Some(SeedLocator::Image(_))
            ) {
                return Err(ConfigError::ImageLocatorWithLocalExecutor);
            }
        }
        ExecutorConfig::Docker(docker) => {
            let allowed_roots =
                canonicalize_policy_paths(&config.policy.mount_roots, "mount root")?;
            for mount in &docker.mounts {
                let source = canonicalize_requested_path(&mount.source, "mount source")?;
                if !allowed_roots.iter().any(|root| source.starts_with(root)) {
                    return Err(ConfigError::MountDenied { path: source });
                }
            }
            reject_overlapping_targets(&docker.mounts)?;
        }
    }
    if let InfobaseConfig::Server(server) = &config.infobase {
        validate_resolved_lock(&server.locks, &config.policy)?;
    }
    if let Some(allure) = &config.allure {
        validate_publication("allure", &allure.service_url)?;
        validate_resolved_lock(&allure.locks, &config.policy)?;
    }
    if let Some(gitflic) = &config.gitflic {
        validate_publication("gitflic", &gitflic.api_url)?;
    }
    if let Some(gitlab) = &config.gitlab {
        validate_publication("gitlab", &gitlab.api_url)?;
    }
    if let Some(telegram) = &config.telegram {
        validate_publication("telegram", &telegram.api_url)?;
    }
    for (name, pipeline) in &config.pipelines {
        if !config.expanded_pipelines.contains_key(name) {
            validate_va_block(pipeline)?;
        }
        if config.version == 2 && config.execution_scope.is_none() {
            validate_v2_pipeline(pipeline, !config.expanded_pipelines.contains_key(name))?;
        }
        let kinds: BTreeSet<StepKind> = pipeline
            .steps
            .iter()
            .filter_map(|step| match step {
                StepSpec::BuiltIn { step, .. } => Some(*step),
                StepSpec::Exec(_) | StepSpec::Gateway(_) => None,
            })
            .collect();
        for kind in &kinds {
            let requirement = match kind {
                StepKind::Syntax | StepKind::Yaxunit | StepKind::Va
                    if !kinds.contains(&StepKind::Prepare) =>
                {
                    Some("v8.prepare")
                }
                StepKind::ReportPublish if !kinds.iter().any(|kind| kind.is_test()) => {
                    Some("a test step")
                }
                StepKind::MakeCfe if config.version != 2 => Some("schema v2"),
                StepKind::ReleasePublish if !kinds.iter().any(|kind| kind.is_release_builder()) => {
                    Some("v8.make.cf or v8.make.cfe")
                }
                StepKind::Prepare
                | StepKind::Syntax
                | StepKind::Yaxunit
                | StepKind::Va
                | StepKind::ReportPublish
                | StepKind::MakeCf
                | StepKind::MakeCfe
                | StepKind::ReleasePublish
                | StepKind::NotifySend => None,
                StepKind::Cleanup | StepKind::SonarScan => None,
            };
            if let Some(required) = requirement {
                return Err(ConfigError::InvalidGraphInput {
                    step: format!("{kind:?}"),
                    required: required.to_owned(),
                });
            }
        }
    }
    Ok(())
}

fn validate_v2_pipeline(pipeline: &PipelineConfig, require_cleanup: bool) -> Result<(), ConfigError> {
    let positions = pipeline
        .steps
        .iter()
        .enumerate()
        .filter_map(|(position, step)| match step {
            StepSpec::BuiltIn { step, .. } => Some((position, *step)),
            StepSpec::Exec(_) | StepSpec::Gateway(_) => None,
        })
        .collect::<Vec<_>>();
    if let Some((publish, _)) = positions
        .iter()
        .find(|(_, kind)| *kind == StepKind::ReleasePublish)
        && (!positions.iter().any(|(_, kind)| kind.is_release_builder())
            || positions
                .iter()
                .any(|(position, kind)| kind.is_release_builder() && position >= publish))
    {
        return Err(ConfigError::InvalidGraphInput {
            step: StepKind::ReleasePublish.identity().into(),
            required: "all declared release build steps before publication".into(),
        });
    }
    if positions.iter().any(|(_, kind)| kind.is_release_builder())
        && positions.len() == pipeline.steps.len()
        && positions.iter().all(|(_, kind)| {
            kind.is_release_builder()
                || matches!(kind, StepKind::ReleasePublish | StepKind::Cleanup)
        })
    {
        if positions.iter().any(|(position, kind)| {
            *kind == StepKind::Cleanup && *position != pipeline.steps.len().saturating_sub(1)
        }) {
            return Err(ConfigError::InvalidGraphInput {
                step: "v8.cleanup".into(),
                required: "last step".into(),
            });
        }
        return Ok(());
    }
    if positions
        .iter()
        .any(|(_, kind)| *kind == StepKind::SonarScan)
        && positions.iter().all(|(_, kind)| {
            matches!(
                kind,
                StepKind::SonarScan | StepKind::NotifySend | StepKind::Cleanup
            )
        })
    {
        if positions.iter().any(|(position, kind)| {
            *kind == StepKind::Cleanup && *position != pipeline.steps.len().saturating_sub(1)
        }) {
            return Err(ConfigError::InvalidGraphInput {
                step: "v8.cleanup".into(),
                required: "last step".into(),
            });
        }
        return Ok(());
    }
    let prepare = positions
        .iter()
        .find_map(|(position, kind)| (*kind == StepKind::Prepare).then_some(*position))
        .ok_or_else(|| ConfigError::InvalidGraphInput {
            step: "schema-v2".to_owned(),
            required: "v8.prepare".to_owned(),
        })?;
    let cleanup = positions
        .iter()
        .find_map(|(position, kind)| (*kind == StepKind::Cleanup).then_some(*position));
    if require_cleanup && cleanup.is_none() {
        return Err(ConfigError::InvalidGraphInput {
            step: "schema-v2".to_owned(),
            required: "terminal v8.cleanup".to_owned(),
        });
    }
    if cleanup.is_some_and(|position| position != pipeline.steps.len().saturating_sub(1) || position <= prepare) {
        return Err(ConfigError::InvalidGraphInput {
            step: "v8.cleanup".to_owned(),
            required: "last step after v8.prepare".to_owned(),
        });
    }
    for (position, kind) in &positions {
        if kind.is_release_builder() && *position <= prepare {
            return Err(ConfigError::InvalidGraphInput {
                step: kind.identity().to_owned(),
                required: "earlier v8.prepare".to_owned(),
            });
        }
    }
    Ok(())
}

fn reject_relative_shared_root_if_unix(path: &Path) -> Result<(), ConfigError> {
    #[cfg(unix)]
    if !path.is_absolute() {
        return Err(ConfigError::HostPathUnavailable {
            category: "shared lock root".to_owned(),
            path: path.to_path_buf(),
            message: "shared lock root must be an absolute path".to_owned(),
        });
    }
    #[cfg(not(unix))]
    let _ = path;
    Ok(())
}

fn validate_shared_lock_root(path: &Path, policy: &HostPolicy) -> Result<PathBuf, ConfigError> {
    reject_relative_shared_root_if_unix(path)?;
    let approved_roots = canonicalize_policy_paths(
        &policy
            .approved_shared_lock_roots
            .iter()
            .cloned()
            .collect::<Vec<_>>(),
        "shared lock root",
    )?;
    let link_metadata =
        std::fs::symlink_metadata(path).map_err(|error| ConfigError::HostPathUnavailable {
            category: "shared lock root".to_owned(),
            path: path.to_path_buf(),
            message: error.to_string(),
        })?;
    if link_metadata.file_type().is_symlink() {
        return Err(ConfigError::HostPathUnavailable {
            category: "shared lock root".to_owned(),
            path: path.to_path_buf(),
            message: "shared lock root must not be a symbolic link".to_owned(),
        });
    }
    if !link_metadata.is_dir() {
        return Err(ConfigError::HostPathUnavailable {
            category: "shared lock root".to_owned(),
            path: path.to_path_buf(),
            message: "shared lock root must be a directory".to_owned(),
        });
    }
    let root = canonicalize_requested_path(path, "shared lock root")?;
    if !approved_roots.iter().any(|approved| approved == &root) {
        return Err(ConfigError::UnapprovedSharedLockRoot { root });
    }
    inspect_shared_lock_dir(&root).map_err(|error| ConfigError::HostPathUnavailable {
        category: "shared lock root".to_owned(),
        path: root.clone(),
        message: error.to_string(),
    })?;
    Ok(root)
}

fn validate_resolved_lock(lock: &LockConfig, policy: &HostPolicy) -> Result<(), ConfigError> {
    if lock.mode == LockMode::Shared {
        let _ = validate_shared_lock_root(&lock.root, policy)?;
    }
    Ok(())
}

fn verify_shared_lock_root_runtime(
    lock: &LockConfig,
    policy: &HostPolicy,
) -> Result<(), ConfigError> {
    if lock.mode != LockMode::Shared {
        return Ok(());
    }
    let root = validate_shared_lock_root(&lock.root, policy)?;
    inspect_shared_protocol_files(&root).map_err(|error| ConfigError::HostPathUnavailable {
        category: "shared lock root".to_owned(),
        path: root.clone(),
        message: error.to_string(),
    })?;
    verify_exclusive_semantics_with_mode(&root, LockAccessMode::Shared).map_err(|error| {
        ConfigError::HostPathUnavailable {
            category: "shared lock root".to_owned(),
            path: root,
            message: error.to_string(),
        }
    })
}

pub async fn validate_runtime(
    config: &ResolvedConfig,
    probe: &dyn RuntimeProbe,
    cancellation: CancellationToken,
) -> Result<(), ConfigError> {
    check_cancelled(&cancellation)?;
    if !config.requires_runner() {
        return Ok(());
    }
    let runner_version_envelope = await_probe(
        probe.runner_version(&config.executor, cancellation.clone()),
        &cancellation,
    )
    .await?;
    if runner_version_envelope.name != "v8-runner" {
        return Err(ConfigError::RuntimeProbe {
            message: format!(
                "unexpected runner identity {}",
                runner_version_envelope.name
            ),
        });
    }
    if !crate::executor::supports_runner_version(&runner_version_envelope.version) {
        return Err(ConfigError::UnsupportedRunnerVersion {
            expected: crate::executor::SUPPORTED_RUNNER_VERSIONS,
            actual: runner_version_envelope.version,
        });
    }

    if let InfobaseConfig::Server(server) = &config.infobase {
        verify_shared_lock_root_runtime(&server.locks, &config.policy)?;
    }
    if let Some(allure) = &config.allure {
        if allure.publish_mode == PublishMode::Live {
            verify_shared_lock_root_runtime(&allure.locks, &config.policy)?;
        } else {
            validate_resolved_lock(&allure.locks, &config.policy)?;
        }
    }

    if let InfobaseConfig::Server(server) = &config.infobase {
        let pipeline = config.execution_scope.as_ref().map(|scope| scope.pipeline.as_str())
            .or(config.default_pipeline.as_deref());
        let plan;
        let references = if config.assignments_from_plan {
            [
                Some(server.databases.prepare.trim()),
                server.databases.syntax.as_deref(),
                Some(server.databases.yaxunit.trim()),
            ]
            .into_iter()
            .flatten()
            .chain(server.databases.va_names())
            .filter(|reference| !reference.is_empty())
            .collect()
        } else if let Some(name) = pipeline {
            plan = crate::planner::Planner::build(config, name).map_err(|error| ConfigError::InvalidGraphInput {
                step: name.to_owned(), required: error.to_string(),
            })?;
            plan.nodes().iter().filter_map(|node| node.database_reference()).collect::<Vec<_>>()
        } else {
            [
                server.databases.prepare.trim(),
                server.databases.yaxunit.trim(),
            ]
            .into_iter()
            .chain(server.databases.va_names())
            .collect()
        };
        for reference in references {
            let exists = await_probe(
                probe.server_ref_exists(server, reference, cancellation.clone()),
                &cancellation,
            )
            .await?;
            if !exists {
                return Err(ConfigError::ServerRefMissing {
                    reference: reference.to_owned(),
                });
            }
        }
    }

    if let ExecutorConfig::Docker(docker) = &config.executor {
        let mut paths = Vec::new();
        match &config.infobase {
            InfobaseConfig::File(file) => add_image_seed(&file.seed, &mut paths),
            InfobaseConfig::Server(server) => add_image_seed(&server.seed, &mut paths),
        }
        if let Some(SeedLocator::Image(path)) = &config.prepare.migration.close_epf {
            paths.push(path);
        }
        for path in paths {
            let exists = await_probe_with_cleanup(
                probe.image_path_exists(docker, path, cancellation.clone()),
                &cancellation,
            )
            .await?;
            if !exists {
                return Err(ConfigError::RuntimePathMissing {
                    path: path.to_string(),
                });
            }
        }
    }
    Ok(())
}

async fn await_probe<T>(
    future: impl Future<Output = Result<T, ConfigError>>,
    cancellation: &CancellationToken,
) -> Result<T, ConfigError> {
    let result = tokio::select! {
        biased;
        _ = cancellation.cancelled() => return Err(ConfigError::Cancelled),
        result = future => result,
    };
    check_cancelled(cancellation)?;
    result
}

async fn await_probe_with_cleanup<T>(
    future: impl Future<Output = Result<T, ConfigError>>,
    cancellation: &CancellationToken,
) -> Result<T, ConfigError> {
    tokio::pin!(future);
    tokio::select! {
        biased;
        result = &mut future => result,
        _ = cancellation.cancelled() => {
            // DockerExecutor observes the same token and must finish its bounded
            // ownership-safe cleanup before this future is dropped.
            future.await
        }
    }
}

fn add_image_seed<'a>(source: &'a InfobaseSource, paths: &mut Vec<&'a Utf8Path>) {
    match source {
        InfobaseSource::File1Cd(SeedLocator::Image(path))
        | InfobaseSource::DumpDt(SeedLocator::Image(path)) => paths.push(path),
        InfobaseSource::Empty
        | InfobaseSource::File1Cd(SeedLocator::Host(_))
        | InfobaseSource::DumpDt(SeedLocator::Host(_)) => {}
    }
}

fn check_cancelled(cancellation: &CancellationToken) -> Result<(), ConfigError> {
    if cancellation.is_cancelled() {
        Err(ConfigError::Cancelled)
    } else {
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use async_trait::async_trait;
    use semver::Version;
    use std::sync::{Arc, Mutex};

    #[derive(Default)]
    struct RecordingProbe {
        calls: Arc<Mutex<Vec<String>>>,
    }

    #[async_trait]
    impl RuntimeProbe for RecordingProbe {
        async fn runner_version(
            &self,
            _executor: &ExecutorConfig,
            _cancellation: CancellationToken,
        ) -> Result<RuntimeVersion, ConfigError> {
            self.calls.lock().unwrap().push("runner_version".into());
            Ok(RuntimeVersion {
                name: "v8-runner".into(),
                version: Version::new(0, 11, 2),
            })
        }

        async fn server_ref_exists(
            &self,
            _config: &ServerInfobaseConfig,
            reference: &str,
            _cancellation: CancellationToken,
        ) -> Result<bool, ConfigError> {
            self.calls
                .lock()
                .unwrap()
                .push(format!("server_ref:{reference}"));
            Ok(true)
        }

        async fn image_path_exists(
            &self,
            _executor: &DockerExecutorConfig,
            path: &Utf8Path,
            _cancellation: CancellationToken,
        ) -> Result<bool, ConfigError> {
            self.calls.lock().unwrap().push(format!("image_path:{path}"));
            Ok(true)
        }
    }

    #[test]
    fn local_allure_uses_branch_slug_and_handles_detached_head() {
        let checkout = tempfile::tempdir().unwrap();
        let git = checkout.path().join(".git");
        std::fs::create_dir(&git).unwrap();
        std::fs::write(git.join("HEAD"), "ref: refs/heads/Feature/my_branch\n").unwrap();
        assert_eq!(
            local_allure_branch(checkout.path()).as_deref(),
            Some("Feature/my_branch")
        );
        std::fs::write(git.join("HEAD"), "deadbeef\n").unwrap();
        assert_eq!(local_allure_branch(checkout.path()), None);
    }

    #[test]
    fn allure_uses_stable_user_locks_without_project_environment() {
        for locks in ["", "  locks: { mode: shared, root: '${ALLURE_LOCK_ROOT}' }\n"] {
            let yaml = format!(
                "version: 1\ninfobase: {{ type: file }}\nallure:\n  service_url: https://allure.example/api\n  project_id: proj\n  request_timeout: 30s\n{locks}pipelines: {{ ci: [v8.prepare, v8.test.yaxunit, report.publish] }}\n",
            );
            let raw: RawConfig = serde_yaml::from_str(&yaml).unwrap();
            let config = resolve_config(raw, Selection::default(), &HostPolicy::deny_all()).unwrap();
            let lock = config.allure.unwrap().locks;
            assert_eq!(lock.mode, LockMode::Local);
            assert_eq!(
                lock.root,
                crate::user_storage::path("service/allure-locks").unwrap()
            );
        }
    }

    #[test]
    fn missing_lock_mode_defaults_to_shared_and_unknown_mode_fails() {
        let temp = tempfile::tempdir().unwrap();
        let shared_dir = temp.path().join("locks");
        std::fs::create_dir_all(&shared_dir).unwrap();
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            std::fs::set_permissions(&shared_dir, std::fs::Permissions::from_mode(0o700)).unwrap();
        }
        let yaml = format!(
            "version: 1\ninfobase: {{ type: file }}\nallure:\n  service_url: https://allure.example/api\n  project_id: proj\n  request_timeout: 30s\n  locks:\n    root: '{}'\npipelines: {{ ci: [v8.prepare, v8.test.yaxunit, report.publish] }}\n",
            shared_dir.display()
        );
        let raw: RawConfig = serde_yaml::from_str(&yaml).unwrap();
        let mut policy = HostPolicy::deny_all();
        policy.approved_shared_lock_roots.insert(shared_dir);
        let resolved = resolve_config(raw, Selection::default(), &policy).unwrap();
        assert_eq!(resolved.allure.unwrap().locks.mode, LockMode::Shared);

        let unknown_mode_yaml = format!(
            "version: 1\ninfobase: {{ type: file }}\nallure:\n  service_url: https://allure.example/api\n  project_id: proj\n  request_timeout: 30s\n  locks:\n    mode: cluster-wide\n    root: '{}'\npipelines: {{ ci: [v8.prepare, v8.test.yaxunit, report.publish] }}\n",
            temp.path().display()
        );
        let err = serde_yaml::from_str::<RawConfig>(&unknown_mode_yaml).unwrap_err();
        assert!(err.to_string().contains("cluster-wide") || err.to_string().contains("unknown"));
    }

    #[cfg(unix)]
    #[test]
    fn shared_lock_rejects_relative_root_before_resolve() {
        let temp = tempfile::tempdir().unwrap();
        let source_dir = temp.path().join("repo");
        let existing_relative = source_dir.join("relative/locks");
        std::fs::create_dir_all(&existing_relative).unwrap();
        std::fs::write(source_dir.join("seed.dt"), b"seed").unwrap();

        let mut policy = HostPolicy::deny_all();
        policy
            .approved_shared_lock_roots
            .insert(existing_relative.canonicalize().unwrap());

        let server_yaml = "version: 1\ninfobase:\n  type: server\n  seed: seed.dt\n  server: onec.example\n  user: Admin\n  dbms: { kind: postgresql, server: pg.example, user: pg, password: secret }\n  databases: { prepare: prep, yaxunit: yax, va: va }\n  locks: { mode: shared, root: relative/locks }\npipelines: { ci: [v8.prepare] }\n";
        let mut raw_server: RawConfig = serde_yaml::from_str(server_yaml).unwrap();
        match &mut raw_server {
            RawConfig::V1(data) => data.source_dir = source_dir.clone(),
            RawConfig::V2(data) => data.source_dir = source_dir.clone(),
        }
        let err = resolve_config(raw_server, Selection::default(), &policy)
            .expect_err("relative shared lock root on unix must fail before resolve_path");
        let message = err.to_string();
        assert!(
            message.contains("relative/locks"),
            "error should include relative path: {message}"
        );
        assert!(
            !matches!(err, ConfigError::UnapprovedSharedLockRoot { .. }),
            "must fail before resolving and matching policy: {err:?}"
        );

        let allure_yaml = "version: 1\ninfobase: { type: file }\nallure:\n  service_url: https://allure.example/api\n  project_id: proj\n  request_timeout: 30s\n  locks: { mode: shared, root: relative/locks }\npipelines: { ci: [v8.prepare, v8.test.yaxunit, report.publish] }\n";
        let mut raw_allure: RawConfig = serde_yaml::from_str(allure_yaml).unwrap();
        match &mut raw_allure {
            RawConfig::V1(data) => data.source_dir = source_dir,
            RawConfig::V2(data) => data.source_dir = source_dir,
        }
        let err = resolve_config(raw_allure, Selection::default(), &policy)
            .expect_err("relative allure shared lock root on unix must fail before resolve_path");
        assert!(err.to_string().contains("relative/locks"), "{err}");
    }

    #[tokio::test]
    async fn shared_lock_error_includes_path_and_reason() {
        let temp = tempfile::tempdir().unwrap();
        let unapproved = temp.path().join("unapproved-locks");
        std::fs::create_dir_all(&unapproved).unwrap();

        let unapproved_yaml = format!(
            "version: 1\ninfobase: {{ type: file }}\nallure:\n  service_url: https://allure.example/api\n  project_id: proj\n  request_timeout: 30s\n  locks: {{ mode: shared, root: '{}' }}\npipelines: {{ ci: [v8.prepare, v8.test.yaxunit, report.publish] }}\n",
            unapproved.display()
        );
        let raw: RawConfig = serde_yaml::from_str(&unapproved_yaml).unwrap();
        let err = resolve_config(raw, Selection::default(), &HostPolicy::deny_all()).unwrap_err();
        let msg = err.to_string();
        assert!(msg.contains("unapproved-locks"), "missing path: {msg}");
        assert!(
            msg.contains("approved") || msg.contains("administratively"),
            "missing reason: {msg}"
        );

        let missing = temp.path().join("missing-locks");
        let missing_yaml = format!(
            "version: 1\ninfobase: {{ type: file }}\nallure:\n  service_url: https://allure.example/api\n  project_id: proj\n  request_timeout: 30s\n  locks: {{ mode: shared, root: '{}' }}\npipelines: {{ ci: [v8.prepare, v8.test.yaxunit, report.publish] }}\n",
            missing.display()
        );
        let raw_missing: RawConfig = serde_yaml::from_str(&missing_yaml).unwrap();
        let mut policy = HostPolicy::deny_all();
        policy.approved_shared_lock_roots.insert(temp.path().to_path_buf());
        let err = resolve_config(raw_missing, Selection::default(), &policy).unwrap_err();
        let msg = err.to_string();
        assert!(msg.contains("missing-locks"), "missing path: {msg}");
        assert!(!msg.is_empty(), "missing reason: {msg}");

        let file_root = temp.path().join("not-a-dir");
        std::fs::write(&file_root, b"file").unwrap();
        let mut file_policy = HostPolicy::deny_all();
        file_policy.approved_shared_lock_roots.insert(file_root.clone());
        let file_yaml = format!(
            "version: 1\ninfobase: {{ type: file }}\nallure:\n  service_url: https://allure.example/api\n  project_id: proj\n  request_timeout: 30s\n  publish_mode: live\n  locks: {{ mode: shared, root: '{}' }}\npipelines: {{ ci: [v8.prepare, v8.test.yaxunit, report.publish] }}\n",
            file_root.display()
        );
        let raw_file: RawConfig = serde_yaml::from_str(&file_yaml).unwrap();
        let err = resolve_config(raw_file, Selection::default(), &file_policy)
            .expect_err("file as shared lock root must fail");
        let msg = err.to_string();
        assert!(msg.contains("not-a-dir"), "missing path: {msg}");

        // Runtime check must also catch a shared lock directory deleted or corrupted before execution.
        let runtime_dir = temp.path().join("runtime-shared-locks");
        std::fs::create_dir_all(&runtime_dir).unwrap();
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            std::fs::set_permissions(&runtime_dir, std::fs::Permissions::from_mode(0o700)).unwrap();
        }
        let mut runtime_policy = HostPolicy::deny_all();
        runtime_policy
            .approved_shared_lock_roots
            .insert(runtime_dir.clone());
        let runtime_yaml = format!(
            "version: 1\ninfobase: {{ type: file }}\nallure:\n  service_url: https://allure.example/api\n  project_id: proj\n  request_timeout: 30s\n  publish_mode: live\n  locks: {{ mode: shared, root: '{}' }}\npipelines: {{ ci: [v8.prepare, v8.test.yaxunit, report.publish] }}\n",
            runtime_dir.display()
        );
        let resolved = resolve_config(
            serde_yaml::from_str(&runtime_yaml).unwrap(),
            Selection::default(),
            &runtime_policy,
        )
        .unwrap();
        std::fs::remove_dir_all(&runtime_dir).unwrap();
        let probe = RecordingProbe::default();
        let err = validate_runtime(&resolved, &probe, CancellationToken::new())
            .await
            .expect_err("runtime validation must reject missing live allure shared lock root");
        assert!(err.to_string().contains("runtime-shared-locks"), "{err}");
        assert!(
            !runtime_dir.exists(),
            "validate_runtime must not recreate missing shared root"
        );
    }

    #[tokio::test]
    async fn validate_runtime_rejects_incompatible_shared_protocol_file_with_zero_server_probes() {
        let temp = tempfile::tempdir().unwrap();
        let server_locks = temp.path().join("server-locks");
        let allure_locks = temp.path().join("allure-locks");
        std::fs::create_dir_all(&server_locks).unwrap();
        std::fs::create_dir_all(&allure_locks).unwrap();
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            std::fs::set_permissions(&server_locks, std::fs::Permissions::from_mode(0o700))
                .unwrap();
            std::fs::set_permissions(&allure_locks, std::fs::Permissions::from_mode(0o700))
                .unwrap();
        }
        let seed = temp.path().join("seed.dt");
        std::fs::write(&seed, b"seed").unwrap();

        let mut policy = HostPolicy::deny_all();
        policy
            .approved_shared_lock_roots
            .insert(server_locks.clone());
        policy
            .approved_shared_lock_roots
            .insert(allure_locks.clone());

        let yaml = format!(
            "version: 1\ninfobase:\n  type: server\n  seed: '{}'\n  server: onec.example\n  user: Admin\n  dbms: {{ kind: postgresql, server: pg.example, user: pg, password: secret }}\n  databases: {{ prepare: prep, yaxunit: yax, va: va }}\n  locks: {{ mode: shared, root: '{}' }}\nallure:\n  service_url: https://allure.example/api\n  project_id: proj\n  request_timeout: 30s\n  publish_mode: live\n  locks: {{ mode: shared, root: '{}' }}\npipelines: {{ ci: [v8.prepare, v8.test.yaxunit, report.publish] }}\n",
            seed.display(),
            server_locks.display(),
            allure_locks.display()
        );
        let resolved =
            resolve_config(serde_yaml::from_str(&yaml).unwrap(), Selection::default(), &policy)
                .unwrap();

        // Corrupt existing protocol file in allure_locks (directory where .dirty is expected to be a file).
        std::fs::create_dir_all(allure_locks.join("stale.dirty")).unwrap();
        let probe = RecordingProbe::default();
        let err = validate_runtime(&resolved, &probe, CancellationToken::new())
            .await
            .expect_err("incompatible allure shared protocol object must fail before server probe");
        assert!(err.to_string().contains("stale.dirty"), "{err}");
        assert!(
            !probe
                .calls
                .lock()
                .unwrap()
                .iter()
                .any(|call| call.starts_with("server_ref:")),
            "no server_ref probes allowed when allure shared lock preflight fails: {:?}",
            probe.calls.lock().unwrap()
        );
        std::fs::remove_dir_all(allure_locks.join("stale.dirty")).unwrap();

        // Now corrupt existing protocol file in server_locks (e.g. 0600 on Unix, or directory at .lock cross-platform).
        let bad_server_lock = server_locks.join("existing.lock");
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            std::fs::write(&bad_server_lock, b"").unwrap();
            std::fs::set_permissions(&bad_server_lock, std::fs::Permissions::from_mode(0o600))
                .unwrap();
        }
        #[cfg(not(unix))]
        {
            std::fs::create_dir_all(&bad_server_lock).unwrap();
        }
        let probe2 = RecordingProbe::default();
        let err2 = validate_runtime(&resolved, &probe2, CancellationToken::new())
            .await
            .expect_err("incompatible server shared lock object must fail before server probe");
        assert!(err2.to_string().contains("existing.lock"), "{err2}");
        assert!(
            !probe2
                .calls
                .lock()
                .unwrap()
                .iter()
                .any(|call| call.starts_with("server_ref:")),
            "no server_ref probes allowed when server shared lock preflight fails: {:?}",
            probe2.calls.lock().unwrap()
        );
    }
}
