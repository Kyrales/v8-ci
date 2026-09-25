use super::*;
use crate::config::{DockerExecutorConfig, HostPolicy, MountRequest, RedactionSet, SeedLocator};
use camino::Utf8Component;
use uuid::Uuid;

const DOCKER_TIMEOUT: Duration = Duration::from_secs(30);
const CLEANUP_TIMEOUT: Duration = Duration::from_secs(5);

pub struct DockerExecutor<'a> {
    config: DockerExecutorConfig,
    policy: HostPolicy,
    layout: ExecutorLayout,
    port: &'a dyn ProcessPort,
    identity: RunnerIdentity,
    mounts: Vec<MountRequest>,
}

impl<'a> DockerExecutor<'a> {
    pub async fn prepare(
        config: DockerExecutorConfig,
        policy: HostPolicy,
        layout: ExecutorLayout,
        port: &'a dyn ProcessPort,
        cancellation: CancellationToken,
    ) -> Result<Self, ExecutorError> {
        let mounts = validate_mounts(&config.mounts, &policy, &layout)?;
        let inspect = process_request(
            layout.docker_executable.clone(),
            [
                "image",
                "inspect",
                "--format",
                "{{.Id}}",
                config.image.as_str(),
            ]
            .into_iter()
            .map(OsString::from)
            .collect(),
            layout.project_root.clone(),
            BTreeMap::new(),
            DOCKER_TIMEOUT,
            ProcessSensitivity::normal(RedactionSet::default()),
        );
        let output = port.run(inspect, cancellation.clone()).await?;
        if output.status != ProcessStatus::Exited(0) {
            return Err(ExecutorError::InvalidImageIdentity);
        }
        let image_id = output.stdout.text.trim().to_owned();
        if image_id.is_empty() {
            return Err(ExecutorError::InvalidImageIdentity);
        }

        let probe_name = container_name(&layout.run_id, "runner-probe", 0);
        let probe_args = docker_run_args(
            &config,
            &policy,
            &layout,
            &mounts,
            &image_id,
            &probe_name,
            "runner-probe",
            Utf8Path::new(PROJECT_CONTAINER_ROOT),
            Path::new("v8-runner"),
            &[OsString::from("--json-message"), OsString::from("version")],
        )?;
        let probe = process_request(
            layout.docker_executable.clone(),
            probe_args,
            layout.project_root.clone(),
            BTreeMap::new(),
            DOCKER_TIMEOUT,
            with_env_redactions(
                ProcessSensitivity::normal(RedactionSet::default()),
                &config.env,
                &BTreeMap::new(),
                &policy,
            ),
        );
        let mut context = Self {
            config,
            policy,
            layout,
            port,
            identity: RunnerIdentity {
                executable: None,
                image_id: Some(image_id),
                version: Version::new(0, 0, 0),
            },
            mounts,
        };
        let output = match port.run(probe, cancellation).await {
            Ok(output) => output,
            Err(error @ (ProcessError::Cancelled | ProcessError::Timeout)) => {
                context.cleanup(&probe_name, "runner-probe", None).await?;
                return Err(ExecutorError::Process(error));
            }
            Err(error) => return Err(ExecutorError::Process(error)),
        };
        let envelope = parse_version(&output)?;
        context.identity.version = envelope.version;
        Ok(context)
    }

    pub fn identity(&self) -> &RunnerIdentity {
        &self.identity
    }

    pub fn probe_runner(&self) -> &RunnerIdentity {
        self.identity()
    }

    pub fn map_path(&self, path: &Path) -> Result<Utf8PathBuf, ExecutorError> {
        let path = canonical(path)?;
        let mappings = self.path_mappings()?;
        for (host, container) in mappings {
            if let Ok(relative) = path.strip_prefix(&host) {
                let mut mapped = container.as_str().trim_end_matches('/').to_owned();
                for component in relative.components() {
                    let std::path::Component::Normal(component) = component else {
                        continue;
                    };
                    let component = component
                        .to_str()
                        .ok_or_else(|| ExecutorError::NonUtf8Path { path: path.clone() })?;
                    mapped.push('/');
                    mapped.push_str(component);
                }
                return Ok(Utf8PathBuf::from(mapped));
            }
        }
        Err(ExecutorError::PathNotMapped { path })
    }

    pub fn map_locator(&self, locator: &SeedLocator) -> Result<Utf8PathBuf, ExecutorError> {
        match locator {
            SeedLocator::Host(path) => self.map_path(path),
            SeedLocator::Image(path) => Ok(path.clone()),
        }
    }

