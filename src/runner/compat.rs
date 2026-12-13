use super::TestSummary;
use super::envelope::{
    Envelope, ExecutionStatus, LaunchData, MakeData, PushData, RefusalData, TestData,
    TestErrorKind, VersionData,
};
use crate::executor::{RunnerContract, RunnerIdentity, SUPPORTED_RUNNER_VERSIONS, runner_contract};
use crate::process::ProcessStatus;
use semver::Version;
use serde::de::DeserializeOwned;

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum RunnerCommand {
    Version,
    CreateFileInfobase,
    Push,
    Launch,
    TestYaxunit,
    TestVa,
    Make,
    Download,
    Syntax,
}

pub(crate) fn test_summary(
    command: RunnerCommand,
    bytes: &[u8],
) -> Result<(Option<TestSummary>, bool), UnsupportedContract> {
    let envelope: Envelope<TestData> = parse(bytes, command)?;
    summarize_test(command, envelope.ok, &envelope.data)
}

fn summarize_test(
    command: RunnerCommand,
    ok: bool,
    data: &TestData,
) -> Result<(Option<TestSummary>, bool), UnsupportedContract> {
    let report_summary = data.report
        .as_ref()
        .and_then(|report| report.get("summary"));
    let metrics = data.execution.metrics.as_ref();
    let parsed = report_summary
        .or(metrics)
        .cloned()
        .and_then(|summary| serde_json::from_value::<TestSummary>(summary).ok());
    let selection = data.report
        .as_ref()
        .and_then(|report| report.get("selection"));
    let mut confirmed_empty = false;
    if let Some(selection) = selection {
        let valid_signal = selection.get("version").and_then(|value| value.as_u64()) == Some(1)
            && selection.get("source").and_then(|value| value.as_str()) == Some("vanessa")
            && selection.get("completed").and_then(|value| value.as_bool()) == Some(true)
            && selection
                .get("selected_scenarios")
                .and_then(|value| value.as_u64())
                == Some(0);
        let zero = |summary: TestSummary| {
            summary.total == 0
                && summary.passed == 0
                && summary.failed == 0
                && summary.skipped == 0
                && summary.errors == 0
        };
        let metrics_consistent = metrics.is_none_or(|metrics| {
            !["total", "passed", "failed", "skipped", "errors"]
                .iter()
                .any(|key| metrics.get(*key).is_some())
                || serde_json::from_value::<TestSummary>(metrics.clone()).is_ok_and(zero)
        });
        if command != RunnerCommand::TestVa
            || !valid_signal
            || !parsed.is_some_and(zero)
            || !metrics_consistent
            || !ok
            || !data.ok
            || data.execution.status != ExecutionStatus::Succeeded
            || !data.execution.errors.is_empty()
            || !data.execution.interruptions.is_empty()
        {
            return Err(envelope_error(
                command,
                "invalid or contradictory empty VA selection evidence",
            ));
        }
        confirmed_empty = true;
    }

    Ok((parsed, confirmed_empty))
}

impl RunnerCommand {
    pub(crate) const fn envelope_name(self) -> &'static str {
        match self {
            Self::Version => "version",
            Self::CreateFileInfobase => "infobase create",
            Self::Push => "push",
            Self::Launch => "launch",
            Self::TestYaxunit | Self::TestVa => "test",
            Self::Make => "make",
            Self::Download => "download",
            Self::Syntax => "check",
        }
    }
}

#[derive(Clone, Copy, Debug, Eq, PartialEq, serde::Serialize)]
#[serde(rename_all = "kebab-case")]
pub enum CommandOutcome {
    Succeeded,
    TestFailed,
    InfraFailed,
    Cancelled,
}

#[derive(Debug, thiserror::Error)]
pub enum UnsupportedContract {
    #[error("unsupported v8-runner version {actual}; supported versions: {expected}")]
    Version {
        expected: &'static str,
        actual: Version,
    },
    #[error("malformed v8-runner JSON: {message}")]
    MalformedJson { message: String },
    #[error("unsupported {command} envelope: {message}")]
    Envelope {
        command: &'static str,
        message: String,
    },
    #[error("v8-runner process status disagrees with {command} envelope")]
    ProcessDisagreement {
        command: &'static str,
        status: ProcessStatus,
    },
    #[error("launch external EPF wait is incomplete: {message}")]
    LaunchWait { message: String },
}

