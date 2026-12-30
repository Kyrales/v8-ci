use super::*;
use crate::{
    executor::sonar::{SonarDockerExecutor, SonarRunRequest},
    steps::sonar::{
        GitLabSonarExport, SonarContext, SonarError, SonarInputs, SonarResult,
        publish_sonar_artifacts, resolve_sonar_context,
    },
};

impl PipelineStepExecutor<'_, '_, '_> {
    pub(crate) fn with_sonar_options(
        mut self,
        options: crate::executor::DockerExecutionOptions,
    ) -> Self {
        self.sonar_options = options;
        self
    }

    pub(super) async fn sonar_scan(
        &mut self,
        store: &mut RunStore,
        attempt: u32,
        timeout: Option<Duration>,
        log: ProcessLogContext,
        cancellation: CancellationToken,
    ) -> StepExecutionOutcome {
        self.sonar_scan_access(
            &mut RunStoreAccess::new(store),
            attempt,
            timeout,
            log,
            cancellation,
        )
        .await
    }

    pub(super) async fn sonar_scan_access(
        &mut self,
        store: &mut RunStoreAccess<'_>,
        attempt: u32,
        timeout: Option<Duration>,
        log: ProcessLogContext,
        cancellation: CancellationToken,
    ) -> StepExecutionOutcome {
        let redactions = self.config.redactions.clone();
        let operation = async {
            if let Some(export) = gitlab_export(&project_root(self.config))? {
                export.clear()?;
            }
            let mut config = self
                .config
                .sonar
                .clone()
                .ok_or_else(|| SonarError("sonar.scan requires Sonar configuration".into()))?;
            if let Some(timeout) = timeout {
                config.scanner.timeout = timeout;
            }
            let inputs = SonarInputs::collect(
                &project_root(self.config),
                &config.properties_file,
                &self.config.policy,
            )?;
            let ci = store
                .with(|store| store.ci_context())
                .map_err(|e| SonarError(e.to_string()))?;
            let mut context = resolve_sonar_context(ci.as_ref(), &crate::ProcessEnv)?;
            let git = resolve_executable(&configured_executable("V8_CI_GIT", "git")).ok();
            if ci.is_none()
                && matches!(context, SonarContext::Main)
                && inputs.root().join(".git").is_dir()
                && std::env::var_os("CI_COMMIT_TAG").is_none()
                && let Some(executable) = &git
            {
                let output = self
                    .executor
                    .host_process_port()
                    .run(
                        crate::process::ProcessRequest {
                            executable: executable.clone(),
                            args: vec![
                                "symbolic-ref".into(),
                                "--quiet".into(),
                                "--short".into(),
                                "HEAD".into(),
                            ],
                            cwd: inputs.root().to_owned(),
                            env: BTreeMap::new(),
                            timeout: Duration::from_secs(10),
                            sensitivity: ProcessSensitivity::normal(redactions.clone()),
                            log: None,
                        },
                        cancellation.clone(),
                    )
                    .await
                    .map_err(|e| SonarError(e.to_string()))?;
                let branch = output.stdout.text.trim();
                if output.status == ProcessStatus::Exited(0)
                    && !output.stdout.truncated
                    && !branch.is_empty()
                    && !branch.chars().any(char::is_control)
                {
                    context = SonarContext::Branch(branch.into());
                } else {
                    let _ = log
                        .stage
                        .message(
                            "SONARQUBE",
                            "Git branch unavailable; main project context is used",
                        )
                        .await;
                }
            }
            let mut layout = self.executor.layout().clone();
            layout.run_root = store.root().to_owned();
            layout.docker_executable = resolve_executable(&layout.docker_executable)
                .map_err(|e| SonarError(e.to_string()))?;
            let executor = SonarDockerExecutor::new(self.executor.host_process_port());
            let record = layout.run_root.join("sonar-resources.json");
            if record.exists() {
                executor.reconcile_sonar_resources(&layout, &record).await?;
            }
            let mut options = self.sonar_options.clone();
            if config
                .scanner
                .context
                .as_deref()
                .is_some_and(|selected| options.context.as_deref() != Some(selected))
            {
                options.expected_endpoint = None;
                options.expected_image_id = None;
            }
            let output = executor
                .execute(
                    SonarRunRequest {
                        config: &config,
                        inputs: &inputs,
                        context: &context,
                        policy: &self.config.policy,
                        layout: &layout,
                        options,
                        attempt,
                        redactions: redactions.clone(),
                        log: Some(log.clone()),
                        git_executable: git,
                    },
                    cancellation.clone(),
                )
                .await?;
            for warning in &output.warnings {
                let _ = log.stage.message("SONARQUBE", warning).await;
            }
            let result = SonarResult::submitted(
                &output,
                &config.server_url,
                &inputs.manifest_sha256()?,
                attempt,
            )?;
            let export = gitlab_export(inputs.root())?;
            store.with(|store| {
                publish_sonar_artifacts(
                    store,
                    &result,
                    Some(&output.metadata),
                    &output.log,
                    &redactions,
                )
            })?;
            if let (Some(export), Some(submission)) = (export, result.submission()) {
                export.publish(submission)?;
            }
            Ok::<_, SonarError>(result)
        }
        .await;
        match operation {
            Ok(result) => {
                if let Some(submission) = result.submission() {
                    let message = format!(
                        "Отчёт отправлен, обработка в SonarQube: {}",
                        submission.dashboard_url
                    );
                    let _ = log.stage.message("SONARQUBE", &message).await;
                    self.progress_message = Some(message);
                }
                StepExecutionOutcome::Succeeded
            }
            Err(error) => {
                let message = redactions.redact(&error.to_string());
                let failure = SonarResult::failed(&message, &redactions, attempt);
                let _ = store.with(|store| {
                    publish_sonar_artifacts(store, &failure, None, &message, &redactions)
                });
                if let Ok(Some(export)) = gitlab_export(&project_root(self.config)) {
                    let _ = export.clear();
                }
                if cancellation.is_cancelled() {
                    StepExecutionOutcome::Cancelled
                } else {
                    StepExecutionOutcome::infra("sonar.failed", message)
                }
            }
        }
    }
}

