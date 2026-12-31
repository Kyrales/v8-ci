mod compat;
pub(crate) mod managed;
pub(crate) mod effective;
pub(crate) mod envelope;
mod syntax;

pub use syntax::{
    SyntaxInvocation, SyntaxIssue, SyntaxReport, SyntaxSeverity, enrich_syntax_report,
    parse_syntax_report,
};

pub(crate) use compat::validate_common;
pub(crate) use syntax::enrich_redacted_syntax_report;

pub use compat::{CommandOutcome, RunnerCommand, UnsupportedContract, classify};
pub(crate) use effective::syntax_platform_snapshot;
pub use effective::{
    AssignedCredentials, AssignedDbms, AssignedInfobase, EffectiveConfigBuilder,
    EffectiveConfigError, EffectiveConfigGuard, FrozenProjectLayers, ProjectSourceLayout,
};

use crate::config::RedactionSet;
use crate::domain::StepId;
use crate::executor::{ExecutionId, ExecutorCommand, ExecutorContext, ExecutorError};
use crate::process::{ProcessError, ProcessSensitivity};
use crate::run_store::{ArtifactDestination, RunStore, RunStoreAccess, RunStoreError};
use cap_fs_ext::{DirExt, FollowSymlinks, OpenOptionsFollowExt};
use cap_std::fs::{Dir, OpenOptions as CapOpenOptions};
use serde::Serialize;
use sha2::Digest;
use std::collections::BTreeMap;
use std::ffi::OsString;
use std::fs;
use std::io::{Read, Seek, SeekFrom};
use std::path::{Path, PathBuf};
use std::time::Duration;
use thiserror::Error;
use tokio_util::sync::CancellationToken;
use uuid::Uuid;

#[derive(Clone, Copy, Debug, serde::Deserialize, Eq, PartialEq)]
pub struct TestSummary {
    pub total: u32,
    pub passed: u32,
    pub failed: u32,
    pub skipped: u32,
    pub errors: u32,
}

impl std::fmt::Display for TestSummary {
    fn fmt(&self, formatter: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        write!(
            formatter,
            "total={}; passed={}; failed={}; errors={}; skipped={}",
            self.total, self.passed, self.failed, self.errors, self.skipped
        )
    }
}

async fn read_after_bind_mount(path: &Path) -> Option<Vec<u8>> {
    for attempt in 0..=80 {
        if let Ok(bytes) = fs::read(path)
            && !bytes.is_empty()
        {
            return Some(bytes);
        }
        if attempt == 80 {
            break;
        }
        tokio::time::sleep(Duration::from_millis(100)).await;
    }
    None
}

pub struct RunnerClient<'executor, 'context, 'store> {
    executor: &'executor ExecutorContext<'context>,
    store: RunStoreAccess<'store>,
    redactions: RedactionSet,
    timeout: Duration,
    test_summary: Option<TestSummary>,
    resources_quiescent: bool,
    confirmed_empty_selection: bool,
    syntax_report: Option<SyntaxReport>,
    failure_message: Option<String>,
    log: Option<crate::process::ProcessLogContext>,
    test_attempt: Option<(crate::domain::StepId, u32)>,
}

impl<'executor, 'context, 'store> RunnerClient<'executor, 'context, 'store> {
    pub fn new(
        executor: &'executor ExecutorContext<'context>,
        store: &'store mut RunStore,
        redactions: RedactionSet,
    ) -> Self {
        Self::with_store_access(executor, RunStoreAccess::new(store), redactions)
    }

    pub fn with_store_access(
        executor: &'executor ExecutorContext<'context>,
        store: RunStoreAccess<'store>,
        redactions: RedactionSet,
    ) -> Self {
        Self {
            executor,
            store,
            redactions,
            timeout: Duration::from_secs(300),
            test_summary: None,
            resources_quiescent: true,
            confirmed_empty_selection: false,
            syntax_report: None,
            failure_message: None,
            log: None,
            test_attempt: None,
        }
    }

    pub(crate) const fn test_summary(&self) -> Option<TestSummary> {
        self.test_summary
    }

    pub(crate) fn confirmed_empty_selection(&self) -> bool {
        self.confirmed_empty_selection
    }

    pub(crate) fn resources_quiescent(&self) -> bool {
        self.resources_quiescent
    }

    pub(crate) fn failure_message(&self) -> Option<&str> {
        self.failure_message.as_deref()
    }

    pub(crate) fn register_temporary_file_database(
        &mut self,
        database: &Path,
    ) -> Result<(), RunStoreError> {
        self.store
            .with(|store| store.allocate_file_infobase(crate::run_store::DatabasePayloadKind::StepInfobase, database))
            .map(|_| ())
    }

    pub fn with_timeout(mut self, timeout: Duration) -> Self {
        self.timeout = timeout;
        self
    }

    pub(crate) fn with_test_attempt(mut self, stage: crate::domain::StepId, attempt: u32) -> Self {
        self.test_attempt = Some((stage, attempt));
        self
    }

    pub fn with_log(mut self, log: crate::process::ProcessLogContext) -> Self {
        self.log = Some(log);
        self
    }

    pub fn with_optional_log(mut self, log: Option<crate::process::ProcessLogContext>) -> Self {
        self.log = log;
        self
    }

    pub async fn version(
        &mut self,
        step: &str,
        config: EffectiveConfigGuard,
        cancellation: CancellationToken,
    ) -> Result<CommandOutcome, RunnerClientError> {
        self.invoke(
            step,
            config,
            RunnerCommand::Version,
            &[],
            None,
            cancellation,
        )
        .await
    }

