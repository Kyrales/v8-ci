use super::*;
use crate::config::{DockerExecutorConfig, HostPolicy, MountRequest, RedactionSet, SeedLocator};
use camino::Utf8Component;
use uuid::Uuid;

const DOCKER_TIMEOUT: Duration = Duration::from_secs(30);
const ENDPOINT_RETRY_TIMEOUT: Duration = Duration::from_secs(5);
const RUNNER_PROBE_TIMEOUT: Duration = Duration::from_secs(60);
const CLEANUP_TIMEOUT: Duration = Duration::from_secs(5);
const CLEANUP_BUDGET: Duration = Duration::from_secs(60);
type ObserveCleanup<'a> = dyn FnMut(&str, &str) -> Result<(), ExecutorError> + Send + 'a;

#[cfg(test)]
mod connection_tests {
    use super::*;
    use sha2::{Digest, Sha256};

    #[test]
    fn snapshot_copies_only_selected_tls_and_survives_source_retarget() {
        let source = tempfile::tempdir().unwrap();
        let identity = DockerIdentity {
            context: "tls-context".into(),
            endpoint: "tcp://original:2376".into(),
            image_id: "sha256:original".into(),
        };
        let hash = format!("{:x}", Sha256::digest(identity.context.as_bytes()));
        let tls = source
            .path()
            .join("contexts/tls")
            .join(&hash)
            .join("docker");
        std::fs::create_dir_all(&tls).unwrap();
        for file in ["ca.pem", "cert.pem", "key.pem"] {
            std::fs::write(tls.join(file), file).unwrap();
        }
        std::fs::write(source.path().join("config.json"), "registry-secret-canary").unwrap();
        let metadata = serde_json::json!({"Name": identity.context,
            "Endpoints":{"docker":{"Host":identity.endpoint,"SkipTLSVerify":true}},
            "TLSMaterial":{"docker":["ca.pem","cert.pem","key.pem"]}});
        let frozen = frozen_context_from_metadata(&identity, &metadata, source.path()).unwrap();
        let path = frozen.path().to_owned();
        std::fs::write(tls.join("key.pem"), "changed-key").unwrap();
        assert_eq!(
            std::fs::read(path.join("contexts/tls").join(&hash).join("docker/key.pem")).unwrap(),
            b"key.pem"
        );
        assert!(!path.join("config.json").exists());
        let meta: serde_json::Value = serde_json::from_slice(
            &std::fs::read(path.join("contexts/meta").join(&hash).join("meta.json")).unwrap(),
        )
        .unwrap();
        assert_eq!(meta["Endpoints"]["docker"]["Host"], "tcp://original:2376");
        assert_eq!(meta["Endpoints"]["docker"]["SkipTLSVerify"], true);
        drop(frozen);
        assert!(!path.exists());
        let mut traversal = metadata;
        traversal["TLSMaterial"]["docker"] = serde_json::json!(["../outside"]);
        assert!(matches!(
            frozen_context_from_metadata(&identity, &traversal, source.path()),
            Err(ExecutorError::DockerContextUnavailable)
        ));
    }

    #[tokio::test]
    #[ignore = "requires installed Docker and V8_CI_TEST_DOCKER_CONTEXT; readonly, no daemon calls"]
    async fn installed_docker_reads_operation_snapshot() {
        let context = std::env::var("V8_CI_TEST_DOCKER_CONTEXT").unwrap();
        let executable = resolve_executable(Path::new("docker")).unwrap();
        let port = crate::process::SystemProcessPort::new();
        let cwd = std::env::current_dir().unwrap();
        let endpoint = docker_identity_query(
            &port,
            &executable,
            &cwd,
            &[
                "--context",
                &context,
                "context",
                "inspect",
                "--format",
                "{{.Endpoints.docker.Host}}",
                &context,
            ],
            CancellationToken::new(),
        )
        .await
        .unwrap();
        let identity = DockerIdentity {
            context: context.clone(),
            endpoint,
            image_id: String::new(),
        };
        let frozen = freeze_docker_context(
            &identity,
            &port,
            &executable,
            &cwd,
            CancellationToken::new(),
        )
        .await
        .unwrap();
        let mut request = docker_process_request(
            executable,
            [
                "--context",
                &context,
                "context",
                "inspect",
                "--format",
                "{{.Endpoints.docker.Host}}",
                &context,
            ]
            .into_iter()
            .map(OsString::from)
            .collect(),
            cwd,
            BTreeMap::new(),
            DOCKER_TIMEOUT,
            ProcessSensitivity::normal(RedactionSet::default()),
        )
        .unwrap();
        pin_request_config(&mut request, Some(&frozen));
        let output = port.run(request, CancellationToken::new()).await.unwrap();
        assert_eq!(output.status, ProcessStatus::Exited(0));
        assert_eq!(output.stdout.text.trim(), identity.endpoint);
    }
}

#[derive(Clone, Debug, Eq, PartialEq, serde::Serialize, serde::Deserialize)]
pub struct DockerIdentity {
    pub context: String,
    pub endpoint: String,
    pub image_id: String,
}

#[derive(Clone, Debug, Default, Eq, PartialEq)]
pub struct DockerExecutionOptions {
    pub context: Option<String>,
    pub expected_image_id: Option<String>,
    pub expected_endpoint: Option<String>,
}

