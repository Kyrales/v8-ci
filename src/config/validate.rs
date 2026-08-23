use super::*;
use camino::{Utf8Component, Utf8Path, Utf8PathBuf};
use std::collections::{BTreeMap, BTreeSet};
use std::path::{Component, Path, PathBuf};
use std::time::Duration;
use tokio_util::sync::CancellationToken;
use url::Url;

pub fn resolve_config(
    raw: RawConfig,
    request: Selection,
    policy: &HostPolicy,
) -> Result<ResolvedConfig, ConfigError> {
    if raw.version != 1 {
        return Err(ConfigError::UnsupportedVersion {
            version: raw.version,
        });
    }
    if let Some(name) = raw.default_pipeline.as_ref() {
        if !raw.pipelines.contains_key(name) {
            return Err(ConfigError::UnknownDefaultPipeline { name: name.clone() });
        }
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
        .or(raw.infobase.as_ref())
        .ok_or(ConfigError::MissingInfobase)?;

    let mut redactions = RedactionSet::default();
    let executor = resolve_executor(
        raw_executor,
        &raw.source_dir,
        raw.env.as_ref(),
        policy,
        &mut redactions,
    )?;
    let infobase = resolve_infobase(
        raw_infobase,
        &executor,
        &raw.source_dir,
        raw.env.as_ref(),
        policy,
        &mut redactions,
    )?;
    let prepare = resolve_prepare(
        &raw.prepare,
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
        return Err(ConfigError::ImageSeedWithLocalExecutor);
    }
    let pipelines = raw
        .pipelines
        .iter()
        .map(|(name, steps)| {
            resolve_pipeline(
                steps,
                &raw.source_dir,
                raw.env.as_ref(),
                policy,
                &mut redactions,
            )
            .map(|pipeline| (name.clone(), pipeline))
        })
        .collect::<Result<_, _>>()?;
    let allure = raw
        .allure
        .as_ref()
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
        .map(|value| resolve_gitflic(value, raw.env.as_ref(), policy, &mut redactions))
        .transpose()?;
    let telegram = raw
        .telegram
        .as_ref()
        .map(|value| resolve_telegram(value, raw.env.as_ref(), policy, &mut redactions))
        .transpose()?;

    Ok(ResolvedConfig {
        version: raw.version,
        project: resolve_path(
            &raw.source_dir,
            raw.project.as_deref().unwrap_or("v8project.yaml"),
        ),
        selected_profile,
        default_pipeline: raw.default_pipeline,
        executor,
        infobase,
        prepare,
        pipelines,
        allure,
        gitflic,
        telegram,
        redactions,
        policy: policy.clone(),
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
            mounts,
        }) => {
            let mounts = mounts
                .iter()
                .map(|mount| {
                    if !is_absolute_posix(&mount.target) {
                        return Err(ConfigError::InvalidImagePath {
                            path: mount.target.to_string(),
                        });
                    }
                    let source = resolve_path(source_dir, &mount.source);
                    let allowed = policy
                        .mount_roots
                        .iter()
                        .map(|root| normalize_path(root))
                        .any(|root| source.starts_with(root));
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
                mounts,
            }))
        }
    }
}