    pub async fn syntax(
        &mut self,
        step: &str,
        config: EffectiveConfigGuard,
        modes: &[String],
        cancellation: CancellationToken,
    ) -> Result<SyntaxInvocation, RunnerClientError> {
        self.syntax_report = None;
        let args = modes
            .iter()
            .map(|mode| OsString::from(format!("--{mode}")))
            .collect::<Vec<_>>();
        let outcome = self
            .invoke(
                step,
                config,
                RunnerCommand::Syntax,
                &args,
                None,
                cancellation,
            )
            .await?;
        Ok(SyntaxInvocation {
            outcome,
            report: self.syntax_report.take(),
            resources_quiescent: self.resources_quiescent,
        })
    }

    pub async fn push(
        &mut self,
        step: &str,
        config: EffectiveConfigGuard,
        cancellation: CancellationToken,
    ) -> Result<CommandOutcome, RunnerClientError> {
        self.invoke(step, config, RunnerCommand::Push, &[], None, cancellation)
            .await
    }

    pub async fn launch(
        &mut self,
        step: &str,
        config: EffectiveConfigGuard,
        args: &[OsString],
        cancellation: CancellationToken,
    ) -> Result<CommandOutcome, RunnerClientError> {
        self.invoke(
            step,
            config,
            RunnerCommand::Launch,
            args,
            None,
            cancellation,
        )
        .await
    }

    pub async fn test_yaxunit(
        &mut self,
        step: &str,
        config: EffectiveConfigGuard,
        junit_output: &Path,
        cancellation: CancellationToken,
    ) -> Result<CommandOutcome, RunnerClientError> {
        if crate::executor::runner_contract(&self.executor.identity().version)
            == Some(crate::executor::RunnerContract::Modern)
        {
            let mut args = self.test_command_prefix();
            args.extend(["yaxunit", "--retain-junit", "all"].map(OsString::from));
            return self.invoke_exact(
                step, &config, RunnerCommand::TestYaxunit,
                &args,
                Some(junit_output), cancellation,
            ).await;
        }
        let mapped = self.executor.map_path(junit_output)?;
        self.invoke(
            step,
            config,
            RunnerCommand::TestYaxunit,
            &[mapped.as_os_str().to_owned(), OsString::from("all")],
            Some(junit_output),
            cancellation,
        )
        .await
    }

    pub async fn test_va(
        &mut self,
        step: &str,
        config: EffectiveConfigGuard,
        disable_hardware_licenses: bool,
        cancellation: CancellationToken,
    ) -> Result<CommandOutcome, RunnerClientError> {
        let mut args = self.test_command_prefix();
        if disable_hardware_licenses {
            args.extend([
                OsString::from("--raw-key"),
                OsString::from("/UseHwLicenses-"),
            ]);
        }
        args.push(OsString::from("va"));
        self.invoke_exact(
            step,
            &config,
            RunnerCommand::TestVa,
            &args,
            None,
            cancellation,
        )
        .await
    }

    fn test_command_prefix(&self) -> Vec<OsString> {
        let mut args = vec![OsString::from("test")];
        if self.executor.identity().version < semver::Version::new(0, 20, 1) {
            args.push(OsString::from("--no-push"));
        }
        args
    }

    pub async fn make(
        &mut self,
        step: &str,
        config: EffectiveConfigGuard,
        args: &[OsString],
        cancellation: CancellationToken,
    ) -> Result<CommandOutcome, RunnerClientError> {
        self.invoke(step, config, RunnerCommand::Make, args, None, cancellation)
            .await
    }

    pub(crate) async fn release_command(
        &mut self,
        step: &str,
        config: &EffectiveConfigGuard,
        command: RunnerCommand,
        args: &[OsString],
        cancellation: CancellationToken,
    ) -> Result<CommandOutcome, RunnerClientError> {
        let mut argv: Vec<_> = command.argv().iter().map(OsString::from).collect();
        argv.extend_from_slice(args);
        let outcome = self.invoke_exact(step, config, command, &argv, None, cancellation).await?;
        if outcome == CommandOutcome::InfraFailed
            && let Some(message) = &self.failure_message
        {
            return Err(RunnerClientError::ReportedFailure(message.clone()));
        }
        Ok(outcome)
    }

    async fn invoke(
        &mut self,
        step: &str,
        config: EffectiveConfigGuard,
        command: RunnerCommand,
        extra_args: &[OsString],
        preserve_output: Option<&Path>,
        cancellation: CancellationToken,
    ) -> Result<CommandOutcome, RunnerClientError> {
        let mut args = command
            .argv()
            .iter()
            .map(OsString::from)
            .collect::<Vec<_>>();
        args.extend_from_slice(extra_args);
        self.invoke_exact(step, &config, command, &args, preserve_output, cancellation)
            .await
    }