pub fn classify(
    command: RunnerCommand,
    process_status: ProcessStatus,
    bytes: &[u8],
    identity: &RunnerIdentity,
) -> Result<CommandOutcome, UnsupportedContract> {
    if runner_contract(&identity.version) != Some(RunnerContract::Legacy) {
        return Err(UnsupportedContract::Version {
            expected: SUPPORTED_RUNNER_VERSIONS,
            actual: identity.version.clone(),
        });
    }
    match command {
        RunnerCommand::Version => classify_version(process_status, bytes, identity),
        RunnerCommand::Launch => classify_launch(process_status, bytes),
        RunnerCommand::Push => classify_push(process_status, bytes),
        RunnerCommand::Make => classify_make(process_status, bytes),
        RunnerCommand::CreateFileInfobase | RunnerCommand::Download => {
            Err(envelope_error(command, "command requires the modern runner"))
        }
        RunnerCommand::Syntax => super::syntax::classify_syntax(process_status, bytes),
        RunnerCommand::TestYaxunit | RunnerCommand::TestVa => {
            classify_test(command, process_status, bytes)
        }
    }
}

pub(crate) fn modern_result(
    command: RunnerCommand,
    status: ProcessStatus,
    bytes: &[u8],
    require_ibcmd: bool,
    expected_output: Option<(&str, Option<&str>)>,
) -> Result<CommandOutcome, UnsupportedContract> {
    let response: super::envelope::ModernEnvelope<serde_json::Value> = serde_json::from_slice(bytes)
        .map_err(|error| envelope_error(command, error.to_string()))?;
    if response.command != command.envelope_name()
        || response.ok != (status == ProcessStatus::Exited(0))
        || response.ok == response.error.is_some()
    {
        return Err(envelope_error(command, "modern command and status fields disagree"));
    }
    if let Some(error) = response.error {
        return Ok(if error.code == "cancelled" {
            CommandOutcome::Cancelled
        } else {
            CommandOutcome::InfraFailed
        });
    }
    let data = response.data;
    if require_ibcmd && data.pointer("/provider/selected").and_then(serde_json::Value::as_str) != Some("ibcmd") {
        return Err(envelope_error(command, "temporary file infobase requires the ibcmd provider"));
    }
    let successful = match command {
        RunnerCommand::CreateFileInfobase | RunnerCommand::Push => {
            data["ok"].as_bool() == Some(true)
                && data["provider_dispatched"].is_boolean()
                && data["steps"].as_array().is_some_and(|steps| {
                    if command == RunnerCommand::Push {
                        steps.iter().all(|step| step["ok"].as_bool() == Some(true))
                            && (!require_ibcmd || (
                                data["provider_dispatched"].as_bool() == Some(true)
                                && steps.iter().any(|step| step["applied"].as_bool() == Some(true))
                            ))
                    } else {
                        data["provider_dispatched"].as_bool() == Some(true)
                            && steps.iter().any(|step| {
                                step["target"].as_str() == Some("infobase")
                                    && step["action"].as_str() == Some("create")
                                    && step["status"].as_str() == Some("ok")
                            })
                            && steps.iter().all(|step| matches!(step["status"].as_str(), Some("ok" | "skipped")))
                    }
                })
        }
        RunnerCommand::Download => {
            data["published"].as_bool() == Some(true)
                && data.pointer("/execution/status").and_then(serde_json::Value::as_str) == Some("succeeded")
                && expected_output.zip(data["output"].as_str()).is_some_and(|((expected, extension), actual)| {
                    super::normalize_runner_path(actual) == super::normalize_runner_path(expected)
                        && expected.rsplit_once('.').is_some_and(|(_, ext)| {
                            data["artifact_kind"].as_str() == Some(ext)
                                && match (ext, data["subject"]["kind"].as_str(), extension) {
                                    ("cf", Some("main"), None) => true,
                                    ("cfe", Some("extension"), Some(name)) => data["subject"]["name"].as_str() == Some(name),
                                    _ => false,
                                }
                        })
                })
        }
        _ => false,
    };
    if successful {
        Ok(CommandOutcome::Succeeded)
    } else {
        Err(envelope_error(command, "modern command did not complete its operation"))
    }
}