impl DockerExecutionOptions {
    pub fn pin_cleanup(&self, saved: Option<&DockerIdentity>) -> Result<Self, ExecutorError> {
        let Some(saved) = saved else {
            if self.context.as_ref().is_some_and(|value| !value.is_empty())
                && self
                    .expected_endpoint
                    .as_ref()
                    .is_some_and(|value| !value.is_empty())
            {
                return Ok(self.clone()); // Explicit daemon mapping for legacy history.
            }
            return Err(ExecutorError::MissingDockerIdentity);
        };
        if saved.context.is_empty() || saved.endpoint.is_empty() || saved.image_id.is_empty() {
            return Err(ExecutorError::MissingDockerIdentity);
        }
        if self
            .context
            .as_ref()
            .is_some_and(|value| value != &saved.context)
            || self
                .expected_endpoint
                .as_ref()
                .is_some_and(|value| value != &saved.endpoint)
        {
            return Err(ExecutorError::DockerEndpointMismatch);
        }
        if self
            .expected_image_id
            .as_ref()
            .is_some_and(|value| value != &saved.image_id)
        {
            return Err(ExecutorError::DockerImageMismatch);
        }
        Ok(Self {
            context: Some(saved.context.clone()),
            expected_endpoint: Some(saved.endpoint.clone()),
            expected_image_id: Some(saved.image_id.clone()),
        })
    }
    pub fn is_requested(&self) -> bool {
        self.context.is_some()
            || self.expected_image_id.is_some()
            || self.expected_endpoint.is_some()
    }

    pub fn pin_continuation(
        &self,
        original: Option<&DockerIdentity>,
    ) -> Result<Self, ExecutorError> {
        let original = original
            .filter(|identity| !identity.image_id.is_empty())
            .ok_or(ExecutorError::MissingDockerIdentity)?;
        if self
            .expected_image_id
            .as_ref()
            .is_some_and(|expected| expected != &original.image_id)
        {
            return Err(ExecutorError::DockerImageMismatch);
        }
        Ok(Self {
            // The receiving host can select its own context/endpoint, while
            // every segment must use the original immutable image.
            context: self.context.clone(),
            expected_endpoint: self.expected_endpoint.clone(),
            expected_image_id: Some(original.image_id.clone()),
        })
    }
}

pub async fn verify_docker_endpoint(
    identity: &DockerIdentity,
    port: &dyn ProcessPort,
    executable: &Path,
    cwd: &Path,
    cancellation: CancellationToken,
) -> Result<(), ExecutorError> {
    check_docker_endpoint(identity, port, executable, cwd, cancellation, None).await
}

async fn check_docker_endpoint(
    identity: &DockerIdentity,
    port: &dyn ProcessPort,
    executable: &Path,
    cwd: &Path,
    cancellation: CancellationToken,
    retry_timeout: Option<Duration>,
) -> Result<(), ExecutorError> {
    let args = [
        "--context",
        &identity.context,
        "context",
        "inspect",
        "--format",
        "{{.Endpoints.docker.Host}}",
        &identity.context,
    ];
    let query = |timeout| {
        docker_identity_query_with_timeout(
            port,
            executable,
            cwd,
            &args,
            cancellation.clone(),
            timeout,
        )
    };
    let mut timeout = DOCKER_TIMEOUT;
    let mut result = query(timeout).await;
    if let (Err(ExecutorError::Process(ProcessError::Timeout)), Some(retry)) =
        (&result, retry_timeout)
    {
        if cancellation.is_cancelled() {
            return Err(ProcessError::Cancelled.into());
        }
        timeout = retry;
        result = query(timeout).await;
    }
    let endpoint = result.map_err(|error| match error {
        ExecutorError::Process(ProcessError::Timeout) => {
            ExecutorError::DockerEndpointCheckTimeout {
                seconds: timeout.as_secs(),
            }
        }
        other => other,
    })?;
    if endpoint != identity.endpoint {
        return Err(ExecutorError::DockerEndpointMismatch);
    }
    Ok(())
}

/// Resolve and verify before any probe or container is started. Never switch
/// the user's global Docker context or rely on a cleared process environment.
#[allow(clippy::too_many_arguments)]
pub async fn resolve_docker_identity(
    port: &dyn ProcessPort,
    executable: &Path,
    cwd: &Path,
    context: Option<&str>,
    image: &str,
    expected_id: Option<&str>,
    expected_endpoint: Option<&str>,
    cancellation: CancellationToken,
) -> Result<DockerIdentity, ExecutorError> {
    let context = match context {
        Some(name) if !name.trim().is_empty() => name.to_owned(),
        Some(_) => return Err(ExecutorError::DockerContextUnavailable),
        None => {
            docker_identity_query(
                port,
                executable,
                cwd,
                &["context", "show"],
                cancellation.clone(),
            )
            .await?
        }
    };
    let endpoint = docker_identity_query(
        port,
        executable,
        cwd,
        &[
            "--context",
            &context,
            "context",
            "inspect",
            "--format",
            "{{.Endpoints.docker.Host}}",
            &context,
        ],
        cancellation.clone(),
    )
    .await?;
    if expected_endpoint.is_some_and(|expected| expected != endpoint) {
        return Err(ExecutorError::DockerEndpointMismatch);
    }
    let image_id = docker_identity_query(
        port,
        executable,
        cwd,
        &[
            "--context",
            &context,
            "image",
            "inspect",
            "--format",
            "{{.Id}}",
            image,
        ],
        cancellation,
    )
    .await
    .map_err(|error| match error {
        ExecutorError::DockerContextUnavailable => ExecutorError::DockerImageUnavailable {
            image: image.to_owned(),
            context: context.clone(),
        },
        other => other,
    })?;
    if expected_id.is_some_and(|expected| expected != image_id) {
        return Err(ExecutorError::DockerImageMismatch);
    }
    Ok(DockerIdentity {
        context,
        endpoint,
        image_id,
    })
}

// Docker's context store must not depend on a cleared child environment or
// container HOME/USERPROFILE values. Global --config takes precedence over env.
pub(super) fn docker_process_request(
    executable: PathBuf,
    mut args: Vec<OsString>,
    cwd: PathBuf,
    env: BTreeMap<OsString, OsString>,
    timeout: Duration,
    sensitivity: ProcessSensitivity,
) -> Result<ProcessRequest, ExecutorError> {
    let directory = trusted_docker_config()?;
    let offset = if args.first().is_some_and(|arg| arg == "--context") {
        2
    } else {
        0
    };
    args.splice(
        offset..offset,
        [OsString::from("--config"), directory.into_os_string()],
    );
    Ok(process_request(
        executable,
        args,
        cwd,
        env,
        timeout,
        sensitivity,
    ))
}