    async fn invoke_exact(
        &mut self,
        step: &str,
        config: &EffectiveConfigGuard,
        command: RunnerCommand,
        command_args: &[OsString],
        preserve_output: Option<&Path>,
        cancellation: CancellationToken,
    ) -> Result<CommandOutcome, RunnerClientError> {
        let execution_id = ExecutionId::recorded(step, 0);
        if let Some(container) = self.executor.recorded_container_name(&execution_id) {
            self.store
                .with(|store| store.note_va_container(step, &container))?;
        }
        self.failure_message = None;
        let diagnostic_step = step.to_owned();
        self.publish_effective_connection(&diagnostic_step, config.path())?;
        let mapped_config = self.executor.map_path(config.path())?;
        let mut args = vec![
            OsString::from("--config"),
            OsString::from(mapped_config.as_str()),
            OsString::from("--json-message"),
            OsString::from("--no-color"),
        ];
        args.extend_from_slice(command_args);
        let diagnostic_argv = args
            .iter()
            .map(|arg| self.redactions.redact(&arg.to_string_lossy()))
            .collect::<Vec<_>>();
        let executable = self
            .executor
            .identity()
            .executable
            .clone()
            .unwrap_or_else(|| PathBuf::from("v8-runner"));
        let cwd = config
            .path()
            .parent()
            .ok_or(RunnerClientError::InvalidEffectiveConfig)?
            .to_path_buf();
        let request = ExecutorCommand {
            executable,
            args,
            cwd: cwd.clone(),
            env: BTreeMap::new(),
            timeout: self.timeout,
            sensitivity: ProcessSensitivity::normal(self.redactions.clone()),
            id: execution_id,
            log: self.log.clone().map(|mut log| {
                log.process_id = format!("v8-runner:{step}");
                log.command = diagnostic_argv.join(" ");
                log
            }),
        };
        let result = match (self.executor, &self.test_attempt) {
            (ExecutorContext::Docker(docker), Some((stage, attempt))) => {
                docker
                    .run_test(request, stage, *attempt, &mut self.store, cancellation)
                    .await
            }
            _ => self.executor.run(request, cancellation).await,
        };
        if matches!(
            &result,
            Err(ExecutorError::CleanupAfterFailure { .. }
                | ExecutorError::CleanupUncertain { .. }
                | ExecutorError::ContainerStillPresent { .. }
                | ExecutorError::ContainerOwnershipMismatch { .. }
                | ExecutorError::Process(ProcessError::Shutdown { .. }))
        ) {
            self.resources_quiescent = false;
            let _ = self.store.with(|store| {
                store.mark_consumer_unsafe(
                    diagnostic_step
                        .split("/attempt-")
                        .next()
                        .unwrap_or(&diagnostic_step),
                )
            });
        }

        // The platform /Out file is independent of the runner's stdout envelope.
        // Preserve it even when classification below rejects a failed/incomplete reply.
        let reported_log = if command == RunnerCommand::Syntax {
            result
                .as_ref()
                .ok()
                .and_then(|output| {
                    serde_json::from_str::<serde_json::Value>(&output.stdout.text).ok()
                })
                .and_then(|value| {
                    value
                        .get("data")?
                        .get("platform_log_path")?
                        .as_str()
                        .map(PathBuf::from)
                })
        } else {
            None
        };
        self.import_external_logs(&diagnostic_step, &cwd, reported_log.as_deref())
            .await?;

        match result {
            Ok(output) => {
                self.test_summary = None;
                if self.executor.uses_modern_runner()
                    && matches!(command, RunnerCommand::TestYaxunit | RunnerCommand::TestVa)
                    && serde_json::from_str::<serde_json::Value>(&output.stdout.text).ok()
                        .is_some_and(|reply| reply["data"]["error_kind"].as_str() == Some("enterprise_end_unconfirmed"))
                {
                    self.resources_quiescent = false;
                    self.store.with(|store| store.mark_consumer_unsafe(
                        diagnostic_step.split("/attempt-").next().unwrap_or(&diagnostic_step),
                    ))?;
                }
                let preserved = match (preserve_output, &config.report_work) {
                    (Some(_), Some(root)) => self.read_retained_junit(root, &output.stdout.text).ok(),
                    (Some(path), None) => read_after_bind_mount(path).await,
                    (None, _) => None,
                };
                let handled = (|| {
                    let raw = self.redactions.redact(&output.stdout.text);
                    let stdout = self.redactions.redact(&output.stdout.text);
                    let stderr = self.redactions.redact(&output.stderr.text);
                    self.publish(&diagnostic_step, "v8-runner.json", raw.as_bytes())?;
                    self.publish(&diagnostic_step, "stdout.log", stdout.as_bytes())?;
                    self.publish(&diagnostic_step, "stderr.log", stderr.as_bytes())?;
                    let mut modern_summary = None;
                    let bytes = output.stdout.text.as_bytes();
                    let identity = self.executor.identity();
                    let classified = match (crate::executor::runner_contract(&identity.version), command) {
                        (Some(crate::executor::RunnerContract::Modern), RunnerCommand::TestYaxunit | RunnerCommand::TestVa) => {
                            compat::modern_test(command, output.status, bytes)
                                .map(|(outcome, summary, empty)| {
                                    modern_summary = Some((summary, empty));
                                    outcome
                                })
                        }
                        (Some(crate::executor::RunnerContract::Modern), RunnerCommand::CreateFileInfobase | RunnerCommand::Push | RunnerCommand::Download) => {
                            let arg = |flag| command_args.windows(2)
                                .find(|pair| pair[0] == flag)
                                .and_then(|pair| pair[1].to_str());
                            let expected_output = arg("--output").map(|path| (path, arg("--extension")));
                            compat::modern_result(command, output.status, bytes, config.temporary_release, expected_output)
                        }
                        (Some(crate::executor::RunnerContract::Modern), RunnerCommand::Syntax) => {
                            syntax::classify_syntax(output.status, bytes)
                        }
                        (Some(crate::executor::RunnerContract::Modern), RunnerCommand::Launch) => {
                            compat::classify_launch(output.status, bytes)
                        }
                        (Some(crate::executor::RunnerContract::Modern), RunnerCommand::Version) => {
                            compat::classify_version(output.status, bytes, identity)
                        }
                        _ => classify(command, output.status, bytes, identity),
                    };
                    match classified {
                        Ok(outcome) => {
                            if command == RunnerCommand::Syntax {
                                self.syntax_report =
                                    Some(parse_syntax_report(output.stdout.text.as_bytes())?);
                            }
                            if matches!(command, RunnerCommand::TestYaxunit | RunnerCommand::TestVa)
                                && matches!(
                                    outcome,
                                    CommandOutcome::Succeeded | CommandOutcome::TestFailed
                                )
                            {
                                let (summary, empty) = match modern_summary {
                                    Some(summary) => summary,
                                    None => compat::test_summary(command, output.stdout.text.as_bytes())?,
                                };
                                self.test_summary = summary;
                                self.confirmed_empty_selection = empty;
                            }
                            self.publish_result(
                                &diagnostic_step,
                                command,
                                &diagnostic_argv,
                                Some(outcome),
                                None,
                            )?;
                            match outcome {
                                CommandOutcome::TestFailed => self.store.with(|store| {
                                    store.record_attempt_warning(
                                        &diagnostic_step,
                                        "runner.test-failed",
                                        "v8-runner reported test failures",
                                    )
                                })?,
                                CommandOutcome::InfraFailed => {
                                    self.failure_message = runner_failure_message(&output.stdout.text, &self.redactions);
                                    self.store.with(|store| {
                                    store.record_attempt_error(
                                        &diagnostic_step,
                                        "runner.infra-failed",
                                        self.failure_message.as_deref().unwrap_or("v8-runner reported an infrastructure failure"),
                                    )
                                    })?;
                                }
                                CommandOutcome::Cancelled => self.store.with(|store| {
                                    store.record_attempt_error(
                                        &diagnostic_step,
                                        "runner.cancelled",
                                        "v8-runner reported cancellation",
                                    )
                                })?,
                                CommandOutcome::Succeeded => {}
                            }
                            Ok(outcome)
                        }
                        Err(error) => {
                            let message = if matches!(command, RunnerCommand::TestYaxunit | RunnerCommand::TestVa)
                                && matches!(output.status, crate::process::ProcessStatus::Exited(code) if code != 0)
                                && output.stdout.text.trim().is_empty()
                            {
                                bounded_failure_message(&output.stderr.text, &self.redactions)
                            } else {
                                None
                            }.unwrap_or_else(|| self.redactions.redact(&error.to_string()));
                            self.failure_message = Some(message.clone());
                            self.publish_result(
                                &diagnostic_step,
                                command,
                                &diagnostic_argv,
                                None,
                                Some(&message),
                            )?;
                            self.store.with(|store| {
                                store.record_attempt_error(
                                    &diagnostic_step,
                                    "runner.contract",
                                    &message,
                                )
                            })?;
                            Err(RunnerClientError::Unsupported(error))
                        }
                    }
                })();
                if let (Some(path), Some(bytes)) = (preserve_output, preserved) {
                    if let Some(parent) = path.parent() {
                        fs::create_dir_all(parent).map_err(RunnerClientError::Io)?;
                    }
                    fs::write(path, bytes).map_err(RunnerClientError::Io)?;
                }
                handled
            }
            Err(error) => {
                if matches!(
                    &error,
                    ExecutorError::CleanupAfterFailure { .. }
                        | ExecutorError::CleanupUncertain { .. }
                        | ExecutorError::ContainerStillPresent { .. }
                        | ExecutorError::ContainerOwnershipMismatch { .. }
                        | ExecutorError::Process(ProcessError::Shutdown { .. })
                ) {
                    self.resources_quiescent = false;
                }
                self.publish(&diagnostic_step, "v8-runner.json", b"")?;
                self.publish(&diagnostic_step, "stdout.log", b"")?;
                self.publish(&diagnostic_step, "stderr.log", b"")?;
                let outcome = match &error {
                    ExecutorError::Process(ProcessError::Cancelled) => CommandOutcome::Cancelled,
                    _ => CommandOutcome::InfraFailed,
                };
                let message = self.redactions.redact(&error.to_string());
                self.failure_message = Some(message.clone());
                self.publish_result(
                    &diagnostic_step,
                    command,
                    &diagnostic_argv,
                    Some(outcome),
                    Some(&message),
                )?;
                self.store.with(|store| {
                    store.record_attempt_error(
                        &diagnostic_step,
                        if self.resources_quiescent {
                            "runner.process"
                        } else {
                            "runner.cleanup-uncertain"
                        },
                        &message,
                    )
                })?;
                Ok(outcome)
            }
        }
    }