pub(crate) fn modern_test(
    command: RunnerCommand,
    status: ProcessStatus,
    bytes: &[u8],
) -> Result<(CommandOutcome, Option<TestSummary>, bool), UnsupportedContract> {
    let response: super::envelope::ModernEnvelope<serde_json::Value> = serde_json::from_slice(bytes)
        .map_err(|error| envelope_error(command, error.to_string()))?;
    if response.command != command.envelope_name()
        || response.ok != (status == ProcessStatus::Exited(0))
        || response.ok == response.error.is_some()
    {
        return Err(envelope_error(command, "modern test command and status fields disagree"));
    }
    if let Some(error) = &response.error {
        if error.code.is_empty() || error.kind.is_empty() || error.message.is_empty() {
            return Err(envelope_error(command, "modern runner error is incomplete"));
        }
        if response.data.get("execution").is_none() {
            let outcome = if error.code == "cancelled" {
                CommandOutcome::Cancelled
            } else {
                CommandOutcome::InfraFailed
            };
            return Ok((outcome, None, false));
        }
    }
    let test: TestData = serde_json::from_value(response.data)
        .map_err(|error| envelope_error(command, error.to_string()))?;
    if response.ok != test.ok {
        return Err(envelope_error(command, "modern test execution status disagrees"));
    }
    let outcome = match test.execution.status {
        ExecutionStatus::Succeeded if test.ok && test.error_kind.is_none() => CommandOutcome::Succeeded,
        ExecutionStatus::Cancelled if !test.ok => CommandOutcome::Cancelled,
        ExecutionStatus::Failed if !test.ok && test.error_kind == Some(TestErrorKind::TestFailures) => CommandOutcome::TestFailed,
        ExecutionStatus::Failed | ExecutionStatus::InvalidOutput | ExecutionStatus::TimedOut if !test.ok => CommandOutcome::InfraFailed,
        _ => return Err(envelope_error(command, "modern test execution status disagrees")),
    };
    let (summary, mut empty) = if matches!(outcome, CommandOutcome::Succeeded | CommandOutcome::TestFailed) {
        summarize_test(command, response.ok, &test)?
    } else {
        (None, false)
    };
    if command == RunnerCommand::TestVa && outcome == CommandOutcome::Succeeded && !empty {
        let all_zero = |summary: &serde_json::Value| {
            ["total", "passed", "failed", "skipped", "errors"]
                .iter()
                .all(|key| summary[key].as_u64() == Some(0))
        };
        empty = test.report.as_ref().and_then(|report| report.get("summary")).is_some_and(all_zero)
            && test.execution.metrics.as_ref().is_some_and(all_zero)
            && test.execution.errors.is_empty() && test.execution.interruptions.is_empty();
    }
    Ok((outcome, summary, empty))
}

pub(super) fn classify_version(
    status: ProcessStatus,
    bytes: &[u8],
    identity: &RunnerIdentity,
) -> Result<CommandOutcome, UnsupportedContract> {
    let envelope: Envelope<VersionData> = parse(bytes, RunnerCommand::Version)?;
    validate_common(&envelope, RunnerCommand::Version, status)?;
    if envelope.data.name != "v8-runner" || envelope.data.version != identity.version.to_string() {
        return Err(envelope_error(
            RunnerCommand::Version,
            "runner identity does not match version envelope",
        ));
    }
    Ok(CommandOutcome::Succeeded)
}