    pub async fn run(
        &self,
        command: ExecutorCommand,
        cancellation: CancellationToken,
    ) -> Result<ProcessOutput, ExecutorError> {
        let owning_log = command.log.clone();
        let image_id = self
            .identity
            .image_id
            .as_deref()
            .ok_or(ExecutorError::InvalidImageIdentity)?;
        let name = container_name(&self.layout.run_id, command.id.step(), command.id.attempt);
        let cwd = self.map_path(&command.cwd)?;
        let mut args = docker_run_args(
            &self.config,
            &self.policy,
            &self.layout,
            &self.mounts,
            image_id,
            &name,
            command.id.step(),
            &cwd,
            &command.executable,
            &command.args,
        )?;
        let sensitivity = with_env_redactions(
            command.sensitivity,
            &self.config.env,
            &command.env,
            &self.policy,
        );
        insert_command_env(&mut args, command.env, &self.policy, image_id);
        let log = super::actual_process_log(
            owning_log,
            format!("docker:{}", command.id.step()),
            &self.layout.docker_executable,
            &args,
        );
        let mut request = process_request(
            self.layout.docker_executable.clone(),
            args,
            self.layout.project_root.clone(),
            BTreeMap::new(),
            command.timeout,
            sensitivity,
        );
        request.log = log.clone();
        match self.port.run(request, cancellation).await {
            Ok(output) => Ok(output),
            Err(error @ (ProcessError::Cancelled | ProcessError::Timeout)) => {
                self.cleanup(&name, command.id.step(), log).await?;
                Err(ExecutorError::Process(error))
            }
            Err(error) => Err(ExecutorError::Process(error)),
        }
    }

    pub(crate) async fn image_path_exists(
        &self,
        path: &Utf8Path,
        cancellation: CancellationToken,
    ) -> Result<bool, ExecutorError> {
        let output = self
            .run(
                ExecutorCommand {
                    executable: PathBuf::from("/usr/bin/test"),
                    args: vec![OsString::from("-e"), OsString::from(path.as_str())],
                    cwd: self.layout.project_root.clone(),
                    env: BTreeMap::new(),
                    timeout: DOCKER_TIMEOUT,
                    sensitivity: ProcessSensitivity::normal(RedactionSet::default()),
                    id: ExecutionId::new("image-path-probe", 0),
                    log: None,
                },
                cancellation,
            )
            .await?;
        Ok(output.status == ProcessStatus::Exited(0))
    }

    async fn cleanup(
        &self,
        name: &str,
        step: &str,
        log: Option<crate::process::ProcessLogContext>,
    ) -> Result<(), ExecutorError> {
        let inspect = self
            .docker_control(&[
                "inspect",
                "--format",
                "{{ index .Config.Labels \"v8-ci.run\" }}|{{ index .Config.Labels \"v8-ci.step\" }}",
                name,
            ], log.clone())
            .await?;
        let expected = format!("{}|{}", self.layout.run_id, step);
        if inspect.status != ProcessStatus::Exited(0) {
            return Ok(());
        }
        if inspect.stdout.text.trim() != expected {
            return Err(ExecutorError::ContainerOwnershipMismatch {
                name: name.to_owned(),
            });
        }
        let _ = self
            .docker_control(&["stop", "--time", "2", name], log.clone())
            .await?;
        let _ = self.docker_control(&["kill", name], log.clone()).await?;
        let final_inspect = self.docker_control(&["inspect", name], log).await?;
        if final_inspect.status == ProcessStatus::Exited(0) {
            return Err(ExecutorError::ContainerStillPresent {
                name: name.to_owned(),
            });
        }
        Ok(())
    }

    async fn docker_control(
        &self,
        args: &[&str],
        log: Option<crate::process::ProcessLogContext>,
    ) -> Result<ProcessOutput, ExecutorError> {
        let arguments = args.iter().map(OsString::from).collect::<Vec<_>>();
        let log = super::actual_process_log(
            log,
            "docker-control",
            &self.layout.docker_executable,
            &arguments,
        );
        let mut request = process_request(
            self.layout.docker_executable.clone(),
            arguments,
            self.layout.project_root.clone(),
            BTreeMap::new(),
            CLEANUP_TIMEOUT,
            ProcessSensitivity::normal(RedactionSet::default()),
        );
        request.log = log;
        Ok(self.port.run(request, CancellationToken::new()).await?)
    }

    fn path_mappings(&self) -> Result<Vec<(PathBuf, Utf8PathBuf)>, ExecutorError> {
        let mut mappings = vec![
            (
                canonical(&self.layout.run_root)?,
                Utf8PathBuf::from(RUN_CONTAINER_ROOT),
            ),
            (
                canonical(&self.layout.project_root)?,
                Utf8PathBuf::from(PROJECT_CONTAINER_ROOT),
            ),
        ];
        for mount in &self.mounts {
            mappings.push((canonical(&mount.source)?, mount.target.clone()));
        }
        mappings.sort_by_key(|left| std::cmp::Reverse(left.0.as_os_str().len()));
        Ok(mappings)
    }
}