    fn read_retained_junit(&self, root: &Path, stdout: &str) -> std::io::Result<Vec<u8>> {
        let invalid = || std::io::Error::other("runner JUnit path does not identify a report in this attempt");
        let receipt: envelope::ModernEnvelope<envelope::TestData> = serde_json::from_str(stdout)?;
        if receipt.command != "test" {
            return Err(invalid());
        }
        let report = receipt.data.retained_paths
            .as_ref()
            .and_then(|paths| paths.get("junit_xml"))
            .and_then(serde_json::Value::as_str)
            .ok_or_else(invalid)?;
        let mapped = self.executor.map_path(root).map_err(std::io::Error::other)?;
        let relative = retained_report_path(mapped.as_str(), report).ok_or_else(invalid)?;
        read_confined_junit(root, Path::new(&relative))
    }

    pub(crate) async fn import_external_logs(
        &mut self,
        operation: &str,
        directory: &Path,
        reported_log: Option<&Path>,
    ) -> Result<(), RunnerClientError> {
        let Some(log_context) = self.log.clone() else {
            return Ok(());
        };
        let log = log_context.stage;
        let stage = StepId::new(log_context.stage_id);
        let operation_root = directory.parent().unwrap_or(directory);
        let operation_dir = match self
            .store
            .with(|store| store.open_managed_dir(operation_root))
        {
            Ok(dir) => dir,
            Err(error) => {
                log.message(
                    "ЛОГ-ФАЙЛ",
                    format!("{operation}: каталог логов недоступен: {error}"),
                )
                .await
                .map_err(|error| RunnerClientError::ExternalLog(error.to_string()))?;
                return Ok(());
            }
        };
        let mut sources = ["runner.log", "enterprise.out.log", "enterprise.err.log"]
            .into_iter()
            .map(|name| (name.to_owned(), directory.join(name)))
            .collect::<Vec<_>>();
        sources.extend([
            (
                "platform.out.log".to_owned(),
                operation_root.join("platform.out.log"),
            ),
            (
                "platform.stderr.log".to_owned(),
                operation_root.join("platform.stderr.log"),
            ),
            (
                "logs/mcp/actions.log".to_owned(),
                operation_root.join("logs/mcp/actions.log"),
            ),
            (
                "edt/.metadata/.log".to_owned(),
                operation_root.join("edt-build-workspace/.metadata/.log"),
            ),
            (
                "edt/.metadata/.bak_0.log".to_owned(),
                operation_root.join("edt-build-workspace/.metadata/.bak_0.log"),
            ),
            (
                "edt/.metadata/1cedtcli.log".to_owned(),
                operation_root.join("edt-build-workspace/.metadata/1cedtcli.log"),
            ),
            (
                "edt/.metadata/1cedtcli-shutdown-hook.log".to_owned(),
                operation_root.join("edt-build-workspace/.metadata/1cedtcli-shutdown-hook.log"),
            ),
        ]);
        if let Some(reported) = reported_log {
            let mapped = self.executor.map_path(operation_root)?;
            let relative = if reported.has_root() {
                reported.strip_prefix(Path::new(mapped.as_str())).ok()
            } else {
                Some(reported)
            };
            if let Some(relative) = relative.filter(|path| {
                !path.as_os_str().is_empty()
                    && path
                        .components()
                        .all(|part| matches!(part, std::path::Component::Normal(_)))
            }) {
                let path = operation_root.join(relative);
                if !sources.iter().any(|(_, existing)| existing == &path) {
                    sources.push((relative.to_string_lossy().into_owned(), path));
                }
            } else {
                log.message(
                    "ЛОГ-ФАЙЛ",
                    format!("{operation}: отклонён путь платформенного лога вне каталога операции"),
                )
                .await
                .map_err(|error| RunnerClientError::ExternalLog(error.to_string()))?;
            }
        }
        for log_directory in ["logs/platform", "private/runner-work/logs/platform"] {
            let Ok(()) = validate_external_log_chain(operation_root, Path::new(log_directory)) else {
                continue;
            };
            let Ok(entries) = operation_dir.open_dir(log_directory).and_then(|dir| dir.entries()) else {
                continue;
            };
            let mut entries = entries.filter_map(Result::ok).collect::<Vec<_>>();
            entries.sort_by_key(|entry| entry.file_name());
            for entry in entries {
                let name = entry.file_name();
                if Path::new(&name)
                    .extension()
                    .and_then(|value| value.to_str())
                    == Some("log")
                {
                    let path = operation_root.join(log_directory).join(&name);
                    if !sources.iter().any(|(_, existing)| existing == &path) {
                        sources.push((format!("{log_directory}/{}", name.to_string_lossy()), path));
                    }
                }
            }
        }
        for (name, path) in sources {
            let relative = match path.strip_prefix(operation_root) {
                Ok(relative) => relative,
                Err(_) => continue,
            };
            if let Err(error) = validate_external_log_chain(operation_root, relative) {
                if error.kind() == std::io::ErrorKind::NotFound {
                    continue;
                }
                log.message(
                    "ЛОГ-ФАЙЛ",
                    format!("{operation}: отклонён небезопасный {name}: {error}"),
                )
                .await
                .map_err(|error| RunnerClientError::ExternalLog(error.to_string()))?;
                continue;
            }
            let mut file = match open_external_log_nofollow(&operation_dir, relative) {
                Ok(file) => file,
                Err(error) if error.kind() == std::io::ErrorKind::NotFound => continue,
                Err(error) => {
                    log.message(
                        "ЛОГ-ФАЙЛ",
                        format!("{operation}: ошибка открытия {name}: {error}"),
                    )
                    .await
                    .map_err(|error| RunnerClientError::ExternalLog(error.to_string()))?;
                    continue;
                }
            };
            let length = file.metadata().map_err(RunnerClientError::Io)?.len();
            if length == 0 {
                continue;
            }
            let mut hasher = sha2::Sha256::new();
            // This buffer lives across `.await` points below and therefore becomes
            // part of the async future. Heap allocation keeps the composed pipeline
            // future small enough for the default Windows main-thread stack.
            let mut buffer = vec![0_u8; 64 * 1024];
            let mut binary = false;
            let mut remaining = length;
            while remaining > 0 {
                let limit = usize::try_from(remaining.min(buffer.len() as u64)).unwrap();
                let count = file
                    .read(&mut buffer[..limit])
                    .map_err(RunnerClientError::Io)?;
                if count == 0 {
                    return Err(RunnerClientError::ExternalLog(format!(
                        "{name} изменился во время чтения снимка"
                    )));
                }
                remaining -= count as u64;
                if buffer[..count].contains(&0) {
                    log.message(
                        "ЛОГ-ФАЙЛ",
                        format!("{operation}: пропущен нетекстовый {name}"),
                    )
                    .await
                    .map_err(|error| RunnerClientError::ExternalLog(error.to_string()))?;
                    binary = true;
                    break;
                }
                hasher.update(&buffer[..count]);
            }
            if binary {
                continue;
            }
            let hash = format!("{:x}", hasher.finalize());
            let identity = format!(
                "{operation}:{:x}:{name}:{hash}",
                sha2::Sha256::digest(path.to_string_lossy().as_bytes())
            );
            let offset = self
                .store
                .with(|store| store.external_log_import_offset(&identity))
                .min(length);
            if offset == length {
                continue;
            }
            file.seek(SeekFrom::Start(offset))
                .map_err(RunnerClientError::Io)?;
            log.flush()
                .await
                .map_err(|error| RunnerClientError::ExternalLog(error.to_string()))?;
            self.store.with(|store| {
                store.prepare_external_log_import(&stage, identity.clone(), length)
            })?;
            let imported = async {
                let time_zone = if name.starts_with("logs/mcp/") || name.starts_with("edt/") {
                    "; время записей=UTC"
                } else {
                    ""
                };
                log.message(
                    "ЛОГ-ФАЙЛ",
                    format!(
                        "Начало: {name}; операция={operation}; размер={}{time_zone}",
                        format_log_size(length)
                    ),
                )
                .await
                .map_err(|error| RunnerClientError::ExternalLog(error.to_string()))?;
                let is_small_platform_log =
                    name.starts_with("logs/platform/") && length <= 1024 * 1024;
                if is_small_platform_log {
                    let expected = length - offset;
                    let mut bytes = Vec::with_capacity(expected as usize);
                    (&mut file)
                        .take(expected)
                        .read_to_end(&mut bytes)
                        .map_err(RunnerClientError::Io)?;
                    if bytes.len() as u64 != expected {
                        return Err(RunnerClientError::ExternalLog(format!(
                            "{name} изменился во время импорта снимка"
                        )));
                    }
                    log.log_file_content(&without_empty_stream_sections(&bytes))
                        .await
                        .map_err(|error| RunnerClientError::ExternalLog(error.to_string()))?;
                } else {
                    let mut remaining = length - offset;
                    while remaining > 0 {
                        let limit = usize::try_from(remaining.min(buffer.len() as u64)).unwrap();
                        let count = file
                            .read(&mut buffer[..limit])
                            .map_err(RunnerClientError::Io)?;
                        if count == 0 {
                            return Err(RunnerClientError::ExternalLog(format!(
                                "{name} изменился во время импорта снимка"
                            )));
                        }
                        remaining -= count as u64;
                        log.log_file_content(&buffer[..count])
                            .await
                            .map_err(|error| RunnerClientError::ExternalLog(error.to_string()))?;
                    }
                }
                let mut verification = open_external_log_nofollow(&operation_dir, relative)
                    .map_err(RunnerClientError::Io)?;
                let mut verification_hasher = sha2::Sha256::new();
                let mut remaining = length;
                while remaining > 0 {
                    let limit = usize::try_from(remaining.min(buffer.len() as u64)).unwrap();
                    let count = verification
                        .read(&mut buffer[..limit])
                        .map_err(RunnerClientError::Io)?;
                    if count == 0 {
                        return Err(RunnerClientError::ExternalLog(format!(
                            "{name} изменился до проверки импортированного снимка"
                        )));
                    }
                    remaining -= count as u64;
                    verification_hasher.update(&buffer[..count]);
                }
                if format!("{:x}", verification_hasher.finalize()) != hash {
                    return Err(RunnerClientError::ExternalLog(format!(
                        "{name} изменился во время импорта; диапазон не подтверждён"
                    )));
                }
                log.message("ЛОГ-ФАЙЛ", format!("Конец: {name}"))
                    .await
                    .map_err(|error| RunnerClientError::ExternalLog(error.to_string()))?;
                log.flush()
                    .await
                    .map_err(|error| RunnerClientError::ExternalLog(error.to_string()))
            }
            .await;
            if let Err(error) = imported {
                let _ = log.flush().await;
                self.store
                    .with(|store| store.abort_external_log_import(&identity))?;
                return Err(error);
            }
            self.store
                .with(|store| store.commit_external_log_import(&identity))?;
        }
        Ok(())
    }