pub(super) fn classify_launch(
    status: ProcessStatus,
    bytes: &[u8],
) -> Result<CommandOutcome, UnsupportedContract> {
    if let Some(outcome) = classify_refusal(RunnerCommand::Launch, status, bytes)? {
        return Ok(outcome);
    }
    let envelope: Envelope<LaunchData> = parse(bytes, RunnerCommand::Launch)?;
    let wait = envelope.data.external_epf_wait.as_ref().ok_or_else(|| {
        UnsupportedContract::LaunchWait {
            message: "missing external_epf_wait".to_owned(),
        }
    })?;
    if wait.timed_out || wait.exit_code != Some(0) {
        return Err(UnsupportedContract::LaunchWait {
            message: "wait timed out or returned nonzero/unknown exit code".to_owned(),
        });
    }
    validate_common(&envelope, RunnerCommand::Launch, status)?;
    if !envelope.data.ok {
        return Err(envelope_error(
            RunnerCommand::Launch,
            "launch data is unsuccessful",
        ));
    }
    let _launch_evidence = (
        &envelope.data.mode,
        envelope.data.pid,
        &envelope.data.binary,
        envelope.data.provider_dispatched,
        &envelope.data.platform_resolution,
        &envelope.data.via,
        &envelope.data.message,
        wait.pid,
        &wait.execute_path,
        &wait.output_path,
        &wait.stderr_path,
    );
    if let Some(resolution) = &envelope.data.platform_resolution {
        let _resolution_evidence = (
            &resolution.path,
            &resolution.version,
            &resolution.source,
            &resolution.installation_root,
        );
    }
    if envelope.data.binary.is_empty() {
        return Err(envelope_error(
            RunnerCommand::Launch,
            "launch resolution is incomplete",
        ));
    }
    if !envelope.data.provider_dispatched {
        return Ok(CommandOutcome::Succeeded);
    }
    if let Some(readiness) = &envelope.data.mcp_readiness {
        let _mcp_evidence = (
            readiness.ok,
            &readiness.url,
            &readiness.tools,
            &readiness.missing_tools,
            &readiness.message,
        );
    }
    Ok(CommandOutcome::Succeeded)
}

fn classify_push(
    status: ProcessStatus,
    bytes: &[u8],
) -> Result<CommandOutcome, UnsupportedContract> {
    let command = RunnerCommand::Push;
    if let Some(outcome) = classify_refusal(command, status, bytes)? {
        return Ok(outcome);
    }
    let envelope: Envelope<PushData> = parse(bytes, command)?;
    validate_common(&envelope, command, status)?;
    let data = &envelope.data;
    if data.ok != envelope.ok || data.steps.iter().any(|step| step.source_set.is_empty()) {
        return Err(envelope_error(command, "push status fields disagree"));
    }
    for step in &data.steps {
        if let super::envelope::PushMode::Partial { file_count } = step.mode
            && file_count == 0
        {
            return Err(envelope_error(command, "partial push has no files"));
        }
        if data.ok && !step.ok {
            return Err(envelope_error(
                command,
                "push step failed in successful receipt",
            ));
        }
        let _evidence = (&step.mode, &step.message, step.duration_ms);
    }
    let _evidence = (data.provider_dispatched, data.duration_ms);
    validate_provider(data.provider.as_ref(), command)?;
    Ok(if data.ok {
        CommandOutcome::Succeeded
    } else {
        CommandOutcome::InfraFailed
    })
}

fn classify_make(
    status: ProcessStatus,
    bytes: &[u8],
) -> Result<CommandOutcome, UnsupportedContract> {
    let command = RunnerCommand::Make;
    if let Some(outcome) = classify_refusal(command, status, bytes)? {
        return Ok(outcome);
    }
    let envelope: Envelope<MakeData> = parse(bytes, command)?;
    validate_common(&envelope, command, status)?;
    let data = &envelope.data;
    if data.ok != envelope.ok
        || (data.ok && !data.provider_dispatched)
        || (data.ok
            && (data.output_path.is_empty() || data.execution.status != ExecutionStatus::Succeeded))
    {
        return Err(envelope_error(command, "make status fields disagree"));
    }
    let _make_evidence = (
        &data.provider,
        data.provider_dispatched,
        &data.mode,
        &data.source_set,
        &data.extension,
        &data.platform_log_path,
        &data.artifacts,
        data.duration_ms,
        &data.message,
        &data.execution.errors,
        &data.execution.diagnostics,
        &data.execution.payload,
        &data.execution.metrics,
        &data.execution.artifacts,
        &data.execution.interruptions,
    );
    Ok(match data.execution.status {
        ExecutionStatus::Succeeded if data.ok => CommandOutcome::Succeeded,
        ExecutionStatus::Cancelled if !data.ok => CommandOutcome::Cancelled,
        ExecutionStatus::Failed | ExecutionStatus::TimedOut | ExecutionStatus::InvalidOutput
            if !data.ok =>
        {
            CommandOutcome::InfraFailed
        }
        _ => return Err(envelope_error(command, "make execution status disagrees")),
    })
}