fn gitlab_export(project_root: &Path) -> Result<Option<GitLabSonarExport>, SonarError> {
    if std::env::var("GITLAB_CI").as_deref() != Ok("true") {
        return Ok(None);
    }
    let root = std::env::var_os("CI_PROJECT_DIR")
        .map(PathBuf::from)
        .ok_or_else(|| SonarError("GitLab export requires CI_PROJECT_DIR".into()))?;
    let canonical = root.canonicalize()?;
    if !project_root.canonicalize()?.starts_with(&canonical) {
        return Err(SonarError("Sonar project is outside CI_PROJECT_DIR".into()));
    }
    GitLabSonarExport::new(&root, &root.join("build/sonar")).map(Some)
}

#[cfg(test)]
mod tests {
    use super::super::*;
    use crate::{
        config::{EnvError, EnvSource, HostPolicy, Selection},
        executor::{ExecutorLayout, RunnerRequirement},
        process::{ProcessOutput, ProcessPort, ProcessRequest},
    };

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
    struct NoProcesses;

    struct PrepareWaitsForSonar {
        result: PathBuf,
    }

    #[async_trait]
    impl ProcessPort for PrepareWaitsForSonar {
        async fn run(
            &self,
            request: ProcessRequest,
            _: CancellationToken,
        ) -> Result<ProcessOutput, ProcessError> {
            let push = request.args.iter().any(|arg| arg == "push");
            if push {
                // Preparation cannot complete until the independently running scanner
                // has committed its failure artifact through the same journal.
                while !self.result.exists() {
                    tokio::task::yield_now().await;
                }
            }
            Ok(ProcessOutput {
                status: ProcessStatus::Exited(0),
                stdout: crate::process::CapturedOutput {
                    text: if push {
                        include_str!("../../tests/fixtures/runner/push-ok.json")
                    } else {
                        include_str!("../../tests/fixtures/runner/version-ok.json")
                    }
                    .into(),
                    truncated: false,
                },
                stderr: Default::default(),
                duration: Duration::from_millis(1),
            })
        }
    }