    fn publish_effective_connection(
        &mut self,
        step: &str,
        config: &Path,
    ) -> Result<(), RunnerClientError> {
        let local = config.with_file_name("v8project.local.yaml");
        let value: serde_yaml::Value =
            serde_yaml::from_slice(&fs::read(local).map_err(RunnerClientError::Io)?)?;
        let infobase = value
            .get("infobases")
            .and_then(|bases| bases.get("origin"))
            .and_then(serde_yaml::Value::as_mapping);
        let connection = infobase
            .and_then(|mapping| mapping.get("connection"))
            .and_then(serde_yaml::Value::as_str)
            .unwrap_or_default();
        let user = infobase
            .and_then(|mapping| mapping.get("user"))
            .and_then(serde_yaml::Value::as_str)
            .unwrap_or_default();
        let password_present = infobase.is_some_and(|mapping| {
            mapping.contains_key(serde_yaml::Value::String("password".to_owned()))
        });
        let bytes = serde_json::to_vec(&serde_json::json!({
            "connection": self.redactions.redact(connection),
            "user": self.redactions.redact(user),
            "password_present": password_present,
        }))?;
        self.publish(step, "effective-connection.json", &bytes)
    }

    fn publish_result(
        &mut self,
        step: &str,
        command: RunnerCommand,
        argv: &[String],
        outcome: Option<CommandOutcome>,
        error: Option<&str>,
    ) -> Result<(), RunnerClientError> {
        let identity = self.executor.identity();
        let bytes = serde_json::to_vec_pretty(&ResultDiagnostic {
            command: command.envelope_name(),
            argv,
            outcome,
            error,
            runner_identity: RunnerIdentityDiagnostic {
                executable: identity.executable.clone(),
                image_id: identity.image_id.clone(),
                version: identity.version.to_string(),
            },
        })?;
        self.publish(step, "result.json", &bytes)
    }