fn trusted_docker_config() -> Result<PathBuf, ExecutorError> {
    std::env::var_os("DOCKER_CONFIG")
        .map(PathBuf::from)
        .or_else(|| {
            std::env::var_os(if cfg!(windows) { "USERPROFILE" } else { "HOME" })
                .map(|home| PathBuf::from(home).join(".docker"))
        })
        .filter(|path| path.is_absolute())
        .ok_or(ExecutorError::DockerContextUnavailable)
}

pub(super) fn pin_request_config(request: &mut ProcessRequest, frozen: Option<&tempfile::TempDir>) {
    if let Some(frozen) = frozen {
        let index = request
            .args
            .iter()
            .position(|arg| arg == "--config")
            .expect("Docker requests always specify client config");
        request.args[index + 1] = frozen.path().as_os_str().to_owned();
    }
}

pub(super) async fn freeze_docker_context(
    identity: &DockerIdentity,
    port: &dyn ProcessPort,
    executable: &Path,
    cwd: &Path,
    cancellation: CancellationToken,
) -> Result<tempfile::TempDir, ExecutorError> {
    let invalid = || ExecutorError::DockerContextUnavailable;
    let json = docker_identity_query(
        port,
        executable,
        cwd,
        &[
            "--context",
            &identity.context,
            "context",
            "inspect",
            "--format",
            "{{json .}}",
            &identity.context,
        ],
        cancellation,
    )
    .await?;
    let metadata: serde_json::Value = serde_json::from_str(&json).map_err(|_| invalid())?;
    frozen_context_from_metadata(identity, &metadata, &trusted_docker_config()?)
}

fn frozen_context_from_metadata(
    identity: &DockerIdentity,
    metadata: &serde_json::Value,
    source_config: &Path,
) -> Result<tempfile::TempDir, ExecutorError> {
    use sha2::{Digest, Sha256};
    let invalid = || ExecutorError::DockerContextUnavailable;
    if metadata["Name"].as_str() != Some(&identity.context) {
        return Err(invalid());
    }
    if metadata["Endpoints"]["docker"]["Host"].as_str() != Some(&identity.endpoint) {
        return Err(ExecutorError::DockerEndpointMismatch);
    }
    let frozen = tempfile::Builder::new()
        .prefix("v8-ci-docker-")
        .tempdir()
        .map_err(|_| invalid())?;
    // Protect the directory before writing any connection credentials. Children
    // inherit this DACL; Unix TempDir is created with mode 0700.
    #[cfg(windows)]
    crate::runner::effective::secure_windows_acl(frozen.path()).map_err(|_| invalid())?;
    let hash = format!("{:x}", Sha256::digest(identity.context.as_bytes()));
    let meta_directory = frozen.path().join("contexts/meta").join(&hash);
    std::fs::create_dir_all(&meta_directory).map_err(|_| invalid())?;
    let meta = serde_json::json!({"Name": identity.context,
        "Endpoints": {"docker": metadata["Endpoints"]["docker"]}});
    std::fs::write(
        meta_directory.join("meta.json"),
        serde_json::to_vec(&meta).map_err(|_| invalid())?,
    )
    .map_err(|_| invalid())?;
    // Copy only Docker TLS files. Registry auth, unrelated contexts and other
    // client settings never enter the operation snapshot or run artifacts.
    if let Some(files) = metadata["TLSMaterial"]["docker"].as_array() {
        let source = source_config
            .join("contexts/tls")
            .join(&hash)
            .join("docker");
        let destination = frozen
            .path()
            .join("contexts/tls")
            .join(&hash)
            .join("docker");
        std::fs::create_dir_all(&destination).map_err(|_| invalid())?;
        for file in files {
            let file = file
                .as_str()
                .filter(|file| matches!(*file, "ca.pem" | "cert.pem" | "key.pem"))
                .ok_or_else(invalid)?;
            let path = source.join(file);
            let info = std::fs::symlink_metadata(&path).map_err(|_| invalid())?;
            if !info.is_file() || info.len() > 1024 * 1024 {
                return Err(invalid());
            }
            let bytes = std::fs::read(path).map_err(|_| invalid())?;
            std::fs::write(destination.join(file), bytes).map_err(|_| invalid())?;
        }
    }
    Ok(frozen)
}

async fn docker_identity_query(
    port: &dyn ProcessPort,
    executable: &Path,
    cwd: &Path,
    args: &[&str],
    cancellation: CancellationToken,
) -> Result<String, ExecutorError> {
    docker_identity_query_with_timeout(port, executable, cwd, args, cancellation, DOCKER_TIMEOUT)
        .await
}

async fn docker_identity_query_with_timeout(
    port: &dyn ProcessPort,
    executable: &Path,
    cwd: &Path,
    args: &[&str],
    cancellation: CancellationToken,
    timeout: Duration,
) -> Result<String, ExecutorError> {
    let request = docker_process_request(
        executable.to_owned(),
        args.iter().map(OsString::from).collect(),
        cwd.to_owned(),
        BTreeMap::new(),
        timeout,
        ProcessSensitivity::normal(RedactionSet::default()),
    )?;
    let output = port.run(request, cancellation).await?;
    let value = output.stdout.text.trim();
    if output.status != ProcessStatus::Exited(0)
        || output.stdout.truncated
        || value.is_empty()
        || value.contains(['\r', '\n'])
    {
        return Err(ExecutorError::DockerContextUnavailable);
    }
    Ok(value.to_owned())
}

#[derive(Clone)]
pub struct DockerExecutor<'a> {
    pub(super) config: DockerExecutorConfig,
    pub(super) policy: HostPolicy,
    pub(super) layout: ExecutorLayout,
    pub(super) port: &'a dyn ProcessPort,
    pub(super) identity: RunnerIdentity,
    pub(super) docker_identity: Option<DockerIdentity>,
    pub(super) frozen_context: Option<std::sync::Arc<tempfile::TempDir>>,
    pub(super) mounts: Vec<MountRequest>,
    pub(crate) prepare_workspace:
        Option<std::sync::Arc<super::docker_prepare::DockerPrepareWorkspace>>,
}