fn classify_test(
    command: RunnerCommand,
    status: ProcessStatus,
    bytes: &[u8],
) -> Result<CommandOutcome, UnsupportedContract> {
    if let Some(outcome) = classify_refusal(command, status, bytes)? {
        return Ok(outcome);
    }
    let envelope: Envelope<TestData> = parse(bytes, command)?;
    validate_common(&envelope, command, status)?;
    let data = &envelope.data;
    if let super::envelope::TestTarget::Module { name } = &data.target
        && name.is_empty()
    {
        return Err(envelope_error(command, "test module name is empty"));
    }
    let _diagnostic_evidence = (
        &data.target,
        &data.mode,
        &data.diagnostics,
        &data.retained_paths,
        &data.report,
        &data.execution.diagnostics,
        &data.execution.payload,
        &data.execution.metrics,
        &data.execution.artifacts,
        &data.execution.interruptions,
    );
    for error in &data.execution.errors {
        if error.code.is_empty() || error.message.is_empty() {
            return Err(envelope_error(command, "execution error is incomplete"));
        }
        let _error_evidence = (&error.details, &error.artifact, error.retryable);
    }
    let outcome = match data.execution.status {
        ExecutionStatus::Succeeded if data.ok && envelope.ok && data.error_kind.is_none() => {
            CommandOutcome::Succeeded
        }
        ExecutionStatus::Cancelled if !data.ok && !envelope.ok => CommandOutcome::Cancelled,
        ExecutionStatus::Failed
            if !data.ok
                && !envelope.ok
                && matches!(data.error_kind, Some(TestErrorKind::TestFailures))
                && !data
                    .execution
                    .errors
                    .iter()
                    .any(|error| error.code == "junit_export_failed") =>
        {
            CommandOutcome::TestFailed
        }
        ExecutionStatus::Failed | ExecutionStatus::TimedOut | ExecutionStatus::InvalidOutput
            if !data.ok && !envelope.ok =>
        {
            CommandOutcome::InfraFailed
        }
        _ => return Err(envelope_error(command, "test status fields disagree")),
    };
    Ok(outcome)
}

fn parse<T: DeserializeOwned>(
    bytes: &[u8],
    command: RunnerCommand,
) -> Result<Envelope<T>, UnsupportedContract> {
    serde_json::from_slice(bytes).map_err(|error| match error.classify() {
        serde_json::error::Category::Syntax | serde_json::error::Category::Eof => {
            UnsupportedContract::MalformedJson {
                message: error.to_string(),
            }
        }
        serde_json::error::Category::Data | serde_json::error::Category::Io => {
            envelope_error(command, error.to_string())
        }
    })
}

fn classify_refusal(
    command: RunnerCommand,
    status: ProcessStatus,
    bytes: &[u8],
) -> Result<Option<CommandOutcome>, UnsupportedContract> {
    if status == ProcessStatus::Exited(0) {
        return Ok(None);
    }
    let Ok(raw) = serde_json::from_slice::<serde_json::Value>(bytes) else {
        return Ok(None);
    };
    let is_refusal = raw.get("ok") == Some(&serde_json::Value::Bool(false))
        && raw.get("command").and_then(serde_json::Value::as_str) == Some(command.envelope_name())
        && raw
            .get("data")
            .and_then(|data| data.get("message"))
            .and_then(serde_json::Value::as_str)
            .is_some()
        && raw["data"].as_object().is_some_and(|data| data.len() == 1)
        && raw.get("error").is_some_and(|error| !error.is_null());
    if !is_refusal {
        return Ok(None);
    }
    let envelope: Envelope<RefusalData> =
        serde_json::from_value(raw).map_err(|error| envelope_error(command, error.to_string()))?;
    validate_common(&envelope, command, status)?;
    if envelope.data.message.is_empty() || envelope.error.is_none() {
        return Err(envelope_error(command, "invalid refusal envelope"));
    }
    Ok(Some(CommandOutcome::InfraFailed))
}

fn validate_provider(
    provider: Option<&super::envelope::ProviderReceipt>,
    command: RunnerCommand,
) -> Result<(), UnsupportedContract> {
    if let Some(provider) = provider {
        let _origin = &provider.origin;
        if let super::envelope::ProviderOrigin::Override { file } = &provider.origin {
            let _ = file;
        }
        if provider.selected.is_none() && provider.skipped.is_empty() {
            return Err(envelope_error(command, "provider receipt is empty"));
        }
        for skipped in &provider.skipped {
            let _provider = &skipped.provider;
            if skipped.reason.is_empty() {
                return Err(envelope_error(command, "provider skip reason is empty"));
            }
        }
    }
    Ok(())
}

