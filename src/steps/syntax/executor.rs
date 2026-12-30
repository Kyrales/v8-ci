use super::{SyntaxExceptionSet, SyntaxVerdict, render_junit};
use crate::config::{RedactionSet, SyntaxConfig};
use crate::executor::ExecutorContext;
use crate::infobase::{InfobaseError, InfobaseProvider, PreparedInfobase};
use crate::process::ProcessLogContext;
use crate::run_store::{ArtifactDestination, ArtifactMetadata, RunStoreAccess};
use crate::runner::{
    AssignedCredentials, AssignedDbms, CommandOutcome, EffectiveConfigBuilder, RunnerClient,
    TestSummary, enrich_redacted_syntax_report,
};
use crate::scheduler::{FailureReason, StepExecutionOutcome};
use std::path::{Component, Path, PathBuf};
use std::time::Duration;
use tokio_util::sync::CancellationToken;

pub struct SyntaxRequest<'a> {
    pub id: &'a str,
    pub attempt: u32,
    pub prepared: &'a PreparedInfobase,
    pub primary_config: PathBuf,
    pub credentials: Option<AssignedCredentials>,
    pub dbms: Option<AssignedDbms>,
    pub options: &'a SyntaxConfig,
}

pub struct SyntaxResult {
    pub outcome: StepExecutionOutcome,
    pub failure: Option<FailureReason>,
    pub artifacts: Vec<ArtifactMetadata>,
    pub materialized: Option<PreparedInfobase>,
    pub summary: Option<TestSummary>,
    pub resources_quiescent: bool,
}

pub struct SyntaxStepExecutor<'p, 'e, 'c> {
    provider: &'p dyn InfobaseProvider,
    executor: &'e ExecutorContext<'c>,
    redactions: RedactionSet,
    timeout: Duration,
    log: Option<ProcessLogContext>,
}

impl<'p, 'e, 'c> SyntaxStepExecutor<'p, 'e, 'c> {
    pub fn new(
        provider: &'p dyn InfobaseProvider,
        executor: &'e ExecutorContext<'c>,
        redactions: RedactionSet,
    ) -> Self {
        Self {
            provider,
            executor,
            redactions,
            timeout: Duration::from_secs(1200),
            log: None,
        }
    }

    pub fn with_timeout(mut self, timeout: Duration) -> Self {
        self.timeout = timeout;
        self
    }
    pub fn with_log(mut self, log: ProcessLogContext) -> Self {
        self.log = Some(log);
        self
    }

    pub async fn execute_with_store_access(
        &self,
        store: &mut RunStoreAccess<'_>,
        request: SyntaxRequest<'_>,
        cancellation: CancellationToken,
    ) -> SyntaxResult {
        let mut result = SyntaxResult {
            outcome: StepExecutionOutcome::InfraFailed,
            failure: None,
            artifacts: Vec::new(),
            materialized: None,
            summary: None,
            resources_quiescent: true,
        };
        let execution = self
            .execute_inner(store, request, cancellation, &mut result)
            .await;
        if let Err(message) = execution {
            result.outcome = StepExecutionOutcome::InfraFailed;
            result.failure = Some(FailureReason::new(
                "syntax.execution",
                self.redactions.redact(&message),
            ));
        }
        result
    }