    #[tokio::test]
    async fn graph_sonar_failure_is_published_while_real_prepare_is_running() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path();
        std::fs::write(root.join("seed.1CD"), b"prepared contents").unwrap();
        std::fs::write(
            root.join("v8project.yaml"),
            "format: EDT\nsource-set:\n  - name: main\n    type: CONFIGURATION\n    path: .\n",
        )
        .unwrap();
        std::fs::write(
            root.join("sonar-project.properties"),
            "sonar.projectKey=test\n",
        )
        .unwrap();
        std::fs::write(root.join("v8ci.yaml"), format!("version: 2\nscheduling: {{max_parallel: 2}}\ninfobase: {{type: file, seed: seed.1CD}}\npipelines:\n  ci:\n    - step: v8.prepare\n      needs: []\n    - sonar.scan\n    - v8.cleanup\nsonar:\n  server_url: http://sonar:9000\n  scanner:\n    image: scanner@sha256:{}\n", "a".repeat(64))).unwrap();
        let mut policy = HostPolicy::deny_all();
        policy.allowed_env.insert("SONAR_TOKEN".into());
        policy.mount_roots.push(root.to_owned());
        let config = crate::config::resolve_config(
            crate::config::load_config(&root.join("v8ci.yaml"), &Environment).unwrap(),
            Selection::default(),
            &policy,
        )
        .unwrap();
        let plan = crate::planner::Planner::build(&config, "ci").unwrap();
        assert_eq!(
            plan.execution().mode,
            crate::config::PipelineExecutionMode::Graph
        );
        let mut store = RunStore::create(root, config.redactions.clone()).unwrap();
        let port = PrepareWaitsForSonar {
            result: store.root().join("results/sonar/sonar.scan/result.json"),
        };
        let executor = ExecutorContext::Local(
            crate::executor::LocalExecutor::prepare(
                crate::config::LocalExecutorConfig {
                    env: BTreeMap::new(),
                },
                policy,
                ExecutorLayout {
                    project_root: root.to_owned(),
                    run_root: store.root().to_owned(),
                    docker_executable: "missing-docker".into(),
                    runner_executable: "missing-runner".into(),
                    run_id: "test".into(),
                },
                &port,
                CancellationToken::new(),
            )
            .await
            .unwrap(),
        );
        std::fs::remove_file(root.join("sonar-project.properties")).unwrap();
        let mut serial = PipelineStepExecutor::new(&config, &executor, "test".into()).unwrap();
        serial.enable_graph(&plan);
        let workers =
            crate::composition::GraphPipelineExecutor::new(&config, &executor, "test".into());
        let mut scheduler = crate::scheduler::Scheduler::new(&mut store, CancellationToken::new());
        let summary = tokio::time::timeout(
            Duration::from_secs(5),
            scheduler.run_graph(&plan, None, &workers, &mut serial),
        )
        .await
        .expect("Sonar must publish while preparation is blocked")
        .unwrap();
        assert_eq!(
            summary.outcome(&StepId::new("v8.prepare")),
            Some(&StepExecutionOutcome::Succeeded)
        );
        assert!(matches!(
            summary.outcome(&StepId::new("sonar.scan")),
            Some(StepExecutionOutcome::InfraFailedWithReason { .. })
        ));
        assert_eq!(
            summary.outcome(&StepId::new("v8.cleanup")),
            Some(&StepExecutionOutcome::Succeeded)
        );
        assert!(serial.prepared.is_some());
    }
    #[async_trait]
    impl ProcessPort for NoProcesses {
        async fn run(
            &self,
            _: ProcessRequest,
            _: CancellationToken,
        ) -> Result<ProcessOutput, ProcessError> {
            panic!("no 1C or Docker process is expected before input validation")
        }
    }
    #[tokio::test]
    async fn sonar_pipeline_publishes_input_failure_without_infobase_or_runner() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path();
        std::fs::write(
            root.join("sonar-project.properties"),
            "sonar.projectKey=test\n",
        )
        .unwrap();
        std::fs::write(root.join("v8ci.yaml"),format!("version: 2\ndefault_pipeline: scan\npipelines: {{scan: [sonar.scan]}}\nsonar:\n  server_url: http://sonar:9000\n  scanner:\n    image: scanner@sha256:{}\n","a".repeat(64))).unwrap();
        let mut policy = HostPolicy::deny_all();
        policy.mount_roots.push(root.to_owned());
        policy.allowed_env.insert("SONAR_TOKEN".into());
        let config = crate::config::resolve_config(
            crate::config::load_config(&root.join("v8ci.yaml"), &Environment).unwrap(),
            Selection::default(),
            &policy,
        )
        .unwrap();
        let plan = crate::planner::Planner::build(&config, "scan").unwrap();
        let mut store = RunStore::create(root, config.redactions.clone()).unwrap();
        let port = NoProcesses;
        let executor = ExecutorContext::prepare_scoped(
            config.executor.clone(),
            policy,
            ExecutorLayout {
                project_root: root.to_owned(),
                run_root: store.root().to_owned(),
                docker_executable: "missing-docker".into(),
                runner_executable: "missing-v8-runner".into(),
                run_id: "test".into(),
            },
            &port,
            CancellationToken::new(),
            None,
            RunnerRequirement::NotRequired,
        )
        .await
        .unwrap();
        std::fs::remove_file(root.join("sonar-project.properties")).unwrap();
        let mut pipeline = PipelineStepExecutor::new(&config, &executor, "test".into()).unwrap();
        crate::scheduler::Scheduler::new(&mut store, CancellationToken::new())
            .run_serial(&plan, &mut pipeline)
            .await
            .unwrap();
        let path = store
            .registered_artifact_path("results/sonar/sonar.scan/result.json")
            .unwrap()
            .expect("failure artifact");
        let result: crate::steps::sonar::SonarResult =
            serde_json::from_slice(&std::fs::read(path).unwrap()).unwrap();
        assert!(result.submission().is_none());
    }
}