pub(crate) fn validate_common<T>(
    envelope: &Envelope<T>,
    command: RunnerCommand,
    status: ProcessStatus,
) -> Result<(), UnsupportedContract> {
    if envelope.command != command.envelope_name() {
        return Err(envelope_error(command, "unexpected command name"));
    }
    let _common_evidence = (envelope.duration_ms, &envelope.warnings);
    for step in &envelope.steps {
        let expected_ok = matches!(
            step.status,
            super::envelope::StepStatus::Succeeded
                | super::envelope::StepStatus::Skipped
                | super::envelope::StepStatus::Degraded
        );
        if step.name.is_empty() || step.ok != expected_ok {
            return Err(envelope_error(command, "invalid step result"));
        }
        let _step_evidence = (
            &step.kind,
            step.duration_ms,
            &step.target,
            &step.message,
            &step.diagnostics,
            &step.errors,
            &step.artifacts,
        );
    }
    if let Some(error) = &envelope.error {
        if error.code.is_empty() || error.message.is_empty() {
            return Err(envelope_error(command, "incomplete envelope error"));
        }
        let _error_kind = &error.kind;
    }
    let process_ok = status == ProcessStatus::Exited(0);
    if process_ok != envelope.ok {
        return Err(UnsupportedContract::ProcessDisagreement {
            command: command.envelope_name(),
            status,
        });
    }
    Ok(())
}

fn envelope_error(command: RunnerCommand, message: impl Into<String>) -> UnsupportedContract {
    UnsupportedContract::Envelope {
        command: command.envelope_name(),
        message: message.into(),
    }
}

#[cfg(test)]
mod tests {
    #[test]
    fn modern_vanessa_confirms_empty_selection_from_native_summary() {
        use super::{CommandOutcome, RunnerCommand, modern_test};
        use crate::process::ProcessStatus;
        use serde_json::json;
        let summary = json!({"total":0,"passed":0,"failed":0,"skipped":0,"errors":0});
        let mut reply = json!({"ok":true,"command":"test","data":{
            "ok":true,"target":"all","mode":"compact","error_kind":null,"diagnostics":[],
            "report":{"summary":summary},"execution":{"status":"succeeded","metrics":summary}
        }});
        let classify = |data: &serde_json::Value| modern_test(
            RunnerCommand::TestVa, ProcessStatus::Exited(0), &serde_json::to_vec(data).unwrap(),
        ).unwrap();
        let (outcome, _, empty) = classify(&reply);
        assert_eq!(outcome, CommandOutcome::Succeeded);
        assert!(empty);
        reply["data"]["execution"]["metrics"]["total"] = json!(1);
        assert!(!classify(&reply).2);
    }

    #[test]
    fn modern_release_requires_matching_success_and_the_selected_provider() {
        use super::{CommandOutcome, RunnerCommand, modern_result};
        use crate::process::ProcessStatus;
        use serde_json::json;

        for (command, data) in [
            (
                RunnerCommand::CreateFileInfobase,
                json!({"ok":true,"provider_dispatched":true,"steps":[{"target":"infobase","action":"create","status":"ok"}]}),
            ),
            (
                RunnerCommand::Push,
                json!({"ok":true,"provider_dispatched":true,"steps":[{"ok":true,"applied":true}]}),
            ),
            (
                RunnerCommand::Download,
                json!({"published":true,"output":"C:/проект/output.cf","artifact_kind":"cf","subject":{"kind":"main"},"execution":{"status":"succeeded"}}),
            ),
        ] {
            let mut receipt = json!({
                "command": command.envelope_name(), "ok": true, "data": data,
                "warning_details": [], "steps": [], "error": null
            });
            receipt["data"]["provider"] = json!({"selected":"ibcmd"});
            let bytes = serde_json::to_vec(&receipt).unwrap();
            assert_eq!(
                modern_result(command, ProcessStatus::Exited(0), &bytes, true, Some(("C:/проект/output.cf", None))).unwrap(),
                CommandOutcome::Succeeded
            );
            assert!(modern_result(command, ProcessStatus::Exited(4), &bytes, true, Some(("C:/проект/output.cf", None))).is_err());
            receipt["data"]["provider"]["selected"] = json!("designer");
            let bytes = serde_json::to_vec(&receipt).unwrap();
            assert!(modern_result(command, ProcessStatus::Exited(0), &bytes, true, Some(("C:/проект/output.cf", None))).is_err());
        }
    }