    fn publish(&mut self, step: &str, name: &str, bytes: &[u8]) -> Result<(), RunnerClientError> {
        let staged_dir = self
            .store
            .root()
            .join("staging/runner")
            .join(Uuid::new_v4().to_string());
        fs::create_dir_all(&staged_dir).map_err(RunnerClientError::Io)?;
        let staged = staged_dir.join(name);
        fs::write(&staged, bytes).map_err(RunnerClientError::Io)?;
        let destination = ArtifactDestination::new(Path::new("steps").join(step).join(name))?;
        self.store
            .with(|store| store.publish_artifact(&staged, &destination))?;
        Ok(())
    }
}

fn format_log_size(bytes: u64) -> String {
    const KIB: u64 = 1024;
    const MIB: u64 = 1024 * KIB;
    if bytes < KIB {
        return format!("{bytes} байт");
    }
    let (value, unit) = if bytes < MIB {
        (bytes as f64 / KIB as f64, "КиБ")
    } else {
        (bytes as f64 / MIB as f64, "МиБ")
    };
    format!("{value:.1} {unit}").replace('.', ",")
}

fn without_empty_stream_sections(bytes: &[u8]) -> Vec<u8> {
    let lines = bytes
        .split_inclusive(|byte| *byte == b'\n')
        .collect::<Vec<_>>();
    let mut result = Vec::with_capacity(bytes.len());
    let mut index = 0;
    while index < lines.len() {
        let line = lines[index];
        let label = line.strip_suffix(b"\n").unwrap_or(line);
        let label = label.strip_suffix(b"\r").unwrap_or(label);
        let is_stream = matches!(label, b"stdout:" | b"stderr:");
        let next_is_blank = lines
            .get(index + 1)
            .is_none_or(|next| next.iter().all(|byte| byte.is_ascii_whitespace()));
        if is_stream && next_is_blank {
            index += 2;
            continue;
        }
        result.extend_from_slice(line);
        index += 1;
    }
    result
}