impl<'a> DockerExecutor<'a> {
    /// Cleanup uses the recorded image and endpoint without probing a runner or
    /// remounting project inputs which may no longer exist after a crash.
    pub(crate) async fn prepare_workspace_cleanup(
        saved: DockerIdentity,
        policy: HostPolicy,
        mut layout: ExecutorLayout,
        port: &'a dyn ProcessPort,
        cancellation: CancellationToken,
        options: DockerExecutionOptions,
    ) -> Result<Self, ExecutorError> {
        layout.docker_executable = resolve_executable(&layout.docker_executable)?;
        let identity = resolve_docker_identity(
            port,
            &layout.docker_executable,
            &layout.project_root,
            options.context.as_deref(),
            &saved.image_id,
            options.expected_image_id.as_deref(),
            options.expected_endpoint.as_deref(),
            cancellation.clone(),
        )
        .await?;
        let frozen = freeze_docker_context(
            &identity,
            port,
            &layout.docker_executable,
            &layout.project_root,
            cancellation,
        )
        .await?;
        Ok(Self {
            config: DockerExecutorConfig {
                image: saved.image_id.clone(),
                env: BTreeMap::new(),
                extra_hosts: BTreeMap::new(),
                mounts: Vec::new(),
            },
            policy,
            layout,
            port,
            identity: RunnerIdentity {
                executable: None,
                image_id: Some(saved.image_id),
                version: Version::new(0, 0, 0),
            },
            docker_identity: Some(identity),
            frozen_context: Some(std::sync::Arc::new(frozen)),
            mounts: Vec::new(),
            prepare_workspace: None,
        })
    }

    pub async fn prepare(
        config: DockerExecutorConfig,
        policy: HostPolicy,
        layout: ExecutorLayout,
        port: &'a dyn ProcessPort,
        cancellation: CancellationToken,
    ) -> Result<Self, ExecutorError> {
        Self::prepare_internal(
            config,
            policy,
            layout,
            port,
            cancellation,
            None,
            RunnerRequirement::Required,
        )
        .await
    }

    pub async fn prepare_with_options(
        config: DockerExecutorConfig,
        policy: HostPolicy,
        layout: ExecutorLayout,
        port: &'a dyn ProcessPort,
        cancellation: CancellationToken,
        options: DockerExecutionOptions,
    ) -> Result<Self, ExecutorError> {
        Self::prepare_internal(
            config,
            policy,
            layout,
            port,
            cancellation,
            Some(options),
            RunnerRequirement::Required,
        )
        .await
    }

    pub(crate) async fn prepare_without_runner(
        config: DockerExecutorConfig,
        policy: HostPolicy,
        layout: ExecutorLayout,
        port: &'a dyn ProcessPort,
        cancellation: CancellationToken,
        options: Option<DockerExecutionOptions>,
    ) -> Result<Self, ExecutorError> {
        Self::prepare_internal(
            config,
            policy,
            layout,
            port,
            cancellation,
            options,
            RunnerRequirement::NotRequired,
        )
        .await
    }

