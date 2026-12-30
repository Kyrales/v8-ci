use super::*;
use crate::scheduler::{GraphStage, GraphStepExecutor, GraphWorkerResult};

/// Immutable borrowed runtime; each attempt creates its own provider, log and counters.
pub(crate) struct GraphPipelineExecutor<'config, 'executor, 'context> {
    config: &'config ResolvedConfig,
    executor: &'executor ExecutorContext<'context>,
    run_id: String,
    sonar_options: crate::executor::DockerExecutionOptions,
}

impl<'config, 'executor, 'context> GraphPipelineExecutor<'config, 'executor, 'context> {
    pub(crate) fn new(
        config: &'config ResolvedConfig,
        executor: &'executor ExecutorContext<'context>,
        run_id: String,
    ) -> Self {
        Self {
            config,
            executor,
            run_id,
            sonar_options: Default::default(),
        }
    }

    pub(crate) fn with_sonar_options(
        mut self,
        options: crate::executor::DockerExecutionOptions,
    ) -> Self {
        self.sonar_options = options;
        self
    }
}

impl PipelineStepExecutor<'_, '_, '_> {
    pub(crate) fn enable_graph(&mut self, plan: &crate::domain::Plan) {
        self.graph_mode = true;
        self.test_stage_ids = test_stage_ids(plan);
    }
}