    #[test]
    fn extracts_structured_test_summary() {
        let bytes = br#"{"ok":true,"command":"test","duration_ms":20,"data":{"ok":true,"target":"all","mode":"compact","error_kind":null,"diagnostics":[],"retained_paths":null,"report":{"summary":{"total":148,"passed":144,"failed":0,"skipped":4,"errors":0}},"execution":{"status":"succeeded","errors":[],"diagnostics":[],"payload":null}},"warnings":[],"steps":[]}"#;
        let summary = super::test_summary(super::RunnerCommand::TestYaxunit, bytes).unwrap();
        assert_eq!(
            summary.0.unwrap().to_string(),
            "total=148; passed=144; failed=0; errors=0; skipped=4"
        );
    }

    #[test]
    fn confirms_empty_selection_only_with_versioned_signal() {
        let bytes = br#"{"ok":true,"command":"test","duration_ms":20,"data":{"ok":true,"target":"all","mode":"compact","error_kind":null,"diagnostics":[],"retained_paths":null,"report":{"summary":{"total":0,"passed":0,"failed":0,"skipped":0,"errors":0},"selection":{"version":1,"source":"vanessa","completed":true,"selected_scenarios":0}},"execution":{"status":"succeeded","errors":[],"diagnostics":[],"payload":null}},"warnings":[],"steps":[]}"#;
        assert!(
            super::test_summary(super::RunnerCommand::TestVa, bytes)
                .unwrap()
                .1
        );
    }

    #[test]
    fn empty_selection_requires_successful_va_and_complete_zero_summary() {
        let baseline = serde_json::json!({"ok":true,"command":"test","duration_ms":20,"data":{"ok":true,"target":"all","mode":"compact","error_kind":null,"diagnostics":[],"retained_paths":null,"report":{"summary":{"total":0,"passed":0,"failed":0,"skipped":0,"errors":0},"selection":{"version":1,"source":"vanessa","completed":true,"selected_scenarios":0}},"execution":{"status":"succeeded","errors":[],"diagnostics":[],"payload":null}},"warnings":[],"steps":[]});
        let mut invalid = Vec::new();
        let mut no_summary = baseline.clone();
        no_summary["data"]["report"]
            .as_object_mut()
            .unwrap()
            .remove("summary");
        invalid.push(no_summary);
        let mut invalid_counts = baseline.clone();
        invalid_counts["data"]["report"]["summary"]["passed"] = serde_json::json!(1);
        invalid.push(invalid_counts);
        let mut disagreeing_metrics = baseline.clone();
        disagreeing_metrics["data"]["execution"]["metrics"] =
            serde_json::json!({"total":1,"passed":1,"failed":0,"skipped":0,"errors":0});
        invalid.push(disagreeing_metrics);
        let mut unsuccessful = baseline.clone();
        unsuccessful["data"]["execution"]["status"] = serde_json::json!("failed");
        invalid.push(unsuccessful);
        for record in invalid {
            assert!(
                super::test_summary(
                    super::RunnerCommand::TestVa,
                    &serde_json::to_vec(&record).unwrap()
                )
                .is_err(),
                "invalid signal accepted: {record}"
            );
        }
        assert!(
            super::test_summary(
                super::RunnerCommand::TestYaxunit,
                &serde_json::to_vec(&baseline).unwrap()
            )
            .is_err()
        );
    }

    #[test]
    fn ignores_missing_or_unknown_test_summary() {
        let bytes = br#"{"ok":true,"command":"test","duration_ms":20,"data":{"ok":true,"target":"all","mode":"compact","error_kind":null,"diagnostics":[],"retained_paths":null,"report":{},"execution":{"status":"succeeded","errors":[],"diagnostics":[],"payload":null,"metrics":{"duration_ms":20}}},"warnings":[],"steps":[]}"#;
        let summary = super::test_summary(super::RunnerCommand::TestVa, bytes).unwrap();
        assert_eq!(summary, (None, false));
    }
}