    #[allow(clippy::too_many_arguments)]
    async fn prepare_internal(
        config: DockerExecutorConfig,
        policy: HostPolicy,
        layout: ExecutorLayout,
        port: &'a dyn ProcessPort,
        cancellation: CancellationToken,
        options: Option<DockerExecutionOptions>,
        runner: RunnerRequirement,
    ) -> Result<Self, ExecutorError> {
        let mounts = validate_mounts(&config.mounts, &policy, &layout)?;
        reject_docker_control_environment(&filtered_env(&config.env, &policy))?;
        let docker_identity = if let Some(options) = options {
            Some(
                resolve_docker_identity(
                    port,
                    &layout.docker_executable,
                    &layout.project_root,
                    options.context.as_deref(),
                    &config.image,
                    options.expected_image_id.as_deref(),
                    options.expected_endpoint.as_deref(),
                    cancellation.clone(),
                )
                .await?,
            )
        } else {
            None
        };
        let frozen_context = if let Some(identity) = &docker_identity {
            Some(
                freeze_docker_context(
                    identity,
                    port,
                    &layout.docker_executable,
                    &layout.project_root,
                    cancellation.clone(),
                )
                .await?,
            )
        } else {
            None
        };
        let image_id = if let Some(identity) = &docker_identity {
            identity.image_id.clone()
        } else {
            let inspect = docker_process_request(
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
            )?;
            let output = port.run(inspect, cancellation.clone()).await?;
            if output.status != ProcessStatus::Exited(0) {
                return Err(ExecutorError::InvalidImageIdentity);
            }
            let image_id = output.stdout.text.trim().to_owned();
            if image_id.is_empty() || output.stdout.truncated {
                return Err(ExecutorError::InvalidImageIdentity);
            }
            image_id
        };

        if runner == RunnerRequirement::NotRequired {
            return Ok(Self {
                config,
                policy,
                layout,
                port,
                identity: RunnerIdentity {
                    executable: None,
                    image_id: Some(image_id),
                    version: Version::new(0, 0, 0),
                },
                docker_identity,
                frozen_context: frozen_context.map(std::sync::Arc::new),
                mounts,
                prepare_workspace: None,
            });
        }
        let probe_name = container_name(&layout.run_id, "runner-probe", 0);
        let environment = docker_run_environment(
            &filtered_env(&config.env, &policy),
            &BTreeMap::new(),
            &policy,
        );
        let mut probe_args = docker_run_args(
            &config,
            &layout,
            &mounts,
            &image_id,
            &probe_name,
            "runner-probe",
            Utf8Path::new(PROJECT_CONTAINER_ROOT),
            Path::new("v8-runner"),
            &[OsString::from("--json-message"), OsString::from("version")],
            None,
        )?;
        insert_environment_names(&mut probe_args, &environment, &image_id);
        prefix_context(&mut probe_args, docker_identity.as_ref());
        let mut probe = docker_process_request(
            layout.docker_executable.clone(),
            probe_args,
            layout.project_root.clone(),
            environment,
            RUNNER_PROBE_TIMEOUT,
            with_env_redactions(
                ProcessSensitivity::normal(RedactionSet::default()),
                &config.env,
                &BTreeMap::new(),
                &policy,
            ),
        )?;
        pin_request_config(&mut probe, frozen_context.as_ref());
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
            docker_identity,
            frozen_context: frozen_context.map(std::sync::Arc::new),
            mounts,
            prepare_workspace: None,
        };
        let output = match port.run(probe, cancellation.clone()).await {
            Ok(output) => output,
            Err(error) if process_may_have_started(&error) => {
                return Err(context
                    .cleanup_failure(
                        &probe_name,
                        "runner-probe",
                        None,
                        ExecutorError::Process(error),
                    )
                    .await);
            }
            Err(error) => return Err(ExecutorError::Process(error)),
        };
        let envelope = parse_version(&output)?;
        context.identity.version = envelope.version;
        if runner_contract(&context.identity.version) == Some(RunnerContract::Modern) {
            let command = ExecutorCommand {
                executable: "/bin/sh".into(),
                args: ["-ec", "binary=$(command -v v8-runner); for marker; do grep -aqF -- \"$marker\" \"$binary\"; done", "v8-runner-contract"]
                    .into_iter().chain(MODERN_RUNNER_MARKERS.iter().copied())
                    .map(OsString::from).collect(),
                cwd: context.layout.project_root.clone(),
                env: Default::default(),
                timeout: RUNNER_PROBE_TIMEOUT,
                sensitivity: ProcessSensitivity::normal(RedactionSet::default()),
                id: ExecutionId::recorded("runner-contract", 0),
                log: None,
            };
            if context.run(command, cancellation).await?.status != ProcessStatus::Exited(0) {
                return Err(modern_runner_receipt());
            }
        }
        Ok(context)
    }

    pub(crate) fn recorded_container_name(&self, id: &ExecutionId) -> Option<String> {
        id.container_nonce.map(|nonce| {
            container_name_with_nonce(&self.layout.run_id, id.step(), id.attempt, nonce)
        })
    }

    pub fn identity(&self) -> &RunnerIdentity {
        &self.identity
    }

    pub fn docker_identity(&self) -> Option<&DockerIdentity> {
        self.docker_identity.as_ref()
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
        self.run_with_code(command, None, cancellation).await
    }

    pub(super) async fn run_with_code(
        &self,
        command: ExecutorCommand,
        code: Option<crate::config::SecretString>,
        cancellation: CancellationToken,
    ) -> Result<ProcessOutput, ExecutorError> {
        Box::pin(self.run_inner(command, code, None, cancellation)).await
    }

    pub(crate) async fn run_test(
        &self,
        command: ExecutorCommand,
        stage: &crate::domain::StepId,
        attempt: u32,
        store: &mut crate::run_store::RunStoreAccess<'_>,
        cancellation: CancellationToken,
    ) -> Result<ProcessOutput, ExecutorError> {
        let observation = command
            .id
            .container_nonce
            .zip(self.docker_identity.as_ref());
        if let Some((operation, docker)) = observation
            && store.with(|run| run.identity().is_some() && run.docker_identity() == Some(docker))
        {
            let name = self
                .recorded_container_name(&command.id)
                .expect("recorded operation");
            store
                .with(|run| {
                    run.observe_test_container(crate::run_store::ContainerObservation {
                        stage: stage.clone(),
                        attempt,
                        operation,
                        id: String::new(),
                        name: name.clone(),
                        docker: docker.clone(),
                        step_label: command.id.step().to_owned(),
                        confirmed: false,
                        confirmation_write_failed: false,
                    })
                })
                .map_err(|error| ExecutorError::CleanupObservation(error.to_string()))?;
            let mut observe = |name: &str, id: &str| {
                store
                    .with(|run| run.record_observed_container_id(operation, name, id))
                    .map_err(|error| ExecutorError::CleanupObservation(error.to_string()))
            };
            let result =
                Box::pin(self.run_inner(command, None, Some(&mut observe), cancellation)).await;
            if !matches!(result, Err(ExecutorError::CleanupAfterFailure { .. })) {
                store
                    .with(|run| run.confirm_test_container(operation))
                    .map_err(|error| ExecutorError::CleanupAfterFailure {
                        primary: Box::new(ExecutorError::CleanupObservation(error.to_string())),
                        cleanup: Box::new(ExecutorError::CleanupUncertain { name }),
                    })?;
            }
            result
        } else {
            self.run(command, cancellation).await
        }
    }

    async fn run_inner(
        &self,
        command: ExecutorCommand,
        code: Option<crate::config::SecretString>,
        observe: Option<&mut ObserveCleanup<'_>>,
        cancellation: CancellationToken,
    ) -> Result<ProcessOutput, ExecutorError> {
        if let Some(identity) = &self.docker_identity {
            check_docker_endpoint(
                identity,
                self.port,
                &self.layout.docker_executable,
                &self.layout.project_root,
                cancellation.clone(),
                Some(ENDPOINT_RETRY_TIMEOUT),
            )
            .await?;
        }
        if let Some(workspace) = &self.prepare_workspace {
            workspace
                .sync_private_inputs(self, cancellation.clone())
                .await?;
        }
        let owning_log = command.log.clone();
        let image_id = self
            .identity
            .image_id
            .as_deref()
            .ok_or(ExecutorError::InvalidImageIdentity)?;
        let name = self
            .recorded_container_name(&command.id)
            .unwrap_or_else(|| {
                container_name(&self.layout.run_id, command.id.step(), command.id.attempt)
            });
        let cwd = self.map_path(&command.cwd)?;
        let mut args = docker_run_args(
            &self.config,
            &self.layout,
            &self.mounts,
            image_id,
            &name,
            command.id.step(),
            &cwd,
            &command.executable,
            &command.args,
            self.prepare_workspace.as_deref(),
        )?;
        let sensitivity = with_env_redactions(
            command.sensitivity,
            &self.config.env,
            &command.env,
            &self.policy,
        );
        let mut environment = docker_run_environment(
            &filtered_env(&self.config.env, &self.policy),
            &command.env,
            &self.policy,
        );
        environment.remove(std::ffi::OsStr::new(MAINTENANCE_CODE_ENV));
        if let Some(code) = code {
            environment.insert(MAINTENANCE_CODE_ENV.into(), code.expose_secret().into());
        }
        reject_docker_control_environment(&environment)?;
        insert_environment_names(&mut args, &environment, image_id);
        prefix_context(&mut args, self.docker_identity.as_ref());
        let log = super::actual_process_log(
            owning_log,
            format!("docker:{}", command.id.step()),
            &self.layout.docker_executable,
            &args,
        );
        let mut request = docker_process_request(
            self.layout.docker_executable.clone(),
            args,
            self.layout.project_root.clone(),
            environment,
            command.timeout,
            sensitivity,
        )?;
        request.log = log.clone();
        pin_request_config(&mut request, self.frozen_context.as_deref());
        if let Some(workspace) = &self.prepare_workspace {
            workspace.begin_process(&name, command.id.step())?;
        }
        let result = match self.port.run(request, cancellation).await {
            Ok(output) => Ok(output),
            Err(error) if process_may_have_started(&error) => {
                let primary = ExecutorError::Process(error);
                Err(
                    match self
                        .cleanup_observing(&name, command.id.step(), log, observe)
                        .await
                    {
                        Ok(()) => primary,
                        Err(cleanup) => ExecutorError::CleanupAfterFailure {
                            primary: Box::new(primary),
                            cleanup: Box::new(cleanup),
                        },
                    },
                )
            }
            Err(error) => Err(ExecutorError::Process(error)),
        };
        if let Some(workspace) = &self.prepare_workspace {
            // An uncertain stop forbids reading or removing the only outputs.
            if !matches!(result, Err(ExecutorError::CleanupAfterFailure { .. })) {
                workspace.complete_process(self).await?;
                if let Err(export) = workspace.sync_diagnostics(self).await {
                    return Err(match result {
                        Ok(_) => export,
                        Err(primary) => ExecutorError::CleanupAfterFailure {
                            primary: Box::new(primary),
                            cleanup: Box::new(export),
                        },
                    });
                }
            }
        }
        result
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

    async fn cleanup_failure(
        &self,
        name: &str,
        step: &str,
        log: Option<crate::process::ProcessLogContext>,
        primary: ExecutorError,
    ) -> ExecutorError {
        match self.cleanup(name, step, log).await {
            Ok(()) => primary,
            Err(cleanup) => ExecutorError::CleanupAfterFailure {
                primary: Box::new(primary),
                cleanup: Box::new(cleanup),
            },
        }
    }

    pub(super) async fn cleanup(
        &self,
        name: &str,
        step: &str,
        log: Option<crate::process::ProcessLogContext>,
    ) -> Result<(), ExecutorError> {
        self.cleanup_observing(name, step, log, None).await
    }

    async fn cleanup_observing(
        &self,
        name: &str,
        step: &str,
        log: Option<crate::process::ProcessLogContext>,
        mut observe: Option<&mut ObserveCleanup<'_>>,
    ) -> Result<(), ExecutorError> {
        // Killing the CLI does not cancel daemon-side create. Until a container is
        // discovered, an empty successful list cannot prove creation has finished.
        let deadline = tokio::time::Instant::now() + CLEANUP_BUDGET;
        tokio::time::timeout_at(deadline, async {
            self.verify_endpoint(CancellationToken::new()).await?;
            let filter = format!("name=^/{name}$");
            loop {
                let listed = if observe.is_some() {
                    self.list_owned_test_container(name, step, log.clone()).await?
                } else {
                    self.list_container_id(&filter, name, log.clone()).await?
                };
                let id = listed.as_str();
                if id.is_empty() {
                    tokio::time::sleep(Duration::from_millis(250)).await;
                    continue;
                }
                if id.len() != 64 || !id.bytes().all(|byte| byte.is_ascii_hexdigit()) {
                    return Err(ExecutorError::CleanupUncertain { name: name.to_owned() });
                }
                // Keep proof of creation even if auto-removal wins the race with inspect.
                if let Some(observe) = observe.as_mut() {
                    observe(name, id)?;
                }
                let inspected = self.docker_control(
                    &["inspect", "--format",
                        "{{.Id}}|{{ index .Config.Labels \"v8-ci.run\" }}|{{ index .Config.Labels \"v8-ci.step\" }}", id],
                    log.clone(),
                ).await?;
                if inspected.status != ProcessStatus::Exited(0) || inspected.stdout.truncated {
                    return Err(ExecutorError::CleanupUncertain { name: name.to_owned() });
                }
                let expected = format!("{id}|{}|{step}", self.layout.run_id);
                if let Some(workspace) = &self.prepare_workspace {
                    let nonce = self.docker_control(&["inspect", "--format", "{{ index .Config.Labels \"v8-ci.nonce\" }}", id], log.clone()).await?;
                    if nonce.status != ProcessStatus::Exited(0) || nonce.stdout.truncated || nonce.stdout.text.trim() != workspace.record.nonce {
                        return Err(ExecutorError::ContainerOwnershipMismatch { name: name.to_owned() });
                    }
                }
                if inspected.stdout.text.trim() != expected {
                    return Err(ExecutorError::ContainerOwnershipMismatch { name: name.to_owned() });
                }
                if let Some(workspace) = &self.prepare_workspace {
                    workspace.acknowledge_process()?;
                }
                return self.remove_verified_container(name, id, log).await;
            }
        }).await.unwrap_or_else(|_| Err(ExecutorError::CleanupUncertain { name: name.to_owned() }))
    }

    pub(crate) async fn reconcile_test_containers(
        &self,
        observations: &[crate::run_store::ContainerObservation],
        store: &mut crate::run_store::RunStore,
        cancellation: CancellationToken,
    ) -> Result<(), ExecutorError> {
        let reconcile = async {
            self.verify_endpoint(cancellation.clone()).await?;
            for entry in observations {
                if self.docker_identity.as_ref() != Some(&entry.docker)
                    || entry.name.is_empty()
                    || !entry
                        .name
                        .bytes()
                        .all(|byte| byte.is_ascii_alphanumeric() || matches!(byte, b'-' | b'_'))
                {
                    return Err(ExecutorError::ContainerOwnershipMismatch {
                        name: entry.name.clone(),
                    });
                }
                let id = if entry.id.is_empty() {
                    let discovered = self
                        .list_owned_test_container(&entry.name, &entry.step_label, None)
                        .await?;
                    // This operation has no witnessed container yet. An empty
                    // list cannot distinguish absence from a delayed create.
                    if discovered.is_empty() {
                        return Err(ExecutorError::CleanupUncertain {
                            name: entry.name.clone(),
                        });
                    }
                    store
                        .record_observed_container_id(entry.operation, &entry.name, &discovered)
                        .map_err(|error| ExecutorError::CleanupObservation(error.to_string()))?;
                    discovered
                } else {
                    entry.id.clone()
                };
                if id.len() != 64 || !id.bytes().all(|byte| byte.is_ascii_hexdigit()) {
                    return Err(ExecutorError::CleanupUncertain {
                        name: entry.name.clone(),
                    });
                }
                let mut present = self.container_presence(&entry.name, &id, None).await?;
                if matches!(present, (true, false) | (false, true)) {
                    // Auto-removal may complete between the two queries.
                    present = self.container_presence(&entry.name, &id, None).await?;
                }
                match present {
                    (false, false) => {}
                    (true, true) if !entry.step_label.is_empty() => {
                        let output = self.docker_control(&[
                            "inspect", "--format",
                            "{{.Id}}|{{.Name}}|{{ index .Config.Labels \"v8-ci.run\" }}|{{ index .Config.Labels \"v8-ci.step\" }}",
                            &id,
                        ], None).await?;
                        let expected = format!(
                            "{}|/{}|{}|{}",
                            id, entry.name, self.layout.run_id, entry.step_label
                        );
                        if output.status != ProcessStatus::Exited(0)
                            || output.stdout.truncated
                            || output.stdout.text.trim() != expected
                        {
                            return Err(ExecutorError::ContainerOwnershipMismatch {
                                name: entry.name.clone(),
                            });
                        }
                        self.remove_verified_container(&entry.name, &id, None)
                            .await?;
                    }
                    _ => {
                        return Err(ExecutorError::CleanupUncertain {
                            name: entry.name.clone(),
                        });
                    }
                }
                store.record_reconciled_container(entry.operation).map_err(|error| {
                    ExecutorError::CleanupObservation(error.to_string())
                })?;
            }
            Ok(())
        };
        tokio::select! {
            biased;
            _ = cancellation.cancelled() => Err(ExecutorError::Process(ProcessError::Cancelled)),
            result = tokio::time::timeout(CLEANUP_BUDGET, reconcile) => result.unwrap_or_else(|_| {
                Err(ExecutorError::CleanupUncertain { name: "test containers".into() })
            }),
        }
    }

    async fn remove_verified_container(
        &self,
        name: &str,
        id: &str,
        log: Option<crate::process::ProcessLogContext>,
    ) -> Result<(), ExecutorError> {
        let removed = self
            .docker_control(&["rm", "--force", "--volumes", id], log.clone())
            .await?;
        let error = &removed.stderr.text;
        let removal_in_progress = removed.status == ProcessStatus::Exited(1)
            && !removed.stderr.truncated
            && error
                .strip_suffix("\r\n")
                .or_else(|| error.strip_suffix('\n'))
                .unwrap_or(error)
                == format!(
                    "Error response from daemon: removal of container {id} is already in progress"
                );
        if removed.status != ProcessStatus::Exited(0) && !removal_in_progress {
            return Err(ExecutorError::CleanupUncertain {
                name: name.to_owned(),
            });
        }
        self.confirm_container_absent(name, id, removal_in_progress, log)
            .await
    }

    async fn confirm_container_absent(
        &self,
        name: &str,
        id: &str,
        wait: bool,
        log: Option<crate::process::ProcessLogContext>,
    ) -> Result<(), ExecutorError> {
        loop {
            let present = self.container_presence(name, id, log.clone()).await?;
            if present == (false, false) {
                return Ok(());
            }
            if !wait {
                return Err(ExecutorError::ContainerStillPresent { name: name.into() });
            }
            tokio::time::sleep(Duration::from_millis(250)).await;
        }
    }

    async fn container_presence(
        &self,
        name: &str,
        id: &str,
        log: Option<crate::process::ProcessLogContext>,
    ) -> Result<(bool, bool), ExecutorError> {
        let filters = [format!("id={id}"), format!("name=^/{name}$")];
        let mut present = [false; 2];
        for (index, filter) in filters.iter().enumerate() {
            let observed = self.list_container_id(filter, name, log.clone()).await?;
            if !observed.is_empty() {
                if observed != id {
                    return Err(ExecutorError::ContainerStillPresent { name: name.into() });
                }
                present[index] = true;
            }
        }
        Ok((present[0], present[1]))
    }

    async fn list_container_id(
        &self,
        filter: &str,
        name: &str,
        log: Option<crate::process::ProcessLogContext>,
    ) -> Result<String, ExecutorError> {
        self.list_container(filter, "{{.ID}}", name, log).await
    }

    async fn list_owned_test_container(
        &self,
        name: &str,
        step: &str,
        log: Option<crate::process::ProcessLogContext>,
    ) -> Result<String, ExecutorError> {
        let output = self.list_container(
            &format!("name=^/{name}$"),
            r#"{{.ID}}|/{{.Names}}|{{.Label "v8-ci.run"}}|{{.Label "v8-ci.step"}}"#,
            name,
            log,
        ).await?;
        if output.is_empty() {
            return Ok(output);
        }
        let id = output.split('|').next().unwrap_or_default();
        if step.is_empty()
            || id.len() != 64
            || !id.bytes().all(|byte| byte.is_ascii_hexdigit())
            || output != format!("{id}|/{name}|{}|{step}", self.layout.run_id)
        {
            return Err(ExecutorError::ContainerOwnershipMismatch { name: name.into() });
        }
        Ok(id.to_owned())
    }

    async fn list_container(
        &self,
        filter: &str,
        format: &str,
        name: &str,
        log: Option<crate::process::ProcessLogContext>,
    ) -> Result<String, ExecutorError> {
        let output = self
            .docker_control(
                &[
                    "ps",
                    "--all",
                    "--no-trunc",
                    "--filter",
                    filter,
                    "--format",
                    format,
                ],
                log,
            )
            .await?;
        if output.status != ProcessStatus::Exited(0) || output.stdout.truncated {
            return Err(ExecutorError::CleanupUncertain { name: name.into() });
        }
        Ok(output.stdout.text.trim().to_owned())
    }
    pub(super) async fn docker_control(
        &self,
        args: &[&str],
        log: Option<crate::process::ProcessLogContext>,
    ) -> Result<ProcessOutput, ExecutorError> {
        self.docker_control_with_timeout(args, log, CLEANUP_TIMEOUT)
            .await
    }

    pub(super) async fn docker_prepare_control(
        &self,
        args: &[&str],
        log: Option<crate::process::ProcessLogContext>,
    ) -> Result<ProcessOutput, ExecutorError> {
        self.docker_control_with_timeout(args, log, DOCKER_TIMEOUT)
            .await
    }

    async fn docker_control_with_timeout(
        &self,
        args: &[&str],
        log: Option<crate::process::ProcessLogContext>,
        timeout: Duration,
    ) -> Result<ProcessOutput, ExecutorError> {
        let mut arguments = args.iter().map(OsString::from).collect::<Vec<_>>();
        prefix_context(&mut arguments, self.docker_identity.as_ref());
        let log = super::actual_process_log(
            log,
            "docker-control",
            &self.layout.docker_executable,
            &arguments,
        );
        let mut request = docker_process_request(
            self.layout.docker_executable.clone(),
            arguments,
            self.layout.project_root.clone(),
            BTreeMap::new(),
            timeout,
            ProcessSensitivity::normal(RedactionSet::default()),
        )?;
        request.log = log;
        pin_request_config(&mut request, self.frozen_context.as_deref());
        Ok(self.port.run(request, CancellationToken::new()).await?)
    }

    pub(super) async fn verify_endpoint(
        &self,
        cancellation: CancellationToken,
    ) -> Result<(), ExecutorError> {
        if let Some(identity) = &self.docker_identity {
            verify_docker_endpoint(
                identity,
                self.port,
                &self.layout.docker_executable,
                &self.layout.project_root,
                cancellation,
            )
            .await?;
        }
        Ok(())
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

pub(super) fn prefix_context(args: &mut Vec<OsString>, identity: Option<&DockerIdentity>) {
    if let Some(identity) = identity {
        args.splice(
            0..0,
            [
                OsString::from("--context"),
                OsString::from(&identity.context),
            ],
        );
    }
}

fn reject_docker_control_environment(
    env: &BTreeMap<OsString, OsString>,
) -> Result<(), ExecutorError> {
    if env.keys().any(|key| {
        key.to_string_lossy()
            .to_ascii_uppercase()
            .starts_with("DOCKER_")
    }) {
        Err(ExecutorError::DockerControlEnvironment)
    } else {
        Ok(())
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
    layout: &ExecutorLayout,
    mounts: &[MountRequest],
    image_id: &str,
    name: &str,
    step: &str,
    cwd: &Utf8Path,
    executable: &Path,
    command_args: &[OsString],
    workspace: Option<&super::docker_prepare::DockerPrepareWorkspace>,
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
    if workspace.is_some() {
        args.retain(|arg| arg != "--rm");
    }
    args.push(OsString::from("--workdir"));
    args.push(OsString::from(cwd.as_str()));
    if let Some(workspace) = workspace {
        args.extend(workspace.mount_args());
    } else {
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

fn docker_run_environment(
    executor_env: &BTreeMap<OsString, OsString>,
    command_env: &BTreeMap<OsString, OsString>,
    policy: &HostPolicy,
) -> BTreeMap<OsString, OsString> {
    executor_env
        .iter()
        .chain(command_env)
        .filter(|(name, _)| {
            name.to_str()
                .is_some_and(|name| policy.allowed_env.contains(name))
        })
        .map(|(name, value)| (name.clone(), value.clone()))
        .collect()
}

fn insert_environment_names(
    args: &mut Vec<OsString>,
    env: &BTreeMap<OsString, OsString>,
    image_id: &str,
) {
    let image = args
        .iter()
        .position(|arg| arg == image_id)
        .unwrap_or(args.len());
    let extra = env
        .keys()
        .flat_map(|name| [OsString::from("--env"), name.clone()])
        .collect::<Vec<_>>();
    args.splice(image..image, extra);
}

pub(super) fn push_mount(args: &mut Vec<OsString>, source: &Path, target: &str, read_only: bool) {
    args.push(OsString::from("--volume"));
    let mut value = docker_mount_source(source);
    value.push(":");
    value.push(target);
    value.push(if read_only { ":ro" } else { ":rw" });
    args.push(value);
}

#[cfg(windows)]
pub(super) fn docker_mount_source(source: &Path) -> OsString {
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
pub(super) fn docker_mount_source(source: &Path) -> OsString {
    source.as_os_str().to_owned()
}

fn container_name(run: &str, step: &str, attempt: u32) -> String {
    container_name_with_nonce(run, step, attempt, Uuid::new_v4())
}

fn container_name_with_nonce(run: &str, step: &str, attempt: u32, nonce: Uuid) -> String {
    format!(
        "v8-ci-{}-{}-{attempt}-{}",
        sanitize(run),
        sanitize(step),
        &nonce.simple().to_string()[..8]
    )
}

pub(super) fn process_may_have_started(error: &ProcessError) -> bool {
    matches!(
        error,
        ProcessError::Cancelled
            | ProcessError::Timeout
            | ProcessError::Io { .. }
            | ProcessError::Shutdown { .. }
    )
}