    async fn execute_inner(
        &self,
        store: &mut RunStoreAccess<'_>,
        request: SyntaxRequest<'_>,
        cancellation: CancellationToken,
        result: &mut SyntaxResult,
    ) -> Result<(), String> {
        if !matches!(request.id, "syntax" | "v8.syntax") || request.attempt == 0 {
            return Err("invalid syntax attempt identity".into());
        }
        // Runtime inputs must come from the validated frozen config, never from
        // the mutable project exception file after a run has started.
        if request.options.exception_file.is_some() && request.options.exception_bytes().is_none() {
            return Err("syntax exceptions were not frozen before execution".into());
        }
        if cancellation.is_cancelled() {
            result.outcome = StepExecutionOutcome::Cancelled;
            return Ok(());
        }
        let identity = format!("{}/attempt-{}", request.id, request.attempt);
        let attempt_root = store.root().join("steps").join(&identity);
        std::fs::create_dir_all(&attempt_root).map_err(|e| e.to_string())?;
        let materialized = match self
            .provider
            .materialize_for_test_shared(store, request.prepared, &identity, cancellation.clone())
            .await
        {
            Ok(base) => base,
            Err(InfobaseError::Cancelled) => {
                result.outcome = StepExecutionOutcome::Cancelled;
                return Ok(());
            }
            Err(e) => {
                if let Some(reason) = crate::steps::infobase_corruption_reason(
                    &e,
                    ", the syntax check was not started.",
                    &self.redactions,
                ) {
                    result.failure = Some(reason);
                    return Ok(());
                }
                return Err(e.to_string());
            }
        };
        result.materialized = Some(materialized);
        let assigned =
            crate::steps::test::assignment(result.materialized.as_ref().unwrap(), request.dbms)?;
        let mut builder =
            EffectiveConfigBuilder::for_step(&request.primary_config, &attempt_root, assigned)
                .for_syntax();
        if let Some(platform) = &request.options.frozen_platform {
            builder = builder.with_frozen_layers(std::sync::Arc::new(
                crate::runner::FrozenProjectLayers {
                    primary: request.primary_config.to_path_buf(),
                    primary_yaml: serde_yaml::to_string(platform)
                        .map_err(|e| e.to_string())?
                        .into_bytes(),
                    local_yaml: None,
                },
            ));
        }
        builder = match request.credentials {
            Some(credentials) => builder.with_credentials(credentials),
            None => builder.without_credentials(),
        };
        let config = builder.build(self.executor).map_err(|e| e.to_string())?;
        let (invocation, quiescent) = {
            let mut runner = RunnerClient::with_store_access(
                self.executor,
                store.reborrow(),
                self.redactions.clone(),
            )
            .with_timeout(self.timeout);
            if let Some(log) = &self.log {
                runner = runner.with_log(log.clone());
            }
            let invocation = runner
                .syntax(
                    &identity,
                    config,
                    &request.options.modes,
                    cancellation.clone(),
                )
                .await;
            (invocation, runner.resources_quiescent())
        };
        result.resources_quiescent = quiescent;
        if !quiescent {
            store
                .with(|store| store.mark_consumer_unsafe("v8.syntax"))
                .map_err(|e| e.to_string())?;
        }
        let mut report = None;
        let mut verdict = SyntaxVerdict::ToolFailed;
        let mut failure = None;
        match invocation {
            Ok(mut invocation) => {
                if let Some(raw) = invocation.report.as_mut().filter(|raw| raw.completed) {
                    let enriched = {
                        let log = raw
                            .platform_log_path
                            .as_ref()
                            .ok_or("syntax platform log is missing".to_string())
                            .and_then(|path| self.read_log(&attempt_root, path));
                        log.and_then(|text| {
                            enrich_redacted_syntax_report(raw, &text, &self.redactions)
                                .map_err(|e| e.to_string())?;
                            self.publish(
                                store,
                                &format!(
                                    "results/diagnostics/syntax/attempt-{}/platform.log",
                                    request.attempt
                                ),
                                self.redactions.redact(&text).as_bytes(),
                            )
                            .map(|artifact| result.artifacts.push(artifact))
                        })
                    };
                    match enriched {
                        Ok(())
                            if quiescent
                                && matches!(
                                    invocation.outcome,
                                    CommandOutcome::Succeeded | CommandOutcome::TestFailed
                                ) =>
                        {
                            verdict = if invocation.outcome == CommandOutcome::Succeeded {
                                SyntaxVerdict::Clean
                            } else {
                                SyntaxVerdict::IssuesFound
                            };
                            let text = std::str::from_utf8(
                                request.options.exception_bytes().unwrap_or_default(),
                            )
                            .map_err(|e| e.to_string())?;
                            let mut filtered = SyntaxExceptionSet::parse(text).filter(&raw.issues);
                            for issue in filtered
                                .kept
                                .iter_mut()
                                .chain(&mut filtered.excluded_issues)
                            {
                                issue.object = self.redactions.redact(&issue.object);
                                issue.message = self.redactions.redact(&issue.message);
                                issue.full_text = self.redactions.redact(&issue.full_text);
                                if let Some(context) = &mut issue.context {
                                    *context = self.redactions.redact(context);
                                }
                                if let Some(header) = &mut issue.display_group {
                                    *header = self.redactions.redact(header);
                                }
                            }
                            report = Some(filtered);
                        }
                        Err(message) => failure = Some(message),
                        _ => {}
                    }
                }
                result.outcome = if invocation.outcome == CommandOutcome::Cancelled && quiescent {
                    StepExecutionOutcome::Cancelled
                } else if verdict == SyntaxVerdict::ToolFailed {
                    StepExecutionOutcome::InfraFailed
                } else if report.as_ref().is_some_and(|report| report.errors() > 0) {
                    StepExecutionOutcome::TestFailed
                } else {
                    StepExecutionOutcome::Succeeded
                };
            }
            Err(error) => failure = Some(error.to_string()),
        }
        let errors = report.as_ref().map_or(0, |report| report.errors()) as u32;
        let infra = verdict == SyntaxVerdict::ToolFailed;
        let total = if infra {
            1
        } else {
            report.as_ref().map_or(1, |r| r.original.max(1)) as u32
        };
        let skipped = if infra {
            0
        } else {
            report.as_ref().map_or(0, |r| r.excluded) as u32
        };
        let summary = TestSummary {
            total,
            passed: if infra { 0 } else { total - errors - skipped },
            failed: if infra { 0 } else { errors },
            skipped,
            errors: u32::from(infra),
        };
        let junit = render_junit(report.as_ref(), verdict, failure.as_deref());
        result.artifacts.push(self.publish(
            store,
            &format!("results/tests/syntax/attempt-{}/junit.xml", request.attempt),
            &junit,
        )?);
        let remarks = report.as_ref().map(|report| report.remarks_text());
        if let Some(remarks) = &remarks {
            result.artifacts.push(self.publish(
                store,
                &format!(
                    "results/tests/syntax/attempt-{}/syntax-check.txt",
                    request.attempt
                ),
                remarks.as_bytes(),
            )?);
        }
        let json = serde_json::json!({
            "original": report.as_ref().map(|report| report.original),
            "excluded": report.as_ref().map(|report| report.excluded),
            "remaining": report.as_ref().map(|report| report.kept.len()),
            "issues": report.as_ref().map(|report| &report.kept),
            "remarks": remarks,
            "excluded_issues": report.as_ref().map(|report| &report.excluded_issues),
            "completed": !infra, "resources_quiescent": quiescent,
        });
        result.artifacts.push(self.publish(
            store,
            &format!(
                "results/diagnostics/syntax/attempt-{}/summary.json",
                request.attempt
            ),
            &serde_json::to_vec_pretty(&json).map_err(|e| e.to_string())?,
        )?);
        result.summary = Some(summary);
        if let Some(message) = failure {
            result.failure = Some(FailureReason::new(
                "syntax.result",
                self.redactions.redact(&message),
            ));
        }
        Ok(())
    }

