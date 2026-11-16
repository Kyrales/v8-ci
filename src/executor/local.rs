use super::*;
use crate::config::{HostPolicy, LocalExecutorConfig, SeedLocator};

pub struct LocalExecutor<'a> {
    config: LocalExecutorConfig,
    policy: HostPolicy,
    pub(super) layout: ExecutorLayout,
    pub(super) port: &'a dyn ProcessPort,
    identity: RunnerIdentity,
}

impl<'a> LocalExecutor<'a> {
    pub(super) fn without_runner(
        config: LocalExecutorConfig,
        policy: HostPolicy,
        layout: ExecutorLayout,
        port: &'a dyn ProcessPort,
    ) -> Self {
        Self {
            config,
            policy,
            layout,
            port,
            identity: RunnerIdentity {
                executable: None,
                image_id: None,
                version: Version::new(0, 0, 0),
            },
        }
    }
    pub async fn prepare(
        config: LocalExecutorConfig,
        policy: HostPolicy,
        layout: ExecutorLayout,
        port: &'a dyn ProcessPort,
        cancellation: CancellationToken,
    ) -> Result<Self, ExecutorError> {
        let request = process_request(
            layout.runner_executable.clone(),
            ["--json-message", "version"]
                .into_iter()
                .map(OsString::from)
                .collect(),
            layout.project_root.clone(),
            filtered_env(&config.env, &policy),
            Duration::from_secs(30),
            with_env_redactions(
                ProcessSensitivity::normal(crate::config::RedactionSet::default()),
                &config.env,
                &BTreeMap::new(),
                &policy,
            ),
        );
        let output = port.run(request, cancellation).await?;
        let envelope = parse_version(&output)?;
        let executable = layout.runner_executable.clone();
        Ok(Self {
            config,
            policy,
            layout,
            port,
            identity: RunnerIdentity {
                executable: Some(executable),
                image_id: None,
                version: envelope.version,
            },
        })
    }

    pub fn identity(&self) -> &RunnerIdentity {
        &self.identity
    }

    pub fn probe_runner(&self) -> &RunnerIdentity {
        self.identity()
    }

    pub fn map_path(&self, path: &Path) -> Result<Utf8PathBuf, ExecutorError> {
        let path = canonical(path)?;
        let project = canonical(&self.layout.project_root)?;
        let run_root = canonical(&self.layout.run_root)?;
        if path.starts_with(project) || path.starts_with(run_root) {
            let path = utf8(path)?;
            // Designer does not accept Rust's canonical Windows verbatim paths.
            // Check containment above before translating the external tool path.
            #[cfg(windows)]
            let path = if let Some(rest) = path.as_str().strip_prefix(r"\\?\UNC\") {
                Utf8PathBuf::from(format!(r"\\{rest}"))
            } else if let Some(rest) = path.as_str().strip_prefix(r"\\?\") {
                Utf8PathBuf::from(rest)
            } else {
                path
            };
            Ok(path)
        } else {
            Err(ExecutorError::PathNotMapped { path })
        }
    }

    pub fn map_locator(&self, locator: &SeedLocator) -> Result<Utf8PathBuf, ExecutorError> {
        match locator {
            SeedLocator::Host(path) => self.map_path(path),
            SeedLocator::Image(_) => Err(ExecutorError::ImagePathOnLocal),
        }
    }

    pub async fn run(
        &self,
        command: ExecutorCommand,
        cancellation: CancellationToken,
    ) -> Result<ProcessOutput, ExecutorError> {
        let log = super::actual_process_log(
            command.log.clone(),
            command.id.step().to_owned(),
            &command.executable,
            &command.args,
        );
        let sensitivity = with_env_redactions(
            command.sensitivity,
            &self.config.env,
            &command.env,
            &self.policy,
        );
        let env = merge_filtered_env(
            filtered_env(&self.config.env, &self.policy),
            command.env,
            &self.policy,
        );
        let mut request = process_request(
            command.executable,
            command.args,
            command.cwd,
            env,
            command.timeout,
            sensitivity,
        );
        request.log = log;
        Ok(self.port.run(request, cancellation).await?)
    }
}