impl RunnerCommand {
    fn argv(self) -> &'static [&'static str] {
        match self {
            Self::Version => &["version"],
            Self::CreateFileInfobase => &["infobase", "create"],
            Self::Push => &["push"],
            Self::Launch => &["launch"],
            Self::TestYaxunit => &["test", "--no-push", "yaxunit", "--junit-output"],
            Self::TestVa => &["test", "--no-push", "va"],
            Self::Make => &["make"],
            Self::Download => &["download"],
            Self::Syntax => &["syntax"],
        }
    }
}

#[derive(Serialize)]
struct ResultDiagnostic<'a> {
    command: &'static str,
    argv: &'a [String],
    outcome: Option<CommandOutcome>,
    #[serde(skip_serializing_if = "Option::is_none")]
    error: Option<&'a str>,
    runner_identity: RunnerIdentityDiagnostic,
}

#[derive(Serialize)]
struct RunnerIdentityDiagnostic {
    executable: Option<PathBuf>,
    image_id: Option<String>,
    version: String,
}

pub(crate) fn validate_external_log_chain(root: &Path, relative: &Path) -> std::io::Result<()> {
    if relative.is_absolute()
        || relative
            .components()
            .any(|component| !matches!(component, std::path::Component::Normal(_)))
    {
        return Err(std::io::Error::other("unsafe relative log path"));
    }
    let mut current = root.to_path_buf();
    for component in relative.components() {
        current.push(component.as_os_str());
        let metadata = fs::symlink_metadata(&current)?;
        if metadata.file_type().is_symlink() || external_windows_reparse(&metadata) {
            return Err(std::io::Error::other("linked log path is rejected"));
        }
    }
    Ok(())
}

pub(crate) fn normalize_runner_path(value: &str) -> String {
    let value = value.replace('\\', "/");
    if let Some(unc) = value.strip_prefix("//?/UNC/") {
        format!("//{unc}")
    } else {
        value.strip_prefix("//?/").unwrap_or(&value).to_owned()
    }
}

fn retained_report_path(root: &str, report: &str) -> Option<String> {
    let root = normalize_runner_path(root);
    let report = normalize_runner_path(report);
    let relative = report.strip_prefix(root.trim_end_matches('/'))?.strip_prefix('/')?;
    let mut parts = relative.split('/');
    if parts.next() != Some("temp") || parts.any(|part| matches!(part, "" | "." | "..") || part.contains(':')) {
        return None;
    }
    relative.ends_with("/report.xml").then(|| relative.to_owned())
}

fn read_confined_junit(root: &Path, relative: &Path) -> std::io::Result<Vec<u8>> {
    const LIMIT: usize = 32 * 1024 * 1024;
    let invalid = || std::io::Error::other("runner JUnit path does not identify a report in this attempt");
    let mut components = relative.components().peekable();
    let parent = root.parent().ok_or_else(invalid)?;
    let root_name = root.file_name().ok_or_else(invalid)?;
    let mut directory = Dir::open_ambient_dir(parent, cap_std::ambient_authority())?
        .open_dir_nofollow(root_name)?;
    while let Some(component) = components.next() {
        let std::path::Component::Normal(name) = component else { return Err(invalid()); };
        if components.peek().is_none() {
            let file = open_external_log_nofollow(&directory, Path::new(name))?;
            let mut bytes = Vec::new();
            file.take(LIMIT as u64 + 1).read_to_end(&mut bytes)?;
            if bytes.is_empty() || bytes.len() > LIMIT {
                return Err(invalid());
            }
            return Ok(bytes);
        }
        directory = directory.open_dir_nofollow(name)?;
    }
    Err(invalid())
}

pub(crate) fn open_external_log_nofollow(dir: &Dir, path: &Path) -> std::io::Result<fs::File> {
    let mut options = CapOpenOptions::new();
    options.read(true).follow(FollowSymlinks::No);
    let file = dir.open_with(path, &options)?.into_std();
    if !file.metadata()?.is_file() || external_file_has_multiple_links(&file)? {
        return Err(std::io::Error::other("external log is not a regular file"));
    }
    Ok(file)
}

#[cfg(unix)]
fn external_file_has_multiple_links(file: &fs::File) -> std::io::Result<bool> {
    use std::os::unix::fs::MetadataExt;
    Ok(file.metadata()?.nlink() > 1)
}