    fn read_log(&self, attempt_root: &Path, reported: &Path) -> Result<String, String> {
        let mapped = self
            .executor
            .map_path(attempt_root)
            .map_err(|e| e.to_string())?;
        let relative = confined_log_relative(Path::new(mapped.as_str()), reported)?;
        let bytes = crate::steps::test::read_nofollow_bounded(
            &attempt_root.join(relative),
            16 * 1024 * 1024,
        )
        .map_err(|e| e.to_string())?;
        String::from_utf8(bytes).map_err(|e| e.to_string())
    }

    fn publish(
        &self,
        store: &mut RunStoreAccess<'_>,
        destination: &str,
        bytes: &[u8],
    ) -> Result<ArtifactMetadata, String> {
        let path = store
            .root()
            .join("staging/syntax-publish")
            .join(uuid::Uuid::new_v4().to_string())
            .join("artifact");
        std::fs::create_dir_all(path.parent().unwrap()).map_err(|e| e.to_string())?;
        std::fs::write(&path, bytes).map_err(|e| e.to_string())?;
        let target = ArtifactDestination::new(destination).map_err(|e| e.to_string())?;
        let result = store
            .with(|store| store.publish_artifact(&path, &target))
            .map_err(|e| e.to_string());
        let _ = std::fs::remove_file(&path);
        let _ = std::fs::remove_dir(path.parent().unwrap());
        result
    }
}

fn confined_log_relative<'a>(mapped: &Path, reported: &'a Path) -> Result<&'a Path, String> {
    // A Linux container path has a root but no Windows drive prefix.
    let relative = if reported.has_root() {
        reported
            .strip_prefix(mapped)
            .map_err(|_| "syntax log is outside private attempt")?
    } else {
        reported
    };
    if relative.as_os_str().is_empty()
        || relative
            .components()
            .any(|part| !matches!(part, Component::Normal(_)))
    {
        return Err("invalid syntax log path".into());
    }
    Ok(relative)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn container_syntax_log_is_confined_on_windows_and_linux() {
        let root = Path::new("/v8-ci-run/steps/syntax/attempt-1");
        let reported = Path::new("/v8-ci-run/steps/syntax/attempt-1/logs/platform/check.log");
        assert_eq!(
            confined_log_relative(root, reported).unwrap(),
            Path::new("logs/platform/check.log")
        );
        for invalid in [
            "/v8-ci-run/steps/syntax/attempt-2/logs/check.log",
            "/v8-ci-run/steps/syntax/attempt-10/logs/check.log",
            "/v8-ci-run/steps/syntax/attempt-1/../check.log",
            "../check.log",
            "/v8-ci-run/steps/syntax/attempt-1",
        ] {
            assert!(
                confined_log_relative(root, Path::new(invalid)).is_err(),
                "{invalid}"
            );
        }
        assert_eq!(
            confined_log_relative(root, Path::new("logs/check.log")).unwrap(),
            Path::new("logs/check.log")
        );
    }
}