fn resolve_allowed_env(
    names: &[String],
    env: &dyn EnvSource,
    policy: &HostPolicy,
    redactions: &mut RedactionSet,
) -> Result<BTreeMap<String, SecretString>, ConfigError> {
    names
        .iter()
        .filter(|name| policy.allowed_env.contains(*name))
        .map(|name| {
            let value = env
                .get(name)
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
            let seed = match seed {
                None => InfobaseSource::Empty,
                Some(value) => resolve_seed(value, source_dir, env, policy)?,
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
                    .map(|value| resolve_secret(value, env, policy, redactions))
                    .transpose()?,
            }))
        }
        RawInfobaseConfig::Server {
            seed,
            server,
            user,
            password,
            dbms,
            cluster_auth,
            databases,
            locks,
        } => {
            let seed = resolve_seed(seed, source_dir, env, policy)?;
            if !matches!(seed, InfobaseSource::DumpDt(_)) {
                return Err(ConfigError::ServerSeedMustBeDump);
            }
            reject_local_image_seed(executor, &seed)?;
            Ok(InfobaseConfig::Server(ServerInfobaseConfig {
                seed,
                server: interpolate(server, env, policy)?,
                user: interpolate(user, env, policy)?,
                password: password
                    .as_ref()
                    .map(|value| resolve_secret(value, env, policy, redactions))
                    .transpose()?,
                dbms: DbmsConfig {
                    kind: dbms.kind,
                    server: interpolate(&dbms.server, env, policy)?,
                    user: interpolate(&dbms.user, env, policy)?,
                    password: resolve_secret(&dbms.password, env, policy, redactions)?,
                },
                cluster_auth: cluster_auth
                    .as_ref()
                    .map(|auth| {
                        Ok(Credentials {
                            user: interpolate(&auth.user, env, policy)?,
                            password: resolve_secret(&auth.password, env, policy, redactions)?,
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
        Err(ConfigError::ImageSeedWithLocalExecutor)
    } else {
        Ok(())
    }
}

fn resolve_prepare(
    raw: &RawPrepareConfig,
    source_dir: &Path,
    env: &dyn EnvSource,
    policy: &HostPolicy,
    redactions: &mut RedactionSet,
) -> Result<PrepareConfig, ConfigError> {
    Ok(PrepareConfig {
        migration: MigrationConfig {
            close_epf: raw
                .migration
                .close_epf
                .as_ref()
                .map(|value| resolve_locator(value, source_dir, env, policy))
                .transpose()?,
            timeout: parse_duration(&raw.migration.timeout)?,
            use_hw_licenses: raw.migration.use_hw_licenses,
        },
        after: raw
            .after
            .iter()
            .map(|value| resolve_exec(value, source_dir, env, policy, redactions))
            .collect::<Result<_, _>>()?,
    })
}

fn resolve_pipeline(
    raw: &[RawStepSpec],
    source_dir: &Path,
    env: &dyn EnvSource,
    policy: &HostPolicy,
    redactions: &mut RedactionSet,
) -> Result<PipelineConfig, ConfigError> {
    let steps = raw
        .iter()
        .map(|spec| match spec {
            RawStepSpec::Short(step) => Ok(StepSpec::BuiltIn {
                step: parse_step(step)?,
                timeout: None,
                retry: 0,
            }),
            RawStepSpec::Extended(spec) if spec.step == "exec" => {
                let command = spec
                    .command
                    .as_ref()
                    .ok_or_else(|| ConfigError::UnknownStep {
                        step: "exec without command".to_owned(),
                    })?;
                resolve_exec(
                    &RawExecSpec {
                        command: command.clone(),
                        args: spec.args.clone(),
                        cwd: spec.cwd.clone(),
                        env: spec.env.clone(),
                        timeout: spec.timeout.clone(),
                    },
                    source_dir,
                    env,
                    policy,
                    redactions,
                )
                .map(StepSpec::Exec)
            }
            RawStepSpec::Extended(spec) => {
                let step = parse_step(&spec.step)?;
                if spec.retry > 0 && !step.is_test() {
                    return Err(ConfigError::InvalidRetry {
                        step: spec.step.clone(),
                    });
                }
                Ok(StepSpec::BuiltIn {
                    step,
                    timeout: spec
                        .timeout
                        .as_ref()
                        .map(|value| parse_duration(value))
                        .transpose()?,
                    retry: spec.retry,
                })
            }
        })
        .collect::<Result<_, _>>()?;
    Ok(PipelineConfig { steps })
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

fn resolve_allure(
    raw: &RawAllureConfig,
    source_dir: &Path,
    env: &dyn EnvSource,
    policy: &HostPolicy,
    _redactions: &mut RedactionSet,
) -> Result<AllureConfig, ConfigError> {
    let service_url = parse_url(&interpolate(&raw.service_url, env, policy)?)?;
    validate_publication("allure", &service_url, raw.publish_mode, policy)?;
    Ok(AllureConfig {
        service_url,
        project_id: interpolate(&raw.project_id, env, policy)?,
        request_timeout: parse_duration(&raw.request_timeout)?,
        locks: resolve_lock(&raw.locks, source_dir, env, policy)?,
        publish_mode: raw.publish_mode,
    })
}

fn resolve_gitflic(
    raw: &RawGitFlicConfig,
    env: &dyn EnvSource,
    policy: &HostPolicy,
    redactions: &mut RedactionSet,
) -> Result<GitFlicConfig, ConfigError> {
    let api_url = parse_url(&interpolate(&raw.api_url, env, policy)?)?;
    validate_publication("gitflic", &api_url, raw.publish_mode, policy)?;
    Ok(GitFlicConfig {
        api_url,
        project: interpolate(&raw.project, env, policy)?,
        token: resolve_secret(&raw.token, env, policy, redactions)?,
        connect_timeout: parse_duration(&raw.connect_timeout)?,
        request_timeout: parse_duration(&raw.request_timeout)?,
        publish_mode: raw.publish_mode,
    })
}

fn resolve_telegram(
    raw: &RawTelegramConfig,
    env: &dyn EnvSource,
    policy: &HostPolicy,
    redactions: &mut RedactionSet,
) -> Result<TelegramConfig, ConfigError> {
    let api_url = parse_url(&interpolate(&raw.api_url, env, policy)?)?;
    validate_publication("telegram", &api_url, raw.publish_mode, policy)?;
    Ok(TelegramConfig {
        api_url,
        chat_id: interpolate(&raw.chat_id, env, policy)?,
        token: resolve_secret(&raw.token, env, policy, redactions)?,
        request_timeout: parse_duration(&raw.request_timeout)?,
        publish_mode: raw.publish_mode,
    })
}

fn validate_publication(
    integration: &str,
    url: &Url,
    mode: PublishMode,
    policy: &HostPolicy,
) -> Result<(), ConfigError> {
    let origin = url.origin().ascii_serialization();
    let trusted_origin = policy
        .trusted_endpoint_origins
        .iter()
        .any(|trusted| trusted.origin().ascii_serialization() == origin);
    if !trusted_origin || (mode == PublishMode::Live && !policy.trusted_pipeline) {
        return Err(ConfigError::UntrustedPublication {
            integration: integration.to_owned(),
        });
    }
    Ok(())
}

fn resolve_lock(
    raw: &RawLockConfig,
    source_dir: &Path,
    env: &dyn EnvSource,
    policy: &HostPolicy,
) -> Result<LockConfig, ConfigError> {
    let root = resolve_path(source_dir, &interpolate(&raw.root, env, policy)?);
    if raw.mode == LockMode::Shared
        && !policy
            .approved_shared_lock_roots
            .iter()
            .map(|path| normalize_path(path))
            .any(|approved| approved == root)
    {
        return Err(ConfigError::UnapprovedSharedLockRoot { root });
    }
    Ok(LockConfig {
        mode: raw.mode,
        root,
        timeout: parse_duration(&raw.timeout)?,
    })
}

fn parse_step(value: &str) -> Result<StepKind, ConfigError> {
    match value {
        "v8.prepare" => Ok(StepKind::Prepare),
        "v8.test.yaxunit" => Ok(StepKind::Yaxunit),
        "v8.test.va" => Ok(StepKind::Va),
        "report.publish" => Ok(StepKind::ReportPublish),
        "v8.make.cf" => Ok(StepKind::MakeCf),
        "release.publish" => Ok(StepKind::ReleasePublish),
        "notify.send" => Ok(StepKind::NotifySend),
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
    if !value.contains("${") {
        return Ok(value.to_owned());
    }
    if !(value.starts_with("${") && value.ends_with('}') && value.matches("${").count() == 1) {
        return Err(ConfigError::InvalidInterpolation {
            value: value.to_owned(),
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
            value: value.to_owned(),
        });
    }
    if !policy.allowed_env.contains(name) {
        return Err(ConfigError::EnvNotAllowed {
            name: name.to_owned(),
        });
    }
    env.get(name).ok_or_else(|| ConfigError::MissingEnv {
        name: name.to_owned(),
    })
}

fn resolve_secret(
    value: &str,
    env: &dyn EnvSource,
    policy: &HostPolicy,
    redactions: &mut RedactionSet,
) -> Result<SecretString, ConfigError> {
    let secret = SecretString::new(interpolate(value, env, policy)?);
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

fn parse_duration(value: &str) -> Result<Duration, ConfigError> {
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

fn parse_url(value: &str) -> Result<Url, ConfigError> {
    Url::parse(value).map_err(|_| ConfigError::InvalidUrl {
        value: value.to_owned(),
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

pub fn validate_static(config: &ResolvedConfig) -> Result<(), ConfigError> {
    if let Some(name) = config.default_pipeline.as_ref() {
        if !config.pipelines.contains_key(name) {
            return Err(ConfigError::UnknownDefaultPipeline { name: name.clone() });
        }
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
                return Err(ConfigError::ImageSeedWithLocalExecutor);
            }
        }
        ExecutorConfig::Docker(docker) => {
            for mount in &docker.mounts {
                if !config
                    .policy
                    .mount_roots
                    .iter()
                    .map(|root| normalize_path(root))
                    .any(|root| mount.source.starts_with(root))
                {
                    return Err(ConfigError::MountDenied {
                        path: mount.source.clone(),
                    });
                }
            }
            reject_overlapping_targets(&docker.mounts)?;
        }
    }
    if let InfobaseConfig::Server(server) = &config.infobase {
        validate_resolved_lock(&server.locks, &config.policy)?;
    }
    if let Some(allure) = &config.allure {
        validate_publication(
            "allure",
            &allure.service_url,
            allure.publish_mode,
            &config.policy,
        )?;
        validate_resolved_lock(&allure.locks, &config.policy)?;
    }
    if let Some(gitflic) = &config.gitflic {
        validate_publication(
            "gitflic",
            &gitflic.api_url,
            gitflic.publish_mode,
            &config.policy,
        )?;
    }
    if let Some(telegram) = &config.telegram {
        validate_publication(
            "telegram",
            &telegram.api_url,
            telegram.publish_mode,
            &config.policy,
        )?;
    }
    for pipeline in config.pipelines.values() {
        let kinds: BTreeSet<StepKind> = pipeline
            .steps
            .iter()
            .filter_map(|step| match step {
                StepSpec::BuiltIn { step, .. } => Some(*step),
                StepSpec::Exec(_) => None,
            })
            .collect();
        for kind in &kinds {
            let requirement = match kind {
                StepKind::Yaxunit | StepKind::Va if !kinds.contains(&StepKind::Prepare) => {
                    Some("v8.prepare")
                }
                StepKind::ReportPublish
                    if !kinds.contains(&StepKind::Yaxunit) && !kinds.contains(&StepKind::Va) =>
                {
                    Some("a test step")
                }
                StepKind::ReleasePublish if !kinds.contains(&StepKind::MakeCf) => {
                    Some("v8.make.cf")
                }
                StepKind::Prepare
                | StepKind::Yaxunit
                | StepKind::Va
                | StepKind::ReportPublish
                | StepKind::MakeCf
                | StepKind::ReleasePublish
                | StepKind::NotifySend => None,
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

fn validate_resolved_lock(lock: &LockConfig, policy: &HostPolicy) -> Result<(), ConfigError> {
    if lock.mode == LockMode::Shared
        && !policy
            .approved_shared_lock_roots
            .iter()
            .map(|root| normalize_path(root))
            .any(|root| root == lock.root)
    {
        Err(ConfigError::UnapprovedSharedLockRoot {
            root: lock.root.clone(),
        })
    } else {
        Ok(())
    }
}

pub async fn validate_runtime(
    config: &ResolvedConfig,
    probe: &dyn RuntimeProbe,
    cancellation: CancellationToken,
) -> Result<(), ConfigError> {
    check_cancelled(&cancellation)?;
    let version = probe
        .runner_version(&config.executor, cancellation.clone())
        .await?;
    check_cancelled(&cancellation)?;
    if version.name != "v8-runner" {
        return Err(ConfigError::RuntimeProbe {
            message: format!("unexpected runner identity {}", version.name),
        });
    }

    if let InfobaseConfig::Server(server) = &config.infobase {
        for reference in [
            &server.databases.prepare,
            &server.databases.yaxunit,
            &server.databases.va,
        ] {
            check_cancelled(&cancellation)?;
            if !probe
                .server_ref_exists(server, reference, cancellation.clone())
                .await?
            {
                return Err(ConfigError::ServerRefMissing {
                    reference: reference.clone(),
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
            check_cancelled(&cancellation)?;
            if !probe
                .image_path_exists(docker, path, cancellation.clone())
                .await?
            {
                return Err(ConfigError::RuntimePathMissing {
                    path: path.to_string(),
                });
            }
        }
    }
    Ok(())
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