fn validate_mounts(
    mounts: &[MountRequest],
    policy: &HostPolicy,
    layout: &ExecutorLayout,
) -> Result<Vec<MountRequest>, ExecutorError> {
    let roots = policy
        .mount_roots
        .iter()
        .map(|root| canonical(root))
        .collect::<Result<Vec<_>, _>>()?;
    let mut validated = Vec::new();
    for mount in mounts {
        if !mount.target.as_str().starts_with('/')
            || mount
                .target
                .components()
                .any(|component| matches!(component, Utf8Component::ParentDir))
        {
            return Err(ExecutorError::InvalidContainerPath {
                path: mount.target.clone(),
            });
        }
        let source = canonical(&mount.source)?;
        if !roots.iter().any(|root| source.starts_with(root)) {
            return Err(ExecutorError::MountDenied { path: source });
        }
        validated.push(MountRequest {
            source,
            target: mount.target.clone(),
            read_only: mount.read_only,
        });
    }
    let mut targets = vec![
        Utf8PathBuf::from(PROJECT_CONTAINER_ROOT),
        Utf8PathBuf::from(RUN_CONTAINER_ROOT),
    ];
    targets.extend(validated.iter().map(|mount| mount.target.clone()));
    for (index, first) in targets.iter().enumerate() {
        for second in &targets[index + 1..] {
            if first.starts_with(second) || second.starts_with(first) {
                return Err(ExecutorError::OverlappingMountTarget {
                    first: first.clone(),
                    second: second.clone(),
                });
            }
        }
    }
    canonical(&layout.project_root)?;
    canonical(&layout.run_root)?;
    Ok(validated)
}

#[allow(clippy::too_many_arguments)]
fn docker_run_args(
    config: &DockerExecutorConfig,
    policy: &HostPolicy,
    layout: &ExecutorLayout,
    mounts: &[MountRequest],
    image_id: &str,
    name: &str,
    step: &str,
    cwd: &Utf8Path,
    executable: &Path,
    command_args: &[OsString],
) -> Result<Vec<OsString>, ExecutorError> {
    let mut args = [
        "run",
        "--rm",
        "--name",
        name,
        "--label",
        &format!("v8-ci.run={}", layout.run_id),
        "--label",
        &format!("v8-ci.step={step}"),
    ]
    .into_iter()
    .map(OsString::from)
    .collect::<Vec<_>>();
    args.push(OsString::from("--workdir"));
    args.push(OsString::from(cwd.as_str()));
    push_mount(
        &mut args,
        &layout.project_root,
        PROJECT_CONTAINER_ROOT,
        true,
    );
    push_mount(&mut args, &layout.run_root, RUN_CONTAINER_ROOT, false);
    for mount in mounts {
        push_mount(
            &mut args,
            &mount.source,
            mount.target.as_str(),
            mount.read_only,
        );
    }
    for (name, value) in filtered_env(&config.env, policy) {
        args.push(OsString::from("--env"));
        let mut pair = name;
        pair.push("=");
        pair.push(value);
        args.push(pair);
    }
    for (host, address) in &config.extra_hosts {
        args.push(OsString::from("--add-host"));
        args.push(OsString::from(format!("{host}:{address}")));
    }
    args.push(OsString::from(image_id));
    args.push(executable.as_os_str().to_owned());
    args.extend(command_args.iter().cloned());
    Ok(args)
}

fn insert_command_env(
    args: &mut Vec<OsString>,
    env: BTreeMap<OsString, OsString>,
    policy: &HostPolicy,
    image_id: &str,
) {
    let image = args
        .iter()
        .position(|arg| arg == image_id)
        .unwrap_or(args.len());
    let extra = env
        .into_iter()
        .filter(|(name, _)| {
            name.to_str()
                .is_some_and(|name| policy.allowed_env.contains(name))
        })
        .flat_map(|(mut name, value)| {
            name.push("=");
            name.push(value);
            [OsString::from("--env"), name]
        })
        .collect::<Vec<_>>();
    args.splice(image..image, extra);
}

fn push_mount(args: &mut Vec<OsString>, source: &Path, target: &str, read_only: bool) {
    args.push(OsString::from("--volume"));
    let mut value = docker_mount_source(source);
    value.push(":");
    value.push(target);
    value.push(if read_only { ":ro" } else { ":rw" });
    args.push(value);
}

#[cfg(windows)]
fn docker_mount_source(source: &Path) -> OsString {
    let value = source.to_string_lossy();
    if let Some(path) = value.strip_prefix(r"\\?\UNC\") {
        OsString::from(format!(r"\\{path}"))
    } else if let Some(path) = value.strip_prefix(r"\\?\") {
        OsString::from(path)
    } else {
        source.as_os_str().to_owned()
    }
}

#[cfg(not(windows))]
fn docker_mount_source(source: &Path) -> OsString {
    source.as_os_str().to_owned()
}

fn container_name(run: &str, step: &str, attempt: u32) -> String {
    format!(
        "v8-ci-{}-{}-{attempt}-{}",
        sanitize(run),
        sanitize(step),
        &Uuid::new_v4().simple().to_string()[..8]
    )
}
