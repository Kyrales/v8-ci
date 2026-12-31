use async_trait::async_trait;
use std::collections::{BTreeMap, BTreeSet, VecDeque};
use std::ffi::OsString;
use std::fs;
use std::path::Path;
use std::path::PathBuf;
use std::sync::Mutex;
use std::time::Duration;
use tempfile::TempDir;
use tokio_util::sync::CancellationToken;
use v8_ci::config::{HostPolicy, InfobaseSource, LocalExecutorConfig, RedactionSet};
use v8_ci::executor::{ExecutorContext, ExecutorLayout, LocalExecutor};
use v8_ci::infobase::{
    FileInfobase, InfobaseError, InfobaseProvider, PreparedInfobase, ResourceLease, StagedInfobase,
};
use v8_ci::process::{
    CapturedOutput, ProcessError, ProcessOutput, ProcessPort, ProcessRequest, ProcessStatus,
};
use v8_ci::run_store::{DatabasePayloadKind, RunStore};
use v8_ci::scheduler::StepExecutionOutcome;
use v8_ci::steps::test::{TestOutcome, TestRequest, TestStep, TestStepExecutor};

#[test]
fn test_step_builds_exact_public_runner_suffixes() {
    assert_eq!(
        TestStep::Yaxunit.command_suffix(Path::new("attempt-1/junit.xml")),
        [
            OsString::from("test"),
            OsString::from("--no-push"),
            OsString::from("yaxunit"),
            OsString::from("--junit-output"),
            OsString::from("attempt-1/junit.xml"),
            OsString::from("all"),
        ]
    );
    assert_eq!(
        TestStep::Vanessa.command_suffix(Path::new("unused.xml")),
        [
            OsString::from("test"),
            OsString::from("--no-push"),
            OsString::from("va"),
        ]
    );
}

#[test]
fn typed_test_outcomes_bridge_to_scheduler_without_losing_classification() {
    for (test, scheduler) in [
        (TestOutcome::Succeeded, StepExecutionOutcome::Succeeded),
        (TestOutcome::TestFailed, StepExecutionOutcome::TestFailed),
        (TestOutcome::InfraFailed, StepExecutionOutcome::InfraFailed),
        (TestOutcome::Cancelled, StepExecutionOutcome::Cancelled),
    ] {
        assert_eq!(StepExecutionOutcome::from(test), scheduler);
    }
}

#[test]
fn run_store_accepts_only_confined_attempt_infobase_shape() {
    let temp = tempfile::tempdir().expect("temp");
    let mut store = RunStore::create(temp.path(), RedactionSet::default()).expect("store");
    let nested = store.root().join("steps/yaxunit/attempt-1/infobase");
    fs::create_dir_all(&nested).expect("nested infobase");
    store
        .register_infobase(DatabasePayloadKind::StepInfobase, &nested)
        .expect("attempt payload");
    let escaped_shape = store.root().join("steps/yaxunit/not-an-attempt/infobase");
    fs::create_dir_all(&escaped_shape).expect("invalid shape");
    assert!(
        store
            .register_infobase(DatabasePayloadKind::StepInfobase, &escaped_shape)
            .is_err()
    );
}

#[tokio::test]
async fn yaxunit_uses_isolated_copy_exact_argv_and_publishes_partial_junit() {
    let mut harness = Harness::new([Ok(scripted(1, fixture("test-failed.json")))]);
    harness.port.write_junit = true;
    let result = harness.execute(TestStep::Yaxunit, 1).await;

    assert_eq!(result.outcome, TestOutcome::TestFailed);
    assert!(result.attempt_root.ends_with("steps/yaxunit/attempt-1"));
    let PreparedInfobase::File(materialized) = result.materialized.expect("copy") else {
        panic!("file copy")
    };
    assert_ne!(materialized.database(), harness.prepared_path);
    assert_eq!(
        fs::read(materialized.database()).expect("copy"),
        b"prepared"
    );
    assert_eq!(result.artifacts.len(), 1);
    assert!(
        harness
            .store
            .root()
            .join("results/tests/yaxunit/attempt-1/junit.xml")
            .is_file()
    );
    assert_diagnostics(&harness.store, "yaxunit", 1);

    let request = &harness.port.requests()[1];
    let args = strings(&request.args);
    assert_eq!(
        &args[..4],
        ["--config", args[1].as_str(), "--json-message", "--no-color"]
    );
    assert_eq!(args[4], "test");
    assert_eq!(args[5], "--no-push");
    assert_eq!(args[6], "yaxunit");
    assert_eq!(args[7], "--junit-output");
    assert!(args[8].replace('\\', "/").contains("scratch/test-junit"));
    assert_eq!(args[9], "all");
    assert!(!harness.store.root().join("scratch/test-junit").exists());
}