#[async_trait]
impl GraphStepExecutor for GraphPipelineExecutor<'_, '_, '_> {
    async fn execute(
        &self,
        store: &mut RunStoreAccess<'_>,
        stage: GraphStage,
        cancellation: CancellationToken,
    ) -> GraphWorkerResult {
        let id = stage.node.id().clone();
        let mut stage_config;
        let config = match stage.node.database_reference() {
            Some(reference) => {
                stage_config = self.config.clone();
                if let InfobaseConfig::Server(server) = &mut stage_config.infobase {
                    match stage.node.payload().built_in_kind() {
                        Some(StepKind::Prepare) => server.databases.prepare = reference.to_owned(),
                        Some(StepKind::Syntax) => server.databases.syntax = Some(reference.to_owned()),
                        Some(StepKind::Yaxunit) => server.databases.yaxunit = reference.to_owned(),
                        Some(StepKind::Va) => server.databases.va = reference.to_owned(),
                        _ => {}
                    }
                }
                &stage_config
            }
            None => self.config,
        };
        let mut pipeline =
            match PipelineStepExecutor::new(config, self.executor, self.run_id.clone()) {
                Ok(executor) => executor,
                Err(error) => {
                    return GraphWorkerResult {
                        id,
                        outcome: StepExecutionOutcome::infra(
                            "graph.initialize",
                            self.config.redactions.redact(&error.to_string()),
                        ),
                        resources_quiescent: true,
                        materialized: Vec::new(),
                        prepared: None,
                        progress_message: None,
                    };
                }
            };
        pipeline.prepared = stage.prepared;
        pipeline.sonar_options = self.sonar_options.clone();
        let log = ProcessLogContext {
            stage_id: id.as_str().into(),
            process_id: format!("{}-attempt-{}", id.as_str(), stage.context.attempt),
            command: id.as_str().into(),
            stage: stage.context.log,
            redactions: self.config.redactions.clone(),
        };
        *pipeline.operation_log.lock().expect("stage log lock") = Some(log.clone());
        let kind = stage.node.payload().built_in_kind();
        let consumer_stage = crate::scheduler::consumer_stage(&stage.node)
            .unwrap_or_else(|| kind.map(StepKind::identity).unwrap_or(id.as_str()).to_owned());
        let outcome = match stage.node.payload() {
            StepPayload::BuiltIn { kind, timeout, .. } => match kind {
                StepKind::Prepare => {
                    pipeline
                        .prepare_access(
                            store,
                            timeout.unwrap_or(Duration::from_secs(300)),
                            log,
                            cancellation,
                        )
                        .await
                }
                StepKind::SonarScan => {
                    pipeline
                        .sonar_scan_access(
                            store,
                            stage.context.attempt,
                            *timeout,
                            log,
                            cancellation,
                        )
                        .await
                }
                StepKind::Syntax => {
                    pipeline
                        .attempts
                        .insert("syntax".into(), stage.context.attempt - 1);
                    pipeline
                        .syntax_access(
                            store,
                            timeout.unwrap_or(Duration::from_secs(1200)),
                            log,
                            cancellation,
                        )
                        .await
                }
                StepKind::Yaxunit | StepKind::Va => {
                    let step = if *kind == StepKind::Yaxunit {
                        TestStep::Yaxunit
                    } else {
                        TestStep::Vanessa
                    };
                    let safe_id = if consumer_stage.starts_with("v8.test.va.") {
                        consumer_stage.clone()
                    } else if matches!(self.config.infobase, InfobaseConfig::Server(_)) {
                        if *kind == StepKind::Yaxunit {
                            "yaxunit".into()
                        } else {
                            "va".into()
                        }
                    } else {
                        consumer_stage.replace('.', "-")
                    };
                    pipeline.attempts.insert(safe_id, stage.context.attempt - 1);
                    pipeline
                        .test_access(
                            store,
                            &consumer_stage,
                            step,
                            stage
                                .node
                                .va_group()
                                .and_then(|group| group.selection.clone()),
                            timeout.unwrap_or(Duration::from_secs(300)),
                            log,
                            cancellation,
                        )
                        .await
                }
                _ => StepExecutionOutcome::infra(
                    "graph.payload",
                    "worker accepts only database checks",
                ),
            },
            _ => {
                StepExecutionOutcome::infra("graph.payload", "worker accepts only database checks")
            }
        };
        let resources_quiescent = store.with(|store| match kind {
            Some(StepKind::Prepare) => {
                store.consumer_resources_quiescent()
                    && store
                        .prepare_workspace()
                        .is_none_or(|workspace| !workspace.is_pending())
            }
            Some(StepKind::SonarScan) => crate::executor::sonar::resources_quiescent(store.root()),
            _ => store.consumer_stage_resources_quiescent(&consumer_stage),
        }) && !matches!(&outcome, StepExecutionOutcome::InfraFailedWithReason { reason } if matches!(reason.code.as_str(), "test.cleanup-uncertain" | "runner.cleanup-uncertain"));
        if let Some(materialized) = pipeline.syntax_materialized.take() {
            pipeline.materialized.push(materialized);
        }
        let progress_message = pipeline.take_progress_message();
        GraphWorkerResult {
            id: id.clone(),
            outcome,
            resources_quiescent,
            materialized: pipeline.materialized,
            prepared: if kind == Some(StepKind::Prepare) {
                pipeline.prepared
            } else {
                None
            },
            progress_message,
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::config::RedactionSet;
    use crate::executor::{ExecutorLayout, LocalExecutor};
    use crate::process::{CapturedOutput, ProcessOutput, ProcessRequest};
    use std::fs;

    #[derive(Clone, Default)]
    struct ProgressCapture(Arc<Mutex<Vec<u8>>>);
    impl std::io::Write for ProgressCapture {
        fn write(&mut self, bytes: &[u8]) -> std::io::Result<usize> {
            self.0.lock().unwrap().extend_from_slice(bytes);
            Ok(bytes.len())
        }
        fn flush(&mut self) -> std::io::Result<()> {
            Ok(())
        }
    }

    struct Runtime {
        checks: tokio::sync::Barrier,
        pushed: std::sync::atomic::AtomicUsize,
        syntax_infra: bool,
        fail_first_yaxunit: bool,
        yaxunit_calls: std::sync::atomic::AtomicUsize,
    }

    #[async_trait]
    impl crate::process::ProcessPort for Runtime {
        async fn run(
            &self,
            request: ProcessRequest,
            _: CancellationToken,
        ) -> Result<ProcessOutput, ProcessError> {
            let args = request
                .args
                .iter()
                .map(|arg| arg.to_string_lossy().into_owned())
                .collect::<Vec<_>>();
            let (status, text) = if args.iter().any(|arg| arg == "version") {
                (
                    0,
                    include_str!("../../tests/fixtures/runner/version-ok.json"),
                )
            } else if args.iter().any(|arg| arg == "push") {
                self.pushed
                    .fetch_add(1, std::sync::atomic::Ordering::SeqCst);
                (0, include_str!("../../tests/fixtures/runner/push-ok.json"))
            } else {
                self.checks.wait().await;
                if args.iter().any(|arg| arg == "syntax") {
                    if self.syntax_infra {
                        (
                            3,
                            include_str!("../../tests/fixtures/runner/syntax-tool-failed.json"),
                        )
                    } else {
                        let log = request.cwd.parent().unwrap().join("work/check.log");
                        fs::create_dir_all(log.parent().unwrap()).unwrap();
                        fs::write(log, "Синтаксических ошибок не обнаружено!\n").unwrap();
                        (
                            0,
                            include_str!("../../tests/fixtures/runner/syntax-clean.json"),
                        )
                    }
                } else {
                    if let Some(index) = args.iter().position(|arg| arg == "--junit-output") {
                        let junit = PathBuf::from(&args[index + 1]);
                        fs::create_dir_all(junit.parent().unwrap()).unwrap();
                        let attempt = self.yaxunit_calls.fetch_add(1, std::sync::atomic::Ordering::SeqCst);
                        if self.fail_first_yaxunit && attempt == 0 {
                            fs::write(&junit, b"<testsuite tests=\"1\" failures=\"1\"><testcase name=\"unit\"><failure/></testcase></testsuite>").unwrap();
                            return Ok(ProcessOutput {
                                status: ProcessStatus::Exited(3),
                                stdout: CapturedOutput {
                                    text: include_str!("../../tests/fixtures/runner/test-failed.json").into(),
                                    truncated: false,
                                },
                                stderr: CapturedOutput::default(),
                                duration: Duration::from_millis(1),
                            });
                        }
                        fs::write(
                            junit,
                            b"<testsuite tests=\"1\"><testcase name=\"unit\"/></testsuite>",
                        )
                        .unwrap();
                    } else {
                        let config = PathBuf::from(
                            &args[args.iter().position(|arg| arg == "--config").unwrap() + 1],
                        );
                        let allure = config.parent().unwrap().join("build/out/allure/bdd");
                        fs::create_dir_all(&allure).unwrap();
                        fs::write(allure.join("va-result.json"), b"{}").unwrap();
                    }
                    (0, include_str!("../../tests/fixtures/runner/test-ok.json"))
                }
            };
            Ok(ProcessOutput {
                status: ProcessStatus::Exited(status),
                stdout: CapturedOutput {
                    text: text.into(),
                    truncated: false,
                },
                stderr: CapturedOutput::default(),
                duration: Duration::from_millis(1),
            })
        }
    }

    #[tokio::test]
    async fn graph_borrowed_runtime_prepare_checks_report_cleanup() {
        runtime_lifecycle(false, false).await;
    }

    #[tokio::test]
    async fn graph_managed_resume_uses_persisted_mode() {
        runtime_lifecycle(true, false).await;
    }

    #[tokio::test]
    async fn syntax_infra_still_produces_report_after_workers_terminal_and_blocks_cf() {
        runtime_lifecycle(false, true).await;
    }

    #[tokio::test]
    async fn legacy_syntax_infra_still_produces_aggregate_report() {
        runtime_lifecycle_mode(false, true, true).await;
    }

    async fn runtime_lifecycle(resume: bool, syntax_infra: bool) {
        runtime_lifecycle_mode(resume, syntax_infra, false).await;
    }

    #[tokio::test]
    async fn expanded_graph_runs_prepare_and_tests_by_kind() {
        runtime_lifecycle_form(false, false, false, true, false).await;
    }

    #[tokio::test]
    async fn expanded_graph_resumes_with_persisted_identifiers() {
        runtime_lifecycle_form(true, false, false, true, false).await;
    }

    #[tokio::test]
    async fn graph_retries_aliased_yaxunit_without_cancelling_other_checks() {
        runtime_lifecycle_form(false, false, false, true, true).await;
    }

    async fn runtime_lifecycle_mode(resume: bool, syntax_infra: bool, legacy: bool) {
        runtime_lifecycle_form(resume, syntax_infra, legacy, false, false).await;
    }

    async fn runtime_lifecycle_form(resume: bool, syntax_infra: bool, legacy: bool, expanded: bool, retry_yaxunit: bool) {
        let temp = tempfile::tempdir().unwrap();
        let project = temp.path().join("project");
        fs::create_dir_all(&project).unwrap();
        let primary = project.join("v8project.yaml");
        fs::write(&primary, "format: EDT\nsource-set:\n  - name: main\n    type: CONFIGURATION\n    path: .\ntests:\n  va:\n    params_path: VAParams.json\n").unwrap();
        fs::write(project.join("VAParams.json"), "{}").unwrap();
        let seed = project.join("seed.1CD");
        fs::write(&seed, b"prepared contents").unwrap();
        let yaml = format!(
            "version: 2\nscheduling: {{ max_parallel: 3 }}\ninfobase: {{ type: file, seed: '{}' }}\npipelines:\n  ci:\n    - v8.prepare\n    - step: v8.syntax\n      needs: [v8.prepare]\n    - step: v8.test.yaxunit\n      needs: [v8.prepare]\n    - step: v8.test.va\n      needs: [v8.prepare]\n    - report.publish\n    - v8.cleanup\n",
            seed.display()
        );
        let yaml = if syntax_infra {
            yaml.replace(
                "    - report.publish",
                "    - v8.make.cf\n    - report.publish",
            )
        } else {
            yaml
        };
        let yaml = if legacy {
            format!(
                "version: 2\ninfobase: {{ type: file, seed: '{}' }}\npipelines:\n  ci:\n    - v8.prepare\n    - v8.test.yaxunit\n    - v8.test.va\n    - v8.syntax\n    - v8.make.cf\n    - report.publish\n    - v8.cleanup\n",
                seed.display()
            )
        } else {
            yaml
        };
        let yaml = if expanded {
            format!(
                "version: 2\nscheduling: {{max_parallel: 3}}\ninfobase: {{type: file, seed: '{}'}}\npipelines:\n  ci:\n    steps:\n      - {{id: prep, step: v8.prepare}}\n      - {{id: syntax, step: v8.syntax, needs: [prep]}}\n      - {{id: unit, step: v8.test.yaxunit, needs: [prep]}}\n      - {{id: smoke, step: v8.test.va, block: checks, needs: [syntax]}}\n      - {{id: sales, step: v8.test.va, block: business, needs: [unit]}}\n      - {{id: report, step: report.publish, needs: [checks, business]}}\n      - {{id: finish, step: v8.cleanup}}\n",
                seed.display(),
            )
        } else { yaml };
        let yaml = if retry_yaxunit {
            yaml.replace("id: unit, step: v8.test.yaxunit, needs: [prep]", "id: unit, step: v8.test.yaxunit, needs: [prep], retry: 1")
        } else { yaml };
        let mut config = crate::config::resolve_config(
            serde_yaml::from_str(&yaml).unwrap(),
            crate::config::Selection::default(),
            &crate::config::HostPolicy::deny_all(),
        )
        .unwrap();
        config.project = primary;
        config.allure = Some(crate::config::AllureConfig {
            auth: None,
            branch_context: None,
            service_url: "https://reports.example.org".parse().unwrap(),
            project_id: "syntax-tests".into(),
            request_timeout: Duration::from_secs(5),
            locks: crate::config::LockConfig {
                mode: crate::config::LockMode::Shared,
                root: temp.path().join("report-locks"),
                timeout: Duration::from_secs(1),
            },
            publish_mode: crate::config::PublishMode::DryRun,
        });
        let plan = crate::planner::Planner::build(&config, "ci").unwrap();
        let policy = crate::config::ContinuationPolicy {
            managed_state_roots: BTreeMap::from([("test".into(), temp.path().join("state"))]),
            durable_lock_root: temp.path().join("locks"),
            runner_instance_id: "test-runner".into(),
            ci_export_roots: vec![temp.path().join("exports")],
            trusted_tool_roots: vec![temp.path().join("tools")],
            process_lease: Duration::from_secs(30),
            max_handoff_bytes: 1024 * 1024,
            max_handoff_files: 32,
            max_handoff_file_bytes: 512 * 1024,
        };
        for path in policy
            .managed_state_roots
            .values()
            .chain(std::iter::once(&policy.durable_lock_root))
        {
            fs::create_dir_all(path).unwrap();
        }
        let ci = crate::ci_context::CiContext {
            provider: crate::ci_context::CiProvider::Gitflic,
            project: crate::ci_context::ProjectIdentity::new(
                "https://example.org",
                "test",
                "project",
            )
            .unwrap(),
            pipeline_id: "1".into(),
            pipeline_number: None,
            logical_job_name: None,
            commit_sha: "a".repeat(40),
            ref_name: "main".into(),
            ref_kind: crate::ci_context::RefKind::Branch,
            source: None,
            actor: None,
            pipeline_url: None,
        };
        let mut store = if resume {
            let binary = crate::continuation::TrustedBinaryIdentity {
                product: "v8-ci".into(),
                version: env!("CARGO_PKG_VERSION").parse().unwrap(),
                sha256: "a".repeat(64),
                canonical_path: std::env::current_exe().unwrap(),
            };
            let mut store =
                RunStore::create_invocation(&policy, "test", &ci, binary, RedactionSet::default())
                    .unwrap();
            let snapshot = crate::config::CanonicalConfigSnapshot::new(
                2,
                temp.path().to_owned(),
                None,
                "ci".into(),
                serde_json::json!({}),
                [],
                [],
            )
            .unwrap();
            store
                .bind_plan(
                    &snapshot,
                    &crate::domain::ExecutablePlanSnapshot::from_plan(&plan),
                    &plan,
                )
                .unwrap();
            store
        } else {
            RunStore::create(temp.path(), RedactionSet::default()).unwrap()
        };
        let port = Runtime {
            checks: tokio::sync::Barrier::new(if legacy || expanded { 1 } else { 3 }),
            pushed: Default::default(),
            syntax_infra,
            fail_first_yaxunit: retry_yaxunit,
            yaxunit_calls: Default::default(),
        };
        let context = ExecutorContext::Local(
            LocalExecutor::prepare(
                crate::config::LocalExecutorConfig {
                    env: BTreeMap::new(),
                },
                config.policy.clone(),
                ExecutorLayout {
                    project_root: project,
                    run_root: store.root().to_owned(),
                    runner_executable: temp.path().join("runner.exe"),
                    docker_executable: temp.path().join("docker.exe"),
                    run_id: "graph".into(),
                },
                &port,
                CancellationToken::new(),
            )
            .await
            .unwrap(),
        );
        let checks = GraphPipelineExecutor::new(&config, &context, "graph".into());
        let mut serial = PipelineStepExecutor::new(&config, &context, "graph".into()).unwrap();
        if !legacy {
            serial.enable_graph(&plan);
        }
        let resumed_plan;
        let plan = if resume {
            let prefix = plan.prefix_through(&StepId::new("v8.prepare")).unwrap();
            crate::scheduler::Scheduler::new(&mut store, CancellationToken::new())
                .run_graph(&plan, Some(&prefix), &checks, &mut serial)
                .await
                .unwrap();
            drop(serial);
            let locator = store.locator().unwrap().clone();
            let identity = store.identity().unwrap().clone();
            drop(store);
            let (opened, persisted, _) =
                RunStore::open_managed(&policy, &locator, &identity, &ci, RedactionSet::default())
                    .unwrap();
            store = opened;
            resumed_plan = persisted;
            assert_eq!(
                resumed_plan.execution().mode,
                crate::config::PipelineExecutionMode::Graph
            );
            serial = PipelineStepExecutor::new_continuation(
                &config,
                &context,
                "graph".into(),
                &mut store,
                &resumed_plan,
            )
            .unwrap();
            serial.enable_graph(&resumed_plan);
            &resumed_plan
        } else {
            &plan
        };
        let all = plan.prefix_through(&StepId::new(if expanded { "finish" } else { "v8.cleanup" })).unwrap();
        let capture = ProgressCapture::default();
        let progress = crate::progress::ProgressReporter::with_writer(capture.clone());
        let result = tokio::time::timeout(Duration::from_secs(5), async {
            let mut scheduler = crate::scheduler::Scheduler::new_with_progress(
                &mut store,
                CancellationToken::new(),
                progress,
            );
            if legacy {
                scheduler.run_serial(plan, &mut serial).await
            } else {
                scheduler
                    .run_graph(plan, resume.then_some(&all), &checks, &mut serial)
                    .await
            }
        })
        .await
        .expect("borrowed runtime must overlap checks")
        .unwrap();
        if expanded {
            assert_eq!(result.exit_code(), crate::domain::AppExitCode::Success, "{:?}", result.outcomes());
            for id in ["prep", "syntax", "unit", "smoke", "sales", "report", "finish", "v8.test.va.barrier.checks", "v8.test.va.barrier.business"] {
                assert!(matches!(result.outcome(&StepId::new(id)), Some(StepExecutionOutcome::Succeeded)), "{id}: {:?}", result.outcomes());
            }
            if retry_yaxunit {
                assert_eq!(port.yaxunit_calls.load(std::sync::atomic::Ordering::SeqCst), 2);
            }
            return;
        }
        let progress = String::from_utf8(capture.0.lock().unwrap().clone()).unwrap();
        let summary = "Test summary: v8.syntax;";
        assert_eq!(progress.matches(summary).count(), 1, "{progress}");
        assert!(
            progress.find(summary).unwrap() < progress.find("Step completed: v8.syntax;").unwrap(),
            "worker summary must precede terminal progress: {progress}"
        );
        assert_eq!(
            result.exit_code(),
            if syntax_infra {
                crate::domain::AppExitCode::Infra
            } else {
                crate::domain::AppExitCode::Success
            },
            "{:?}",
            result.outcomes()
        );
        assert_eq!(port.pushed.load(std::sync::atomic::Ordering::SeqCst), 1);
        if syntax_infra {
            assert!(matches!(
                result.outcome(&StepId::new("v8.make.cf")),
                Some(StepExecutionOutcome::Skipped { .. })
            ));
        }
        let evidence: serde_json::Value = serde_json::from_slice(
            &fs::read(store.root().join("results/evidence/allure-dry-run.json")).unwrap(),
        )
        .unwrap();
        assert_eq!(
            evidence["files"].as_array().unwrap().len(),
            3,
            "syntax, YAxUnit and VA in one report: {evidence}"
        );
        assert!(
            store
                .root()
                .join("results/tests/syntax/attempt-1/junit.xml")
                .is_file()
        );
        assert_eq!(
            result.outcome(&StepId::new("report.publish")),
            Some(&StepExecutionOutcome::Succeeded)
        );
        assert_eq!(
            result.outcome(&StepId::new("v8.cleanup")),
            Some(&StepExecutionOutcome::Succeeded)
        );
        if resume {
            drop(serial);
            let locator = store.locator().unwrap().clone();
            let identity = store.identity().unwrap().clone();
            drop(store);
            let (opened, _, _) =
                RunStore::open_managed(&policy, &locator, &identity, &ci, RedactionSet::default())
                    .unwrap();
            let steps = opened.notification_steps().unwrap();
            let syntax = steps.iter().find(|step| step.0 == "v8.syntax").unwrap();
            assert_eq!(
                syntax.3.unwrap().total,
                1,
                "syntax statistics survive another reopen"
            );
        }
    }
}