#[cfg(windows)]
fn external_file_has_multiple_links(file: &fs::File) -> std::io::Result<bool> {
    use std::mem::zeroed;
    use std::os::windows::io::AsRawHandle;
    use windows_sys::Win32::Foundation::HANDLE;
    use windows_sys::Win32::Storage::FileSystem::{
        BY_HANDLE_FILE_INFORMATION, GetFileInformationByHandle,
    };
    let mut information: BY_HANDLE_FILE_INFORMATION = unsafe { zeroed() };
    let success =
        unsafe { GetFileInformationByHandle(file.as_raw_handle() as HANDLE, &mut information) };
    if success == 0 {
        return Err(std::io::Error::last_os_error());
    }
    Ok(information.nNumberOfLinks > 1)
}

#[cfg(not(windows))]
pub(crate) fn external_windows_reparse(_metadata: &fs::Metadata) -> bool {
    false
}

#[cfg(windows)]
pub(crate) fn external_windows_reparse(metadata: &fs::Metadata) -> bool {
    use std::os::windows::fs::MetadataExt;
    use windows_sys::Win32::Storage::FileSystem::FILE_ATTRIBUTE_REPARSE_POINT;
    metadata.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0
}

pub(crate) fn runner_failure_message(stdout: &str, redactions: &RedactionSet) -> Option<String> {
    let reply: serde_json::Value = serde_json::from_str(stdout).ok()?;
    if reply.get("ok").and_then(serde_json::Value::as_bool) != Some(false) {
        return None;
    }
    ["/error/message", "/data/message", "/data/execution/errors/0/message"].into_iter()
        .filter_map(|path| reply.pointer(path).and_then(serde_json::Value::as_str))
        .find_map(|message| bounded_failure_message(message, redactions))
}

fn bounded_failure_message(message: &str, redactions: &RedactionSet) -> Option<String> {
    let message = redactions.redact(message);
    let message = message.trim();
    if message.is_empty() {
        return None;
    }
    let mut chars = message.chars();
    let mut bounded: String = chars.by_ref().take(4096).collect();
    if chars.next().is_some() {
        bounded.push('…');
    }
    Some(bounded)
}

#[derive(Debug, Error)]
pub enum RunnerClientError {
    #[error("{0}")]
    ReportedFailure(String),
    #[error(transparent)]
    Unsupported(#[from] UnsupportedContract),
    #[error(transparent)]
    Executor(#[from] ExecutorError),
    #[error(transparent)]
    Store(#[from] RunStoreError),
    #[error("effective config path has no parent")]
    InvalidEffectiveConfig,
    #[error("runner diagnostic I/O failed: {0}")]
    Io(std::io::Error),
    #[error("external log import failed: {0}")]
    ExternalLog(String),
    #[error("effective config YAML failed: {0}")]
    Yaml(#[from] serde_yaml::Error),
    #[error("runner result serialization failed: {0}")]
    Json(#[from] serde_json::Error),
}

#[cfg(test)]
mod readability_tests {
    #[test]
    fn runner_failure_uses_structured_message_and_ignores_success_or_invalid_json() {
        let failure = |stdout: &str| super::runner_failure_message(stdout, &Default::default());
        assert_eq!(failure(r#"{"ok":false,"error":{"message":"missing tools.va.epf_path"},"data":{"message":"fallback"}}"#).as_deref(), Some("missing tools.va.epf_path"));
        assert_eq!(failure(r#"{"ok":false,"data":{"message":"provider failed"}}"#).as_deref(), Some("provider failed"));
        assert!(failure(r#"{"ok":true,"data":{"message":"success"}}"#).is_none());
        assert!(failure("not json").is_none());
        let text = serde_json::json!({"ok":false,"error":{"message":format!("private-token {}", "😀".repeat(70000))}}).to_string();
        let secrets = crate::config::RedactionSet::from_secrets([crate::config::SecretString::new("private-token")]);
        let short = super::runner_failure_message(&text, &secrets).unwrap();
        assert!(!short.contains("private-token"));
        assert!(short.encode_utf16().count() < 10000);
        assert!(short.ends_with('…'));
        let padded = crate::config::RedactionSet::from_secrets([crate::config::SecretString::new("token ")]);
        let text = r#"{"ok":false,"error":{"message":"provider refused token "}}"#;
        assert!(!super::runner_failure_message(text, &padded).unwrap().contains("token"));
    }

    #[test]
    fn retained_junit_uses_only_the_current_runner_work_path() {
        use super::retained_report_path as relative;
        assert_eq!(
            relative("/v8-ci-run/private/run", "/v8-ci-run/private/run/temp/id/runs/attempt/report.xml").as_deref(),
            Some("temp/id/runs/attempt/report.xml")
        );
        assert_eq!(
            relative(r"\\?\C:\Project\work", r"C:\Project\work\temp\id\runs\attempt\report.xml").as_deref(),
            Some("temp/id/runs/attempt/report.xml")
        );
        for path in [
            "/v8-ci-run/private/run2/temp/report.xml",
            "/v8-ci-run/private/run/temp/../report.xml",
            "/v8-ci-run/private/run/temp/attempt/report.xml:stream",
            "/v8-ci-run/private/run/temp//report.xml",
        ] {
            assert!(relative("/v8-ci-run/private/run", path).is_none(), "{path}");
        }
    }

    #[test]
    fn platform_log_hides_only_empty_stdout_and_stderr_sections() {
        let input = b"action: edt_export\nstdout:\n\nstderr:\n\nexit-code: 0\nstdout:\nreal output\nstderr:\nreal error\n";

        assert_eq!(
            super::without_empty_stream_sections(input),
            b"action: edt_export\nexit-code: 0\nstdout:\nreal output\nstderr:\nreal error\n"
        );
    }
}