#[tokio::test]
async fn syntax_uses_assigned_prepared_base_and_publishes_junit() {
    let mut harness = Harness::new([Ok(scripted(
        0,
        include_str!("fixtures/runner/syntax-clean.json"),
    ))]);
    let log = harness
        .store
        .root()
        .join("steps/syntax/attempt-1/check.log");
    fs::create_dir_all(log.parent().unwrap()).unwrap();
    fs::write(&log, "Ошибок не обнаружено\n").unwrap();
    let mut data: serde_json::Value =
        serde_json::from_str(include_str!("fixtures/runner/syntax-clean.json")).unwrap();
    data["data"]["platform_log_path"] =
        serde_json::json!(log.to_string_lossy().trim_start_matches(r"\\?\"));
    harness.port.results.lock().unwrap()[1]
        .as_mut()
        .unwrap()
        .stdout
        .text = data.to_string();
    let context = ExecutorContext::Local(
        LocalExecutor::prepare(
            LocalExecutorConfig {
                env: BTreeMap::new(),
            },
            HostPolicy::deny_all(),
            ExecutorLayout {
                project_root: harness.project.clone(),
                run_root: harness.store.root().to_path_buf(),
                docker_executable: harness.runner.clone(),
                runner_executable: harness.runner.clone(),
                run_id: "syntax-test".into(),
            },
            &harness.port,
            CancellationToken::new(),
        )
        .await
        .unwrap(),
    );
    let prepared = PreparedInfobase::File(FileInfobase::new(
        harness.prepared_path.clone(),
        ResourceLease::new(Vec::new()),
    ));
    let result = v8_ci::steps::syntax::SyntaxStepExecutor::new(
        &harness.provider,
        &context,
        RedactionSet::default(),
    )
    .execute_with_store_access(
        &mut v8_ci::run_store::RunStoreAccess::new(&mut harness.store),
        v8_ci::steps::syntax::SyntaxRequest {
            id: "syntax",
            attempt: 1,
            prepared: &prepared,
            primary_config: harness.project.join("v8project.yaml"),
            credentials: None,
            dbms: None,
            options: &Default::default(),
        },
        CancellationToken::new(),
    )
    .await;
    assert_eq!(
        result.outcome,
        StepExecutionOutcome::Succeeded,
        "{:?}",
        result.failure
    );
    assert!(result.resources_quiescent);
    assert_eq!(result.summary.unwrap().total, 1);
    assert_ne!(
        materialized_path(result.materialized.as_ref().unwrap()),
        harness.prepared_path
    );
    assert!(
        harness
            .store
            .root()
            .join("results/tests/syntax/attempt-1/junit.xml")
            .is_file()
    );
    let requests = harness.port.requests();
    let args = strings(&requests[1].args);
    assert!(args.iter().any(|arg| arg == "syntax"));
    assert!(
        !args
            .iter()
            .any(|arg| matches!(arg.as_str(), "push" | "build" | "test"))
    );
    assert_eq!(
        args.iter()
            .filter(|arg| arg.starts_with("--")
                && !matches!(arg.as_str(), "--config" | "--json-message" | "--no-color"))
            .count(),
        6
    );
}

#[tokio::test]
async fn retry_gets_fresh_attempt_and_can_succeed_after_confirmed_failure() {
    let mut harness = Harness::new([
        Ok(scripted(1, fixture("test-failed.json"))),
        Ok(scripted(0, fixture("test-ok.json"))),
    ]);
    harness.port.write_junit = true;
    let first = harness.execute(TestStep::Yaxunit, 1).await;
    let second = harness.execute(TestStep::Yaxunit, 2).await;

    assert_eq!(first.outcome, TestOutcome::TestFailed);
    assert_eq!(second.outcome, TestOutcome::Succeeded);
    assert_ne!(first.attempt_root, second.attempt_root);
    assert_eq!(
        harness
            .provider
            .identities
            .lock()
            .expect("identities")
            .as_slice(),
        ["yaxunit/attempt-1", "yaxunit/attempt-2"]
    );
    let first_db = materialized_path(first.materialized.as_ref().expect("first"));
    let second_db = materialized_path(second.materialized.as_ref().expect("second"));
    assert_ne!(first_db, second_db);
}

#[derive(Clone)]
struct SyntaxEnv;
impl v8_ci::config::EnvSource for SyntaxEnv {
    fn get(&self, _: &str) -> Result<Option<String>, v8_ci::config::EnvError> {
        Ok(None)
    }
    fn clone_box(&self) -> Box<dyn v8_ci::config::EnvSource> {
        Box::new(self.clone())
    }
}

#[tokio::test]
async fn syntax_full_platform_log_and_exclusions_reach_published_junit() {
    for fixture in [
        include_str!("fixtures/runner/syntax-object-issues.json"),
        include_str!("fixtures/runner/syntax-clean.json"),
    ] {
        let mut harness = Harness::new([Ok(scripted(
            if fixture.contains("issues_found") {
                3
            } else {
                0
            },
            fixture,
        ))]);
        let log = harness
            .store
            .root()
            .join("steps/syntax/attempt-1/check.log");
        fs::create_dir_all(log.parent().unwrap()).unwrap();
        fs::write(
            &log,
            include_str!("fixtures/runner/syntax-object-platform.txt"),
        )
        .unwrap();
        let mut data: serde_json::Value = serde_json::from_str(fixture).unwrap();
        data["data"]["platform_log_path"] =
            serde_json::json!(log.to_string_lossy().trim_start_matches(r"\\?\"));
        harness.port.results.lock().unwrap()[1]
            .as_mut()
            .unwrap()
            .stdout
            .text = data.to_string();
        fs::write(
            harness.project.join("exceptions.txt"),
            "ВидеоконференцииДоступны",
        )
        .unwrap();
        let config_path = harness.project.join("v8ci.yaml");
        fs::write(&config_path, "version: 2\nsyntax: {exception_file: exceptions.txt}\ninfobase: {type: file}\npipelines: {ci: [v8.prepare, v8.syntax, v8.cleanup]}\n").unwrap();
        let config = v8_ci::config::resolve_config(
            v8_ci::config::load_config(&config_path, &SyntaxEnv).unwrap(),
            v8_ci::config::Selection::default(),
            &HostPolicy::deny_all(),
        )
        .unwrap();
        let result = harness.execute_syntax(&config.syntax).await;
        assert_eq!(
            result.outcome,
            StepExecutionOutcome::TestFailed,
            "{:?}",
            result.failure
        );
        let counts = result.summary.unwrap();
        assert_eq!(
            (counts.total, counts.failed, counts.skipped, counts.passed),
            (15, 14, 1, 0)
        );
        let xml = fs::read_to_string(
            harness
                .store
                .root()
                .join("results/tests/syntax/attempt-1/junit.xml"),
        )
        .unwrap();
        assert_eq!(xml.matches("<testcase ").count(), 15);
        assert_eq!(xml.matches("<failure ").count(), 14);
        assert_eq!(xml.matches("<skipped ").count(), 1);
        let remarks = fs::read_to_string(
            harness
                .store
                .root()
                .join("results/tests/syntax/attempt-1/syntax-check.txt"),
        )
        .unwrap();
        assert_eq!(remarks.lines().count(), 14);
        assert!(!remarks.contains("ВидеоконференцииДоступны"));
        assert!(remarks.contains("ПолучитьДанныеКартинкиНаСервере"));
        let summary: serde_json::Value = serde_json::from_slice(
            &fs::read(
                harness
                    .store
                    .root()
                    .join("results/diagnostics/syntax/attempt-1/summary.json"),
            )
            .unwrap(),
        )
        .unwrap();
        assert_eq!(summary["original"], 15);
        assert_eq!(summary["remarks"].as_str(), Some(remarks.as_str()));
        assert_eq!(summary["excluded_issues"].as_array().unwrap().len(), 1);
        assert!(
            summary["excluded_issues"][0]["full_text"]
                .as_str()
                .unwrap()
                .contains("ВидеоконференцииДоступны")
        );
        assert_eq!(
            v8_ci::integrations::allure::collect_result_files(
                harness.store.root(),
                &[harness
                    .store
                    .root()
                    .join("results/tests/syntax/attempt-1/junit.xml")]
            )
            .unwrap()
            .len(),
            1
        );
    }
}

#[tokio::test]
async fn syntax_filter_requires_completed_check_and_confined_full_log() {
    for (exceptions, tool_failed, log_available, expected) in [
        ("unrelated", false, true, StepExecutionOutcome::TestFailed),
        (
            "<<?>>UnknownProcedure(); (Проверка: Тонкий клиент)",
            false,
            true,
            StepExecutionOutcome::Succeeded,
        ),
        (
            "UnknownProcedure",
            true,
            true,
            StepExecutionOutcome::InfraFailed,
        ),
        (
            "UnknownProcedure",
            false,
            false,
            StepExecutionOutcome::InfraFailed,
        ),
    ] {
        let fixture = if tool_failed {
            include_str!("fixtures/runner/syntax-tool-failed.json")
        } else {
            include_str!("fixtures/runner/syntax-issues.json")
        };
        let mut harness = Harness::new([Ok(scripted(3, fixture))]);
        let log = harness
            .store
            .root()
            .join("steps/syntax/attempt-1/check.log");
        let mut data: serde_json::Value = serde_json::from_str(fixture).unwrap();
        data["data"]["platform_log_path"] =
            serde_json::json!(log.to_string_lossy().trim_start_matches(r"\\?\"));
        harness.port.results.lock().unwrap()[1]
            .as_mut()
            .unwrap()
            .stdout
            .text = data.to_string();
        if log_available {
            fs::create_dir_all(log.parent().unwrap()).unwrap();
            fs::write(&log, "{МодульУправляемогоПриложения(2,5)}: Процедура или функция с указанным именем не определена (UnknownProcedure)\n    <<?>>UnknownProcedure(); (Проверка: Тонкий клиент)\n    provider-secret\n").unwrap();
        }
        fs::write(harness.project.join("exceptions.txt"), exceptions).unwrap();
        let config_path = harness.project.join("v8ci.yaml");
        fs::write(&config_path, "version: 2\nsyntax: { exception_file: exceptions.txt }\ninfobase: { type: file }\npipelines:\n  ci: [v8.prepare, v8.syntax, v8.cleanup]\n").unwrap();
        let raw = v8_ci::config::load_config(&config_path, &SyntaxEnv).unwrap();
        let config = v8_ci::config::resolve_config(
            raw,
            v8_ci::config::Selection {
                profile: None,
                pipeline: Some("ci".into()),
            },
            &HostPolicy::deny_all(),
        )
        .unwrap();
        // Changing the project file after validation must not change filtering.
        fs::write(harness.project.join("exceptions.txt"), "replacement").unwrap();
        let result = harness.execute_syntax(&config.syntax).await;
        assert_eq!(result.outcome, expected, "{:?}", result.failure);
        let txt_path = harness
            .store
            .root()
            .join("results/tests/syntax/attempt-1/syntax-check.txt");
        if expected == StepExecutionOutcome::InfraFailed {
            assert!(!txt_path.exists());
        } else {
            let text = fs::read_to_string(&txt_path).expect("published syntax remarks text");
            assert!(!text.contains("provider-secret"));
            assert_eq!(
                text.lines().count(),
                usize::from(expected == StepExecutionOutcome::TestFailed)
            );
            assert!(
                result
                    .artifacts
                    .iter()
                    .any(|artifact| artifact.relative_path.ends_with("syntax-check.txt"))
            );
        }
        for artifact in result.artifacts {
            let bytes = fs::read(harness.store.root().join(artifact.relative_path)).unwrap();
            assert!(!String::from_utf8_lossy(&bytes).contains("provider-secret"));
        }
    }
}

#[tokio::test]
async fn runner_failures_map_to_infra_and_cancellation_stays_cancelled() {
    for (script, expected) in [
        (Ok(scripted(0, "{")), TestOutcome::InfraFailed),
        (
            Ok(scripted(1, fixture("unknown-enum.json"))),
            TestOutcome::InfraFailed,
        ),
        (
            Ok(scripted(1, fixture("test-ok.json"))),
            TestOutcome::InfraFailed,
        ),
        (Err(ProcessError::Timeout), TestOutcome::InfraFailed),
        (Err(ProcessError::Cancelled), TestOutcome::Cancelled),
    ] {
        let mut harness = Harness::new([script]);
        let result = harness.execute(TestStep::Yaxunit, 1).await;
        assert_eq!(result.outcome, expected);
        assert_diagnostics(&harness.store, "yaxunit", 1);
    }
}

#[tokio::test]
async fn vanessa_publishes_only_regular_top_level_allure_files() {
    let mut harness = Harness::new([Ok(scripted(1, fixture("test-failed.json")))]);
    let allure = harness
        .store
        .root()
        .join("steps/va/attempt-1/private/build/out/allure/bdd");
    fs::create_dir_all(&allure).expect("allure");
    fs::write(allure.join("one-result.json"), b"{}").expect("result");
    fs::write(allure.join("attachment.txt"), b"safe").expect("attachment");
    let result = harness.execute(TestStep::Vanessa, 1).await;
    assert_eq!(result.outcome, TestOutcome::TestFailed);
    assert_eq!(result.artifacts.len(), 2);
    assert!(
        harness
            .store
            .root()
            .join("results/tests/va/attempt-1/one-result.json")
            .is_file()
    );
    assert!(
        !harness
            .store
            .root()
            .join("steps/va/attempt-1/private")
            .exists()
    );
    assert_eq!(
        &strings(&harness.port.requests()[1].args)[4..],
        ["test", "--no-push", "va"]
    );

    let mut nested = Harness::new([Ok(scripted(0, fixture("test-ok.json")))]);
    let allure = nested
        .store
        .root()
        .join("steps/va/attempt-1/private/build/out/allure/bdd");
    fs::create_dir_all(allure.join("nested")).expect("nested");
    fs::write(allure.join("nested/result.json"), b"{}").expect("nested result");
    let rejected = nested.execute(TestStep::Vanessa, 1).await;
    assert_eq!(rejected.outcome, TestOutcome::InfraFailed);
    assert!(rejected.artifacts.is_empty());
}

#[tokio::test]
async fn vanessa_preserves_nested_diagnostics_after_private_cleanup_without_configs() {
    let mut harness = Harness::new([Ok(scripted(1, fixture("test-failed.json")))]);
    let private = harness.store.root().join("steps/va/attempt-1/private");
    fs::create_dir_all(private.join("build/out/allure/bdd")).unwrap();
    fs::write(
        private.join("build/out/allure/bdd/scenario-result.json"),
        b"{}",
    )
    .unwrap();
    fs::create_dir_all(private.join("build/out/errors/nested")).unwrap();
    fs::write(
        private.join("build/out/errors/nested/error.txt"),
        "Ошибка входа provider-secret",
    )
    .unwrap();
    fs::create_dir_all(private.join("build/out/testclient")).unwrap();
    let utf16 = [0xff, 0xfe]
        .into_iter()
        .chain(
            "Сообщение клиента provider-secret"
                .encode_utf16()
                .flat_map(u16::to_le_bytes),
        )
        .collect::<Vec<_>>();
    fs::write(private.join("build/out/testclient/client.log"), utf16).unwrap();
    fs::write(private.join("build/out/errors/form.mxl"), b"\0\xff\x01MXL").unwrap();
    let log_path = harness.store.root().join("v8_test_va.log");
    let stage = v8_ci::stage_log::StageLogWriter::open(log_path.clone(), RedactionSet::default())
        .await
        .unwrap();
    let result = harness
        .execute_with_log(
            TestStep::Vanessa,
            1,
            Some(v8_ci::process::ProcessLogContext {
                stage_id: "v8_test_va".to_owned(),
                process_id: "va".to_owned(),
                command: "va".to_owned(),
                stage: stage.handle(),
                redactions: RedactionSet::default(),
            }),
        )
        .await;
    stage.finish("test_failed").await.unwrap();
    assert_eq!(result.outcome, TestOutcome::TestFailed);
    assert_eq!(result.artifacts.len(), 4);
    assert!(!private.exists());
    let diagnostics = harness
        .store
        .root()
        .join("results/diagnostics/va/attempt-1");
    assert_eq!(
        fs::read_to_string(diagnostics.join("errors/nested/error.txt")).unwrap(),
        "Ошибка входа [REDACTED]"
    );
    assert_eq!(
        fs::read_to_string(diagnostics.join("testclient/client.log")).unwrap(),
        "Сообщение клиента [REDACTED]"
    );
    assert!(!diagnostics.join("effective.yaml").exists());
    assert!(!diagnostics.join("va-params.json").exists());
    assert_eq!(
        fs::read(diagnostics.join("errors/form.mxl")).unwrap(),
        b"\0\xff\x01MXL"
    );
    let log = fs::read_to_string(log_path).unwrap();
    assert!(log.contains("Ошибка входа [REDACTED]"));
    assert!(log.contains("Сообщение клиента [REDACTED]"));
    assert!(!log.contains("provider-secret"));
    assert!(!log.contains("MXL"));
}

#[tokio::test]
async fn vanessa_rejects_diagnostic_directory_links_before_publishing() {
    for nested in [false, true] {
        let mut harness = Harness::new([Ok(scripted(0, fixture("test-ok.json")))]);
        let out = harness
            .store
            .root()
            .join("steps/va/attempt-1/private/build/out");
        fs::create_dir_all(out.join("allure/bdd")).unwrap();
        fs::write(out.join("allure/bdd/scenario-result.json"), b"{}").unwrap();
        let target = harness.temp.path().join("external-diagnostics");
        fs::create_dir_all(&target).unwrap();
        fs::write(target.join("secret.txt"), b"external secret").unwrap();
        let link = if nested {
            fs::create_dir_all(out.join("errors")).unwrap();
            out.join("errors/escape")
        } else {
            out.join("errors")
        };
        create_directory_link(&target, &link);
        let result = harness.execute(TestStep::Vanessa, 1).await;
        assert_eq!(result.outcome, TestOutcome::InfraFailed);
        assert!(result.artifacts.is_empty());
        assert!(!harness.store.root().join("results/diagnostics/va").exists());
        assert!(target.join("secret.txt").is_file());
    }
}

#[tokio::test]
async fn vanessa_timeout_preserves_diagnostics_without_allure_results() {
    for empty in [false, true] {
        let mut harness = Harness::new([Err(ProcessError::Timeout)]);
        let private = harness.store.root().join("steps/va/attempt-1/private");
        if empty {
            fs::create_dir_all(private.join("build/out/allure/bdd")).unwrap();
        }
        fs::create_dir_all(private.join("build/out/errors")).unwrap();
        fs::create_dir_all(private.join("build/out/testclient")).unwrap();
        fs::write(
            private.join("build/out/errors/error.json"),
            b"{\"error\":\"failed\"}",
        )
        .unwrap();
        fs::write(
            private.join("build/out/testclient/client.log"),
            "Ошибка клиента provider-secret",
        )
        .unwrap();
        let log_path = harness.store.root().join("v8_test_va.log");
        let stage =
            v8_ci::stage_log::StageLogWriter::open(log_path.clone(), RedactionSet::default())
                .await
                .unwrap();
        let result = harness
            .execute_with_log(
                TestStep::Vanessa,
                1,
                Some(v8_ci::process::ProcessLogContext {
                    stage_id: "v8_test_va".to_owned(),
                    process_id: "va".to_owned(),
                    command: "va".to_owned(),
                    stage: stage.handle(),
                    redactions: RedactionSet::default(),
                }),
            )
            .await;
        stage.finish("infra_failed").await.unwrap();
        assert_eq!(result.outcome, TestOutcome::InfraFailed);
        assert_eq!(result.failure.as_ref().unwrap().code, "runner.test");
        assert_eq!(result.artifacts.len(), 2);
        assert!(private.exists());
        let saved = fs::read_to_string(
            harness
                .store
                .root()
                .join("results/diagnostics/va/attempt-1/testclient/client.log"),
        )
        .unwrap();
        assert!(saved.contains("Ошибка клиента"));
        assert!(!saved.contains("provider-secret"));
        assert!(
            fs::read_to_string(log_path)
                .unwrap()
                .contains("Ошибка клиента")
        );
        assert!(
            !harness
                .store
                .root()
                .join("results/tests/va/attempt-1")
                .exists()
        );
    }
}

#[tokio::test]
async fn test_cli_arguments_follow_runner_version() {
    for (version, needs_no_push) in [
        ("0.11.2", true), ("0.11.3", true), ("0.19.14", true),
        ("0.20.0", true), ("0.20.1", false), ("0.20.2", false), ("0.20.3", false),
    ] {
        for (step, subcommand) in [(TestStep::Yaxunit, "yaxunit"), (TestStep::Vanessa, "va")] {
            let mut harness = Harness::with_version([Ok(scripted(2, ""))], version);
            harness.execute(step, 1).await;
            let requests = harness.port.requests();
            let args = &requests.last().unwrap().args;
            assert!(args.iter().any(|arg| arg == subcommand), "{args:?}");
            assert_eq!(args.iter().any(|arg| arg == "--no-push"), needs_no_push, "{version}: {args:?}");
            if step == TestStep::Yaxunit && !version.starts_with("0.11.") {
                assert!(args.ends_with(&["yaxunit", "--retain-junit", "all"].map(OsString::from)));
            }
        }
    }
}

#[tokio::test]
async fn test_step_preserves_runner_startup_failure() {
    for step in [TestStep::Yaxunit, TestStep::Vanessa] {
        let mut output = scripted(2, "");
        output.stderr.text = "error: unexpected argument found provider-secret".into();
        let mut harness = Harness::with_version([Ok(output)], "0.20.3");
        let result = harness.execute(step, 1).await;
        assert_eq!(result.outcome, TestOutcome::InfraFailed);
        let failure = result.failure.expect("primary error");
        assert!(failure.message.contains("unexpected argument found"), "{failure:?}");
        assert!(!failure.message.contains("provider-secret"));

        for data in [
            serde_json::Value::Null,
            serde_json::json!({"ok":false,"target":"all","mode":"compact",
                "error_kind":"test_setup_failed","diagnostics":[],"execution":{"status":"failed"}}),
        ] {
            let response = serde_json::json!({
                "ok": false, "command": "test", "data": data,
                "error": {"code":"test_setup_failed","kind":"environment","message":"Cannot start tests: provider-secret"},
            });
            let mut harness = Harness::with_version([Ok(scripted(1, &response.to_string()))], "0.20.3");
            let result = harness.execute(step, 1).await;
            assert_eq!(result.outcome, TestOutcome::InfraFailed);
            assert_eq!(result.failure.unwrap().message, "Cannot start tests: [REDACTED]");
        }
    }
}

#[tokio::test]
async fn empty_yaxunit_selection_is_a_failure_in_runner_0203() {
    let response = serde_json::json!({
        "ok": false, "command": "test",
        "data": {"ok":false,"target":"all","mode":"compact","error_kind":"no_tests_selected",
            "diagnostics":[],"execution":{"status":"failed"}},
        "error": {"code":"runtime_failure","kind":"runtime","message":"No tests selected"},
    });
    let mut harness = Harness::with_version([Ok(scripted(1, &response.to_string()))], "0.20.3");
    let result = harness.execute(TestStep::Yaxunit, 1).await;
    assert_eq!(result.outcome, TestOutcome::InfraFailed);
    assert_eq!(result.failure.unwrap().message, "No tests selected");
}

#[tokio::test]
async fn vanessa_timeout_with_confirmed_failed_allure_result_is_test_failed() {
    for prefix in [b"".as_slice(), b"\xEF\xBB\xBF".as_slice()] {
        let mut harness = Harness::new([Err(ProcessError::Timeout)]);
        let allure = harness
            .store
            .root()
            .join("steps/va/attempt-1/private/build/out/allure/bdd");
        fs::create_dir_all(&allure).expect("allure");
        fs::write(
            allure.join("scenario-result.json"),
            [prefix, br#"{"status":"failed"}"#].concat(),
        )
        .expect("failed result");

        let result = harness.execute(TestStep::Vanessa, 1).await;

        assert_eq!(result.outcome, TestOutcome::TestFailed);
        assert_eq!(result.artifacts.len(), 1);
        let published = harness
            .store
            .root()
            .join("results/tests/va/attempt-1/scenario-result.json");
        let json: serde_json::Value =
            serde_json::from_slice(&fs::read(published).unwrap()).unwrap();
        assert_eq!(json["status"], "failed");
    }
}

#[tokio::test]
async fn vanessa_rejects_malformed_allure_with_or_without_bom() {
    for contents in [
        b"".as_slice(),
        b"\xEF\xBB\xBF",
        b"not-json",
        b"\xEF\xBB\xBFnot-json",
        b"\xEF\xBB\xBF\xEF\xBB\xBF{}",
        b"\xFF\xFE{\0}\0",
    ] {
        let mut harness = Harness::new([Ok(scripted(0, fixture("test-ok.json")))]);
        let allure = harness
            .store
            .root()
            .join("steps/v8.test.va.1/attempt-1/private/build/out/allure/bdd");
        fs::create_dir_all(&allure).unwrap();
        fs::write(allure.join("scenario-result.json"), contents).unwrap();
        let result = harness
            .execute_id_with_log(TestStep::Vanessa, 1, "v8.test.va.1", None)
            .await;
        assert_eq!(result.outcome, TestOutcome::InfraFailed, "{contents:?}");
        assert!(result.artifacts.is_empty());
    }
}

#[tokio::test]
async fn missing_nonregular_and_reparse_artifacts_are_rejected() {
    let mut missing = Harness::new([Ok(scripted(0, fixture("test-ok.json")))]);
    let result = missing.execute(TestStep::Yaxunit, 1).await;
    assert_eq!(result.outcome, TestOutcome::InfraFailed);
    assert_eq!(result.failure.as_ref().unwrap().code, "test.artifact");
    assert!(result.failure.as_ref().unwrap().message.contains("missing"));
    assert!(result.artifacts.is_empty());

    let mut missing_va = Harness::new([Ok(scripted(0, fixture("test-ok.json")))]);
    let result = missing_va.execute(TestStep::Vanessa, 1).await;
    assert_eq!(result.outcome, TestOutcome::InfraFailed);
    assert!(result.failure.as_ref().unwrap().message.contains("missing"));
    assert!(result.artifacts.is_empty());

    let mut reparse = Harness::new([Ok(scripted(0, fixture("test-ok.json")))]);
    let allure = reparse
        .store
        .root()
        .join("steps/va/attempt-1/private/build/out/allure/bdd");
    let target = reparse.temp.path().join("reparse-target");
    fs::create_dir_all(&allure).expect("allure");
    fs::create_dir_all(&target).expect("target");
    fs::write(target.join("escaped.json"), b"{}").expect("escaped");
    create_directory_link(&target, &allure.join("escape"));
    let result = reparse.execute(TestStep::Vanessa, 1).await;
    assert_eq!(result.outcome, TestOutcome::InfraFailed);
    assert_eq!(result.failure.as_ref().unwrap().code, "test.artifact");
    assert!(
        result
            .failure
            .as_ref()
            .unwrap()
            .message
            .contains("safe regular file")
    );
    assert!(result.artifacts.is_empty());
}

#[cfg(unix)]
#[tokio::test]
async fn invalid_allure_filename_registers_no_partial_artifacts() {
    use std::os::unix::ffi::OsStringExt;

    let mut harness = Harness::new([Ok(scripted(0, fixture("test-ok.json")))]);
    let allure = harness
        .store
        .root()
        .join("steps/va/attempt-1/private/build/out/allure/bdd");
    fs::create_dir_all(&allure).expect("allure");
    fs::write(allure.join("a-result.json"), b"{}").expect("valid result");
    fs::write(
        allure.join(std::ffi::OsString::from_vec(vec![
            0xff, b'.', b'j', b's', b'o', b'n',
        ])),
        b"{}",
    )
    .expect("non-UTF-8 result");

    let result = harness.execute(TestStep::Vanessa, 1).await;

    assert_eq!(result.outcome, TestOutcome::InfraFailed);
    assert!(result.artifacts.is_empty());
    assert!(
        !harness
            .store
            .root()
            .join("results/tests/va/attempt-1/a-result.json")
            .exists()
    );
    assert!(
        !fs::read_to_string(harness.store.root().join("run.json"))
            .expect("run record")
            .contains("a-result.json")
    );
}

#[tokio::test]
async fn effective_config_and_provider_failures_keep_typed_reasons() {
    let mut effective = Harness::new([Ok(scripted(0, fixture("test-ok.json")))]);
    fs::write(effective.project.join("v8project.yaml"), "not: [valid").unwrap();
    let result = effective.execute(TestStep::Yaxunit, 1).await;
    assert_eq!(
        result.failure.as_ref().unwrap().code,
        "test.effective-config"
    );
    assert!(result.failure.as_ref().unwrap().message.contains("YAML"));

    let mut provider = Harness::new([Ok(scripted(0, fixture("test-ok.json")))]);
    provider.provider.fail = true;
    let result = provider.execute(TestStep::Yaxunit, 1).await;
    assert_eq!(result.failure.as_ref().unwrap().code, "test.provider");
    assert!(
        !result
            .failure
            .as_ref()
            .unwrap()
            .message
            .contains("provider-secret")
    );
    assert!(
        result
            .failure
            .as_ref()
            .unwrap()
            .message
            .contains("[REDACTED]")
    );
}

#[tokio::test]
async fn corrupted_materialization_keeps_reason_and_never_starts_tests() {
    for step in [TestStep::Yaxunit, TestStep::Vanessa] {
        let mut harness = Harness::new([Ok(scripted(0, fixture("test-ok.json")))]);
        harness.provider.corrupted = true;
        let result = harness.execute(step, 1).await;
        assert_eq!(result.outcome, TestOutcome::InfraFailed);
        let failure = result.failure.unwrap();
        assert_eq!(failure.code, "server.infobase.corrupted");
        assert!(failure.message.contains("tests were not started"));
        assert!(failure.message.contains("Информационная база разрушена"));
        assert!(!failure.message.contains("provider-secret"));
        assert_eq!(
            harness.port.requests().len(),
            1,
            "only the runner version probe may execute"
        );
    }
}

#[tokio::test]
async fn corrupted_materialization_keeps_reason_and_never_starts_syntax() {
    let mut harness = Harness::new([Ok(scripted(0, fixture("test-ok.json")))]);
    harness.provider.corrupted = true;
    let result = harness.execute_syntax(&Default::default()).await;
    let failure = result.failure.unwrap();
    assert_eq!(failure.code, "server.infobase.corrupted");
    assert!(failure.message.contains("syntax check was not started"));
    assert!(!failure.message.contains("tests were not started"));
    assert!(!failure.message.contains("provider-secret"));
    assert_eq!(harness.port.requests().len(), 1);
}

struct FakeProvider {
    identities: Mutex<Vec<String>>,
    fail: bool,
    corrupted: bool,
}

#[async_trait]
impl InfobaseProvider for FakeProvider {
    async fn stage(
        &self,
        _: &mut RunStore,
        _: &InfobaseSource,
        _: CancellationToken,
    ) -> Result<StagedInfobase, InfobaseError> {
        unreachable!("not used")
    }

    async fn publish_prepared(
        &self,
        _: &mut RunStore,
        _: StagedInfobase,
        _: CancellationToken,
    ) -> Result<PreparedInfobase, InfobaseError> {
        unreachable!("not used")
    }

    async fn materialize_for_test(
        &self,
        store: &mut RunStore,
        prepared: &PreparedInfobase,
        identity: &str,
        _: CancellationToken,
    ) -> Result<PreparedInfobase, InfobaseError> {
        if self.corrupted {
            return Err(InfobaseError::ServerCorrupted {
                failure: v8_ci::infobase::InfobaseCorruption {
                    server: "kantor2".into(),
                    reference: "otus_jenkins_example_ci_va".into(),
                    operation: "server-restore",
                    exit_code: 1,
                    diagnostic: "Информационная база разрушена provider-secret".into(),
                },
                context: "RestoreIB exited with 1: Информационная база разрушена provider-secret"
                    .into(),
            });
        }
        if self.fail {
            return Err(InfobaseError::Server {
                message: "provider-secret failure".to_owned(),
            });
        }
        self.identities
            .lock()
            .expect("identities")
            .push(identity.to_owned());
        let source = materialized_path(prepared);
        let directory = store.root().join("steps").join(identity).join("infobase");
        fs::create_dir_all(&directory)?;
        let database = directory.join("1Cv8.1CD");
        fs::copy(source, &database)?;
        Ok(PreparedInfobase::File(FileInfobase::new(
            database,
            ResourceLease::new(Vec::new()),
        )))
    }
}

struct RecordingPort {
    results: Mutex<VecDeque<Result<ProcessOutput, ProcessError>>>,
    requests: Mutex<Vec<ProcessRequest>>,
    write_junit: bool,
}

#[async_trait]
impl ProcessPort for RecordingPort {
    async fn run(
        &self,
        request: ProcessRequest,
        _: CancellationToken,
    ) -> Result<ProcessOutput, ProcessError> {
        if self.write_junit {
            let args = strings(&request.args);
            if let Some(index) = args.iter().position(|arg| arg == "--junit-output") {
                fs::write(&args[index + 1], b"<testsuites/>").expect("fake junit");
            }
        }
        self.requests.lock().expect("requests").push(request);
        self.results
            .lock()
            .expect("results")
            .pop_front()
            .expect("script")
    }
}

impl RecordingPort {
    fn requests(&self) -> Vec<ProcessRequest> {
        self.requests.lock().expect("requests").clone()
    }
}

struct Harness {
    temp: TempDir,
    project: PathBuf,
    prepared_path: PathBuf,
    store: RunStore,
    provider: FakeProvider,
    port: RecordingPort,
    runner: PathBuf,
}

impl Harness {
    async fn execute_syntax(
        &mut self,
        options: &v8_ci::config::SyntaxConfig,
    ) -> v8_ci::steps::syntax::SyntaxResult {
        let context = ExecutorContext::Local(
            LocalExecutor::prepare(
                LocalExecutorConfig {
                    env: BTreeMap::new(),
                },
                HostPolicy::deny_all(),
                ExecutorLayout {
                    project_root: self.project.clone(),
                    run_root: self.store.root().to_path_buf(),
                    docker_executable: self.runner.clone(),
                    runner_executable: self.runner.clone(),
                    run_id: "syntax-test".into(),
                },
                &self.port,
                CancellationToken::new(),
            )
            .await
            .unwrap(),
        );
        let prepared = PreparedInfobase::File(FileInfobase::new(
            self.prepared_path.clone(),
            ResourceLease::new(Vec::new()),
        ));
        v8_ci::steps::syntax::SyntaxStepExecutor::new(
            &self.provider,
            &context,
            RedactionSet::from_secrets([v8_ci::config::SecretString::new("provider-secret")]),
        )
        .execute_with_store_access(
            &mut v8_ci::run_store::RunStoreAccess::new(&mut self.store),
            v8_ci::steps::syntax::SyntaxRequest {
                id: "syntax",
                attempt: 1,
                prepared: &prepared,
                primary_config: self.project.join("v8project.yaml"),
                credentials: None,
                dbms: None,
                options,
            },
            CancellationToken::new(),
        )
        .await
    }

    fn new<const N: usize>(scripts: [Result<ProcessOutput, ProcessError>; N]) -> Self {
        Self::with_version(scripts, "0.11.2")
    }

    fn with_version<const N: usize>(
        scripts: [Result<ProcessOutput, ProcessError>; N],
        version: &str,
    ) -> Self {
        let temp = tempfile::tempdir().expect("temp");
        let project = temp.path().join("project");
        fs::create_dir_all(&project).expect("project");
        fs::write(
            project.join("v8project.yaml"),
            "basePath: .\nworkPath: old\ninfobase:\n  connection: File=old\ntests:\n  va:\n    params_path: VAParams.json\n",
        )
        .expect("config");
        fs::write(
            project.join("VAParams.json"),
            r#"{"ДелатьОтчетВФорматеАллюр":false,"ОтчетAllure":{"КаталогВыгрузкиAllure":"outside","КаталогВыгрузкиAllureБазовый":"outside"}}"#,
        )
        .expect("VA params");
        let runner = temp.path().join("v8-runner.exe");
        fs::write(&runner, b"V8TR_MAINTENANCE_CODE restore-pending retain-junit").expect("runner");
        let store = RunStore::create(temp.path(), RedactionSet::default()).expect("store");
        let prepared_path = store.root().join("prepared/source.1CD");
        fs::create_dir_all(prepared_path.parent().expect("parent")).expect("prepared dir");
        fs::write(&prepared_path, b"prepared").expect("prepared");
        let mut results = VecDeque::new();
        for script in scripts {
            results.push_back(Ok(scripted(0, &version_json().replace("0.11.2", version))));
            results.push_back(script);
        }
        Self {
            temp,
            project,
            prepared_path,
            store,
            provider: FakeProvider {
                identities: Mutex::new(Vec::new()),
                fail: false,
                corrupted: false,
            },
            port: RecordingPort {
                results: Mutex::new(results),
                requests: Mutex::new(Vec::new()),
                write_junit: false,
            },
            runner,
        }
    }

    async fn execute(&mut self, step: TestStep, attempt: u32) -> v8_ci::steps::test::TestResult {
        self.execute_with_log(step, attempt, None).await
    }

    async fn execute_with_log(
        &mut self,
        step: TestStep,
        attempt: u32,
        log: Option<v8_ci::process::ProcessLogContext>,
    ) -> v8_ci::steps::test::TestResult {
        self.execute_id_with_log(
            step,
            attempt,
            match step {
                TestStep::Yaxunit => "yaxunit",
                TestStep::Vanessa => "va",
            },
            log,
        )
        .await
    }

    async fn execute_id_with_log(
        &mut self,
        step: TestStep,
        attempt: u32,
        id: &str,
        log: Option<v8_ci::process::ProcessLogContext>,
    ) -> v8_ci::steps::test::TestResult {
        let context = ExecutorContext::Local(
            LocalExecutor::prepare(
                LocalExecutorConfig {
                    env: BTreeMap::new(),
                },
                HostPolicy {
                    sonar_mounts: Vec::new(),
                    allowed_env: BTreeSet::new(),
                    mount_roots: vec![self.project.clone()],
                    approved_shared_lock_roots: BTreeSet::new(),
                    allure_recovery: None,
                    continuation: Default::default(),
                },
                ExecutorLayout {
                    project_root: self.project.clone(),
                    run_root: self.store.root().to_path_buf(),
                    docker_executable: self.runner.clone(),
                    runner_executable: self.runner.clone(),
                    run_id: "test".to_owned(),
                },
                &self.port,
                CancellationToken::new(),
            )
            .await
            .expect("executor"),
        );
        let prepared = PreparedInfobase::File(FileInfobase::new(
            self.prepared_path.clone(),
            ResourceLease::new(Vec::new()),
        ));
        let mut executor = TestStepExecutor::new(
            &self.provider,
            &context,
            RedactionSet::from_secrets([v8_ci::config::SecretString::new("provider-secret")]),
        );
        if let Some(log) = log {
            executor = executor.with_log(log);
        }
        executor
            .execute(
                &mut self.store,
                TestRequest {
                    selection: None,
                    id,
                    attempt,
                    step,
                    prepared: &prepared,
                    primary_config: self.project.join("v8project.yaml"),
                    credentials: None,
                    dbms: None,
                },
                CancellationToken::new(),
            )
            .await
    }
}

fn fixture(name: &str) -> &'static str {
    match name {
        "test-ok.json" => include_str!("fixtures/runner/test-ok.json"),
        "test-failed.json" => include_str!("fixtures/runner/test-failed.json"),
        "unknown-enum.json" => include_str!("fixtures/runner/unknown-enum.json"),
        _ => panic!("fixture"),
    }
}

fn version_json() -> &'static str {
    include_str!("fixtures/runner/version-ok.json")
}

fn scripted(status: i32, stdout: &str) -> ProcessOutput {
    ProcessOutput {
        status: ProcessStatus::Exited(status),
        stdout: CapturedOutput {
            text: stdout.to_owned(),
            truncated: false,
        },
        stderr: CapturedOutput::default(),
        duration: Duration::from_millis(1),
    }
}

fn strings(args: &[OsString]) -> Vec<String> {
    args.iter()
        .map(|arg| arg.to_string_lossy().into_owned())
        .collect()
}

fn materialized_path(prepared: &PreparedInfobase) -> &Path {
    match prepared {
        PreparedInfobase::File(file) => file.database(),
        PreparedInfobase::Server(_) => panic!("file expected"),
    }
}

fn assert_diagnostics(store: &RunStore, id: &str, attempt: u32) {
    for name in ["v8-runner.json", "stdout.log", "stderr.log", "result.json"] {
        assert!(
            store
                .root()
                .join("steps")
                .join(id)
                .join(format!("attempt-{attempt}/{name}"))
                .is_file(),
            "missing {name}"
        );
    }
}

#[cfg(unix)]
fn create_directory_link(target: &Path, link: &Path) {
    std::os::unix::fs::symlink(target, link).expect("directory symlink");
}

#[cfg(windows)]
fn create_directory_link(target: &Path, link: &Path) {
    let status = std::process::Command::new("cmd")
        .args(["/c", "mklink", "/J"])
        .arg(link)
        .arg(target)
        .status()
        .expect("mklink process");
    assert!(status.success(), "junction creation failed");
}

#[tokio::test]
async fn tagged_groups_publish_separate_attempts_and_rewrite_attachment_sources() {
    let mut harness = Harness::new(std::array::from_fn::<_, 3, _>(|_| {
        Ok(scripted(0, fixture("test-ok.json")))
    }));
    let cases = [
        ("v8.test.va.1", 1),
        ("v8.test.va.2", 1),
        ("v8.test.va.1", 2),
    ];
    for (group, attempt) in cases {
        let allure = harness.store.root().join(format!(
            "steps/{group}/attempt-{attempt}/private/build/out/allure/bdd"
        ));
        fs::create_dir_all(&allure).unwrap();
        fs::write(
            allure.join("same-result.json"),
            [
                if group == "v8.test.va.2" {
                    b"\xEF\xBB\xBF".as_slice()
                } else {
                    b"".as_slice()
                },
                br#"{"steps":[{"attachments":[{"source":"same-attachment.txt"}]}]}"#,
            ]
            .concat(),
        )
        .unwrap();
        fs::write(
            allure.join("same-container.json"),
            b"\xEF\xBB\xBF{\"children\":[]}",
        )
        .unwrap();
        fs::write(
            allure.join("same-attachment.txt"),
            format!("{group}/{attempt}"),
        )
        .unwrap();
        fs::write(allure.join("raw-attachment.json"), b"not a JSON document").unwrap();
        let errors = allure.parent().unwrap().parent().unwrap().join("errors");
        fs::create_dir_all(&errors).unwrap();
        fs::write(errors.join("same-error.txt"), format!("{group}/{attempt}")).unwrap();
    }
    for (group, attempt) in cases {
        let result = harness
            .execute_id_with_log(TestStep::Vanessa, attempt, group, None)
            .await;
        assert_eq!(result.outcome, TestOutcome::Succeeded);
        let root = harness
            .store
            .root()
            .join(format!("results/tests/va/{group}/attempt-{attempt}"));
        let expected_attachment = format!("{group}--attempt-{attempt}--same-attachment.txt");
        let json: serde_json::Value = serde_json::from_slice(
            &fs::read(root.join(format!("{group}--attempt-{attempt}--same-result.json"))).unwrap(),
        )
        .unwrap();
        assert_eq!(
            fs::read(root.join(format!("{group}--attempt-{attempt}--raw-attachment.json")))
                .unwrap(),
            b"not a JSON document"
        );
        assert_eq!(
            json["steps"][0]["attachments"][0]["source"],
            expected_attachment
        );
        assert_eq!(
            fs::read_to_string(root.join(expected_attachment)).unwrap(),
            format!("{group}/{attempt}")
        );
        assert_eq!(
            fs::read_to_string(harness.store.root().join(format!(
                "results/diagnostics/va/{group}/attempt-{attempt}/errors/same-error.txt"
            )))
            .unwrap(),
            format!("{group}/{attempt}")
        );
    }
    let files = cases
        .into_iter()
        .flat_map(|(group, attempt)| {
            let root = harness
                .store
                .root()
                .join(format!("results/tests/va/{group}/attempt-{attempt}"));
            [
                root.join(format!("{group}--attempt-{attempt}--same-result.json")),
                root.join(format!("{group}--attempt-{attempt}--same-attachment.txt")),
            ]
        })
        .collect::<Vec<_>>();
    let batch =
        v8_ci::integrations::allure::collect_result_files(harness.store.root(), &files).unwrap();
    assert_eq!(batch.len(), 6);
}

#[tokio::test]
async fn confirmed_empty_va_requires_absent_or_empty_allure_and_is_saved() {
    let mut record: serde_json::Value = serde_json::from_str(fixture("test-ok.json")).unwrap();
    record["data"]["report"] = serde_json::json!({"summary":{"total":0,"passed":0,"failed":0,"skipped":0,"errors":0},"selection":{"version":1,"source":"vanessa","completed":true,"selected_scenarios":0}});
    for populated in [false, true] {
        let mut harness = Harness::new([Ok(scripted(0, &record.to_string()))]);
        if populated {
            let allure = harness
                .store
                .root()
                .join("steps/v8.test.va.1/attempt-1/private/build/out/allure/bdd");
            fs::create_dir_all(&allure).unwrap();
            fs::write(allure.join("one-result.json"), br#"{"status":"passed"}"#).unwrap();
        }
        let result = harness
            .execute_id_with_log(TestStep::Vanessa, 1, "v8.test.va.1", None)
            .await;
        assert_eq!(
            result.outcome,
            if populated {
                TestOutcome::InfraFailed
            } else {
                TestOutcome::Succeeded
            }
        );
        let history: serde_json::Value =
            serde_json::from_slice(&fs::read(harness.store.root().join("run.json")).unwrap())
                .unwrap();
        assert_eq!(
            history["va_group_executions"]["v8.test.va.1"][0]["empty_selection"],
            !populated
        );
    }
}

#[tokio::test]
async fn local_va_unconfirmed_shutdown_stays_unsafe() {
    let mut harness = Harness::new([Err(ProcessError::Shutdown {
        kind: std::io::ErrorKind::Other,
    })]);
    let result = harness
        .execute_id_with_log(TestStep::Vanessa, 1, "v8.test.va.1", None)
        .await;
    assert_eq!(result.outcome, TestOutcome::InfraFailed);
    assert_eq!(result.failure.unwrap().code, "test.cleanup-uncertain");
    assert!(!harness.store.va_resources_quiescent());
}

#[tokio::test]
async fn syntax_timeout_retains_materialized_base_and_uncertain_shutdown_blocks_cleanup() {
    for (error, quiescent) in [
        (ProcessError::Timeout, true),
        (
            ProcessError::Shutdown {
                kind: std::io::ErrorKind::Other,
            },
            false,
        ),
    ] {
        let mut harness = Harness::new([Err(error)]);
        let result = harness.execute_syntax(&Default::default()).await;
        assert_eq!(result.outcome, StepExecutionOutcome::InfraFailed);
        assert_eq!(result.resources_quiescent, quiescent);
        assert!(materialized_path(result.materialized.as_ref().unwrap()).is_file());
        assert_eq!(harness.store.consumer_resources_quiescent(), quiescent);
        if !quiescent {
            assert!(
                harness
                    .store
                    .cleanup_consumer_infobases("v8.syntax")
                    .is_err()
            );
        }
    }
}
