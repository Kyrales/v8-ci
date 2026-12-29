use assert_cmd::Command;
use sha2::{Digest, Sha256};
use std::collections::BTreeMap;
use std::fs;
use std::io::{Read, Write};
use std::net::TcpListener;
use std::process::Command as StdCommand;
use tempfile::tempdir;
use v8_ci::continuation::GenerationStore;
use v8_ci::domain::{StepId, StepState};

fn minimal_config() -> (tempfile::TempDir, std::path::PathBuf) {
    let temp = tempdir().expect("temporary fixture");
    let seed = temp.path().join("seed.1CD");
    fs::write(&seed, b"immutable-seed").expect("seed fixture");
    fs::write(
        temp.path().join("v8project.yaml"),
        "basePath: .\nformat: DESIGNER\nsource-set: [{name: main, type: CONFIGURATION, path: .}]\nworkPath: build\ninfobase:\n  connection: File=placeholder\n",
    )
    .expect("v8project fixture");
    let config = temp.path().join("v8ci.yaml");
    fs::write(
        &config,
        format!(
            "version: 1\ndefault_pipeline: ci\ninfobase:\n  type: file\n  seed: '{}'\n  user: Admin\npipelines:\n  ci:\n    - v8.prepare\n",
            seed.to_string_lossy().replace('\\', "/")
        ),
    )
    .expect("configuration fixture");
    (temp, config)
}

#[test]
fn validate_rejects_unknown_cfe_before_runner_preflight() {
    let (temp, config) = minimal_config();
    fs::write(temp.path().join("v8project.yaml"),
        "source-set: [{name: Main, type: CONFIGURATION, path: .}, {name: Available, type: EXTENSION, path: .}]\n")
        .unwrap();
    fs::write(&config,
        "version: 2\ndefault_pipeline: ci\npipelines:\n  ci: [{step: v8.make.cfe, extensions: [Absent]}]\n")
        .unwrap();
    let output = Command::cargo_bin("v8-ci")
        .unwrap()
        .env("V8_CI_RUNNER", temp.path().join("missing-runner"))
        .arg("--config")
        .arg(&config)
        .arg("validate")
        .output()
        .unwrap();
    assert_eq!(output.status.code(), Some(2));
    assert!(String::from_utf8_lossy(&output.stderr).contains("unknown extension 'Absent'"));
}

#[test]
fn cli_structural_catalog_and_exact_plan_work_without_unselected_inputs() {
    let (temp, config) = minimal_config();
    fs::write(&config, "version: 2\ndefault_pipeline: ci\ninfobase: {type: file}\npipelines:\n  ci:\n    - v8.prepare\n    - {step: v8.syntax, needs: []}\n    - {step: exec, command: '${MISSING_COMMAND}', env: [MISSING_SECRET]}\n    - report.publish\n    - v8.cleanup\n").unwrap();
    let catalog = Command::cargo_bin("v8-ci")
        .unwrap()
        .arg("--config")
        .arg(&config)
        .args(["plan", "ci", "--catalog-only"])
        .output()
        .unwrap();
    assert!(
        catalog.status.success(),
        "{}",
        String::from_utf8_lossy(&catalog.stderr)
    );
    let json: serde_json::Value = serde_json::from_slice(&catalog.stdout).unwrap();
    assert_eq!(json["catalog_only"], true);
    assert_eq!(json["nodes"].as_array().unwrap().len(), 5);
    assert_eq!(
        json["selection_catalog"]["nodes"][1]["required_ids"],
        serde_json::json!(["v8.prepare"])
    );
    let text = String::from_utf8_lossy(&catalog.stdout);
    assert!(!text.contains("MISSING_COMMAND") && !text.contains("MISSING_SECRET"));
    let plan = Command::cargo_bin("v8-ci")
        .unwrap()
        .arg("--config")
        .arg(&config)
        .args([
            "plan",
            "ci",
            "--only-stage",
            "v8.syntax",
            "--only-stage",
            "v8.prepare",
            "--only-stage",
            "v8.syntax",
        ])
        .output()
        .unwrap();
    assert!(
        plan.status.success(),
        "{}",
        String::from_utf8_lossy(&plan.stderr)
    );
    let json: serde_json::Value = serde_json::from_slice(&plan.stdout).unwrap();
    assert_eq!(
        json["nodes"]
            .as_array()
            .unwrap()
            .iter()
            .map(|n| n["id"].as_str().unwrap())
            .collect::<Vec<_>>(),
        ["v8.prepare", "v8.syntax"]
    );
    assert_eq!(json["selection"]["mode"], "subset");
    assert_eq!(
        json["selection"]["ids"],
        serde_json::json!(["v8.prepare", "v8.syntax"])
    );
    assert!(!temp.path().join("build/v8-ci").exists());
    for command in ["plan", "validate", "run"] {
        let mut process = Command::cargo_bin("v8-ci").unwrap();
        process.arg("--config").arg(&config).arg(command);
        if command == "validate" {
            process.args(["--pipeline", "ci"]);
        } else {
            process.arg("ci");
        }
        let result = process
            .args(["--only-stage", "v8.syntax"])
            .output()
            .unwrap();
        assert_eq!(result.status.code(), Some(2));
        let error = String::from_utf8_lossy(&result.stderr);
        assert!(
            error.contains("v8.prepare") && error.contains("v8.syntax"),
            "{error}"
        );
    }
    assert!(!temp.path().join("build/v8-ci").exists());
}

#[test]
fn cli_cleanup_only_does_not_probe_runner_or_configured_docker_image() {
    let (temp, config) = minimal_config();
    fs::write(&config, "version: 2\ndefault_pipeline: ci\nexecutor: {type: docker, image: '${UNAVAILABLE_IMAGE}'}\npipelines:\n  ci: [v8.prepare, v8.syntax, v8.cleanup]\n").unwrap();
    for command in ["validate", "run"] {
        let mut process = Command::cargo_bin("v8-ci").unwrap();
        process.arg("--config").arg(&config).arg(command);
        if command == "validate" {
            process.args(["--pipeline", "ci"]);
        } else {
            process.arg("ci");
        }
        let result = process
            .args(["--only-stage", "v8.cleanup"])
            .env("V8_CI_RUNNER", temp.path().join("missing-runner.exe"))
            .env("V8_CI_DOCKER", temp.path().join("missing-docker.exe"))
            .output()
            .unwrap();
        assert!(
            result.status.success(),
            "{command}: {}",
            String::from_utf8_lossy(&result.stderr)
        );
    }
}

#[test]
fn cli_graph_through_va_then_continue_syntax_and_report() {
    graph_segment_then_report("--through", "v8.test.va", "success");
}

#[test]
fn cli_before_report_finishes_all_checks_then_publishes_without_checkout() {
    graph_segment_then_report("--before", "report.publish", "success");
}

#[test]
fn cli_before_report_preserves_test_failure_and_still_publishes() {
    graph_segment_then_report("--before", "report.publish", "partial");
}

#[test]
fn cli_cleanup_pending_publishes_partial_report_and_blocks_unverified_cleanup() {
    graph_segment_then_report("--before", "report.publish", "cleanup-pending");
}

#[test]
fn cli_gateway_recovers_partial_report_or_cleanup_after_unsafe_resource_skip() {
    for (route, report_selected, unstarted_build, skipped_nested_build) in [
        ("then", true, false, false), ("else", false, false, false),
        ("else", true, true, false), ("then", false, true, false),
        ("then", true, false, true), ("else", false, false, true),
    ] {
        let routing = if unstarted_build {
            format!("
      - {{id: gate, step: gateway, phase: result, needs: [build], {route}: [report]}}
      - {{id: build, step: v8.make.cf, needs: [unit]}}")
        } else if skipped_nested_build {
            format!("
      - {{id: nested, step: gateway, phase: result, needs: [gate], {route}: [build]}}
      - {{id: gate, step: gateway, phase: result, needs: [unit], then: [nested], else: [report]}}
      - {{id: build, step: v8.make.cf}}")
        } else {
            format!("
      - {{id: nested, step: gateway, phase: result, needs: [gate], {route}: [report]}}
      - {{id: gate, step: gateway, phase: result, needs: [unit], then: [nested]}}")
        };
        let report_needs = if skipped_nested_build { ", needs: [build]" } else { "" };
        let yaml = format!(
            r#"
      - {{id: unit, step: v8.test.yaxunit, needs: [prep]}}
{routing}
      - {{id: report, step: report.publish{report_needs}}}
      - {{id: cleanup, step: v8.cleanup}}
"#
        );
        let GatewayContinuationFixture { temp, binary, policy, context, first, runner } =
            gateway_continuation_fixture(&yaml, "unit");
        let run = find_file_option(&temp.path().join("state"), "run.json").unwrap();
        let mut state: serde_json::Value = serde_json::from_slice(&fs::read(&run).unwrap()).unwrap();
        assert_eq!(state["states"]["gate"]["state"], "pending");
        state["lifecycle"] = serde_json::json!({"phase": "cleanup-pending"});
        state["graph_recovery"] = serde_json::json!({"exit": "infra", "report": null, "cleanup": null});
        state["cumulative_exit"] = "infra".into();
        if unstarted_build {
            assert_eq!(state["states"]["build"]["state"], "pending");
        } else {
            state["states"]["gate"] = serde_json::json!({
                "state": "skipped", "reason": {
                    "code": "policy", "message": "consumer resources are not confirmed quiescent"
                }
            });
            state["states"]["report"] = serde_json::json!({
                "state": "skipped", "reason": {
                    "code": "gateway", "message": "gateway did not choose an output"
                }
            });
            state["states"]["nested"] = state["states"]["report"].clone();
            if skipped_nested_build {
                state["states"]["build"] = state["states"]["report"].clone();
            }
        }
        let docker_identity = serde_json::json!({
            "context": "fake-context", "endpoint": "tcp://unsupported:2375", "image_id": "sha256:fake"
        });
        state["docker_identity"] = docker_identity.clone();
        state["cleanup_blockers"] = serde_json::json!([{
            "step": "unit", "attempt": 1, "consumer": null, "docker_test": true
        }]);
        state["container_observations"] = serde_json::json!([{
            "stage": "unit", "attempt": 1, "operation": uuid::Uuid::new_v4(),
            "id": "", "name": "owned-test-container", "docker": docker_identity,
            "step_label": "v8-test-yaxunit-attempt-1",
        }]);
        fs::write(&run, serde_json::to_vec_pretty(&state).unwrap()).unwrap();
        let docker = fake_docker(&temp);
        let marker = temp.path().join("recoverable-container");
        let run_id = run.parent().unwrap().file_name().unwrap().to_string_lossy();
        fs::write(
            &marker,
            format!("{}|/owned-test-container|{run_id}|v8-test-yaxunit-attempt-1", "a".repeat(64)),
        ).unwrap();

        let command = |target: &str| {
            let mut command = Command::new(&binary);
            command.env("V8_CI_RUNNER", &runner).env("V8_CI_DOCKER", &docker).args([
                "--policy", policy.to_str().unwrap(), "continue",
                "--context", context.to_str().unwrap(), "--through", target,
            ]);
            command
        };
        if report_selected {
            let rejected = command("v8.cleanup").assert().code(3);
            let stderr = String::from_utf8_lossy(&rejected.get_output().stderr);
            assert!(stderr.contains("publish the partial report"), "{stderr}");
        }
        let next = temp.path().join("exports/next");
        let report = || command("report.publish")
            .args(["--handoff", first.to_str().unwrap(), "--handoff-out", next.to_str().unwrap()])
            .assert()
            .code(3);
        if unstarted_build && report_selected {
            for started in ["ready", "running", "pending"] {
                let mut interrupted = state.clone();
                interrupted["states"]["build"] = serde_json::json!({"state": started});
                if started == "pending" {
                    interrupted["attempt_history"]["build"] = serde_json::json!([
                        {"attempt": 1, "outcome": "infra-failed", "duration_ms": 1}
                    ]);
                }
                fs::write(&run, serde_json::to_vec_pretty(&interrupted).unwrap()).unwrap();
                let rejected = report();
                let stderr = String::from_utf8_lossy(&rejected.get_output().stderr);
                assert!(stderr.contains("requires a selected gateway route"), "{stderr}");
                assert!(!next.exists());
            }
            fs::write(&run, serde_json::to_vec_pretty(&state).unwrap()).unwrap();
        }
        let report = report();
        if report_selected {
            assert!(next.join("handoff.json").exists(), "{:?}", report.get_output());
        } else {
            let stderr = String::from_utf8_lossy(&report.get_output().stderr);
            assert!(stderr.contains("requires a selected gateway route"), "{stderr}");
            assert!(!next.exists());
        }
        let cleanup = command("v8.cleanup").assert().code(3);
        let state: serde_json::Value = serde_json::from_slice(&fs::read(&run).unwrap()).unwrap();
        assert_eq!(state["lifecycle"]["phase"], "terminal", "{:?}", cleanup.get_output());
        assert!(!marker.exists());
        assert_eq!(state["states"]["gate"]["state"], if unstarted_build { "pending" } else { "skipped" });
        if unstarted_build {
            assert_eq!(state["states"]["build"]["state"], "pending");
        }
        if skipped_nested_build {
            assert_eq!(state["states"]["build"]["state"], "skipped");
        }
        assert_eq!(state["graph_recovery"]["report"]["state"] == "complete", report_selected);
    }
}

#[test]
fn cli_gateway_continuation_and_preflight_ignore_only_the_saved_excluded_route() {
    let yaml = "
      - {id: syntax, step: v8.syntax, needs: [prep]}
      - {id: gate, step: gateway, phase: checks, needs: [syntax], else: [unit]}
      - {id: unit, step: v8.test.yaxunit, needs: [prep]}
      - {id: cleanup, step: v8.cleanup}
";
    for frontier in ["syntax", "gate"] {
        let GatewayContinuationFixture { temp, binary, policy, context, first, runner } =
            gateway_continuation_fixture(yaml, frontier);
        let run = find_file_option(&temp.path().join("state"), "run.json").unwrap();
        let state: serde_json::Value = serde_json::from_slice(&fs::read(&run).unwrap()).unwrap();
        assert_eq!(state["states"]["unit"]["state"], "pending");
        let saved_yes = frontier == "gate";
        assert_eq!(state["gateway_decisions"]["gate"]["branch"] == "yes", saved_yes);
        for (action, input) in [
            (&["validate", "--staged"][..], "--handoff-in"),
            (&["continue"][..], "--handoff"),
        ] {
            let invocation = Command::new(&binary)
                .env("V8_CI_RUNNER", &runner)
                .args(["--policy", policy.to_str().unwrap()])
                .args(action)
                .args([
                    "--context", context.to_str().unwrap(), "--through", "v8.cleanup",
                    input, first.to_str().unwrap(),
                ])
                .assert();
            if saved_yes {
                invocation.success();
            } else {
                let rejected = invocation.code(2);
                let stderr = String::from_utf8_lossy(&rejected.get_output().stderr);
                assert!(stderr.contains("unit"), "{stderr}");
            }
        }
        if saved_yes {
            let state: serde_json::Value = serde_json::from_slice(&fs::read(&run).unwrap()).unwrap();
            assert_eq!(state["states"]["unit"]["reason"]["code"], "gateway");
            assert_eq!(state["lifecycle"]["phase"], "terminal");
        }
    }
}

struct GatewayContinuationFixture {
    temp: tempfile::TempDir,
    binary: std::path::PathBuf,
    policy: std::path::PathBuf,
    context: std::path::PathBuf,
    first: std::path::PathBuf,
    runner: std::path::PathBuf,
}

fn gateway_continuation_fixture(steps: &str, frontier: &str) -> GatewayContinuationFixture {
    let temp = tempdir().unwrap();
    let workspace = temp.path().join("workspace");
    for dir in ["workspace/src", "state", "exports", "locks", "tools"] {
        fs::create_dir_all(temp.path().join(dir)).unwrap();
    }
    let binary = temp.path().join("tools")
        .join(if cfg!(windows) { "v8-ci.exe" } else { "v8-ci" });
    fs::copy(Command::cargo_bin("v8-ci").unwrap().get_program(), &binary).unwrap();
    let runner = fake_runner(&temp, "success");
    fs::write(workspace.join("seed.1CD"), b"seed").unwrap();
    fs::write(workspace.join("v8project.yaml"), "format: EDT\nworkPath: build\nsource-set:\n  - name: main\n    type: CONFIGURATION\n    path: src\n").unwrap();
    let config = workspace.join("v8ci.yaml");
    fs::write(&config, format!(
        "version: 2\ndefault_pipeline: ci\nscheduling: {{max_parallel: 2}}\ninfobase: {{type: file, seed: seed.1CD}}\npipelines:\n  ci:\n    steps:\n      - {{id: prep, step: v8.prepare}}\n{steps}"
    )).unwrap();
    let policy = temp.path().join("policy.yaml");
    let slash = |name| temp.path().join(name).to_string_lossy().replace('\\', "/");
    fs::write(&policy, format!(
        "continuation:\n  managed_state_roots: {{default: '{}'}}\n  ci_export_roots: ['{}']\n  durable_lock_root: '{}'\n  runner_instance_id: gateway-test\n  process_lease: 30s\n  max_handoff_bytes: 1048576\n  max_handoff_files: 64\n  max_handoff_file_bytes: 524288\n  trusted_tool_roots: ['{}']\n",
        slash("state"), slash("exports"), slash("locks"), slash("tools")
    )).unwrap();
    let context = temp.path().join("context.json");
    fs::write(&context, r#"{"provider":"gitflic","project":"https://gitflic.ru/company/gateway-test","pipeline_id":"42","commit_sha":"0123456789abcdef","ref_name":"main","ref_kind":"branch"}"#).unwrap();
    let first = temp.path().join("exports/first");
    Command::new(&binary)
        .env("V8_CI_RUNNER", &runner)
        .args([
            "--config", config.to_str().unwrap(), "--policy", policy.to_str().unwrap(),
            "run", "ci", "--context", context.to_str().unwrap(), "--through", frontier,
            "--handoff-out", first.to_str().unwrap(),
        ])
        .assert()
        .success();
    GatewayContinuationFixture { temp, binary, policy, context, first, runner }
}

#[test]
fn cli_cleanup_recovers_when_docker_removes_the_container_before_inspect() {
    graph_segment_then_report("--before", "report.publish", "cleanup-pending-vanished");
}

#[test]
fn cli_reexports_first_handoff_after_cleanup_pending() {
    graph_segment_then_report("--before", "report.publish", "cleanup-pending-first-export");
}

#[test]
fn cli_exports_interrupted_cleanup_segment_without_running_cleanup() {
    graph_segment_then_report("--before", "report.publish", "cleanup-pending-cleanup-export");
}

#[test]
fn cli_partial_report_allows_tests_outside_the_completed_segment() {
    graph_segment_then_report("--through", "v8.test.yaxunit", "cleanup-pending-unstarted");
}

#[test]
fn cli_partial_report_uploads_the_incomplete_marker_to_allure() {
    graph_segment_then_report("--before", "report.publish", "cleanup-pending-live");
}

#[test]
fn cli_partial_report_checks_handoff_file_count_before_contacting_allure() {
    graph_segment_then_report("--before", "report.publish", "cleanup-pending-report-budget");
}

#[test]
fn cli_partial_report_keeps_the_link_when_html_exceeds_total_handoff_budget() {
    graph_segment_then_report("--before", "report.publish", "cleanup-pending-oversized-html");
}

#[test]
fn cli_partial_report_does_not_retry_an_ambiguous_allure_mutation() {
    graph_segment_then_report("--before", "report.publish", "cleanup-pending-ambiguous");
}

#[test]
fn cli_partial_report_retries_unapplied_creation_only_for_a_missing_project() {
    for scenario in [
        "cleanup-pending-ambiguous-create-existing",
        "cleanup-pending-ambiguous-create-missing",
    ] {
        graph_segment_then_report("--before", "report.publish", scenario);
    }
}

#[test]
fn cli_reconciles_generated_partial_report_without_allure_retry() {
    graph_segment_then_report(
        "--before",
        "report.publish",
        "cleanup-pending-ambiguous-generate",
    );
}

#[test]
fn cli_resumes_partial_allure_from_confirmed_phase() {
    for phase in ["created", "clean", "batch", "generate"] {
        graph_segment_then_report(
            "--before",
            "report.publish",
            &format!("cleanup-pending-guarded-{phase}"),
        );
    }
}

#[test]
fn cli_partial_report_can_retry_after_allure_denies_the_first_mutation() {
    for scenario in ["cleanup-pending-denied", "cleanup-pending-denied-create-existing"] {
        graph_segment_then_report("--before", "report.publish", scenario);
    }
}

#[test]
fn cli_partial_report_can_finish_staged_result_without_allure_configuration() {
    graph_segment_then_report("--before", "report.publish", "cleanup-pending-staged");
}

#[test]
fn cli_partial_report_checks_secrets_when_resuming_a_completed_report() {
    graph_segment_then_report("--before", "report.publish", "cleanup-pending-resumed-secret");
}

#[test]
fn cli_partial_report_exports_compact_result_when_allure_returns_a_long_url() {
    graph_segment_then_report("--before", "report.publish", "cleanup-pending-long-url");
}

#[test]
fn cli_partial_report_cannot_clean_a_created_project_without_verifying_ownership() {
    graph_segment_then_report("--before", "report.publish", "cleanup-pending-denied-clean");
}

fn graph_segment_then_report(boundary_option: &str, target: &str, scenario: &str) {
    let recover = scenario.starts_with("cleanup-pending");
    let first_export = scenario == "cleanup-pending-first-export";
    let unstarted = scenario == "cleanup-pending-unstarted";
    let resumed_secret = scenario == "cleanup-pending-resumed-secret";
    let long_url = scenario == "cleanup-pending-long-url";
    let staged_result = (scenario == "cleanup-pending-staged")
        .then_some(br#"{"partial":true,"publication":{"outcome":"dry-run"}}"#);
    let ambiguous = scenario == "cleanup-pending-ambiguous";
    let ambiguous_create = scenario.starts_with("cleanup-pending-ambiguous-create-");
    let manual = scenario == "cleanup-pending-ambiguous-generate";
    let guarded = scenario.starts_with("cleanup-pending-guarded-");
    let denied = match scenario {
        "cleanup-pending-denied" | "cleanup-pending-denied-create-existing" =>
            Some("POST /allure-docker-service/projects"),
        "cleanup-pending-denied-clean" => Some("GET /allure-docker-service/clean-results"),
        _ => None,
    };
    let oversized_html = scenario == "cleanup-pending-oversized-html";
    let report_budget = scenario == "cleanup-pending-report-budget";
    let live = scenario == "cleanup-pending-live"
        || ambiguous
        || ambiguous_create
        || manual
        || guarded
        || denied.is_some()
        || oversized_html
        || report_budget
        || long_url;
    let temp = tempdir().unwrap();
    let workspace = temp.path().join("workspace");
    for directory in ["workspace", "state", "exports", "locks", "tools"] {
        fs::create_dir_all(temp.path().join(directory)).unwrap();
    }
    fs::create_dir_all(workspace.join("missing-edt")).unwrap();
    let binary = temp
        .path()
        .join("tools")
        .join(if cfg!(windows) { "v8-ci.exe" } else { "v8-ci" });
    fs::copy(Command::cargo_bin("v8-ci").unwrap().get_program(), &binary).unwrap();
    let runner = fake_runner(
        &temp,
        if guarded {
            "allure-recovery-batches"
        } else if recover {
            "success"
        } else {
            scenario
        },
    );
    fs::write(workspace.join("seed.1CD"), b"seed").unwrap();
    fs::write(workspace.join("exceptions.txt"), "original-known-message\n").unwrap();
    fs::write(workspace.join("VAParams.json"), "{}").unwrap();
    fs::write(workspace.join("v8project.yaml"), "format: EDT\nworkPath: build\nsource-set:\n  - name: main\n    type: CONFIGURATION\n    path: missing-edt\ntests:\n  va:\n    params_path: VAParams.json\n").unwrap();
    let slash = |path: &std::path::Path| path.to_string_lossy().replace('\\', "/");
    let projects_dir = temp.path().join("allure-projects");
    let guarded_allure = guarded
        .then(|| fake_allure_recovery_server(&projects_dir, scenario.rsplit_once('-').unwrap().1));
    let config = workspace.join("v8ci.yaml");
    fs::write(&config, format!("version: 2\ndefault_pipeline: ci\nsyntax:\n  exception_file: exceptions.txt\ninfobase: {{ type: file, seed: seed.1CD }}\nreport:\n  publish:\n    allure:\n      service_url: https://reports.example.org\n      project_id: syntax-tests\n      request_timeout: 5s\n      locks: {{ mode: local, root: '{}' }}\n      publish_mode: dry-run\npipelines:\n  ci:\n    - v8.prepare\n    - step: v8.syntax\n      needs: [v8.prepare]\n    - step: v8.test.yaxunit\n      needs: [v8.prepare]\n    - step: v8.test.va\n      needs: [v8.test.yaxunit]\n    - report.publish\n    - v8.cleanup\n", slash(&temp.path().join("locks/report")))).unwrap();
    if boundary_option == "--before" {
        let mut yaml = fs::read_to_string(&config)
            .unwrap()
            .replace("https://reports.example.org", "${LATER_REPORT_URL}")
            .replace(
                "    - report.publish",
                "    - step: v8.test.va\n      needs: [v8.test.yaxunit]\n    - report.publish",
            );
        if live {
            yaml = yaml.replace("publish_mode: dry-run", "publish_mode: live");
        }
        if guarded {
            yaml = yaml.replace("locks: { mode: local,", "locks: { mode: shared,");
        }
        if resumed_secret {
            yaml = yaml.replace(
                "      publish_mode: dry-run",
                "      auth: {enabled: true, username: ci, password: '${RECOVERY_TEST_SECRET}'}\n      publish_mode: dry-run",
            );
        }
        fs::write(&config, yaml).unwrap();
    }
    let policy = temp.path().join("policy.yaml");
    fs::write(&policy, format!("continuation:\n  managed_state_roots: {{ default: '{}' }}\n  ci_export_roots: ['{}']\n  durable_lock_root: '{}'\n  runner_instance_id: graph-test\n  process_lease: 30s\n  max_handoff_bytes: 1048576\n  max_handoff_files: 64\n  max_handoff_file_bytes: 524288\n  trusted_tool_roots: ['{}']\n", slash(&temp.path().join("state")), slash(&temp.path().join("exports")), slash(&temp.path().join("locks")), slash(binary.parent().unwrap()))).unwrap();
    if oversized_html || long_url {
        let text = fs::read_to_string(&policy).unwrap()
            .replace("max_handoff_bytes: 1048576", "max_handoff_bytes: 102400")
            .replace("max_handoff_file_bytes: 524288", "max_handoff_file_bytes: 102400");
        fs::write(&policy, text).unwrap();
    }
    let mut policy_yaml = fs::read_to_string(&policy).unwrap();
    if guarded {
        policy_yaml = policy_yaml.replace("max_handoff_files: 64", "max_handoff_files: 256");
    }
    let recovery_policy = guarded_allure.as_ref().map(|(url, _)| {
        let lock_root = temp.path().join("locks/report");
        fs::create_dir(&lock_root).unwrap();
        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            fs::set_permissions(&lock_root, fs::Permissions::from_mode(0o700)).unwrap();
        }
        format!("approved_shared_lock_roots: ['{0}']\nallure_recovery:\n  service_url: '{url}'\n  projects_root: '{1}'\n  lock_root: '{0}'\n",
            slash(&lock_root), slash(&projects_dir))
    }).unwrap_or_default();
    fs::write(
        &policy,
        format!(
            "allowed_env: [LATER_REPORT_URL, RECOVERY_TEST_SECRET]\n{recovery_policy}{policy_yaml}"
        ),
    )
    .unwrap();
    let context = temp.path().join("context.json");
    fs::write(&context, r#"{"provider":"gitflic","project":"https://gitflic.ru/company/graph-test","pipeline_id":"42","commit_sha":"0123456789abcdef","ref_name":"main","ref_kind":"branch"}"#).unwrap();
    let first = temp.path().join("exports/first");
    if boundary_option == "--before" {
        Command::new(&binary)
            .env("V8_CI_RUNNER", &runner)
            .env_remove("LATER_REPORT_URL")
            .args([
                "--config",
                config.to_str().unwrap(),
                "--policy",
                policy.to_str().unwrap(),
                "validate",
                "--staged",
                "--pipeline",
                "ci",
                "--before",
                target,
                "--context",
                context.to_str().unwrap(),
                "--handoff-out",
                first.to_str().unwrap(),
            ])
            .assert()
            .success();
        assert!(find_file_option(&temp.path().join("state"), "run.json").is_none());
    }
    Command::new(&binary)
        .env("V8_CI_RUNNER", &runner)
        .env_remove("LATER_REPORT_URL")
        .args([
            "--config",
            config.to_str().unwrap(),
            "--policy",
            policy.to_str().unwrap(),
            "run",
            "ci",
            boundary_option,
            target,
            "--context",
            context.to_str().unwrap(),
            "--handoff-out",
            first.to_str().unwrap(),
        ])
        .assert()
        .code(if scenario == "partial" { 1 } else { 0 });
    let calls = fs::read_to_string(temp.path().join("runner-calls.log")).unwrap();
    assert!(
        calls
            .lines()
            .any(|line| line.split_whitespace().any(|token| token == "syntax"))
            == (boundary_option == "--before"),
        "syntax must follow the selected boundary: {calls}"
    );
    let first_run = find_file_option(&temp.path().join("state"), "run.json").unwrap();
    let mut first_state: serde_json::Value =
        serde_json::from_slice(&fs::read(&first_run).unwrap()).unwrap();
    assert_eq!(first_state["states"]["report.publish"]["state"], "pending");
    if boundary_option == "--before" {
        assert_eq!(
            first_state["states"]["v8.test.va.barrier"]["state"],
            "succeeded"
        );
    }
    if recover {
        // Simulate reopening the graph after a crash. Keep the real test frontier
        // and handoff from the previous process, including registered artifacts.
        if first_export {
            let mut interrupted = first_state.clone();
            interrupted["cleanup_blockers"] = serde_json::json!([{
                "step": "v8.test.yaxunit", "attempt": 1, "consumer": null, "docker_test": true,
            }]);
            fs::write(&first_run, serde_json::to_vec_pretty(&interrupted).unwrap()).unwrap();
            let rejected = Command::new(&binary)
                .args([
                    "--policy", policy.to_str().unwrap(), "continue",
                    "--context", context.to_str().unwrap(), "--through", "v8.cleanup",
                ])
                .assert()
                .code(3);
            let stderr = String::from_utf8_lossy(&rejected.get_output().stderr);
            assert!(stderr.contains("interrupted before cleanup-pending was saved"), "{stderr}");
        }
        first_state["lifecycle"] = serde_json::json!({"phase": "cleanup-pending"});
        first_state["graph_recovery"] =
            serde_json::json!({"exit": "infra", "report": null, "cleanup": null});
        if resumed_secret {
            let result_path = "results/publications/report.publish/result.json";
            let result = br#"{"partial":true,"publication":{"outcome":"disabled"}}"#;
            let root = first_run.parent().unwrap();
            let destination = root.join(result_path);
            fs::create_dir_all(destination.parent().unwrap()).unwrap();
            fs::write(destination, result).unwrap();
            let digest = format!("{:x}", Sha256::digest(result));
            first_state["artifacts"][result_path] = serde_json::json!({
                "relative_path": result_path, "size": result.len(), "sha256": digest,
            });
            first_state["graph_recovery"]["result_sha256"] = digest.into();
            first_state["graph_recovery"]["report"] = serde_json::json!({"state": "complete"});
            let secret_path = first_state["artifacts"].as_object().unwrap().keys()
                .find(|path| path.starts_with("results/tests/")).unwrap();
            fs::write(root.join(secret_path), b"recovery-secret-canary").unwrap();
        }
        if let Some(result) = staged_result {
            let staging = uuid::Uuid::new_v4();
            let path = first_run.parent().unwrap().join("staging").join(staging.to_string());
            fs::create_dir_all(&path).unwrap();
            fs::write(path.join("report.json"), result).unwrap();
            first_state["graph_recovery"]["result_staging"] = serde_json::json!(staging);
            first_state["graph_recovery"]["result_sha256"] =
                serde_json::json!(format!("{:x}", Sha256::digest(result)));
        }
        first_state["cumulative_exit"] = "infra".into();
        if scenario == "cleanup-pending-cleanup-export" {
            for step in first_state["states"].as_object_mut().unwrap().values_mut() {
                if step["state"] == "pending" {
                    *step = serde_json::json!({"state": "succeeded"});
                }
            }
            let root = first_run.parent().unwrap();
            let path = root.join("generation.json");
            let mut generation: serde_json::Value =
                serde_json::from_slice(&fs::read(&path).unwrap()).unwrap();
            let number = generation["generation"].as_u64().unwrap();
            first_state["handoff_targets"] = serde_json::json!({number.to_string(): "v8.cleanup"});
            generation["state"] = "executing".into();
            generation["attempt_id"] = uuid::Uuid::new_v4().to_string().into();
            generation["lease_deadline_unix_ms"] = 0.into();
            fs::write(&path, serde_json::to_vec_pretty(&generation).unwrap()).unwrap();
            fs::write(&first_run, serde_json::to_vec_pretty(&first_state).unwrap()).unwrap();
            let output = temp.path().join("exports/cleanup-segment");
            let export = Command::new(&binary)
                .args([
                    "--policy", policy.to_str().unwrap(), "continue",
                    "--handoff", first.to_str().unwrap(), "--context", context.to_str().unwrap(),
                    "--through", "v8.cleanup", "--handoff-out", output.to_str().unwrap(),
                ])
                .assert()
                .code(3);
            let stderr = String::from_utf8_lossy(&export.get_output().stderr);
            assert!(output.join("handoff.json").exists(), "{stderr}");
            let package: serde_json::Value =
                serde_json::from_slice(&fs::read(output.join("handoff.json")).unwrap()).unwrap();
            let run: serde_json::Value =
                serde_json::from_slice(&fs::read(&first_run).unwrap()).unwrap();
            assert_eq!(run["lifecycle"]["phase"], "cleanup-pending");
            assert!(run["graph_recovery"]["cleanup"].is_null());
            #[derive(serde::Serialize)]
            struct Checkpoint<'a> {
                exit: &'a serde_json::Value,
                report: &'a serde_json::Value,
                cleanup: &'a serde_json::Value,
                #[serde(skip_serializing_if = "serde_json::Value::is_null")]
                result_sha256: &'a serde_json::Value,
            }
            let checkpoint = &run["graph_recovery"];
            let digest = format!("{:x}", Sha256::digest(serde_json::to_vec(&(
                &package["frontier"],
                Checkpoint {
                    exit: &checkpoint["exit"], report: &checkpoint["report"],
                    cleanup: &checkpoint["cleanup"], result_sha256: &checkpoint["result_sha256"],
                },
                serde_json::from_value::<Vec<v8_ci::continuation::HandoffArtifact>>(
                    package["artifacts"].clone(),
                ).unwrap(),
            )).unwrap()));
            generation["state"] = "handoff-pending".into();
            generation["pending_export_sha256"] = digest.into();
            generation["pending_next_nonce"] = package["nonce"].clone();
            fs::write(&path, serde_json::to_vec_pretty(&generation).unwrap()).unwrap();
            let replay = Command::new(&binary)
                .args([
                    "--policy", policy.to_str().unwrap(), "continue",
                    "--handoff", first.to_str().unwrap(), "--context", context.to_str().unwrap(),
                    "--through", "v8.cleanup", "--handoff-out", output.to_str().unwrap(),
                ])
                .assert()
                .code(3);
            let generation = GenerationStore::open(root).unwrap().record().unwrap();
            assert_eq!(generation.generation, number + 1, "{:?}", replay.get_output());
            assert_eq!(fs::read_to_string(temp.path().join("runner-calls.log")).unwrap(), calls);
            return;
        }
        if first_export {
            let run_path = first.join("run.json");
            let mut diagnostic: serde_json::Value =
                serde_json::from_slice(&fs::read(&run_path).unwrap()).unwrap();
            diagnostic["lifecycle"] = first_state["lifecycle"].clone();
            diagnostic["cumulative_exit"] = first_state["cumulative_exit"].clone();
            let diagnostic = serde_json::to_vec_pretty(&diagnostic).unwrap();
            fs::write(run_path, &diagnostic).unwrap();
            let manifest_path = first.join("handoff.json");
            let mut manifest: v8_ci::continuation::HandoffManifestV1 =
                serde_json::from_slice(&fs::read(&manifest_path).unwrap()).unwrap();
            let artifact = manifest
                .artifacts
                .iter_mut()
                .find(|artifact| artifact.path == std::path::Path::new("run.json"))
                .unwrap();
            artifact.size = diagnostic.len() as u64;
            artifact.sha256 = format!("{:x}", Sha256::digest(&diagnostic));
            first_state["graph_recovery"]["initial_handoff"] = serde_json::json!({
                "target": target, "manifest": manifest,
            });
            let manifest_bytes = serde_json::to_vec_pretty(&manifest).unwrap();
            fs::write(manifest_path, &manifest_bytes).unwrap();
            first_state["handoff_manifests"]["1"] =
                format!("{:x}", Sha256::digest(serde_json::to_vec(&manifest).unwrap())).into();
            fs::write(&first_run, serde_json::to_vec_pretty(&first_state).unwrap()).unwrap();
            fs::rename(&first, temp.path().join("unpublished-first")).unwrap();
            let retry = |target: &str| {
                let mut command = Command::new(&binary);
                command.env_remove("LATER_REPORT_URL").args([
                    "--policy", policy.to_str().unwrap(), "continue",
                    "--context", context.to_str().unwrap(), "--through", target,
                    "--handoff-out", first.to_str().unwrap(),
                ]);
                command
            };
            retry("v8.test.yaxunit").assert().code(3);
            assert!(!first.exists());
            let artifact = manifest
                .artifacts
                .iter()
                .find(|artifact| artifact.path.starts_with("results/tests"))
                .unwrap();
            let artifact_path = first_run.parent().unwrap().join(&artifact.path);
            let original_artifact = fs::read(&artifact_path).unwrap();
            fs::write(&artifact_path, b"tampered").unwrap();
            let rejected = retry(target).assert().code(3);
            let stderr = String::from_utf8_lossy(&rejected.get_output().stderr);
            assert!(stderr.contains("handoff file integrity mismatch"), "{stderr}");
            assert!(!first.exists());
            fs::write(artifact_path, original_artifact).unwrap();
            let replay = retry(target).assert().code(3);
            let stderr = String::from_utf8_lossy(&replay.get_output().stderr);
            assert!(first.exists(), "{stderr}");
            assert_eq!(fs::read(first.join("handoff.json")).unwrap(), manifest_bytes);
            assert_eq!(fs::read_to_string(temp.path().join("runner-calls.log")).unwrap(), calls);
            let generation = GenerationStore::open(first_run.parent().unwrap())
                .unwrap().record().unwrap();
            assert_eq!(generation.generation, 1);
            assert_eq!(generation.state, v8_ci::continuation::GenerationState::Ready);
        }
        if !live && !unstarted && !first_export && !resumed_secret {
            let path = find_file_option(first_run.parent().unwrap(), "generation.json").unwrap();
            let mut generation: serde_json::Value = serde_json::from_slice(&fs::read(&path).unwrap()).unwrap();
            let number = generation["generation"].as_u64().unwrap();
            first_state["handoff_targets"] = serde_json::json!({number.to_string(): "v8.cleanup"});
            first_state["final_segment_without_export"] = number.into();
            generation["state"] = "executing".into();
            generation["attempt_id"] = uuid::Uuid::new_v4().to_string().into();
            generation["lease_deadline_unix_ms"] = u64::MAX.into();
            fs::write(&path, serde_json::to_vec_pretty(&generation).unwrap()).unwrap();
        }
        fs::write(&first_run, serde_json::to_vec_pretty(&first_state).unwrap()).unwrap();
        if unstarted {
            assert_eq!(first_state["states"]["v8.test.va"]["state"], "pending");
            for state in ["running", "ready", "pending"] {
                let mut interrupted = first_state.clone();
                interrupted["states"]["v8.test.va"] = serde_json::json!({"state": state});
                if state == "pending" {
                    interrupted["attempt_history"]["v8.test.va"] = serde_json::json!([
                        {"attempt": 1, "outcome": "infra-failed", "duration_ms": 1}
                    ]);
                }
                fs::write(&first_run, serde_json::to_vec_pretty(&interrupted).unwrap()).unwrap();
                let rejected = Command::new(&binary)
                    .args(["--policy", policy.to_str().unwrap(), "continue", "--handoff", first.to_str().unwrap(),
                        "--context", context.to_str().unwrap(), "--through", "report.publish",
                        "--handoff-out", temp.path().join("exports/interrupted").to_str().unwrap()])
                    .assert().code(3);
                assert!(String::from_utf8_lossy(&rejected.get_output().stderr)
                    .contains("partial report requires a closed test frontier"), "state={state}");
            }
            fs::write(&first_run, serde_json::to_vec_pretty(&first_state).unwrap()).unwrap();
        }
        if !resumed_secret {
        let cleanup = Command::new(&binary)
            .args([
                "--policy",
                policy.to_str().unwrap(),
                "continue",
                "--context",
                context.to_str().unwrap(),
                "--through",
                "v8.cleanup",
            ])
            .assert()
            .code(3);
        assert!(
            String::from_utf8_lossy(&cleanup.get_output().stderr)
                .contains("publish the partial report before cleanup")
        );
        }
        if !live {
            let manifest = first.join("handoff.json");
            let original = fs::read(&manifest).unwrap();
            let mut shortened: serde_json::Value = serde_json::from_slice(&original).unwrap();
            assert!(shortened["outcomes"].as_object_mut().unwrap().remove("v8.prepare").is_some());
            fs::write(&manifest, serde_json::to_vec_pretty(&shortened).unwrap()).unwrap();
            let attempt = Command::new(&binary)
                .args(["--policy", policy.to_str().unwrap(), "continue", "--handoff", first.to_str().unwrap(),
                    "--context", context.to_str().unwrap(), "--through", "report.publish", "--handoff-out",
                    temp.path().join("exports/shortened").to_str().unwrap()])
                .assert().code(3);
            assert!(String::from_utf8_lossy(&attempt.get_output().stderr)
                .contains("durable continuation generation is stale, active or ambiguous"));
            fs::write(manifest, original).unwrap();
        }
    }
    fs::write(workspace.join("exceptions.txt"), "modified-known-message\n").unwrap();
    fs::remove_file(workspace.join("v8project.yaml")).unwrap();
    let second = temp.path().join("exports/second");
    let no_requests = report_budget.then(|| TcpListener::bind("127.0.0.1:0").unwrap());
    if report_budget {
        let manifest: v8_ci::continuation::HandoffManifestV1 =
            serde_json::from_slice(&fs::read(first.join("handoff.json")).unwrap()).unwrap();
        let policy_yaml = fs::read_to_string(&policy).unwrap().replace(
            "max_handoff_files: 64",
            &format!("max_handoff_files: {}", manifest.artifacts.len() + 1),
        );
        fs::write(&policy, policy_yaml).unwrap();
    }
    let mut allure = (live && !report_budget && !guarded).then(|| {
        fake_allure_server_with_marker(
            true,
            if manual {
                Some("GET /allure-docker-service/generate-report")
            } else if ambiguous {
                Some("GET /allure-docker-service/clean-results")
            } else if ambiguous_create {
                Some("POST /allure-docker-service/projects")
            } else {
                None
            },
            denied,
            ambiguous,
            oversized_html,
            long_url,
        )
    });
    let mut report_command = Command::new(&binary);
    report_command.env("V8_CI_RUNNER", &runner);
    if let Some(listener) = &no_requests {
        report_command.env("LATER_REPORT_URL", format!("http://{}/", listener.local_addr().unwrap()));
    } else if resumed_secret {
        report_command.env_remove("LATER_REPORT_URL").env("RECOVERY_TEST_SECRET", "recovery-secret-canary");
    } else if staged_result.is_some() {
        report_command.env_remove("LATER_REPORT_URL");
    } else {
        report_command.env(
            "LATER_REPORT_URL",
            allure
                .as_ref()
                .or(guarded_allure.as_ref())
                .map_or("https://reports.example.org", |(url, _)| url.as_str()),
        );
    }
    let report_attempt = report_command
        .args([
            "--policy",
            policy.to_str().unwrap(),
            "continue",
            "--handoff",
            first.to_str().unwrap(),
            "--context",
            context.to_str().unwrap(),
            "--through",
            "report.publish",
            "--handoff-out",
            second.to_str().unwrap(),
        ])
        .assert()
        .code(if recover {
            3
        } else if scenario == "partial" {
            1
        } else {
            0
        });
    if resumed_secret {
        let stderr = String::from_utf8_lossy(&report_attempt.get_output().stderr);
        assert!(stderr.contains("handoff contains a configured secret value"), "{stderr}");
        assert!(!second.exists());
        return;
    }
    if let Some(listener) = no_requests {
        let stderr = String::from_utf8_lossy(&report_attempt.get_output().stderr);
        assert!(stderr.contains("partial report result exceeds the handoff budget"), "{stderr}");
        listener.set_nonblocking(true).unwrap();
        assert!(matches!(listener.accept(), Err(error) if error.kind() == std::io::ErrorKind::WouldBlock));
        let saved: serde_json::Value = serde_json::from_slice(&fs::read(first_run).unwrap()).unwrap();
        assert!(saved["graph_recovery"]["report"].is_null());
        assert!(!second.exists());
        return;
    }
    let mut manually_confirmed_url = None;
    if let Some((url, server)) = guarded_allure {
        let state: serde_json::Value =
            serde_json::from_slice(&fs::read(&first_run).unwrap()).unwrap();
        let recovery = &state["graph_recovery"];
        assert!(recovery["report"].is_null());
        let batches = match scenario.rsplit_once('-').unwrap().1 {
            "created" | "clean" => 0,
            "batch" => 1,
            "generate" => 2,
            _ => unreachable!(),
        };
        assert_eq!(recovery["publication_checkpoint"]["batches"], batches);
        assert!(!second.exists());
        let path = find_file_option(first_run.parent().unwrap(), "generation.json").unwrap();
        let mut generation: serde_json::Value =
            serde_json::from_slice(&fs::read(&path).unwrap()).unwrap();
        generation["lease_deadline_unix_ms"] = 0.into();
        fs::write(&path, serde_json::to_vec_pretty(&generation).unwrap()).unwrap();
        Command::new(&binary)
            .env("LATER_REPORT_URL", &url)
            .args([
                "--policy",
                policy.to_str().unwrap(),
                "continue",
                "--handoff",
                first.to_str().unwrap(),
                "--context",
                context.to_str().unwrap(),
                "--through",
                "report.publish",
                "--handoff-out",
                second.to_str().unwrap(),
            ])
            .assert()
            .code(3);
        server.join().unwrap();
        let result: serde_json::Value = serde_json::from_slice(
            &fs::read(second.join("results/publications/report.publish/result.json")).unwrap(),
        )
        .unwrap();
        assert_eq!(result["partial"], true);
        assert_eq!(result["publication"]["outcome"], "published");
        return;
    }
    let mut previous_allure_url = None;
    if let Some((url, server)) = allure.take() {
        server.join().unwrap();
        previous_allure_url = Some(url.clone());
        if manual {
            let run = first_run.parent().unwrap();
            let state: serde_json::Value =
                serde_json::from_slice(&fs::read(&first_run).unwrap()).unwrap();
            let pending = &state["graph_recovery"]["report"];
            assert_eq!(pending["phase"], "generate-report");
            let report_url =
                format!("{url}allure-docker-service/projects/syntax-tests/reports/12/index.html");
            let reconcile = |operation: &str, outcome: &str, report_url: Option<&str>| {
                let mut cmd = Command::new(&binary);
                cmd.env("LATER_REPORT_URL", &url).args([
                    "--policy",
                    policy.to_str().unwrap(),
                    "reconcile-allure",
                    "--run-id",
                    run.file_name().unwrap().to_str().unwrap(),
                    "--context",
                    context.to_str().unwrap(),
                    "--operation",
                    operation,
                    "--phase",
                    "generate-report",
                    "--outcome",
                    outcome,
                ]);
                if let Some(report_url) = report_url {
                    cmd.args(["--report-url", report_url]);
                }
                cmd.assert()
            };
            let operation = pending["operation"].as_str().unwrap();
            reconcile(&uuid::Uuid::new_v4().to_string(), "unknown", None).code(3);
            reconcile(operation, "unknown", None).code(0);
            reconcile(
                operation,
                "applied",
                Some(&report_url.replace("syntax-tests", "other")),
            )
            .code(2);
            reconcile(operation, "applied", Some(&report_url)).code(0);
            reconcile(operation, "applied", Some(&report_url)).code(0);
            reconcile(operation, "no-effect", None).code(3);
            let path = find_file_option(run, "generation.json").unwrap();
            let mut generation: serde_json::Value =
                serde_json::from_slice(&fs::read(&path).unwrap()).unwrap();
            generation["lease_deadline_unix_ms"] = 0.into();
            fs::write(&path, serde_json::to_vec_pretty(&generation).unwrap()).unwrap();
            Command::new(&binary)
                .env("LATER_REPORT_URL", url)
                .args([
                    "--policy",
                    policy.to_str().unwrap(),
                    "continue",
                    "--handoff",
                    first.to_str().unwrap(),
                    "--context",
                    context.to_str().unwrap(),
                    "--through",
                    "report.publish",
                    "--handoff-out",
                    second.to_str().unwrap(),
                ])
                .assert()
                .code(3);
            manually_confirmed_url = Some(report_url);
        }
    }
    if denied.is_some() {
        let run = first_run.parent().unwrap();
        let state: serde_json::Value = serde_json::from_slice(&fs::read(&first_run).unwrap()).unwrap();
        assert!(state["graph_recovery"]["report"].is_null());
        let path = find_file_option(run, "generation.json").unwrap();
        let mut generation: serde_json::Value = serde_json::from_slice(&fs::read(&path).unwrap()).unwrap();
        generation["lease_deadline_unix_ms"] = 0.into();
        fs::write(&path, serde_json::to_vec_pretty(&generation).unwrap()).unwrap();
        let project_exists = scenario == "cleanup-pending-denied-clean";
        if project_exists {
            let foreign = TcpListener::bind("127.0.0.1:0").unwrap();
            let target = format!("http://{}/", foreign.local_addr().unwrap());
            let attempt = Command::new(&binary)
                .env("LATER_REPORT_URL", target)
                .args(["--policy", policy.to_str().unwrap(), "continue", "--handoff", first.to_str().unwrap(),
                    "--context", context.to_str().unwrap(), "--through", "report.publish",
                    "--handoff-out", second.to_str().unwrap()])
                .assert().code(3);
            assert!(String::from_utf8_lossy(&attempt.get_output().stderr).contains("Allure target or recovery policy changed"));
            foreign.set_nonblocking(true).unwrap();
            assert!(matches!(foreign.accept(), Err(error) if error.kind() == std::io::ErrorKind::WouldBlock));
            let mut generation: serde_json::Value = serde_json::from_slice(&fs::read(&path).unwrap()).unwrap();
            generation["lease_deadline_unix_ms"] = 0.into();
            fs::write(&path, serde_json::to_vec_pretty(&generation).unwrap()).unwrap();
        }
        let address = previous_allure_url.as_deref().unwrap()
            .trim_start_matches("http://").trim_end_matches('/');
        let listener = TcpListener::bind(address).expect("reuse the same Allure endpoint");
        if scenario == "cleanup-pending-denied-create-existing" {
            let (url, server) = fake_allure_server_on(listener, true, None, None, true, false, false, Some(1));
            let retry = Command::new(&binary).env("LATER_REPORT_URL", url)
                .args(["--policy", policy.to_str().unwrap(), "continue", "--handoff", first.to_str().unwrap(),
                    "--context", context.to_str().unwrap(), "--through", "report.publish",
                    "--handoff-out", second.to_str().unwrap()])
                .assert().code(3);
            assert!(String::from_utf8_lossy(&retry.get_output().stderr)
                .contains("Allure results verification is required"));
            server.join().unwrap();
            assert!(!second.exists());
            return;
        }
        if project_exists {
            let retry = Command::new(&binary)
                .env("LATER_REPORT_URL", previous_allure_url.as_deref().unwrap())
                .args(["--policy", policy.to_str().unwrap(), "continue", "--handoff", first.to_str().unwrap(),
                    "--context", context.to_str().unwrap(), "--through", "report.publish",
                    "--handoff-out", second.to_str().unwrap()])
                .assert().code(3);
            assert!(String::from_utf8_lossy(&retry.get_output().stderr)
                .contains("Allure results verification is required"));
            listener.set_nonblocking(true).unwrap();
            assert!(matches!(listener.accept(), Err(error) if error.kind() == std::io::ErrorKind::WouldBlock));
            assert!(!second.exists());
            return;
        }
        let (url, server) = fake_allure_server_on(
            listener,
            true,
            None,
            None,
            project_exists,
            false,
            false,
            None,
        );
        Command::new(&binary)
            .env("LATER_REPORT_URL", url)
            .args([
                "--policy",
                policy.to_str().unwrap(),
                "continue",
                "--handoff",
                first.to_str().unwrap(),
                "--context",
                context.to_str().unwrap(),
                "--through",
                "report.publish",
                "--handoff-out",
                second.to_str().unwrap(),
            ])
            .assert()
            .code(3);
        server.join().unwrap();
        let result: serde_json::Value = serde_json::from_slice(
            &fs::read(second.join("results/publications/report.publish/result.json")).unwrap()
        ).unwrap();
        assert_eq!(result["publication"]["outcome"], "published");
        return;
    }
    if ambiguous || ambiguous_create {
        let run = first_run.parent().unwrap();
        let phase = if ambiguous_create {
            "create-project"
        } else {
            "clean-results"
        };
        let message = String::from_utf8_lossy(&report_attempt.get_output().stderr);
        assert!(
            message.contains("requires reconciliation")
                && message.contains(&format!("phase={phase}")),
            "{message}"
        );
        let path = find_file_option(run, "generation.json").unwrap();
        let mut generation: serde_json::Value = serde_json::from_slice(&fs::read(&path).unwrap()).unwrap();
        generation["lease_deadline_unix_ms"] = 0.into();
        fs::write(&path, serde_json::to_vec_pretty(&generation).unwrap()).unwrap();
        let retry = Command::new(&binary)
            .env_remove("LATER_REPORT_URL")
            .args(["--policy", policy.to_str().unwrap(), "continue", "--handoff", first.to_str().unwrap(),
                "--context", context.to_str().unwrap(), "--through", "report.publish",
                "--handoff-out", second.to_str().unwrap()])
            .assert().code(3);
        let stderr = String::from_utf8_lossy(&retry.get_output().stderr);
        assert!(
            stderr.contains("requires reconciliation")
                && stderr.contains(&format!("phase={phase}")),
            "{stderr}"
        );
        assert!(!second.exists());
        let state: serde_json::Value =
            serde_json::from_slice(&fs::read(&first_run).unwrap()).unwrap();
        assert_eq!(state["lifecycle"]["phase"], "cleanup-pending");
        assert_eq!(state["database_payloads"], first_state["database_payloads"]);
        let url = previous_allure_url.as_deref().unwrap();
        let operation = state["graph_recovery"]["report"]["operation"]
            .as_str()
            .unwrap();
        Command::new(&binary)
            .env("LATER_REPORT_URL", url)
            .args([
                "--policy",
                policy.to_str().unwrap(),
                "reconcile-allure",
                "--run-id",
                run.file_name().unwrap().to_str().unwrap(),
                "--context",
                context.to_str().unwrap(),
                "--operation",
                operation,
                "--phase",
                phase,
                "--outcome",
                "no-effect",
            ])
            .assert()
            .success();
        generation["lease_deadline_unix_ms"] = 0.into();
        fs::write(&path, serde_json::to_vec_pretty(&generation).unwrap()).unwrap();
        let listener =
            TcpListener::bind(url.trim_start_matches("http://").trim_end_matches('/')).unwrap();
        if ambiguous_create {
            let exists = scenario.ends_with("-existing");
            let (_, server) = fake_allure_server_on(
                listener,
                true,
                None,
                None,
                exists,
                false,
                false,
                exists.then_some(1),
            );
            let result = Command::new(&binary)
                .env("LATER_REPORT_URL", url)
                .args([
                    "--policy",
                    policy.to_str().unwrap(),
                    "continue",
                    "--handoff",
                    first.to_str().unwrap(),
                    "--context",
                    context.to_str().unwrap(),
                    "--through",
                    "report.publish",
                    "--handoff-out",
                    second.to_str().unwrap(),
                ])
                .assert()
                .code(3);
            server.join().unwrap();
            assert_eq!(second.exists(), !exists);
            if exists {
                assert!(
                    String::from_utf8_lossy(&result.get_output().stderr)
                        .contains("Allure results verification is required")
                );
            }
            return;
        }
        let retry = Command::new(&binary)
            .env("LATER_REPORT_URL", url)
            .args([
                "--policy",
                policy.to_str().unwrap(),
                "continue",
                "--handoff",
                first.to_str().unwrap(),
                "--context",
                context.to_str().unwrap(),
                "--through",
                "report.publish",
                "--handoff-out",
                second.to_str().unwrap(),
            ])
            .assert()
            .code(3);
        assert!(
            String::from_utf8_lossy(&retry.get_output().stderr)
                .contains("Allure results verification is required")
        );
        listener.set_nonblocking(true).unwrap();
        assert!(
            matches!(listener.accept(), Err(error) if error.kind() == std::io::ErrorKind::WouldBlock)
        );
        return;
    }
    let calls = fs::read_to_string(temp.path().join("runner-calls.log")).unwrap();
    for command in ["push", "syntax", "yaxunit", "va"] {
        assert_eq!(
            calls
                .lines()
                .filter(|line| line.split_whitespace().any(|token| token == command))
                .count(),
            if unstarted && matches!(command, "va" | "syntax") {
                0
            } else if command == "va" && boundary_option == "--before" {
                2
            } else {
                1
            },
            "{command}: {calls}"
        );
    }
    let run = find_file_option(&temp.path().join("state"), "run.json").unwrap();
    let root = run.parent().unwrap();
    assert_eq!(
        fs::read_to_string(root.join("inputs/syntax-exceptions.txt")).unwrap(),
        "original-known-message\n"
    );
    if recover {
        let report_bytes =
            fs::read(second.join("results/publications/report.publish/result.json")).unwrap();
        if let Some(expected) = staged_result {
            assert_eq!(report_bytes, expected);
        }
        let report: serde_json::Value = serde_json::from_slice(&report_bytes).unwrap();
        assert_eq!(report["partial"], true);
        assert_eq!(
            report["publication"]["outcome"],
            if live { "published" } else { "dry-run" }
        );
        if long_url {
            assert_eq!(report["report_url_omitted"], true);
            assert_eq!(report["publication"]["report_url"], "");
            let local: serde_json::Value = serde_json::from_slice(
                &fs::read(root.join("recovery-report.full.json")).unwrap(),
            ).unwrap();
            assert_eq!(local["publication"]["report_url"].as_str().unwrap(), long_allure_report_url());
            assert!(!second.join("recovery-report.full.json").exists());
        } else if oversized_html {
            assert_eq!(report["publication"]["report_url"], "https://reports.invalid/e2e");
            assert_eq!(report["publication"]["emailable"]["reason"], "oversized");
            assert!(!second.join("results/publications/report.publish/report.html").exists());
        } else if let Some(url) = manually_confirmed_url {
            assert_eq!(report["publication"]["report_url"], url);
            assert_eq!(report["publication"]["emailable"]["state"], "unavailable");
        } else if live {
            let artifact = report["publication"]["emailable"]["artifact"].as_str().unwrap();
            assert_eq!(fs::read(second.join(artifact)).unwrap(), b"<html>exact e2e report</html>");
        }
        let diagnostic: serde_json::Value =
            serde_json::from_slice(&fs::read(second.join("run.json")).unwrap()).unwrap();
        assert_eq!(diagnostic["lifecycle"]["phase"], "cleanup-pending");
        assert!(diagnostic.get("graph_recovery").is_none());
        assert!(!second.join("allure-publication-plan.json").exists());
        assert_eq!(diagnostic["states"]["report.publish"]["state"], "pending");
        if unstarted {
            assert_eq!(diagnostic["states"]["v8.test.va"]["state"], "pending");
            return;
        }
        if first_export {
            return;
        }
        if !live {
            use sha2::{Digest, Sha256};
            #[derive(serde::Serialize)]
            struct RecoveryCheckpoint<'a> {
                exit: &'a serde_json::Value,
                report: &'a serde_json::Value,
                cleanup: &'a serde_json::Value,
                result_sha256: &'a serde_json::Value,
                result_staging: &'a serde_json::Value,
                #[serde(skip_serializing_if = "serde_json::Value::is_null")]
                initial_handoff: &'a serde_json::Value,
            }
            let manifest = |folder: &std::path::Path| -> v8_ci::continuation::HandoffManifestV1 {
                serde_json::from_slice(&fs::read(folder.join("handoff.json")).unwrap()).unwrap()
            };
            let incoming = manifest(&first);
            let outgoing = manifest(&second);
            let state: serde_json::Value = serde_json::from_slice(&fs::read(&run).unwrap()).unwrap();
            let checkpoint = &state["graph_recovery"];
            let digest = format!("{:x}", Sha256::digest(serde_json::to_vec(&(
                &outgoing.frontier,
                RecoveryCheckpoint {
                    exit: &checkpoint["exit"],
                    report: &checkpoint["report"],
                    cleanup: &checkpoint["cleanup"],
                    result_sha256: &checkpoint["result_sha256"],
                    result_staging: &checkpoint["result_staging"],
                    initial_handoff: &checkpoint["initial_handoff"],
                },
                &outgoing.artifacts,
            )).unwrap()));
            let path = find_file_option(root, "generation.json").unwrap();
            fs::write(&path, serde_json::to_vec_pretty(&serde_json::json!({
                "version": 1, "generation": incoming.generation, "nonce": incoming.nonce,
                "state": "handoff-pending", "attempt_id": uuid::Uuid::new_v4(),
                "lease_deadline_unix_ms": 0, "journal_cursor": 0,
                "pending_export_sha256": digest, "pending_next_nonce": outgoing.nonce,
            })).unwrap()).unwrap();
            let replay = Command::new(&binary)
                .args(["--policy", policy.to_str().unwrap(), "continue", "--handoff", first.to_str().unwrap(),
                    "--context", context.to_str().unwrap(), "--through", "report.publish",
                    "--handoff-out", second.to_str().unwrap()])
                .assert().code(3);
            assert!(!String::from_utf8_lossy(&replay.get_output().stderr).contains("pending handoff export differs"));
            let generation: serde_json::Value = serde_json::from_slice(&fs::read(path).unwrap()).unwrap();
            assert_eq!(generation["generation"], outgoing.generation);
            assert_eq!(generation["state"], "ready");
            assert_eq!(manifest(&second), outgoing);
        }
        let cleanup = Command::new(&binary)
            .args([
                "--policy",
                policy.to_str().unwrap(),
                "continue",
                "--handoff",
                second.to_str().unwrap(),
                "--context",
                context.to_str().unwrap(),
                "--through",
                "v8.cleanup",
            ])
            .assert()
            .code(3);
        assert!(
            String::from_utf8_lossy(&cleanup.get_output().stderr)
                .contains("recover this graph before deleting")
        );
        let state: serde_json::Value = serde_json::from_slice(&fs::read(&run).unwrap()).unwrap();
        assert_eq!(state["lifecycle"]["phase"], "cleanup-pending");
        assert_eq!(state["database_payloads"], first_state["database_payloads"]);
        if !live || manual {
            let mut state = state;
            let docker = serde_json::json!({
                "context": "fake-context", "endpoint": "tcp://unsupported:2375", "image_id": "sha256:fake"
            });
            state["docker_identity"] = docker.clone();
            state["cleanup_blockers"] = serde_json::json!([{
                "step": "v8.test.va.2", "attempt": 1, "consumer": "v8.test.va.2", "docker_test": true
            }]);
            state["container_observations"] = serde_json::json!([{
                "stage": "v8.test.va.2", "attempt": 1, "operation": uuid::Uuid::new_v4(),
                "id": "", "name": "owned-test-container", "docker": docker,
                "step_label": "v8-test-va-2-attempt-1",
            }]);
            fs::write(&run, serde_json::to_vec_pretty(&state).unwrap()).unwrap();
            let docker = fake_docker(&temp);
            let marker = temp.path().join("recoverable-container");
            let absent = Command::new(&binary)
                .env("V8_CI_DOCKER", &docker)
                .args(["--policy", policy.to_str().unwrap(), "continue", "--context",
                    context.to_str().unwrap(), "--through", "v8.cleanup"])
                .assert().code(3);
            assert!(String::from_utf8_lossy(&absent.get_output().stderr).contains("cleanup is uncertain"));
            let id = "a".repeat(64);
            let owner = format!("{id}|/owned-test-container|{}|v8-test-va-2-attempt-1", root.file_name().unwrap().to_string_lossy());
            fs::write(&marker, format!("{id}|/owned-test-container|foreign-run|v8-test-va-2-attempt-1")).unwrap();
            let foreign = Command::new(&binary)
                .env("V8_CI_DOCKER", &docker)
                .args(["--policy", policy.to_str().unwrap(), "continue", "--context",
                    context.to_str().unwrap(), "--through", "v8.cleanup"])
                .assert().code(3);
            assert!(String::from_utf8_lossy(&foreign.get_output().stderr).contains("ownership could not be verified"));
            assert!(marker.exists());
            let still_unverified: serde_json::Value =
                serde_json::from_slice(&fs::read(&run).unwrap()).unwrap();
            assert_eq!(still_unverified["container_observations"][0]["id"], "");
            fs::write(&marker, owner).unwrap();
            let vanished_before_inspect = scenario == "cleanup-pending-vanished";
            if vanished_before_inspect {
                fs::write(temp.path().join("remove-container-on-inspect"), b"").unwrap();
                let inspection = Command::new(&binary)
                    .env("V8_CI_DOCKER", &docker)
                    .args(["--policy", policy.to_str().unwrap(), "continue", "--context",
                        context.to_str().unwrap(), "--through", "v8.cleanup"])
                    .assert().code(3);
                assert!(String::from_utf8_lossy(&inspection.get_output().stderr)
                    .contains("ownership could not be verified"));
                assert!(!marker.exists());
                let saved: serde_json::Value =
                    serde_json::from_slice(&fs::read(&run).unwrap()).unwrap();
                assert_eq!(saved["lifecycle"]["phase"], "cleanup-pending");
                assert_eq!(saved["container_observations"][0]["id"], id);
            }
            for _ in 0..2 {
                Command::new(&binary)
                    .env("V8_CI_DOCKER", &docker)
                    .args(["--policy", policy.to_str().unwrap(), "continue", "--context",
                        context.to_str().unwrap(), "--through", "v8.cleanup"])
                    .assert().code(3);
                let state: serde_json::Value = serde_json::from_slice(&fs::read(&run).unwrap()).unwrap();
                assert_eq!(state["lifecycle"]["phase"], "terminal");
                assert_eq!(state["terminal_exit"], "infra");
                assert_eq!(state["database_payloads"], serde_json::json!([]));
            }
            let trace = fs::read_to_string(temp.path().join("docker-calls.log")).unwrap();
            assert!(trace.lines().any(|line| line.contains(&format!("id={id}"))));
            assert!(trace.lines().any(|line| line.contains("name=^/owned-test-container$")));
            assert_eq!(trace.lines().filter(|line| line.contains(&format!("rm --force --volumes {id}"))).count(), usize::from(!vanished_before_inspect));
            assert!(!marker.exists());
            assert!(root.join("results/publications/report.publish/result.json").is_file());
        }
        return;
    }
    let evidence: serde_json::Value = serde_json::from_slice(
        &fs::read(root.join("results/evidence/allure-dry-run.json")).unwrap(),
    )
    .unwrap();
    assert_eq!(
        evidence["files"].as_array().unwrap().len(),
        if boundary_option == "--before" { 4 } else { 3 }
    );
    let state: serde_json::Value = serde_json::from_slice(&fs::read(&run).unwrap()).unwrap();
    assert_eq!(
        state["attempt_history"]["report.publish"]
            .as_array()
            .unwrap()
            .len(),
        1
    );
}

fn write_pipeline(config: &std::path::Path, include_default: bool, steps: &[&str]) {
    let seed = config.parent().expect("config parent").join("seed.1CD");
    let default = if include_default {
        "default_pipeline: ci\n"
    } else {
        ""
    };
    let steps = steps
        .iter()
        .map(|step| format!("    - {step}\n"))
        .collect::<String>();
    fs::write(
        config,
        format!(
            "version: 1\n{default}infobase:\n  type: file\n  seed: '{}'\n  user: Admin\npipelines:\n  ci:\n{steps}",
            seed.to_string_lossy().replace('\\', "/")
        ),
    )
    .expect("configuration fixture");
}

#[cfg(windows)]
#[test]
fn cli_graph_cancel_resume_keeps_barriers() {
    use std::os::windows::process::CommandExt;
    use windows_sys::Win32::System::Console::GenerateConsoleCtrlEvent;
    let (temp, config) = minimal_config();
    for directory in ["state", "exports", "locks", "tools"] {
        fs::create_dir_all(temp.path().join(directory)).unwrap();
    }
    let binary = temp.path().join("tools/v8-ci.exe");
    fs::copy(Command::cargo_bin("v8-ci").unwrap().get_program(), &binary).unwrap();
    let runner = fake_runner(&temp, "syntax-hang");
    let slash = |path: &std::path::Path| path.to_string_lossy().replace('\\', "/");
    let policy = temp.path().join("policy.yaml");
    fs::write(&policy, format!("continuation:\n  managed_state_roots: {{ default: '{}' }}\n  ci_export_roots: ['{}']\n  durable_lock_root: '{}'\n  runner_instance_id: graph-cancel-test\n  process_lease: 30s\n  max_handoff_bytes: 1048576\n  max_handoff_files: 64\n  max_handoff_file_bytes: 524288\n  trusted_tool_roots: ['{}']\n", slash(&temp.path().join("state")), slash(&temp.path().join("exports")), slash(&temp.path().join("locks")), slash(binary.parent().unwrap()))).unwrap();
    fs::write(&config, "version: 2\ndefault_pipeline: ci\ninfobase: { type: file, seed: seed.1CD }\npipelines:\n  ci:\n    - v8.prepare\n    - step: v8.syntax\n      needs: [v8.prepare]\n    - step: v8.test.yaxunit\n      needs: [v8.syntax]\n    - v8.cleanup\n").unwrap();
    let context = temp.path().join("context.json");
    fs::write(&context, r#"{"provider":"gitflic","project":"https://gitflic.ru/company/graph-cancel-test","pipeline_id":"42","commit_sha":"0123456789abcdef","ref_name":"main","ref_kind":"branch"}"#).unwrap();
    let second = temp.path().join("exports/second");
    let mut child = StdCommand::new(&binary)
        .creation_flags(0x0000_0200)
        .env("V8_CI_RUNNER", &runner)
        .stdout(fs::File::create(temp.path().join("cancel.stdout")).unwrap())
        .stderr(fs::File::create(temp.path().join("cancel.stderr")).unwrap())
        .args([
            "--config",
            config.to_str().unwrap(),
            "--policy",
            policy.to_str().unwrap(),
            "run",
            "ci",
            "--context",
            context.to_str().unwrap(),
            "--through",
            "v8.test.yaxunit",
            "--handoff-out",
            second.to_str().unwrap(),
        ])
        .spawn()
        .unwrap();
    let deadline = std::time::Instant::now() + std::time::Duration::from_secs(15);
    let marker = temp.path().join("runner-calls.log.syntax-started");
    while !marker.exists() && std::time::Instant::now() < deadline {
        assert!(
            child.try_wait().unwrap().is_none(),
            "continue exited before syntax started"
        );
        std::thread::sleep(std::time::Duration::from_millis(20));
    }
    if !marker.exists() {
        child.kill().unwrap();
        panic!("syntax did not start");
    }
    assert_ne!(unsafe { GenerateConsoleCtrlEvent(1, child.id()) }, 0);
    let status = loop {
        if let Some(status) = child.try_wait().unwrap() {
            break status;
        }
        if std::time::Instant::now() >= deadline {
            child.kill().unwrap();
            panic!("cancellation did not drain syntax");
        }
        std::thread::sleep(std::time::Duration::from_millis(20));
    };
    assert_eq!(
        status.code(),
        Some(130),
        "{}",
        fs::read_to_string(temp.path().join("cancel.stderr")).unwrap()
    );
    let run = find_file_option(&temp.path().join("state"), "run.json").unwrap();
    let before: serde_json::Value = serde_json::from_slice(&fs::read(&run).unwrap()).unwrap();
    assert_eq!(before["states"]["v8.syntax"]["state"], "cancelled");
    assert!(
        second.join("handoff.json").is_file(),
        "cancelled segment must export its terminal state"
    );
    let resumed = Command::new(&binary)
        .env("V8_CI_RUNNER", &runner)
        .args([
            "--policy",
            policy.to_str().unwrap(),
            "continue",
            "--handoff",
            second.to_str().unwrap(),
            "--context",
            context.to_str().unwrap(),
            "--through",
            "v8.cleanup",
        ])
        .output()
        .unwrap();
    assert_eq!(
        resumed.status.code(),
        Some(130),
        "continuation must preserve cancellation: {}",
        String::from_utf8_lossy(&resumed.stderr)
    );
    let calls = fs::read_to_string(temp.path().join("runner-calls.log")).unwrap();
    assert_eq!(
        calls
            .lines()
            .filter(|line| line.split_whitespace().any(|token| token == "syntax"))
            .count(),
        1,
        "cancelled syntax must not restart"
    );
    assert!(
        !calls
            .lines()
            .any(|line| line.split_whitespace().any(|token| token == "yaxunit")),
        "cancelled producer must block its consumer"
    );
    let after: serde_json::Value = serde_json::from_slice(&fs::read(&run).unwrap()).unwrap();
    assert_eq!(after["states"]["v8.syntax"]["state"], "cancelled");
    assert_eq!(after["states"]["v8.cleanup"]["state"], "succeeded");
}

fn fake_runner(temp: &tempfile::TempDir, scenario: &str) -> std::path::PathBuf {
    let source = temp.path().join("fake-v8-runner.rs");
    fs::write(
        &source,
        include_str!("fixtures/fake-v8-runner.rs")
            .replace("__SCENARIO__", scenario)
            .replace(
                "__SENTINEL__",
                &format!(
                    "{:?}",
                    temp.path().join("runner-calls.log").to_string_lossy()
                ),
            ),
    )
    .expect("fake runner source");
    let executable = temp.path().join(if cfg!(windows) {
        "v8-runner.exe"
    } else {
        "v8-runner"
    });
    let status = StdCommand::new("rustc")
        .args(["--edition=2024", "-o"])
        .arg(&executable)
        .arg(&source)
        .status()
        .expect("compile fake runner");
    assert!(status.success(), "fake runner compilation failed");
    executable
}

fn fake_server_tool(temp: &tempfile::TempDir) -> std::path::PathBuf {
    fake_server_tool_with_corruption(temp, None)
}

fn fake_server_tool_with_corruption(
    temp: &tempfile::TempDir,
    corrupted_ref: Option<&str>,
) -> std::path::PathBuf {
    let source = temp.path().join("fake-server-tool.rs");
    let trace = temp.path().join("server-calls.log");
    let terminated = temp.path().join("server-session-terminated");
    fs::write(
        &source,
        format!(
            r#"use std::io::Write;
fn main() {{
    let args = std::env::args().skip(1).collect::<Vec<_>>();
    writeln!(std::fs::OpenOptions::new().create(true).append(true).open({trace:?}).unwrap(), "{{}}", args.join(" ")).unwrap();
    if args.iter().any(|value| value == "/RestoreIB") && {corrupted_ref:?}.is_some_and(|reference: &str| args.iter().any(|value| value.ends_with(reference))) {{
        eprintln!("Информационная база разрушена fixture-secret");
        std::process::exit(1);
    }}
    if let Some(position) = args.iter().position(|value| value == "/DumpIB") {{
        std::fs::write(&args[position + 1], b"snapshot").unwrap();
    }}
    if args.iter().any(|value| value == "/RestoreIB") && args.iter().any(|value| value == "/N") {{
        std::process::exit(255);
    }}
    if args.starts_with(&["cluster".into(), "list".into()]) {{
        println!("cluster : 11111111-1111-1111-1111-111111111111\nhost : cluster.example\nport : 1541");
    }}
    if args.starts_with(&["infobase".into(), "summary".into(), "list".into()]) {{
        println!("infobase : aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa\nname : ci_prepare\n\ninfobase : bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb\nname : ci_yaxunit\n\ninfobase : cccccccc-cccc-cccc-cccc-cccccccccccc\nname : ci_va\n\ninfobase : eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee\nname : ci_syntax");
    }}
    if args.starts_with(&["session".into(), "list".into()]) && !std::path::Path::new({terminated:?}).exists() {{
        println!("session : dddddddd-dddd-dddd-dddd-dddddddddddd\ninfobase : aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    }}
    if args.starts_with(&["session".into(), "terminate".into()]) {{
        std::fs::write({terminated:?}, []).unwrap();
    }}
}}"#,
            trace = trace,
            terminated = terminated,
            corrupted_ref = corrupted_ref,
        ),
    )
    .unwrap();
    let executable = temp.path().join(if cfg!(windows) {
        "server-tool.exe"
    } else {
        "server-tool"
    });
    assert!(
        StdCommand::new("rustc")
            .args(["--edition=2024", "-o"])
            .arg(&executable)
            .arg(&source)
            .status()
            .unwrap()
            .success()
    );
    executable
}

fn fake_server_probe(temp: &tempfile::TempDir, stdout: &str) -> std::path::PathBuf {
    let source = temp.path().join("fake-server-probe.rs");
    fs::write(
        &source,
        format!("fn main() {{ println!(\"{{}}\", {stdout:?}); }}\n"),
    )
    .expect("fake server probe source");
    let executable = temp.path().join(if cfg!(windows) {
        "server-probe.exe"
    } else {
        "server-probe"
    });
    assert!(
        StdCommand::new("rustc")
            .args(["--edition=2024", "-o"])
            .arg(&executable)
            .arg(&source)
            .status()
            .expect("compile fake server probe")
            .success()
    );
    executable
}

fn write_server_config(temp: &tempfile::TempDir, config: &std::path::Path) {
    let root = temp.path().to_string_lossy().replace('\\', "/");
    fs::write(temp.path().join("seed.dt"), b"seed").expect("server seed");
    fs::write(
        config,
        format!(
            "version: 1\ndefault_pipeline: ci\ninfobase:\n  type: server\n  seed: '{root}/seed.dt'\n  server: cluster.example:1545\n  user: Admin\n  dbms:\n    kind: postgresql\n    server: db.example\n    user: postgres\n    password: '${{PG_PASSWORD}}'\n  databases:\n    prepare: ci_prepare\n    yaxunit: ci_yaxunit\n    va: ci_va\n  locks:\n    mode: local\n    root: '{root}/locks'\n    timeout: 1s\npipelines:\n  ci:\n    - v8.prepare\n"
        ),
    )
    .expect("server configuration");
}

fn fake_docker(temp: &tempfile::TempDir) -> std::path::PathBuf {
    fake_docker_with_seed_probe(temp, true)
}

fn fake_docker_with_seed_probe(temp: &tempfile::TempDir, seed_exists: bool) -> std::path::PathBuf {
    let source = temp.path().join("fake-docker.rs");
    let trace = temp.path().join("docker-calls.log");
    fs::write(
        &source,
        format!(
            r#"use std::io::Write;
fn main() {{
    let args = std::env::args().skip(1).collect::<Vec<_>>();
    writeln!(std::fs::OpenOptions::new().create(true).append(true).open({trace:?}).unwrap(), "{{}}", args.join(" ")).unwrap();
    let mut args = args;
    while args.first().is_some_and(|arg| arg == "--config" || arg == "--context") {{ args.drain(..2); }}
    if args.starts_with(&["context".into(), "show".into()]) {{ println!("fake-context"); return; }}
    if args.starts_with(&["context".into(), "inspect".into()]) {{
        if args.iter().any(|arg| arg.contains("json")) {{
            println!("{{{{\"Name\":\"fake-context\",\"Endpoints\":{{{{\"docker\":{{{{\"Host\":\"tcp://unsupported:2375\"}}}}}}}}}}}}");
        }} else {{ println!("tcp://unsupported:2375"); }}
        return;
    }}
    if args.starts_with(&["image".into(), "inspect".into()]) {{ println!("sha256:fake"); return; }}
    let recoverable = std::path::Path::new({trace:?}).with_file_name("recoverable-container");
    if args.starts_with(&["ps".into(), "--all".into()]) {{
        if recoverable.exists() {{
            if args.last().is_some_and(|format| format.contains(".Label")) {{
                println!("{{}}", std::fs::read_to_string(&recoverable).unwrap());
            }} else {{
                println!("{{}}", "a".repeat(64));
            }}
        }}
        return;
    }}
    if args.first().is_some_and(|arg| arg == "inspect") && recoverable.exists() {{
        if recoverable.with_file_name("remove-container-on-inspect").exists() {{
            std::fs::remove_file(&recoverable).unwrap();
            std::process::exit(1);
        }}
        println!("{{}}", std::fs::read_to_string(&recoverable).unwrap());
        return;
    }}
    if args.starts_with(&["rm".into(), "--force".into(), "--volumes".into()]) && recoverable.exists() {{
        assert_eq!(args[3], "a".repeat(64));
        std::fs::remove_file(&recoverable).unwrap();
        return;
    }}
    let volumes = args.windows(2).filter(|pair| pair[0] == "--volume").map(|pair| pair[1].clone()).collect::<Vec<_>>();
    let map = |value: &str| -> std::path::PathBuf {{
        let normalized = value.replace('\\', "/");
        for volume in &volumes {{
            if let Some(marker) = volume.find(":/v8-ci-run:") {{
                if let Some(relative) = normalized.strip_prefix("/v8-ci-run") {{ return std::path::PathBuf::from(&volume[..marker]).join(relative.trim_start_matches('/')); }}
            }}
        }}
        std::path::PathBuf::from(value)
    }};
    let image = args.iter().position(|value| value == "sha256:fake").unwrap();
    let command = &args[image + 1..];
    if command.get(3).map(String::as_str) == Some("designer-source-copy") {{
        if std::path::Path::new({trace:?}).with_file_name("source-copy-fail").exists() {{ std::process::exit(1); }}
        std::fs::create_dir_all(map(&command[5])).unwrap();
        return;
    }}
    if command.iter().any(|value| value == "version") {{ println!("{{{{\"ok\":true,\"command\":\"version\",\"duration_ms\":1,\"data\":{{{{\"name\":\"v8-runner\",\"version\":\"0.11.2\"}}}},\"warnings\":[],\"steps\":[],\"error\":null}}}}"); return; }}
    if command.first().map(String::as_str) == Some("/usr/bin/test") {{
        if !{seed_exists} {{ std::process::exit(1); }}
        return;
    }}
    if command.first().map(String::as_str) == Some("cp") {{ let target = map(&command[2]); std::fs::write(target, b"image-seed").unwrap(); return; }}
    if command.first().map(String::as_str) == Some("rac") {{
        if command.get(1..3) == Some(&["cluster".into(), "list".into()]) {{
            println!("cluster : 11111111-1111-1111-1111-111111111111\nhost : cluster.example\nport : 1541");
        }}
        if command.get(1..4) == Some(&["infobase".into(), "summary".into(), "list".into()]) {{
            println!("infobase : aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa\nname : ci_prepare\n\ninfobase : bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb\nname : ci_yaxunit\n\ninfobase : cccccccc-cccc-cccc-cccc-cccccccccccc\nname : ci_va");
        }}
        return;
    }}
    if command.first().map(String::as_str) == Some("1cv8") {{
        if let Some(position) = command.iter().position(|value| value == "/DumpIB") {{
            let target = map(&command[position + 1]);
            if let Some(parent) = target.parent() {{ std::fs::create_dir_all(parent).unwrap(); }}
            std::fs::write(target, b"snapshot").unwrap();
        }}
        return;
    }}
    if command.iter().any(|value| value == "push") {{ println!("{{{{\"ok\":true,\"command\":\"push\",\"duration_ms\":1,\"data\":{{{{\"ok\":true,\"provider_dispatched\":true,\"provider\":null,\"steps\":[{{{{\"source_set\":\"main\",\"mode\":\"full\",\"ok\":true,\"message\":null,\"duration_ms\":1}}}}],\"duration_ms\":1}}}},\"warnings\":[],\"steps\":[]}}}}"); return; }}
    if command.iter().any(|value| value == "test") {{
        if let Some(position) = command.iter().position(|value| value == "--junit-output") {{ let target = map(&command[position + 1]); std::fs::write(target, b"<testsuites/>").unwrap(); }}
        println!("{{{{\"ok\":true,\"command\":\"test\",\"duration_ms\":1,\"data\":{{{{\"ok\":true,\"target\":\"all\",\"mode\":\"compact\",\"error_kind\":null,\"diagnostics\":[],\"retained_paths\":null,\"report\":null,\"execution\":{{{{\"status\":\"succeeded\",\"errors\":[],\"diagnostics\":[],\"payload\":null}}}}}}}},\"warnings\":[],\"steps\":[]}}}}"); return;
    }}
    std::process::exit(3);
}}"#,
            trace = trace
        ),
    )
    .unwrap();
    let executable = temp.path().join(if cfg!(windows) {
        "docker.exe"
    } else {
        "docker"
    });
    assert!(
        StdCommand::new("rustc")
            .args(["--edition=2024", "-o"])
            .arg(&executable)
            .arg(&source)
            .status()
            .unwrap()
            .success()
    );
    executable
}

#[test]
fn runtime_validation_failure_terminalizes_and_cleans_run() {
    let (temp, config) = minimal_config();
    fs::write(
        &config,
        "version: 1\ndefault_pipeline: ci\nexecutor:\n  type: docker\n  image: fake-image\ninfobase:\n  type: file\n  seed: image:/seed/base.1cd\npipelines:\n  ci:\n    - v8.prepare\n",
    )
    .unwrap();
    let docker = fake_docker_with_seed_probe(&temp, false);

    Command::cargo_bin("v8-ci")
        .unwrap()
        .env("V8_CI_DOCKER", docker)
        .args(["--config", config.to_str().unwrap(), "run"])
        .assert()
        .code(3);

    let run = single_run_root(&temp);
    let record: serde_json::Value =
        serde_json::from_slice(&fs::read(run.join("run.json")).unwrap()).unwrap();
    assert_eq!(record["terminal_exit"], "infra");
    assert_eq!(record["lifecycle"]["phase"], "terminal");
    assert!(record["cleanup"].is_object());
}

#[test]
fn summary_write_failure_terminalizes_and_cleans_prepared_database() {
    let (temp, config) = minimal_config();
    let runner = fake_runner(&temp, "summary-failure");

    Command::cargo_bin("v8-ci")
        .unwrap()
        .env("V8_CI_RUNNER", runner)
        .args(["--config", config.to_str().unwrap(), "run"])
        .assert()
        .code(3);

    let run = single_run_root(&temp);
    let record: serde_json::Value =
        serde_json::from_slice(&fs::read(run.join("run.json")).unwrap()).unwrap();
    assert_eq!(record["terminal_exit"], "infra");
    assert_eq!(record["lifecycle"]["phase"], "terminal");
    assert!(
        record["cleanup"]["removed"]
            .as_array()
            .unwrap()
            .iter()
            .any(|path| path == "prepared/1Cv8.1CD")
    );
    assert!(!run.join("prepared/1Cv8.1CD").exists());
}

#[test]
fn plan_is_static_and_prints_the_stable_dag() {
    let (temp, config) = minimal_config();
    let runner = fake_runner(&temp, "success");

    let output = Command::cargo_bin("v8-ci")
        .expect("v8-ci binary")
        .env("V8_CI_RUNNER", runner)
        .args([
            "--config",
            config.to_str().expect("UTF-8 config"),
            "plan",
            "ci",
        ])
        .output()
        .expect("run plan");

    assert!(
        output.status.success(),
        "stderr: {}",
        String::from_utf8_lossy(&output.stderr)
    );
    let plan: serde_json::Value = serde_json::from_slice(&output.stdout).expect("plan JSON");
    assert_eq!(plan["nodes"][0]["id"], "v8.prepare");
    assert!(!temp.path().join("runner-calls.log").exists());
}

#[test]
fn banner_shows_resolved_default_and_explicit_profiles() {
    let (_temp, config) = minimal_config();
    let yaml = fs::read_to_string(&config).unwrap();
    fs::write(
        &config,
        format!("{yaml}\ndefault_profile: file\nprofiles:\n  file: {{}}\n  alternate: {{}}\n"),
    )
    .unwrap();
    for (args, profile) in [
        (vec![], "file"),
        (vec!["--profile", "alternate"], "alternate"),
    ] {
        let output = Command::cargo_bin("v8-ci")
            .unwrap()
            .args(["--config", config.to_str().unwrap(), "plan", "ci"])
            .args(args)
            .output()
            .unwrap();
        assert!(
            output.status.success(),
            "{}",
            String::from_utf8_lossy(&output.stderr)
        );
        let stderr = String::from_utf8_lossy(&output.stderr);
        let expected = format!(
            "v8-ci version {}, profile {profile}, pipeline ci",
            env!("CARGO_PKG_VERSION")
        );
        assert_eq!(
            stderr
                .lines()
                .filter(|line| line.starts_with("v8-ci version "))
                .collect::<Vec<_>>(),
            [expected]
        );
        serde_json::from_slice::<serde_json::Value>(&output.stdout).unwrap();
    }
}

#[test]
fn missing_explicit_config_is_a_configuration_error() {
    let temp = tempdir().expect("temporary fixture");
    let missing = temp.path().join("missing.yaml");

    Command::cargo_bin("v8-ci")
        .expect("v8-ci binary")
        .args([
            "--config",
            missing.to_str().expect("UTF-8 config"),
            "plan",
            "ci",
        ])
        .assert()
        .code(2);
}

#[test]
fn validate_rejects_inconsistent_va_dependencies_before_runtime_checks() {
    for explicit_pipeline in [false, true] {
        let (temp, config) = minimal_config();
        fs::write(&config, "version: 2\ndefault_pipeline: ci\ninfobase: { type: file, seed: seed.1CD }\npipelines:\n  ci:\n    - v8.prepare\n    - v8.test.yaxunit\n    - step: v8.test.va\n      needs: [v8.prepare]\n    - step: v8.test.va\n      needs: [v8.test.yaxunit]\n    - v8.cleanup\n").unwrap();
        let runner = fake_runner(&temp, "success");
        let mut command = Command::cargo_bin("v8-ci").unwrap();
        command.env("V8_CI_RUNNER", runner).args([
            "--config",
            config.to_str().unwrap(),
            "validate",
        ]);
        if explicit_pipeline {
            command.args(["--pipeline", "ci"]);
        }
        let output = command.output().unwrap();
        assert_eq!(
            output.status.code(),
            Some(2),
            "{}",
            String::from_utf8_lossy(&output.stderr)
        );
        let diagnostic = String::from_utf8_lossy(&output.stderr);
        assert!(
            diagnostic.contains("all VA groups must declare the same needs"),
            "{diagnostic}"
        );
        assert!(
            !diagnostic.contains("runtime checks started"),
            "{diagnostic}"
        );
        assert!(!temp.path().join("build/v8-ci").exists());
    }
}

#[test]
fn validate_runs_real_runner_preflight_without_mutating_the_project() {
    let (temp, config) = minimal_config();
    let runner = fake_runner(&temp, "success");

    Command::cargo_bin("v8-ci")
        .expect("v8-ci binary")
        .env("V8_CI_RUNNER", &runner)
        .args([
            "--config",
            config.to_str().expect("UTF-8 config"),
            "validate",
        ])
        .assert()
        .success();

    assert_eq!(
        fs::read(temp.path().join("seed.1CD")).expect("seed"),
        b"immutable-seed"
    );
}

#[test]
fn validate_prints_progress_for_bootstrap_log() {
    let (temp, config) = minimal_config();
    let runner = fake_runner(&temp, "success");

    let output = Command::cargo_bin("v8-ci")
        .expect("v8-ci binary")
        .env("V8_CI_RUNNER", &runner)
        .args([
            "--config",
            config.to_str().expect("UTF-8 config"),
            "validate",
        ])
        .output()
        .expect("validate process");
    assert!(output.status.success());
    let stderr = String::from_utf8_lossy(&output.stderr);
    assert!(stderr.contains("Validation: static configuration passed"));
    assert!(stderr.contains("Validation: runtime checks started"));
    assert!(stderr.contains("Validation: runtime checks passed"));
}

#[test]
fn validate_does_not_require_a_default_pipeline() {
    let (temp, config) = minimal_config();
    let runner = fake_runner(&temp, "success");
    let yaml = fs::read_to_string(&config)
        .expect("config")
        .replace("default_pipeline: ci\n", "");
    fs::write(&config, yaml).expect("config without default pipeline");

    Command::cargo_bin("v8-ci")
        .expect("v8-ci binary")
        .env("V8_CI_RUNNER", runner)
        .args([
            "--config",
            config.to_str().expect("UTF-8 config"),
            "validate",
        ])
        .assert()
        .success();
}

#[test]
fn validate_resolves_the_default_runner_from_path() {
    let (temp, config) = minimal_config();
    let compiled = fake_runner(&temp, "success");
    let bin = temp.path().join("path-bin");
    fs::create_dir(&bin).expect("PATH directory");
    let runner = bin.join(if cfg!(windows) {
        "v8-runner.exe"
    } else {
        "v8-runner"
    });
    fs::rename(compiled, &runner).expect("install fake runner on PATH");
    let path = std::env::join_paths(std::iter::once(bin).chain(std::env::split_paths(
        &std::env::var_os("PATH").unwrap_or_default(),
    )))
    .expect("joined PATH");

    Command::cargo_bin("v8-ci")
        .expect("v8-ci binary")
        .env_remove("V8_CI_RUNNER")
        .env("PATH", path)
        .args([
            "--config",
            config.to_str().expect("UTF-8 config"),
            "validate",
        ])
        .assert()
        .success();
}

#[test]
fn unsupported_runner_preflight_does_not_touch_seed_or_start_pipeline_commands() {
    let (temp, config) = minimal_config();
    let runner = fake_runner(&temp, "unsupported-version");

    Command::cargo_bin("v8-ci")
        .expect("v8-ci binary")
        .env("V8_CI_RUNNER", runner)
        .args(["--config", config.to_str().expect("UTF-8 config"), "run"])
        .assert()
        .code(3);

    assert_eq!(
        fs::read(temp.path().join("seed.1CD")).unwrap(),
        b"immutable-seed"
    );
    let calls = fs::read_to_string(temp.path().join("runner-calls.log")).unwrap();
    assert_eq!(
        calls.lines().count(),
        1,
        "unsupported runner started a mutating command"
    );
    assert!(calls.contains("version"));
    let record: serde_json::Value =
        serde_json::from_slice(&fs::read(single_run_root(&temp).join("run.json")).unwrap())
            .unwrap();
    assert_eq!(record["errors"][0]["code"], "preflight.executor");
    assert!(
        record["errors"][0]["message"]
            .as_str()
            .unwrap()
            .contains("unsupported v8-runner version 0.5.5")
    );
}

#[test]
fn docker_validate_uses_a_private_writable_root_and_read_only_project_mount() {
    let (temp, config) = minimal_config();
    fs::write(
        &config,
        "version: 1\nexecutor:\n  type: docker\n  image: fake-image\ninfobase:\n  type: file\n  seed: image:/seed/base.1cd\npipelines: {}\n",
    )
    .unwrap();
    let docker = fake_docker(&temp);
    let project_before = fs::read(temp.path().join("v8project.yaml")).unwrap();

    Command::cargo_bin("v8-ci")
        .unwrap()
        .env("V8_CI_DOCKER", docker)
        .args(["--config", config.to_str().unwrap(), "validate"])
        .assert()
        .success();

    assert_eq!(
        fs::read(temp.path().join("v8project.yaml")).unwrap(),
        project_before
    );
    assert!(!temp.path().join("build").exists());
    let trace = fs::read_to_string(temp.path().join("docker-calls.log")).unwrap();
    let run = trace.lines().find(|line| line.contains(" run ")).unwrap();
    let volumes = run
        .split_whitespace()
        .skip_while(|arg| *arg != "--volume")
        .collect::<Vec<_>>();
    assert!(volumes.iter().any(|arg| arg.ends_with(":/workspace:ro")));
    assert!(volumes.iter().any(|arg| arg.ends_with(":/v8-ci-run:rw")));
}

#[test]
fn validate_rejects_successful_rac_with_malformed_probe_stdout() {
    let (temp, config) = minimal_config();
    write_server_config(&temp, &config);
    let runner = fake_runner(&temp, "success");
    let server_probe = fake_server_probe(&temp, "not-json");
    let policy = temp.path().join("policy.yaml");
    fs::write(&policy, "allowed_env: [PG_PASSWORD]\n").expect("policy");

    let registry = temp.path().join("registry");
    fs::create_dir(&registry).unwrap();
    let text = fs::read_to_string(&policy).unwrap();
    fs::write(
        &policy,
        format!(
            "{}resource_registry_root: {}\n",
            text,
            serde_json::to_string(&registry).unwrap()
        ),
    )
    .unwrap();
    Command::cargo_bin("v8-ci")
        .expect("v8-ci binary")
        .env("V8_CI_RUNNER", runner)
        .env("V8_CI_RAC", server_probe)
        .env("PG_PASSWORD", "secret")
        .args([
            "--config",
            config.to_str().expect("UTF-8 config"),
            "--policy",
            policy.to_str().expect("UTF-8 policy"),
            "validate",
        ])
        .assert()
        .code(3);
}

#[test]
fn run_rejects_rac_output_without_matching_cluster() {
    let (temp, config) = minimal_config();
    write_server_config(&temp, &config);
    let runner = fake_runner(&temp, "success");
    let server_probe = fake_server_probe(
        &temp,
        "cluster : 11111111-1111-1111-1111-111111111111\\nhost : other.example\\nport : 1541",
    );
    let policy = temp.path().join("policy.yaml");
    fs::write(&policy, "allowed_env: [PG_PASSWORD]\n").expect("policy");

    let registry = temp.path().join("registry");
    fs::create_dir(&registry).unwrap();
    let text = fs::read_to_string(&policy).unwrap();
    fs::write(
        &policy,
        format!(
            "{}resource_registry_root: {}\n",
            text,
            serde_json::to_string(&registry).unwrap()
        ),
    )
    .unwrap();
    Command::cargo_bin("v8-ci")
        .expect("v8-ci binary")
        .env("V8_CI_RUNNER", runner)
        .env("V8_CI_RAC", server_probe)
        .env("PG_PASSWORD", "secret")
        .args([
            "--config",
            config.to_str().expect("UTF-8 config"),
            "--policy",
            policy.to_str().expect("UTF-8 policy"),
            "run",
        ])
        .assert()
        .code(3);
}

#[test]
fn successful_file_run_keeps_results_and_removes_database_payloads() {
    let (temp, config) = minimal_config();
    let runner = fake_runner(&temp, "success");

    Command::cargo_bin("v8-ci")
        .expect("v8-ci binary")
        .env("V8_CI_RUNNER", &runner)
        .args(["--config", config.to_str().expect("UTF-8 config"), "run"])
        .assert()
        .success();

    let runs = fs::read_dir(temp.path().join("build/v8-ci"))
        .expect("runs directory")
        .filter_map(Result::ok)
        .filter(|entry| {
            entry.file_name() != ".leases" && entry.file_type().is_ok_and(|kind| kind.is_dir())
        })
        .collect::<Vec<_>>();
    assert_eq!(runs.len(), 1);
    let root = runs[0].path();
    assert!(root.join("run.json").is_file());
    assert!(root.join("results/summary.json").is_file());
    assert!(!root.join("prepared/1Cv8.1CD").exists());
    assert!(!root.join("ibcmd-data").exists());
    assert_eq!(
        fs::read(temp.path().join("seed.1CD")).expect("seed"),
        b"immutable-seed"
    );
}

#[test]
fn successful_run_prints_its_run_id_as_json() {
    let (temp, config) = minimal_config();
    let runner = fake_runner(&temp, "success");

    let output = Command::cargo_bin("v8-ci")
        .expect("v8-ci binary")
        .env("V8_CI_RUNNER", runner)
        .args(["--config", config.to_str().expect("UTF-8 config"), "run"])
        .output()
        .expect("run pipeline");

    assert!(output.status.success());
    let stderr = String::from_utf8_lossy(&output.stderr);
    let mut lines = stderr.lines();
    assert!(lines.next().unwrap().starts_with("v8-ci version "));
    assert_eq!(lines.next(), Some("v8-runner version 0.11.2"));
    assert!(stderr.contains("[v8-ci] [INFO] Run started:"));
    assert!(stderr.contains(&format!("version={};", env!("CARGO_PKG_VERSION"))));
    assert!(stderr.contains("[v8-ci] [INFO] Run completed:"));
    assert!(!String::from_utf8_lossy(&output.stdout).contains("[v8-ci]"));
    let json: serde_json::Value = serde_json::from_slice(&output.stdout).expect("run JSON output");
    assert_eq!(
        json["run_id"],
        single_run_root(&temp)
            .file_name()
            .unwrap()
            .to_string_lossy()
            .as_ref()
    );
    assert_eq!(json["exit"], "success");
    let record: serde_json::Value = serde_json::from_slice(
        &fs::read(single_run_root(&temp).join("run.json")).expect("run record"),
    )
    .expect("run record JSON");
    assert_eq!(record["runner_identity"]["version"], "0.11.2");
    assert!(
        std::path::Path::new(
            record["runner_identity"]["executable"]
                .as_str()
                .expect("runner executable")
        )
        .is_absolute()
    );
    assert!(record["runner_identity"]["image_id"].is_null());
}

#[test]
fn partial_test_failure_continues_to_va_and_exits_one() {
    let (temp, config) = minimal_config();
    fs::write(
        temp.path().join("VAParams.json"),
        r#"{"ОтчетAllure":{"КаталогВыгрузкиAllure":"outside","КаталогВыгрузкиAllureБазовый":"outside"}}"#,
    )
    .expect("VA params fixture");
    fs::write(
        temp.path().join("v8project.yaml"),
        "basePath: .\nformat: DESIGNER\nsource-set: [{name: main, type: CONFIGURATION, path: .}]\nworkPath: build\ninfobase:\n  connection: File=placeholder\ntests:\n  va:\n    params_path: VAParams.json\n",
    )
    .expect("v8project fixture");
    write_pipeline(
        &config,
        true,
        &[
            "v8.prepare",
            "v8.test.yaxunit",
            "v8.test.va",
            "report.publish",
        ],
    );
    let runner = fake_runner(&temp, "partial");

    Command::cargo_bin("v8-ci")
        .expect("v8-ci binary")
        .env("V8_CI_RUNNER", &runner)
        .args(["--config", config.to_str().expect("UTF-8 config"), "run"])
        .assert()
        .code(1);

    let run = single_run_root(&temp);
    let record: serde_json::Value =
        serde_json::from_slice(&fs::read(run.join("run.json")).expect("run JSON"))
            .expect("valid run JSON");
    assert_eq!(record["states"]["v8.test.yaxunit"]["state"], "test-failed");
    assert_eq!(record["states"]["v8.test.va"]["state"], "succeeded");
    assert_eq!(record["states"]["report.publish"]["state"], "succeeded");
}

#[test]
fn public_run_routes_tests_through_runner_client_and_persists_its_contract() {
    let (temp, config) = minimal_config();
    write_pipeline(&config, true, &["v8.prepare", "v8.test.yaxunit"]);
    let runner = fake_runner(&temp, "success");

    Command::cargo_bin("v8-ci")
        .expect("v8-ci binary")
        .env("V8_CI_RUNNER", runner)
        .args(["--config", config.to_str().expect("UTF-8 config"), "run"])
        .assert()
        .success();

    let root = single_run_root(&temp);
    let runner_contract = root.join("steps/v8-test-yaxunit/attempt-1/v8-runner.json");
    assert!(
        runner_contract.is_file(),
        "public run bypassed RunnerClient; missing {}",
        runner_contract.display()
    );
    let effective_connection = find_file(&root, "effective-connection.json");
    let effective: serde_json::Value =
        serde_json::from_slice(&fs::read(effective_connection).expect("effective connection"))
            .expect("effective connection JSON");
    assert!(
        effective["connection"]
            .as_str()
            .is_some_and(|value| value.starts_with("File="))
    );
    assert_eq!(effective["user"], "Admin");
    assert_eq!(effective["password_present"], false);
    let trace = fs::read_to_string(temp.path().join("runner-calls.log")).unwrap();
    assert!(trace.contains("effective-user-admin=true;effective-password=false"));
}

#[test]
fn public_pipeline_publishes_va_allure_and_removes_private_output() {
    let (temp, config) = minimal_config();
    let root = temp.path().to_string_lossy().replace('\\', "/");
    fs::write(
        temp.path().join("VAParams.json"),
        r#"{"ДелатьОтчетВФорматеАллюр":true,"ОтчетAllure":{"КаталогВыгрузкиAllure":"outside","КаталогВыгрузкиAllureБазовый":"outside"}}"#,
    )
    .expect("VA params fixture");
    fs::write(
        temp.path().join("v8project.yaml"),
        "basePath: .\nformat: DESIGNER\nsource-set: [{name: main, type: CONFIGURATION, path: .}]\nworkPath: build\ninfobase:\n  connection: File=placeholder\ntests:\n  va:\n    params_path: VAParams.json\n",
    )
    .expect("v8project fixture");
    fs::write(
        &config,
        format!(
            "version: 1\ndefault_pipeline: ci\ninfobase:\n  type: file\n  seed: '{root}/seed.1CD'\n  user: Admin\nallure:\n  service_url: https://allure.example.invalid/\n  project_id: local\n  request_timeout: 1s\n  locks:\n    mode: local\n    root: '{root}/locks'\n    timeout: 1s\n  publish_mode: dry-run\npipelines:\n  ci:\n    - v8.prepare\n    - v8.test.yaxunit\n    - v8.test.va\n    - report.publish\n"
        ),
    )
    .expect("pipeline fixture");
    let policy = temp.path().join("policy.yaml");
    fs::write(&policy, "").expect("policy fixture");
    let runner = fake_runner(&temp, "success");

    let output = Command::cargo_bin("v8-ci")
        .expect("v8-ci binary")
        .env("V8_CI_RUNNER", runner)
        .args([
            "--config",
            config.to_str().expect("UTF-8 config"),
            "--policy",
            policy.to_str().expect("UTF-8 policy"),
            "run",
        ])
        .output()
        .expect("run test pipeline");
    assert!(output.status.success());
    let stderr = String::from_utf8_lossy(&output.stderr);
    assert!(stderr.contains(
        "Test summary: v8.test.yaxunit; total=148; passed=144; failed=0; errors=0; skipped=4"
    ));
    assert!(stderr.contains(
        "Test summary: v8.test.va; total=111; passed=111; failed=0; errors=0; skipped=0"
    ));

    let run = single_run_root(&temp);
    let yaxunit_log = fs::read_to_string(run.join("v8_test_yaxunit.log")).expect("YAxUnit log");
    assert!(
        yaxunit_log.contains(
            "[ТЕСТЫ] YAxUnit: всего=148; успешно=144; не пройдено=0; ошибок=0; пропущено=4"
        )
    );
    let va_log = fs::read_to_string(run.join("v8_test_va.log")).expect("VA log");
    assert!(va_log.contains(
        "[ТЕСТЫ] Vanessa Automation: всего=111; успешно=111; не пройдено=0; ошибок=0; пропущено=0"
    ));
    let record = fs::read_to_string(run.join("run.json")).expect("run record");
    assert!(record.contains("va-result.json"), "VA artifact is absent");
    assert!(
        run.join("results/tests/yaxunit/attempt-1/junit.xml")
            .is_file(),
        "JUnit artifact is outside the portable handoff namespace"
    );
    assert!(
        run.join("results/tests/va/attempt-1/va-result.json")
            .is_file(),
        "VA artifact is outside the portable handoff namespace"
    );
    let evidence = fs::read_to_string(run.join("results/evidence/allure-dry-run.json"))
        .expect("Allure dry-run evidence");
    let evidence_json: serde_json::Value = serde_json::from_str(&evidence).expect("dry-run JSON");
    assert!(
        evidence_json["files"]
            .as_array()
            .unwrap()
            .iter()
            .any(|file| {
                file.as_str()
                    .is_some_and(|name| name.starts_with("junit-") && name.ends_with(".xml"))
            }),
        "JUnit input is absent"
    );
    assert!(evidence.contains("va-result.json"), "VA input is absent");
    assert!(!run.join("steps/v8-test-va/attempt-1/private").exists());
}

#[test]
fn live_report_registers_exact_emailable_html() {
    let (temp, config) = minimal_config();
    let root = temp.path().to_string_lossy().replace('\\', "/");
    let (service_url, server) = fake_allure_server();
    fs::write(
        &config,
        format!(
            "version: 1\ndefault_pipeline: ci\ninfobase:\n  type: file\n  seed: '{root}/seed.1CD'\n  user: Admin\nallure:\n  service_url: {service_url}\n  project_id: local\n  request_timeout: 3s\n  locks:\n    mode: local\n    root: '{root}/locks'\n    timeout: 1s\n  publish_mode: live\npipelines:\n  ci:\n    - v8.prepare\n    - v8.test.yaxunit\n    - report.publish\n"
        ),
    )
    .expect("pipeline fixture");
    let policy = temp.path().join("policy.yaml");
    fs::write(&policy, "").expect("policy fixture");
    let runner = fake_runner(&temp, "success");

    let output = Command::cargo_bin("v8-ci")
        .expect("v8-ci binary")
        .arg("--gui-events")
        .env("V8_CI_RUNNER", runner)
        .args([
            "--config",
            config.to_str().expect("UTF-8 config"),
            "--policy",
            policy.to_str().expect("UTF-8 policy"),
            "run",
        ])
        .assert()
        .success()
        .get_output()
        .clone();
    server.join().expect("Allure server");
    let events = String::from_utf8(output.stdout)
        .unwrap()
        .lines()
        .map(|line| {
            serde_json::from_str::<serde_json::Value>(line).expect("only JSONL on GUI stdout")
        })
        .collect::<Vec<_>>();
    assert_eq!(events.len(), 2);
    assert_eq!(events[1]["event"], "invocation-finished");
    assert!(String::from_utf8_lossy(&output.stderr).contains("Report publication: published"));

    let run = single_run_root(&temp);
    let html_path = "results/publications/report.publish/report.html";
    assert_eq!(
        fs::read(run.join(html_path)).expect("emailable artifact"),
        b"<html>exact e2e report</html>"
    );
    let record: serde_json::Value =
        serde_json::from_slice(&fs::read(run.join("run.json")).expect("run record"))
            .expect("run JSON");
    assert_eq!(record["artifacts"][html_path]["size"], 29);
    let result = fs::read_to_string(run.join("results/publications/report.publish/result.json"))
        .expect("publication result");
    assert!(result.contains(html_path));
    assert!(!result.contains("exact e2e report"));
}

#[test]
fn windows_ci_runtime_does_not_resolve_or_send_telegram() {
    let (temp, config) = minimal_config();
    let runner = fake_runner(&temp, "success");
    let root = temp.path().to_string_lossy().replace('\\', "/");
    fs::write(
        temp.path().join("VAParams.json"),
        r#"{"ДелатьОтчетВФорматеАллюр":true,"ОтчетAllure":{"КаталогВыгрузкиAllure":"outside","КаталогВыгрузкиAllureБазовый":"outside"}}"#,
    )
    .expect("VA params fixture");
    fs::write(
        temp.path().join("v8project.yaml"),
        "basePath: .\nformat: DESIGNER\nsource-set: [{name: main, type: CONFIGURATION, path: .}]\nworkPath: build\ninfobase:\n  connection: File=placeholder\ntests:\n  va:\n    params_path: VAParams.json\n",
    )
    .expect("v8project fixture");
    let listener = TcpListener::bind("127.0.0.1:0").expect("Telegram sentinel");
    listener
        .set_nonblocking(true)
        .expect("non-blocking Telegram sentinel");
    let telegram_url = format!(
        "http://{}/",
        listener.local_addr().expect("Telegram sentinel address")
    );
    fs::write(
        &config,
        format!(
            "version: 2\ndefault_pipeline: ci\ninfobase:\n  type: file\n  seed: '{root}/seed.1CD'\n  user: Admin\nreport:\n  publish:\n    allure:\n      service_url: https://allure.example.invalid/\n      project_id: local\n      request_timeout: 1s\n      locks:\n        mode: local\n        root: '{root}/locks'\n        timeout: 1s\n      publish_mode: dry-run\nnotify:\n  send:\n    telegram:\n      api_url: {telegram_url}\n      chat_id: ${{TELEGRAM_CHAT_ID}}\n      token: ${{TELEGRAM_BOT_TOKEN}}\n      request_timeout: 1s\n      publish_mode: live\ncleanup:\n  enabled: true\npipelines:\n  ci:\n    - v8.prepare\n    - v8.test.yaxunit\n    - v8.test.va\n    - report.publish\n    - v8.cleanup\n"
        ),
    )
    .expect("Windows CI fixture");
    let policy = temp.path().join("policy.yaml");
    fs::write(&policy, "").expect("policy fixture");

    Command::cargo_bin("v8-ci")
        .expect("v8-ci binary")
        .env("V8_CI_RUNNER", runner)
        .env_remove("TELEGRAM_CHAT_ID")
        .env_remove("TELEGRAM_BOT_TOKEN")
        .args([
            "--config",
            config.to_str().expect("UTF-8 config"),
            "--policy",
            policy.to_str().expect("UTF-8 policy"),
            "run",
            "ci",
        ])
        .assert()
        .success();

    let record: serde_json::Value = serde_json::from_slice(
        &fs::read(single_run_root(&temp).join("run.json")).expect("run record"),
    )
    .expect("run JSON");
    for step in [
        "v8.prepare",
        "v8.test.yaxunit",
        "v8.test.va",
        "report.publish",
        "v8.cleanup",
    ] {
        assert_eq!(record["states"][step]["state"], "succeeded", "{step}");
    }
    assert!(record["states"].get("notify.send").is_none());
    assert!(matches!(
        listener.accept(),
        Err(error) if error.kind() == std::io::ErrorKind::WouldBlock
    ));
}

fn fake_allure_server() -> (String, std::thread::JoinHandle<()>) {
    fake_allure_server_with_marker(false, None, None, false, false, false)
}

fn long_allure_report_url() -> String {
    format!("https://reports.invalid/{}", "a".repeat(110_000))
}

fn fake_allure_server_with_marker(
    partial: bool,
    disconnect: Option<&'static str>,
    denied: Option<&'static str>,
    project_exists: bool,
    oversized_html: bool,
    long_url: bool,
) -> (String, std::thread::JoinHandle<()>) {
    let listener = TcpListener::bind("127.0.0.1:0").expect("Allure listener");
    fake_allure_server_on(
        listener,
        partial,
        disconnect,
        denied,
        project_exists,
        oversized_html,
        long_url,
        None,
    )
}

fn fake_allure_server_on(
    listener: TcpListener,
    partial: bool,
    disconnect: Option<&'static str>,
    denied: Option<&'static str>,
    project_exists: bool,
    oversized_html: bool,
    long_url: bool,
    max_requests: Option<usize>,
) -> (String, std::thread::JoinHandle<()>) {
    listener.set_nonblocking(true).expect("Allure listener mode");
    let service_url = format!(
        "http://{}/",
        listener.local_addr().expect("listener address")
    );
    let server = std::thread::spawn(move || {
        let mut html = b"<html>exact e2e report</html>".to_vec();
        let report_response = serde_json::to_vec(&serde_json::json!({"data": {"report_url":
            if long_url { long_allure_report_url() } else { "https://reports.invalid/e2e".into() }
        }})).unwrap();
        if oversized_html {
            html.resize(102_400, b' ');
        }
        let deadline = std::time::Instant::now() + std::time::Duration::from_secs(30);
        let total = max_requests.unwrap_or(6 - usize::from(project_exists));
        for received in 0..total {
            let mut stream = loop {
                assert!(
                    std::time::Instant::now() < deadline,
                    "Allure received {received} requests before timeout"
                );
                match listener.accept() {
                    Ok((stream, _)) => break stream,
                    Err(error) if error.kind() == std::io::ErrorKind::WouldBlock => {
                        std::thread::sleep(std::time::Duration::from_millis(10));
                    }
                    Err(error) => {
                        panic!("Allure received {received} requests before accept failed: {error}")
                    }
                }
            };
            stream.set_nonblocking(false).expect("Allure stream mode");
            let remaining = (deadline - std::time::Instant::now())
                .max(std::time::Duration::from_millis(1));
            stream
                .set_read_timeout(Some(remaining))
                .expect("Allure read timeout");
            stream
                .set_write_timeout(Some(remaining))
                .expect("Allure write timeout");
            let request = read_e2e_http_request(&mut stream);
            let line = String::from_utf8_lossy(&request);
            if denied.is_some_and(|request| line.starts_with(request)) {
                stream.write_all(b"HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n").unwrap();
                return;
            }
            if disconnect.is_some_and(|request| line.starts_with(request)) {
                return;
            }
            if line.starts_with("POST /allure-docker-service/projects") {
                assert!(!project_exists, "retry tried to recreate the Allure project");
                stream.write_all(b"HTTP/1.1 201 Created\r\nContent-Length: 0\r\nConnection: close\r\n\r\n").unwrap();
                continue;
            }
            if partial && line.starts_with("POST /allure-docker-service/send-results") {
                assert!(line.contains("v8ci.run.partial=true"), "{line}");
                assert_eq!(
                    line.matches("filename=\"environment.properties\"").count(),
                    1
                );
            }
            let (content_type, body): (&str, &[u8]) =
                if project_exists && line.starts_with("GET /allure-docker-service/projects") {
                    ("application/json", br#"{"data":{"projects":{"syntax-tests":{}}}}"#)
                } else if line.starts_with("GET /allure-docker-service/projects") {
                    ("application/json", b"{\"data\":{\"projects\":{}}}")
                } else if line.starts_with("GET /allure-docker-service/generate-report") {
                    (
                        "application/json",
                        &report_response,
                    )
                } else if line.starts_with("GET /allure-docker-service/emailable-report/export") {
                    ("text/html; charset=utf-8", &html)
                } else {
                    ("application/json", b"{}")
                };
            write!(
                stream,
                "HTTP/1.1 200 OK\r\nContent-Type: {content_type}\r\nContent-Length: {}\r\nConnection: close\r\n\r\n",
                body.len()
            )
            .expect("Allure response headers");
            stream.write_all(body).expect("Allure response body");
        }
    });
    (service_url, server)
}

fn fake_allure_recovery_server(
    projects: &std::path::Path,
    resume_after: &str,
) -> (String, std::thread::JoinHandle<()>) {
    let results = projects.join("syntax-tests/results");
    fs::create_dir_all(projects).unwrap();
    if resume_after != "created" {
        fs::create_dir_all(&results).unwrap();
    }
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    listener.set_nonblocking(true).unwrap();
    let url = format!("http://{}/", listener.local_addr().unwrap());
    let report_url =
        format!("{url}allure-docker-service/projects/syntax-tests/reports/1/index.html");
    let resume_after = resume_after.to_owned();
    let thread = std::thread::spawn(move || {
        let config = r#"{"data":{"version":"2.44.0","check_results_every_seconds":"NONE"}}"#;
        let projects = r#"{"data":{"projects":{"syntax-tests":{}}}}"#;
        let generated = serde_json::json!({"data":{"report_url":report_url},
            "meta_data":{"message":"Report successfully generated for project_id 'syntax-tests'"}}).to_string();
        let clean = ("GET", "clean-results", 200,
            r#"{"meta_data":{"message":"Results successfully cleaned for project_id 'syntax-tests'"}}"#);
        let mut routes = vec![("GET", "config", 200, config)];
        if resume_after == "created" {
            routes.extend([
                ("GET", "projects", 200, r#"{"data":{"projects":{}}}"#),
                ("POST", "projects", 201, r#"{"data":{"id":"syntax-tests"},"meta_data":{"message":"Project successfully created"}}"#),
            ]);
        } else {
            routes.extend([("GET", "projects", 200, projects), clean]);
        }
        let send = ("POST", "send-results", 200,
            r#"{"meta_data":{"message":"Results successfully sent for project_id 'syntax-tests'"}}"#);
        let accepted = match resume_after.as_str() {
            "created" | "clean" => 0,
            "batch" => 1,
            "generate" => 2,
            _ => unreachable!(),
        };
        routes.extend(std::iter::repeat_n(send, accepted));
        routes.push(if accepted == 2 {
            ("GET", "generate-report", 403, "{}")
        } else if resume_after == "created" {
            ("GET", "clean-results", 403, "{}")
        } else {
            ("POST", "send-results", 401, "{}")
        });
        routes.extend([
            ("GET", "config", 200, config),
            ("GET", "projects", 200, projects),
        ]);
        if resume_after == "created" {
            routes.push(clean);
        }
        routes.extend(std::iter::repeat_n(send, 2 - accepted));
        routes.extend([
            ("GET", "generate-report", 200, generated.as_str()),
            (
                "GET",
                "emailable-report/export",
                200,
                "<html>recovered</html>",
            ),
        ]);
        for (method, route, status, response) in routes {
            let deadline = std::time::Instant::now() + std::time::Duration::from_secs(30);
            let mut socket = loop {
                match listener.accept() {
                    Ok((socket, _)) => break socket,
                    Err(error) if error.kind() == std::io::ErrorKind::WouldBlock => {
                        assert!(
                            std::time::Instant::now() < deadline,
                            "missing {method} {route}"
                        );
                        std::thread::sleep(std::time::Duration::from_millis(10));
                    }
                    Err(error) => panic!("{error}"),
                }
            };
            socket.set_nonblocking(false).unwrap();
            socket
                .set_read_timeout(Some(std::time::Duration::from_secs(5)))
                .unwrap();
            let request = read_e2e_http_request(&mut socket);
            let request_line = request.split(|byte| *byte == b'\n').next().unwrap();
            assert!(
                request_line
                    .starts_with(format!("{method} /allure-docker-service/{route}").as_bytes()),
                "expected {method} {route}, got {}",
                String::from_utf8_lossy(request_line)
            );
            if method == "POST" && route == "projects" {
                fs::create_dir_all(&results).unwrap();
            }
            if route == "send-results" && status == 200 {
                let expected_max = fs::read_dir(&results).unwrap().count();
                write_multipart_results(&request, &results);
                assert!(fs::read_dir(&results).unwrap().count() > expected_max);
            }
            if route == "generate-report" {
                assert!(fs::read_dir(&results).unwrap().count() > 100);
            }
            write!(socket, "HTTP/1.1 {status} Test\r\nContent-Type: {}\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{response}",
                if route == "emailable-report/export" { "text/html" } else { "application/json" }, response.len()).unwrap();
        }
    });
    (url, thread)
}

fn write_multipart_results(request: &[u8], results: &std::path::Path) {
    fn find(bytes: &[u8], needle: &[u8]) -> usize {
        bytes
            .windows(needle.len())
            .position(|part| part == needle)
            .unwrap()
    }
    let head_end = find(request, b"\r\n\r\n");
    let head = std::str::from_utf8(&request[..head_end]).unwrap();
    let boundary = head
        .lines()
        .find_map(|line| line.split_once("boundary="))
        .unwrap()
        .1;
    let separator = format!("\r\n--{boundary}");
    let mut body = &request[head_end + 4..];
    body = &body[find(body, b"\r\n") + 2..];
    loop {
        let part_head_end = find(body, b"\r\n\r\n");
        let part_head = std::str::from_utf8(&body[..part_head_end]).unwrap();
        let name = part_head
            .split_once("filename=\"")
            .unwrap()
            .1
            .split('"')
            .next()
            .unwrap();
        assert!(
            name.bytes()
                .all(|byte| byte.is_ascii_alphanumeric() || matches!(byte, b'-' | b'_' | b'.'))
        );
        let content = &body[part_head_end + 4..];
        let tail = find(content, separator.as_bytes());
        fs::write(results.join(name), &content[..tail]).unwrap();
        body = &content[tail + separator.len()..];
        if body.starts_with(b"--") {
            break;
        }
        assert!(body.starts_with(b"\r\n"));
        body = &body[2..];
    }
}

fn read_e2e_http_request(stream: &mut std::net::TcpStream) -> Vec<u8> {
    let mut bytes = Vec::new();
    let mut buffer = [0_u8; 4096];
    let mut expected = None;
    loop {
        let read = stream.read(&mut buffer).expect("HTTP request");
        if read == 0 {
            break;
        }
        bytes.extend_from_slice(&buffer[..read]);
        if expected.is_none()
            && let Some(header_end) = bytes.windows(4).position(|part| part == b"\r\n\r\n")
        {
            let headers = String::from_utf8_lossy(&bytes[..header_end]);
            let content_length = headers
                .lines()
                .find_map(|line| {
                    line.to_ascii_lowercase()
                        .strip_prefix("content-length:")
                        .and_then(|value| value.trim().parse::<usize>().ok())
                })
                .unwrap_or(0);
            expected = Some(header_end + 4 + content_length);
        }
        if expected.is_some_and(|length| bytes.len() >= length) {
            break;
        }
    }
    bytes
}

#[test]
fn runner_infrastructure_failure_exits_three() {
    let (temp, config) = minimal_config();
    write_pipeline(&config, true, &["v8.prepare", "v8.test.yaxunit"]);
    let runner = fake_runner(&temp, "infra");

    Command::cargo_bin("v8-ci")
        .expect("v8-ci binary")
        .env("V8_CI_RUNNER", &runner)
        .args(["--config", config.to_str().expect("UTF-8 config"), "run"])
        .assert()
        .code(3);

    let record: serde_json::Value = serde_json::from_slice(
        &fs::read(single_run_root(&temp).join("run.json")).expect("run record"),
    )
    .expect("run record JSON");
    assert_eq!(
        record["attempt_history"]["v8.prepare"][0]["reason"]["code"],
        "prepare.failed"
    );
    assert!(record["errors"].as_array().unwrap().iter().any(|error| {
        error["code"] == "prepare.failed"
            && error["message"]
                .as_str()
                .is_some_and(|message| message.contains("runner push"))
    }));
}

#[test]
fn runner_failure_reason_is_saved_on_the_preparation_stage_for_both_contracts() {
    for scenario in ["infra-detailed", "modern-infra-detailed"] {
        let (temp, config) = minimal_config();
        write_pipeline(&config, true, &["v8.prepare", "v8.test.yaxunit"]);
        let runner = fake_runner(&temp, scenario);
        Command::cargo_bin("v8-ci").unwrap().env("V8_CI_RUNNER", &runner)
            .args(["--config", config.to_str().unwrap(), "run"]).assert().code(3);
        let record: serde_json::Value = serde_json::from_slice(
            &fs::read(single_run_root(&temp).join("run.json")).unwrap()).unwrap();
        let message = record["attempt_history"]["v8.prepare"][0]["reason"]["message"].as_str().unwrap();
        assert!(message.contains("tools.va.epf_path is required"), "{scenario}: {message}");
        assert!(record["errors"].as_array().unwrap().iter().any(|error|
            error["step"] == "v8.prepare" && error["message"].as_str().unwrap().contains("tools.va.epf_path is required")));
    }
}

#[test]
fn run_without_name_requires_an_existing_default() {
    let (temp, config) = minimal_config();
    write_pipeline(&config, false, &["v8.prepare"]);
    let runner = fake_runner(&temp, "success");

    Command::cargo_bin("v8-ci")
        .expect("v8-ci binary")
        .env("V8_CI_RUNNER", &runner)
        .args(["--config", config.to_str().expect("UTF-8 config"), "run"])
        .assert()
        .code(2);
}

#[test]
fn explicit_administrative_policy_is_loaded() {
    let (temp, config) = minimal_config();
    let policy = temp.path().join("policy.yaml");
    fs::write(&policy, "allowed_env: []\nmount_roots: []\n").expect("policy fixture");

    Command::cargo_bin("v8-ci")
        .expect("v8-ci binary")
        .args([
            "--config",
            config.to_str().expect("UTF-8 config"),
            "--policy",
            policy.to_str().expect("UTF-8 policy"),
            "plan",
            "ci",
        ])
        .assert()
        .success();
}

#[test]
fn dry_run_publication_writes_evidence_without_http() {
    let (temp, config) = minimal_config();
    let seed = temp
        .path()
        .join("seed.1CD")
        .to_string_lossy()
        .replace('\\', "/");
    fs::write(
        &config,
        format!(
            "version: 1\ndefault_pipeline: ci\ninfobase:\n  type: file\n  seed: '{seed}'\nallure:\n  service_url: https://allure.example.invalid/\n  project_id: local\n  request_timeout: 1s\n  locks:\n    mode: local\n    root: '{}'\n    timeout: 1s\n  publish_mode: dry-run\npipelines:\n  ci:\n    - v8.prepare\n    - v8.test.yaxunit\n    - report.publish\n",
            temp.path().join("locks").to_string_lossy().replace('\\', "/")
        ),
    )
    .expect("dry-run config");
    let policy = temp.path().join("policy.yaml");
    fs::write(&policy, "").expect("policy");
    let runner = fake_runner(&temp, "success");

    Command::cargo_bin("v8-ci")
        .expect("v8-ci binary")
        .env("V8_CI_RUNNER", &runner)
        .args([
            "--config",
            config.to_str().expect("UTF-8 config"),
            "--policy",
            policy.to_str().expect("UTF-8 policy"),
            "run",
        ])
        .assert()
        .success();

    let evidence =
        fs::read_to_string(single_run_root(&temp).join("results/evidence/allure-dry-run.json"))
            .expect("dry-run evidence");
    assert!(evidence.contains("allure-report"));
    assert!(evidence.contains("\"project_id\": \"local\""));
    assert!(!evidence.contains("local-test-token"));
}

#[test]
fn absent_publication_adapters_persist_typed_disabled_results() {
    let (temp, config) = minimal_config();
    fs::write(temp.path().join("Configuration.xml"), "<Configuration/>").unwrap();
    let runner = fake_runner(&temp, "success");
    write_pipeline(
        &config,
        true,
        &[
            "v8.prepare",
            "v8.test.yaxunit",
            "report.publish",
            "v8.make.cf",
            "release.publish",
            "notify.send",
        ],
    );

    Command::cargo_bin("v8-ci")
        .unwrap()
        .env("V8_CI_RUNNER", &runner)
        .env("V8_CI_IBCMD", &runner)
        .env("V8_CI_DESIGNER", &runner)
        .args(["--config", config.to_str().unwrap(), "run"])
        .assert()
        .success();

    let root = single_run_root(&temp);
    let record: serde_json::Value =
        serde_json::from_slice(&fs::read(root.join("run.json")).unwrap()).unwrap();
    for (step, kind) in [
        ("report.publish", "report"),
        ("release.publish", "release"),
        ("notify.send", "notify"),
    ] {
        let result: serde_json::Value = serde_json::from_slice(
            &fs::read(
                root.join("results/publications")
                    .join(step)
                    .join("result.json"),
            )
            .unwrap(),
        )
        .unwrap();
        assert_eq!(result["publication"]["kind"], kind);
        assert_eq!(result["publication"]["result"]["outcome"], "disabled");
        let relative = format!("results/publications/{step}/result.json");
        assert_eq!(
            record["artifacts"][&relative]["sha256"]
                .as_str()
                .unwrap()
                .len(),
            64
        );
    }
}

#[test]
fn public_run_dispatches_exec_cf_and_all_publication_adapters_in_dry_run() {
    let (temp, config) = minimal_config();
    fs::write(temp.path().join("Configuration.xml"), "<Configuration/>").unwrap();
    let runner = fake_runner(&temp, "success");
    let ibcmd = temp
        .path()
        .join(if cfg!(windows) { "ibcmd.exe" } else { "ibcmd" });
    fs::copy(&runner, &ibcmd).unwrap();
    let tool_path = std::env::join_paths(std::iter::once(temp.path().to_path_buf()).chain(
        std::env::split_paths(&std::env::var_os("PATH").unwrap_or_default()),
    ))
    .unwrap();
    let root = temp.path().to_string_lossy().replace('\\', "/");
    let seed = format!("{root}/seed.1CD");
    let executable = runner.to_string_lossy().replace('\\', "/");
    fs::write(
        &config,
        format!(
            "version: 1\ndefault_pipeline: ci\ninfobase:\n  type: file\n  seed: '{seed}'\n  user: Admin\nallure:\n  service_url: https://allure.example.invalid/\n  project_id: local\n  request_timeout: 1s\n  locks:\n    mode: local\n    root: '{root}/locks'\n    timeout: 1s\n  publish_mode: dry-run\ngitflic:\n  api_url: https://gitflic.example.invalid/api/\n  project: example/project\n  token: local-token\n  connect_timeout: 1s\n  request_timeout: 1s\n  publish_mode: dry-run\ntelegram:\n  api_url: https://telegram.example.invalid/\n  chat_id: local-chat\n  token: local-token\n  request_timeout: 1s\n  publish_mode: dry-run\npipelines:\n  ci:\n    - v8.prepare\n    - step: exec\n      command: '{executable}'\n      args: [exec-probe]\n    - v8.test.yaxunit\n    - report.publish\n    - v8.make.cf\n    - release.publish\n    - notify.send\n"
        ),
    )
    .unwrap();
    let policy = temp.path().join("policy.yaml");
    fs::write(&policy, format!("mount_roots: ['{root}']\n")).unwrap();

    Command::cargo_bin("v8-ci")
        .unwrap()
        .env("V8_CI_RUNNER", &runner)
        .env_remove("V8_CI_IBCMD")
        .env("PATH", tool_path)
        .env("V8_CI_DESIGNER", &runner)
        .env("V8_CI_RELEASE_TAG", "v1")
        .args([
            "--config",
            config.to_str().unwrap(),
            "--policy",
            policy.to_str().unwrap(),
            "run",
        ])
        .assert()
        .success();

    let run = single_run_root(&temp);
    let results = fs::read_dir(run.join("results"))
        .unwrap()
        .filter_map(Result::ok)
        .map(|entry| entry.file_name().to_string_lossy().into_owned())
        .collect::<Vec<_>>();
    assert!(results.iter().any(|name| name.ends_with(".cf")));
    assert!(results.iter().any(|name| name.ends_with(".cf.sha256")));
    let cf_log = fs::read_to_string(find_file(&run, "v8_make_cf.log")).unwrap();
    assert!(
        cf_log.contains(&ibcmd.display().to_string()),
        "CF must invoke ibcmd independently of V8_CI_RUNNER: {cf_log}"
    );
    let calls = fs::read_to_string(temp.path().join("runner-calls.log")).unwrap();
    assert!(calls.contains("infobase config save"));
    assert!(calls.contains("--user Admin"));
    assert!(
        !calls
            .lines()
            .any(|line| line.split_whitespace().any(|arg| arg == "make"))
    );
    for evidence in [
        "allure-dry-run.json",
        "gitflic-dry-run.json",
        "telegram-dry-run.json",
    ] {
        assert!(
            run.join("results/evidence").join(evidence).is_file(),
            "{evidence}"
        );
    }
    for step in ["report.publish", "release.publish", "notify.send"] {
        let outcome = run
            .join("results/publications")
            .join(step)
            .join("result.json");
        assert!(outcome.is_file(), "missing typed outcome for {step}");
    }
    let record: serde_json::Value =
        serde_json::from_slice(&fs::read(run.join("run.json")).unwrap()).unwrap();
    assert_eq!(record["v8_ci_version"], env!("CARGO_PKG_VERSION"));
    assert!(record["duration_ms"].is_number());
    assert!(record["attempt_history"].is_object());
    assert!(record["errors"].is_array());
    assert!(record["warnings"].is_array());
    for step in ["report.publish", "release.publish", "notify.send"] {
        let key = format!("results/publications/{step}/result.json");
        assert_eq!(
            record["artifacts"][key]["sha256"].as_str().unwrap().len(),
            64
        );
    }
    let summary: serde_json::Value =
        serde_json::from_slice(&fs::read(run.join("results/summary.json")).unwrap()).unwrap();
    assert_eq!(summary["v8_ci_version"], env!("CARGO_PKG_VERSION"));
    assert!(
        summary["states"]["v8.prepare"].is_object() || summary["states"]["v8.prepare"].is_string()
    );
    let notification =
        fs::read_to_string(run.join("results/evidence/telegram-dry-run.json")).unwrap();
    assert!(notification.contains("Подготовка базы — успешно"));
    assert!(notification.contains("GitFlic release — успешно"));
}

#[test]
fn standalone_release_builds_cf_with_a_run_confined_file_assignment() {
    let (temp, config) = minimal_config();
    fs::write(temp.path().join("Configuration.xml"), "<Configuration/>").unwrap();
    let runner = fake_runner(&temp, "success");
    fs::write(
        &config,
        "version: 1\ndefault_pipeline: release\ninfobase:\n  type: file\ngitflic:\n  api_url: https://gitflic.example.invalid/api/\n  project: example/project\n  token: local-token\n  connect_timeout: 1s\n  request_timeout: 1s\n  publish_mode: dry-run\npipelines:\n  release:\n    - v8.make.cf\n    - release.publish\n",
    )
    .expect("standalone release config");
    let policy = temp.path().join("policy.yaml");
    fs::write(&policy, "").expect("policy");

    Command::cargo_bin("v8-ci")
        .expect("v8-ci binary")
        .env("V8_CI_RUNNER", &runner)
        .env("V8_CI_DESIGNER", &runner)
        .env("V8_CI_RELEASE_TAG", "v1")
        .args([
            "--config",
            config.to_str().expect("UTF-8 config"),
            "--policy",
            policy.to_str().expect("UTF-8 policy"),
            "run",
        ])
        .assert()
        .success();

    let run = single_run_root(&temp);
    let results = fs::read_dir(run.join("results"))
        .unwrap()
        .filter_map(Result::ok)
        .map(|entry| entry.file_name().to_string_lossy().into_owned())
        .collect::<Vec<_>>();
    assert!(results.iter().any(|name| name.ends_with(".cf")));
    assert!(results.iter().any(|name| name.ends_with(".cf.sha256")));
    assert!(run.join("results/evidence/gitflic-dry-run.json").is_file());
    let effective: serde_json::Value = serde_json::from_slice(
        &fs::read(find_file(&run, "effective-connection.json")).expect("effective connection"),
    )
    .expect("effective connection JSON");
    let assigned = effective["connection"]
        .as_str()
        .and_then(|value| value.strip_prefix("File="))
        .expect("file assignment");
    let confined_root = run.canonicalize().expect("canonical run root");
    assert!(
        std::path::Path::new(assigned)
            .parent()
            .expect("assignment stage")
            .canonicalize()
            .expect("canonical assignment stage")
            .starts_with(&confined_root),
        "assignment {assigned} escaped {}",
        confined_root.display()
    );
    assert!(assigned.replace('\\', "/").contains("/steps/v8-make-cf/"));
    assert!(!run.join("prepared").exists());
    assert!(!run.join("steps/v8-make-cf/infobase").exists());
    assert!(!run.join("ibcmd-data").exists());
    let record: serde_json::Value =
        serde_json::from_slice(&fs::read(run.join("run.json")).expect("run record"))
            .expect("run record JSON");
    assert!(
        record["cleanup"]["removed"]
            .as_array()
            .expect("removed payloads")
            .iter()
            .any(|path| path == "steps/v8-make-cf/infobase")
    );
    assert!(
        record["cleanup"]["removed"]
            .as_array()
            .expect("removed payloads")
            .iter()
            .any(|path| path == "ibcmd-data")
    );
    let trace = fs::read_to_string(temp.path().join("runner-calls.log")).expect("runner trace");
    let initialize = trace.find("CREATEINFOBASE").expect("initialize command");
    let make = trace.find(" make ").expect("make command");
    assert!(
        initialize < make,
        "initialization must precede make: {trace}"
    );
}

#[test]
fn standalone_release_rejects_invalid_tag_before_cf_process_or_artifact_mutation() {
    let (temp, config) = minimal_config();
    fs::write(temp.path().join("Configuration.xml"), "<Configuration/>").unwrap();
    let runner = fake_runner(&temp, "success");
    fs::write(
        &config,
        "version: 1\ndefault_pipeline: release\ninfobase:\n  type: file\ngitflic:\n  api_url: https://gitflic.example.invalid/api/\n  project: example/project\n  token: local-token\n  connect_timeout: 1s\n  request_timeout: 1s\n  publish_mode: dry-run\npipelines:\n  release:\n    - v8.make.cf\n    - release.publish\n",
    )
    .unwrap();
    let policy = temp.path().join("policy.yaml");
    fs::write(&policy, "").unwrap();

    Command::cargo_bin("v8-ci")
        .unwrap()
        .env("V8_CI_RUNNER", &runner)
        .env("V8_CI_DESIGNER", &runner)
        .env("CI_COMMIT_TAG", "release-candidate")
        .args([
            "--config",
            config.to_str().unwrap(),
            "--policy",
            policy.to_str().unwrap(),
            "run",
        ])
        .assert()
        .code(3);

    let run = single_run_root(&temp);
    let trace = fs::read_to_string(temp.path().join("runner-calls.log")).unwrap_or_default();
    assert!(!trace.contains("CREATEINFOBASE"));
    assert!(!trace.contains(" make "));
    assert!(!run.join("staging/cf").exists());
    assert!(
        fs::read_dir(run.join("results"))
            .unwrap()
            .filter_map(Result::ok)
            .all(
                |entry| !entry.file_name().to_string_lossy().ends_with(".cf")
                    && !entry.file_name().to_string_lossy().ends_with(".cf.sha256")
            )
    );
}

#[test]
fn standalone_release_rejects_successful_initialize_without_database_payload() {
    let (temp, config) = minimal_config();
    fs::write(temp.path().join("Configuration.xml"), "<Configuration/>").unwrap();
    let runner = fake_runner(&temp, "missing-init-payload");
    fs::write(
        &config,
        "version: 1\ndefault_pipeline: release\ninfobase:\n  type: file\ngitflic:\n  api_url: https://gitflic.example.invalid/api/\n  project: example/project\n  token: local-token\n  connect_timeout: 1s\n  request_timeout: 1s\n  publish_mode: dry-run\npipelines:\n  release:\n    - v8.make.cf\n    - release.publish\n",
    )
    .expect("standalone release config");
    let policy = temp.path().join("policy.yaml");
    fs::write(&policy, "").expect("policy");

    Command::cargo_bin("v8-ci")
        .expect("v8-ci binary")
        .env("V8_CI_RUNNER", &runner)
        .env("V8_CI_DESIGNER", &runner)
        .env("V8_CI_RELEASE_TAG", "v1")
        .args([
            "--config",
            config.to_str().expect("UTF-8 config"),
            "--policy",
            policy.to_str().expect("UTF-8 policy"),
            "run",
        ])
        .assert()
        .code(3);

    let trace = fs::read_to_string(temp.path().join("runner-calls.log")).expect("runner trace");
    assert!(trace.contains("CREATEINFOBASE"));
    assert!(
        !trace.contains(" make "),
        "make must not run without 1Cv8.1CD"
    );
    let record: serde_json::Value = serde_json::from_slice(
        &fs::read(single_run_root(&temp).join("run.json")).expect("run record"),
    )
    .expect("run record JSON");
    assert_eq!(
        record["attempt_history"]["v8.make.cf"][0]["reason"]["code"],
        "make-cf.verify"
    );
}

#[test]
fn legacy_server_syntax_retry_releases_previous_consumer_lease() {
    let (temp, config) = minimal_config();
    write_server_config(&temp, &config);
    let yaml = fs::read_to_string(&config)
        .unwrap()
        .replace(
            "  server: cluster.example:1545",
            "  server: cluster.example\n  cluster_host: cluster.example",
        )
        .replace(
            "    prepare: ci_prepare",
            "    syntax: ci_syntax\n    prepare: ci_prepare",
        )
        .replace(
            "    - v8.prepare\n",
            "    - v8.prepare\n    - step: v8.syntax\n      retry: 1\n",
        );
    fs::write(&config, yaml).unwrap();
    let runner = fake_runner(&temp, "syntax-retry");
    let server = fake_server_tool(&temp);
    let registry = temp.path().join("registry");
    fs::create_dir(&registry).unwrap();
    let policy = temp.path().join("policy.yaml");
    fs::write(&policy, "allowed_env: [PG_PASSWORD]\n").unwrap();
    let text = fs::read_to_string(&policy).unwrap();
    fs::write(
        &policy,
        format!(
            "{}resource_registry_root: {}\n",
            text,
            serde_json::to_string(&registry).unwrap()
        ),
    )
    .unwrap();
    Command::cargo_bin("v8-ci")
        .unwrap()
        .env("V8_CI_RUNNER", runner)
        .env("V8_CI_RAC", &server)
        .env("V8_CI_DESIGNER", &server)
        .env("PG_PASSWORD", "test-password")
        .args([
            "--config",
            config.to_str().unwrap(),
            "--policy",
            policy.to_str().unwrap(),
            "run",
        ])
        .assert()
        .success();
    let calls = fs::read_to_string(temp.path().join("runner-calls.log")).unwrap();
    assert_eq!(
        calls
            .lines()
            .filter(|line| line.split_whitespace().any(|token| token == "syntax"))
            .count(),
        2,
        "{calls}"
    );
    let server_calls = fs::read_to_string(temp.path().join("server-calls.log")).unwrap();
    assert_eq!(
        server_calls
            .lines()
            .filter(|line| line.contains("/RestoreIB")
                && line.contains("ci_syntax")
                && !line.contains(" /N "))
            .count(),
        2,
        "{server_calls}"
    );
    let run = single_run_root(&temp);
    let state: serde_json::Value =
        serde_json::from_slice(&fs::read(run.join("run.json")).unwrap()).unwrap();
    assert_eq!(
        state["attempt_history"]["v8.syntax"]
            .as_array()
            .unwrap()
            .len(),
        2
    );
    assert!(
        run.join("results/tests/syntax/attempt-2/junit.xml")
            .is_file()
    );
}

#[test]
fn public_run_composes_server_provider_with_rac_and_designer_ports() {
    run_server_provider(false);
}

#[test]
fn public_expanded_run_uses_profile_server_assignments() {
    run_server_provider(true);
}

fn run_server_provider(expanded: bool) {
    let (temp, config) = minimal_config();
    let runner = fake_runner(&temp, "success");
    let server_tool = fake_server_tool(&temp);
    let root = temp.path().to_string_lossy().replace('\\', "/");
    fs::write(temp.path().join("seed.dt"), b"seed").unwrap();
    fs::write(
        &config,
        format!(
            "version: 1\ndefault_pipeline: ci\ninfobase:\n  type: server\n  seed: '{root}/seed.dt'\n  server: 192.0.2.10\n  cluster_host: cluster.example\n  user: Admin\n  password: '${{IB_PASSWORD}}'\n  dbms:\n    kind: postgresql\n    server: db.example\n    user: postgres\n    password: '${{PG_PASSWORD}}'\n  cluster_auth:\n    user: cluster-admin\n    password: '${{CLUSTER_PASSWORD}}'\n  databases:\n    prepare: ci_prepare\n    yaxunit: ci_yaxunit\n    va: ci_va\n  locks:\n    mode: local\n    root: '{root}/locks'\n    timeout: 1s\npipelines:\n  ci:\n    - v8.prepare\n    - v8.test.yaxunit\n"
        ),
    )
    .unwrap();
    if expanded {
        let mut yaml: serde_yaml::Value = serde_yaml::from_slice(&fs::read(&config).unwrap()).unwrap();
        yaml["version"] = 2.into();
        yaml["pipelines"]["ci"] = serde_yaml::from_str(
            "steps:\n  - {id: prep, step: v8.prepare}\n  - {id: unit, step: v8.test.yaxunit, needs: [prep]}\n  - {id: finish, step: v8.cleanup}",
        ).unwrap();
        fs::write(&config, serde_yaml::to_string(&yaml).unwrap()).unwrap();
    }
    let registry = temp.path().join("registry");
    fs::create_dir(&registry).unwrap();
    let policy = temp.path().join("policy.yaml");
    fs::write(
        &policy,
        "allowed_env: [IB_PASSWORD, PG_PASSWORD, CLUSTER_PASSWORD]\n",
    )
    .unwrap();

    let text = fs::read_to_string(&policy).unwrap();
    fs::write(
        &policy,
        format!(
            "{}resource_registry_root: {}\n",
            text,
            serde_json::to_string(&registry).unwrap()
        ),
    )
    .unwrap();
    Command::cargo_bin("v8-ci")
        .unwrap()
        .env("V8_CI_RUNNER", &runner)
        .env("V8_CI_RAC", &server_tool)
        .env("V8_CI_DESIGNER", &server_tool)
        .env("IB_PASSWORD", "infobase-secret")
        .env("PG_PASSWORD", "secret")
        .env("CLUSTER_PASSWORD", "cluster-secret")
        .args([
            "--config",
            config.to_str().unwrap(),
            "--policy",
            policy.to_str().unwrap(),
            "run",
        ])
        .assert()
        .success();

    let trace = fs::read_to_string(temp.path().join("server-calls.log")).unwrap();
    for operation in [
        "cluster list 192.0.2.10:1545",
        "infobase summary list --cluster=11111111-1111-1111-1111-111111111111",
        "infobase update --cluster=11111111-1111-1111-1111-111111111111",
        "--sessions-deny=on",
        "session terminate --cluster=11111111-1111-1111-1111-111111111111",
        "/RestoreIB",
        "/DumpIB",
        "--sessions-deny=off",
    ] {
        assert!(trace.contains(operation), "missing {operation} in {trace}");
    }
    for call in trace
        .lines()
        .filter(|call| !call.contains("DESIGNER") && !call.starts_with("cluster list"))
    {
        assert!(
            call.contains("--cluster-user cluster-admin --cluster-pwd cluster-secret"),
            "RAC credentials missing from {call}"
        );
    }
    for call in trace
        .lines()
        .filter(|call| call.contains("DESIGNER") && call.contains("/DumpIB"))
    {
        assert!(
            call.contains("/N Admin /P infobase-secret"),
            "infobase credentials missing from {call}"
        );
    }
    assert!(trace.lines().any(|call| {
        call.contains("/RestoreIB") && call.contains("/N Admin /P infobase-secret")
    }));
    assert!(trace.contains("DESIGNER /S 192.0.2.10\\ci_prepare"));
    assert!(
        trace
            .lines()
            .any(|call| call.contains("/RestoreIB") && !call.contains("/N"))
    );
    let permission_codes = trace.lines()
        .filter(|call| call.contains("--sessions-deny=on"))
        .filter_map(|call| call.split_whitespace().find_map(|arg| arg.strip_prefix("--permission-code=")))
        .collect::<std::collections::BTreeSet<_>>();
    assert!(!permission_codes.is_empty());
    assert!(trace.lines().filter(|call| call.contains("DESIGNER")).all(|call| {
        permission_codes.iter().any(|code| call.contains(&format!("/UC {code}")))
    }));
    if expanded {
        assert!(trace.contains("DESIGNER /S 192.0.2.10\\ci_yaxunit"));
        let run: serde_json::Value = serde_json::from_slice(
            &fs::read(single_run_root(&temp).join("run.json")).unwrap(),
        ).unwrap();
        assert!(run["test_statistics"]["unit"].is_object());
    }
    if expanded {
        for directory in ["state", "exports", "tools", "durable-locks"] {
            fs::create_dir(temp.path().join(directory)).unwrap();
        }
        let binary = temp.path().join("tools").join(if cfg!(windows) { "v8-ci.exe" } else { "v8-ci" });
        fs::copy(Command::cargo_bin("v8-ci").unwrap().get_program(), &binary).unwrap();
        let text = fs::read_to_string(&policy).unwrap();
        fs::write(&policy, format!("{text}continuation:\n  managed_state_roots: {{default: state}}\n  ci_export_roots: [exports]\n  durable_lock_root: durable-locks\n  runner_instance_id: test-runner\n  process_lease: 30s\n  max_handoff_bytes: 1048576\n  max_handoff_files: 64\n  max_handoff_file_bytes: 524288\n  trusted_tool_roots: [tools]\n")).unwrap();
        let context = temp.path().join("context.json");
        fs::write(&context, r#"{"provider":"gitlab","project":"https://gitlab.example/group/project","pipeline_id":"42","commit_sha":"0123456789abcdef","ref_name":"main","ref_kind":"branch"}"#).unwrap();
        let export = temp.path().join("exports/first");
        let managed = Command::new(&binary)
            .current_dir(temp.path())
            .env("V8_CI_RUNNER", &runner)
            .env("V8_CI_RAC", &server_tool)
            .env("V8_CI_DESIGNER", &server_tool)
            .env("IB_PASSWORD", "infobase-secret")
            .env("PG_PASSWORD", "secret")
            .env("CLUSTER_PASSWORD", "cluster-secret")
            .arg("--config").arg(&config)
            .arg("--policy").arg(&policy)
            .args(["run", "ci", "--through", "unit", "--context"])
            .arg(&context).arg("--handoff-out").arg(&export)
            .output().unwrap();
        let run = find_file_option(&temp.path().join("state"), "run.json").unwrap();
        let record: serde_json::Value = serde_json::from_slice(&fs::read(run).unwrap()).unwrap();
        assert!(managed.status.success(), "{} {:?}", String::from_utf8_lossy(&managed.stderr), record["attempt_history"]);
        assert!(export.is_dir());
        Command::new(&binary)
            .current_dir(temp.path())
            .env("V8_CI_RUNNER", &runner)
            .env("V8_CI_RAC", &server_tool)
            .env("V8_CI_DESIGNER", &server_tool)
            .env("IB_PASSWORD", "infobase-secret")
            .env("PG_PASSWORD", "secret")
            .env("CLUSTER_PASSWORD", "cluster-secret")
            .arg("--policy").arg(&policy)
            .args(["continue", "--handoff"]).arg(&export)
            .arg("--context").arg(&context)
            .args(["--through", "v8.cleanup"])
            .assert().success();
        let record: serde_json::Value = serde_json::from_slice(
            &fs::read(find_file_option(&temp.path().join("state"), "run.json").unwrap()).unwrap(),
        ).unwrap();
        assert_eq!(record["states"]["unit"]["state"], "succeeded");
        assert!(record["test_statistics"]["unit"].is_object());
    }
    let run_record = fs::read_to_string(single_run_root(&temp).join("run.json")).unwrap();
    assert!(!run_record.contains("cluster-secret"));
    assert!(!run_record.contains("infobase-secret"));
    assert!(
        single_run_root(&temp)
            .join("steps/yaxunit/attempt-1/v8-runner.json")
            .is_file()
    );
}

#[test]
fn prepare_reservation_conflict_is_visible_in_managed_ci() {
    use v8_ci::ci_context::ProjectIdentity;
    use v8_ci::continuation::{
        ReservationIdentity, ReservationResource, ReservationStore, RunIdentity,
        TrustedBinaryIdentity,
    };

    let (temp, config) = minimal_config();
    write_server_config(&temp, &config);
    let yaml = fs::read_to_string(&config)
        .unwrap()
        .replace("version: 1", "version: 2")
        .replace("cluster.example:1545", "cluster.example:1541");
    fs::write(
        &config,
        format!("{yaml}    - step: v8.test.yaxunit\n      needs: [v8.prepare]\n    - v8.cleanup\n"),
    )
    .unwrap();
    for directory in ["state", "exports", "locks", "tools"] {
        fs::create_dir(temp.path().join(directory)).unwrap();
    }
    let binary = temp
        .path()
        .join("tools")
        .join(if cfg!(windows) { "v8-ci.exe" } else { "v8-ci" });
    fs::copy(Command::cargo_bin("v8-ci").unwrap().get_program(), &binary).unwrap();
    let policy = temp.path().join("policy.yaml");
    fs::write(&policy, "allowed_env: [PG_PASSWORD]\ncontinuation:\n  managed_state_roots: {default: state}\n  ci_export_roots: [exports]\n  durable_lock_root: locks\n  runner_instance_id: test-runner\n  process_lease: 30s\n  max_handoff_bytes: 1048576\n  max_handoff_files: 64\n  max_handoff_file_bytes: 524288\n  trusted_tool_roots: [tools]\n").unwrap();
    let context = temp.path().join("context.json");
    fs::write(&context, r#"{"provider":"gitlab","project":"https://gitlab.example/group/project","pipeline_id":"9262","commit_sha":"0123456789abcdef","ref_name":"main","ref_kind":"branch"}"#).unwrap();
    let resource = ReservationResource::Server {
        cluster_id: format!("{:x}", Sha256::digest(b"cluster.example")),
        reference: "ci_prepare".into(),
    };
    let owner = ReservationIdentity::Managed {
        run: RunIdentity {
            project: ProjectIdentity::new("https://gitlab.example", "group", "project").unwrap(),
            pipeline_id: "9213".into(),
            commit_sha: "a".repeat(40),
            runner_instance_id: "test-runner".into(),
            run_id: "previous-run".into(),
            ci_context_sha256: "b".repeat(64),
            config_fingerprint: "c".repeat(64),
            plan_sha256: "d".repeat(64),
            binary: TrustedBinaryIdentity {
                product: "v8-ci".into(),
                version: semver::Version::parse(env!("CARGO_PKG_VERSION")).unwrap(),
                sha256: "e".repeat(64),
                canonical_path: binary.canonicalize().unwrap(),
            },
        },
    };
    let root = temp.path().join("locks");
    let record = ReservationStore::open(&root)
        .unwrap()
        .claim(owner, "server".into(), resource)
        .unwrap();
    let record_path = fs::read_dir(root.canonicalize().unwrap())
        .unwrap()
        .map(|entry| entry.unwrap().path())
        .find(|path| path.extension().is_some_and(|ext| ext == "json"))
        .unwrap();
    let runner = fake_runner(&temp, "success");
    let tool = fake_server_tool(&temp);

    let mut ci: serde_json::Value = serde_json::from_slice(&fs::read(&context).unwrap()).unwrap();
    for (pipeline, same_project, owner_pipeline, ambiguous, through) in [
        ("9262", true, "9213", false, "v8.test.yaxunit"),
        ("9263", false, "9213", false, "v8.test.yaxunit"),
        ("9264", true, "9213", false, "v8.prepare"),
        ("9265", true, "9213?query=1", false, "v8.prepare"),
        ("9266", true, "9213", true, "v8.test.yaxunit"),
    ] {
        ci["pipeline_id"] = pipeline.into();
        ci["project"] = if same_project {
            "https://gitlab.example/group/project"
        } else {
            "https://gitlab.example/group/other-project"
        }
        .into();
        fs::write(&context, serde_json::to_vec(&ci).unwrap()).unwrap();
        let mut observed = record.clone();
        let ReservationIdentity::Managed { run } = &mut observed.identity else {
            unreachable!("fixture uses a managed reservation");
        };
        run.pipeline_id = owner_pipeline.into();
        fs::write(&record_path, serde_json::to_vec(&observed).unwrap()).unwrap();
        if ambiguous {
            fs::write(
                root.join(format!("{}.json", "a".repeat(64))),
                serde_json::to_vec(&record).unwrap(),
            )
            .unwrap();
        }
        let output = Command::new(&binary)
            .current_dir(temp.path())
            .env("V8_CI_RUNNER", &runner)
            .env("V8_CI_RAC", &tool)
            .env("V8_CI_DESIGNER", &tool)
            .env("PG_PASSWORD", "fixture-secret")
            .arg("--config")
            .arg(&config)
            .arg("--policy")
            .arg(&policy)
            .args(["run", "ci", "--through", through, "--context"])
            .arg(&context)
            .arg("--handoff-out")
            .arg(temp.path().join("exports").join(pipeline))
            .output()
            .unwrap();
        let stderr = String::from_utf8(output.stderr).unwrap();
        assert_eq!(output.status.code(), Some(3), "{stderr}");
        assert!(
            stderr
                .contains("Step completed: v8.prepare; outcome=infra-failed [prepare.reservation]"),
            "{stderr}"
        );
        assert_eq!(
            stderr.contains(
                "Step skipped: v8.test.yaxunit; reason=v8.prepare failed [prepare.reservation]"
            ),
            through == "v8.test.yaxunit",
            "{stderr}"
        );
        assert!(
            stderr.contains("DT restore was not started. Dependent tests were not started."),
            "{stderr}"
        );
        assert!(!stderr.contains("fixture-secret"), "{stderr}");
        if ambiguous {
            assert!(stderr.contains("Multiple reservation records match this infobase; the owner could not be determined."), "{stderr}");
            assert!(
                !stderr.contains("Reservation file:") && !stderr.contains("Owner pipeline:"),
                "{stderr}"
            );
            assert!(!stderr.contains("Before removing"), "{stderr}");
        } else {
            assert!(
                stderr.contains(&format!(
                    "Infobase \"ci_prepare\" is reserved by pipeline {owner_pipeline} (run previous-run)."
                )),
                "{stderr}"
            );
            if same_project && owner_pipeline == "9213" {
                assert!(
                    stderr.contains(
                        "Owner pipeline: https://gitlab.example/group/project/-/pipelines/9213"
                    ),
                    "{stderr}"
                );
            } else {
                assert!(!stderr.contains("Owner pipeline:"), "{stderr}");
            }
            assert!(
                stderr.contains(&format!("Reservation file: {}", record_path.display())),
                "{stderr}"
            );
            assert!(stderr.contains("no lock or lease is active"), "{stderr}");
            let run_path = find_file_option(&temp.path().join("state"), "run.json").unwrap();
            let run_json = fs::read_to_string(run_path).unwrap();
            assert!(
                run_json.contains("\"code\": \"prepare.reservation\""),
                "{run_json}"
            );
        }
    }
    let trace = fs::read_to_string(temp.path().join("server-calls.log")).unwrap();
    assert!(!trace.contains("/RestoreIB"), "{trace}");
}

#[test]
fn public_server_corruption_has_one_explanation_and_no_restore_fallback() {
    for target in ["ci_prepare", "ci_va"] {
        let (temp, config) = minimal_config();
        write_server_config(&temp, &config);
        let text = fs::read_to_string(&config).unwrap().replace(
            "server: cluster.example:1545",
            "server: cluster.example:1541",
        );
        fs::write(&config, text).unwrap();
        if target == "ci_va" {
            let mut text = fs::read_to_string(&config).unwrap();
            text.push_str("    - step: v8.test.va\n      retry: 1\n");
            fs::write(&config, text).unwrap();
        }
        let runner = fake_runner(&temp, "success");
        let tool = fake_server_tool_with_corruption(&temp, Some(target));
        let registry = temp.path().join("registry");
        fs::create_dir(&registry).unwrap();
        let policy = temp.path().join("policy.yaml");
        fs::write(
            &policy,
            format!(
                "allowed_env: [PG_PASSWORD]\nresource_registry_root: {}\n",
                serde_json::to_string(&registry).unwrap()
            ),
        )
        .unwrap();
        let output = Command::cargo_bin("v8-ci")
            .unwrap()
            .env("V8_CI_RUNNER", runner)
            .env("V8_CI_RAC", &tool)
            .env("V8_CI_DESIGNER", &tool)
            .env("PG_PASSWORD", "fixture-secret")
            .args([
                "--config",
                config.to_str().unwrap(),
                "--policy",
                policy.to_str().unwrap(),
                "run",
            ])
            .output()
            .unwrap();
        assert_eq!(output.status.code(), Some(3));
        let stderr = String::from_utf8(output.stderr).unwrap();
        assert_eq!(
            stderr.matches("is corrupted; RestoreIB failed").count(),
            1,
            "{stderr}"
        );
        let step = if target == "ci_prepare" {
            "v8.prepare"
        } else {
            "v8.test.va"
        };
        assert!(
            stderr.contains(&format!(
                "Step completed: {step}; outcome=infra-failed [server.infobase.corrupted]"
            )),
            "{stderr}"
        );
        if target == "ci_va" {
            assert!(stderr.contains(". Tests were not started."));
        } else {
            assert!(!stderr.contains("Tests were not started"));
        }
        assert!(!stderr.contains("fixture-secret"));
        assert!(!stderr.contains("Информационная база разрушена"));
        let trace = fs::read_to_string(temp.path().join("server-calls.log")).unwrap();
        assert_eq!(trace.lines().filter(|line| line.contains("/RestoreIB") && line.contains(&format!("\\{target} "))).count(), 1, "{trace}");
        let root = single_run_root(&temp);
        let record = fs::read_to_string(root.join("run.json")).unwrap();
        assert!(record.contains("server.infobase.corrupted"));
        assert!(record.contains("Информационная база разрушена"));
        assert!(!record.contains("fixture-secret"));
        assert!(!root.join("steps/va/attempt-1/v8-runner.json").exists());
    }
}

#[test]
fn public_run_composes_docker_executor_and_image_seed_provider() {
    let (temp, config) = minimal_config();
    let docker = fake_docker(&temp);
    fs::write(
        &config,
        "version: 1\ndefault_pipeline: ci\nexecutor:\n  type: docker\n  image: fake-image\ninfobase:\n  type: file\n  seed: image:/seed/base.1cd\npipelines:\n  ci:\n    - v8.prepare\n    - v8.test.yaxunit\n",
    )
    .unwrap();

    let output = Command::cargo_bin("v8-ci")
        .unwrap()
        .env("V8_CI_DOCKER", docker)
        .env("V8_CI_IMAGE_COPY", "cp")
        .args(["--config", config.to_str().unwrap(), "run"])
        .output()
        .unwrap();
    #[cfg(windows)]
    {
        assert_eq!(output.status.code(), Some(3));
        let trace = fs::read_to_string(temp.path().join("docker-calls.log")).unwrap();
        assert!(!trace.contains("volume create"));
        let record: serde_json::Value =
            serde_json::from_slice(&fs::read(single_run_root(&temp).join("run.json")).unwrap())
                .unwrap();
        assert!(
            record["errors"].as_array().unwrap().iter().any(|e| {
                e["message"]
                    .as_str()
                    .is_some_and(|s| s.contains("local Docker Desktop Linux Engine"))
            }),
            "record={record}; stderr={}",
            String::from_utf8_lossy(&output.stderr)
        );
    }
    #[cfg(not(windows))]
    {
        assert!(
            output.status.success(),
            "status={:?}, trace={}",
            output.status.code(),
            fs::read_to_string(temp.path().join("docker-calls.log")).unwrap_or_default()
        );

        let trace = fs::read_to_string(temp.path().join("docker-calls.log")).unwrap();
        for operation in [
            "image inspect",
            "/usr/bin/test -e /seed/base.1cd",
            "cp /seed/base.1cd",
            "push",
            "test --no-push yaxunit",
        ] {
            assert!(trace.contains(operation), "missing {operation} in {trace}");
        }
        assert!(
            single_run_root(&temp)
                .join("steps/v8-test-yaxunit/attempt-1/v8-runner.json")
                .is_file()
        );
    }
}

#[test]
fn docker_server_validation_and_restore_use_executor_paths_and_authenticated_rac() {
    let (temp, config) = minimal_config();
    let docker = fake_docker(&temp);
    fs::write(temp.path().join("seed.dt"), b"seed").unwrap();
    let root = temp.path().to_string_lossy().replace('\\', "/");
    fs::write(
        &config,
        format!(
            "version: 1\ndefault_pipeline: ci\nexecutor:\n  type: docker\n  image: fake-image\ninfobase:\n  type: server\n  seed: '{root}/seed.dt'\n  server: cluster.example\n  user: Admin\n  dbms:\n    kind: postgresql\n    server: db.example\n    user: postgres\n    password: '${{PG_PASSWORD}}'\n  cluster_auth:\n    user: cluster-admin\n    password: '${{CLUSTER_PASSWORD}}'\n  databases:\n    prepare: ci_prepare\n    yaxunit: ci_yaxunit\n    va: ci_va\n  locks:\n    mode: local\n    root: '{root}/locks'\n    timeout: 1s\npipelines:\n  ci:\n    - v8.prepare\n"
        ),
    )
    .unwrap();
    let registry = temp.path().join("registry");
    fs::create_dir(&registry).unwrap();
    let policy = temp.path().join("policy.yaml");
    fs::write(&policy, "allowed_env: [PG_PASSWORD, CLUSTER_PASSWORD]\n").unwrap();

    let text = fs::read_to_string(&policy).unwrap();
    fs::write(
        &policy,
        format!(
            "{}resource_registry_root: {}\n",
            text,
            serde_json::to_string(&registry).unwrap()
        ),
    )
    .unwrap();
    Command::cargo_bin("v8-ci")
        .unwrap()
        .env("V8_CI_DOCKER", docker)
        .env("V8_CI_RAC", "rac")
        .env("V8_CI_DESIGNER", "1cv8")
        .env("PG_PASSWORD", "db-secret")
        .env("CLUSTER_PASSWORD", "cluster-secret")
        .args([
            "--config",
            config.to_str().unwrap(),
            "--policy",
            policy.to_str().unwrap(),
            "run",
        ])
        .assert()
        .success();

    let trace = fs::read_to_string(temp.path().join("docker-calls.log")).unwrap();
    assert!(trace.contains("--workdir /workspace"));
    assert!(trace.contains("1cv8 DESIGNER /S cluster.example\\ci_prepare"));
    assert!(!trace.contains("1cv8 /DESIGNER /S"));
    assert!(trace.contains("rac cluster list cluster.example:1545"));
    assert!(trace.contains("rac infobase summary list"));
    assert!(trace.contains("--cluster-user cluster-admin --cluster-pwd cluster-secret"));
    assert!(trace.contains("/RestoreIB /workspace/seed.dt"));
    assert!(trace.contains("/Out /dev/stderr"));
    assert!(trace.contains("/DumpIB /v8-ci-run/"));
    assert!(
        !fs::read_to_string(single_run_root(&temp).join("run.json"))
            .unwrap()
            .contains("cluster-secret")
    );
    // A failed source snapshot must stop before runner push, even after a
    // successful previous run with the same server assignment.
    fs::write(temp.path().join("source-copy-fail"), b"fail").unwrap();
    fs::write(temp.path().join("docker-calls.log"), b"").unwrap();
    let docker = temp.path().join(if cfg!(windows) {
        "docker.exe"
    } else {
        "docker"
    });
    Command::cargo_bin("v8-ci")
        .unwrap()
        .env("V8_CI_DOCKER", docker)
        .env("V8_CI_RAC", "rac")
        .env("V8_CI_DESIGNER", "1cv8")
        .env("PG_PASSWORD", "db-secret")
        .env("CLUSTER_PASSWORD", "cluster-secret")
        .args([
            "--config",
            config.to_str().unwrap(),
            "--policy",
            policy.to_str().unwrap(),
            "run",
        ])
        .assert()
        .code(3);
    let trace = fs::read_to_string(temp.path().join("docker-calls.log")).unwrap();
    assert!(trace.contains("designer-source-copy"));
    assert!(!trace.contains("--no-color push"));
}

#[test]
fn consecutive_runs_use_distinct_ids_and_leave_the_seed_immutable() {
    let (temp, config) = minimal_config();
    let runner = fake_runner(&temp, "success");
    let seed_before = fs::read(temp.path().join("seed.1CD")).expect("seed before");

    for _ in 0..2 {
        Command::cargo_bin("v8-ci")
            .expect("v8-ci binary")
            .env("V8_CI_RUNNER", &runner)
            .args(["--config", config.to_str().expect("UTF-8 config"), "run"])
            .assert()
            .success();
    }

    let ids = fs::read_dir(temp.path().join("build/v8-ci"))
        .expect("runs")
        .filter_map(Result::ok)
        .filter(|entry| entry.file_name() != ".leases")
        .map(|entry| entry.file_name())
        .collect::<std::collections::BTreeSet<_>>();
    assert_eq!(ids.len(), 2);
    assert_eq!(
        fs::read(temp.path().join("seed.1CD")).expect("seed after"),
        seed_before
    );
}

fn single_run_root(temp: &tempfile::TempDir) -> std::path::PathBuf {
    let runs = fs::read_dir(temp.path().join("build/v8-ci"))
        .expect("runs directory")
        .filter_map(Result::ok)
        .filter(|entry| {
            entry.file_name() != ".leases" && entry.file_type().is_ok_and(|kind| kind.is_dir())
        })
        .collect::<Vec<_>>();
    assert_eq!(runs.len(), 1);
    runs[0].path()
}

fn find_file(root: &std::path::Path, name: &str) -> std::path::PathBuf {
    for entry in fs::read_dir(root).expect("scan run root") {
        let entry = entry.expect("run entry");
        let path = entry.path();
        if path.file_name().and_then(|value| value.to_str()) == Some(name) {
            return path;
        }
        if entry.file_type().expect("entry type").is_dir()
            && let Some(found) = find_file_option(&path, name)
        {
            return found;
        }
    }
    panic!("missing {name} under {}", root.display());
}

fn find_file_option(root: &std::path::Path, name: &str) -> Option<std::path::PathBuf> {
    for entry in fs::read_dir(root).ok()? {
        let entry = entry.ok()?;
        let path = entry.path();
        if path.file_name().and_then(|value| value.to_str()) == Some(name) {
            return Some(path);
        }
        if entry.file_type().ok()?.is_dir()
            && let Some(found) = find_file_option(&path, name)
        {
            return Some(found);
        }
    }
    None
}

#[test]
fn five_processes_continue_one_managed_run_without_checkout_or_repeating_steps() {
    let temp = tempdir().unwrap();
    let workspace = temp.path().join("workspace");
    fs::create_dir_all(workspace.join("tools")).unwrap();
    let built_binary = std::path::PathBuf::from(Command::cargo_bin("v8-ci").unwrap().get_program());
    let tools = temp.path().join("tools");
    fs::create_dir_all(&tools).unwrap();
    let binary = tools.join(if cfg!(windows) { "v8-ci.exe" } else { "v8-ci" });
    fs::copy(&built_binary, &binary).unwrap();
    let runner = fake_runner(&temp, "success");
    fs::write(workspace.join("seed.1CD"), b"staged-seed").unwrap();
    fs::write(workspace.join("tools/close.epf"), b"close-epf").unwrap();
    let after_tool = workspace.join("tools").join(if cfg!(windows) {
        "after-tool.exe"
    } else {
        "after-tool"
    });
    fs::copy(&runner, &after_tool).unwrap();
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        let mut permissions = fs::metadata(&after_tool).unwrap().permissions();
        permissions.set_mode(0o755);
        fs::set_permissions(&after_tool, permissions).unwrap();
    }
    for directory in ["state", "exports", "locks"] {
        fs::create_dir_all(temp.path().join(directory)).unwrap();
    }
    let slash = |path: &std::path::Path| path.to_string_lossy().replace('\\', "/");
    let policy = temp.path().join("policy.yaml");
    fs::write(
        &policy,
        format!(
            "continuation:\n  managed_state_roots: {{ default: '{}' }}\n  ci_export_roots: ['{}']\n  durable_lock_root: '{}'\n  runner_instance_id: test-runner\n  process_lease: 30s\n  max_handoff_bytes: 1048576\n  max_handoff_files: 64\n  max_handoff_file_bytes: 524288\n  trusted_tool_roots: ['{}']\n",
            slash(&temp.path().join("state")),
            slash(&temp.path().join("exports")),
            slash(&temp.path().join("locks")),
            slash(binary.parent().unwrap()),
        ),
    )
    .unwrap();
    let config = workspace.join("v8ci.yaml");
    fs::write(
        workspace.join("v8project.yaml"),
        "basePath: .\nformat: DESIGNER\nsource-set: [{name: main, type: CONFIGURATION, path: .}]\nworkPath: build\ninfobase:\n  connection: File=placeholder\n",
    )
    .unwrap();
    fs::write(
        &config,
        format!(
            "version: 2\ndefault_pipeline: ci\ninfobase:\n  type: file\n  seed: seed.1CD\nprepare:\n  migration:\n    close_epf: tools/close.epf\n  after:\n    - command: tools/{}\n      args: [exec-probe]\nreport:\n  publish: {{}}\nnotify:\n  send: {{}}\ncleanup:\n  enabled: true\npipelines:\n  ci:\n    - v8.prepare\n    - v8.test.yaxunit\n    - report.publish\n    - v8.make.cf\n    - notify.send\n    - v8.cleanup\n",
            after_tool.file_name().unwrap().to_string_lossy()
        ),
    )
    .unwrap();
    let context = temp.path().join("context.json");
    fs::write(
        &context,
        serde_json::to_vec(&serde_json::json!({
            "provider": "gitflic",
            "project": "https://gitflic.ru/company/example-project",
            "pipeline_id": "42",
            "pipeline_number": "42",
            "logical_job_name": "test",
            "commit_sha": "0123456789abcdef",
            "ref_name": "develop",
            "ref_kind": "branch",
            "source": "push",
            "actor": "tester",
            "pipeline_url": "https://gitflic.ru/company/example-project/pipeline/42"
        }))
        .unwrap(),
    )
    .unwrap();
    let first = temp.path().join("exports/first");
    let second = temp.path().join("exports/second");
    let third = temp.path().join("exports/third");
    let fourth = temp.path().join("exports/fourth");
    let first_output = Command::new(&binary)
        .arg("--gui-events")
        .env("V8_CI_RUNNER", &runner)
        .env("V8_CI_DESIGNER", &runner)
        .args([
            "--config",
            config.to_str().unwrap(),
            "--policy",
            policy.to_str().unwrap(),
            "run",
            "ci",
            "--through",
            "v8.test.yaxunit",
            "--context",
            context.to_str().unwrap(),
            "--handoff-out",
            first.to_str().unwrap(),
        ])
        .assert()
        .success()
        .get_output()
        .clone();
    let first_events = String::from_utf8(first_output.stdout)
        .unwrap()
        .lines()
        .map(|line| serde_json::from_str::<serde_json::Value>(line).unwrap())
        .collect::<Vec<_>>();
    assert_eq!(first_events.len(), 2);
    assert_eq!(first_events[0]["event"], "run-started");
    assert_eq!(first_events[1]["event"], "invocation-finished");
    assert_eq!(first_events[1]["exit_code"], 0);
    let first_root = std::path::PathBuf::from(first_events[0]["run_root"].as_str().unwrap());
    assert!(first_root.is_absolute());
    let first_state: serde_json::Value =
        serde_json::from_slice(&fs::read(first_root.join("run.json")).unwrap()).unwrap();
    assert_ne!(
        first_state["lifecycle"]["phase"], "terminal",
        "invocation finish is not run completion"
    );
    let diagnostic = String::from_utf8(fs::read(first.join("run.json")).unwrap()).unwrap();
    assert!(!diagnostic.contains("1Cv8.1CD"), "{diagnostic}");
    let calls = fs::read_to_string(temp.path().join("runner-calls.log")).unwrap();
    assert!(calls.contains("launch thin"), "{calls}");
    assert!(
        calls.contains("--execute") && calls.contains("close.epf"),
        "{calls}"
    );
    assert!(calls.contains("exec-probe"), "{calls}");
    let staged = find_file_option(&temp.path().join("state"), "1Cv8.1CD").unwrap();
    assert_eq!(fs::read(staged).unwrap(), b"staged-seed");
    fs::remove_dir_all(&workspace).unwrap();
    let generation_path = find_file_option(&temp.path().join("state"), "generation.json").unwrap();
    let run_root = generation_path.parent().unwrap();
    let generations = GenerationStore::open(run_root).unwrap();
    let generation = generations.record().unwrap();
    let lease = generations
        .claim(
            generation.generation,
            &generation.nonce,
            std::time::Duration::from_secs(30),
        )
        .unwrap();
    generations.mark_executing(&lease, 2).unwrap();
    let run_path = run_root.join("run.json");
    let mut run_json: serde_json::Value =
        serde_json::from_slice(&fs::read(&run_path).unwrap()).unwrap();
    run_json["states"]["report.publish"] = serde_json::json!({ "state": "running" });
    fs::write(&run_path, serde_json::to_vec_pretty(&run_json).unwrap()).unwrap();
    let mut generation_json: serde_json::Value =
        serde_json::from_slice(&fs::read(&generation_path).unwrap()).unwrap();
    generation_json["lease_deadline_unix_ms"] = serde_json::json!(0);
    fs::write(
        &generation_path,
        serde_json::to_vec_pretty(&generation_json).unwrap(),
    )
    .unwrap();
    let continued = Command::new(&binary)
        .arg("--gui-events")
        .env("V8_CI_RUNNER", &runner)
        .env("V8_CI_DESIGNER", &runner)
        .args([
            "--policy",
            policy.to_str().unwrap(),
            "continue",
            "--handoff",
            first.to_str().unwrap(),
            "--context",
            context.to_str().unwrap(),
            "--through",
            "report.publish",
            "--handoff-out",
            second.to_str().unwrap(),
        ])
        .assert()
        .success()
        .get_output()
        .clone();
    let continued_events = String::from_utf8(continued.stdout)
        .unwrap()
        .lines()
        .map(|line| serde_json::from_str::<serde_json::Value>(line).unwrap())
        .collect::<Vec<_>>();
    assert_eq!(continued_events.len(), 2);
    assert_eq!(continued_events[0]["run_id"], first_events[0]["run_id"]);
    assert_eq!(continued_events[1]["event"], "invocation-finished");
    Command::new(&binary)
        .env("V8_CI_RUNNER", &runner)
        .env("V8_CI_DESIGNER", &runner)
        .env("V8_CI_IBCMD", &runner)
        .args([
            "--policy",
            policy.to_str().unwrap(),
            "continue",
            "--handoff",
            second.to_str().unwrap(),
            "--context",
            context.to_str().unwrap(),
            "--through",
            "v8.make.cf",
            "--handoff-out",
            third.to_str().unwrap(),
        ])
        .assert()
        .success();
    let second_manifest: serde_json::Value =
        serde_json::from_slice(&fs::read(second.join("handoff.json")).unwrap()).unwrap();
    let third_manifest: serde_json::Value =
        serde_json::from_slice(&fs::read(third.join("handoff.json")).unwrap()).unwrap();
    let run_json: serde_json::Value =
        serde_json::from_slice(&fs::read(run_root.join("run.json")).unwrap()).unwrap();
    let states = serde_json::from_value::<BTreeMap<String, StepState>>(run_json["states"].clone())
        .unwrap()
        .into_iter()
        .map(|(id, state)| (StepId::new(id), state))
        .collect::<BTreeMap<_, _>>();
    let make = StepId::new("v8.make.cf");
    let pending_digest = format!(
        "{:x}",
        Sha256::digest(serde_json::to_vec(&(states, &make)).unwrap())
    );
    let pending_generation = serde_json::to_vec_pretty(&serde_json::json!({
        "version": 1,
        "generation": second_manifest["generation"],
        "nonce": second_manifest["nonce"],
        "state": "handoff-pending",
        "attempt_id": uuid::Uuid::new_v4(),
        "lease_deadline_unix_ms": 0,
        "journal_cursor": 3,
        "pending_export_sha256": pending_digest,
        "pending_next_nonce": third_manifest["nonce"]
    }))
    .unwrap();
    let original_manifest = fs::read(third.join("handoff.json")).unwrap();
    let continue_export = || {
        fs::write(&generation_path, &pending_generation).unwrap();
        let mut command = Command::new(&binary);
        command
            .env("V8_CI_RUNNER", &runner)
            .env("V8_CI_DESIGNER", &runner)
            .env("V8_CI_IBCMD", &runner)
            .args([
                "--policy",
                policy.to_str().unwrap(),
                "continue",
                "--handoff",
                second.to_str().unwrap(),
                "--context",
                context.to_str().unwrap(),
                "--through",
                "v8.make.cf",
                "--handoff-out",
                third.to_str().unwrap(),
            ]);
        command
    };
    let verify_export = || {
        continue_export().assert().success();
        assert_eq!(
            fs::read(third.join("handoff.json")).unwrap(),
            original_manifest
        );
    };
    verify_export();
    // A replacement job can have the receipt but no copy of the output directory.
    fs::rename(&third, temp.path().join("original-third")).unwrap();
    let artifact = third_manifest["artifacts"]
        .as_array()
        .unwrap()
        .iter()
        .filter_map(|artifact| artifact["path"].as_str())
        .find(|path| path.starts_with("results/tests/"))
        .unwrap();
    let artifact = run_root.join(artifact);
    let original_artifact = fs::read(&artifact).unwrap();
    fs::write(&artifact, b"tampered").unwrap();
    continue_export().assert().code(3);
    assert!(!third.exists());
    fs::write(artifact, original_artifact).unwrap();
    verify_export();
    Command::new(&binary)
        .env("V8_CI_RUNNER", &runner)
        .env("V8_CI_DESIGNER", &runner)
        .args([
            "--policy",
            policy.to_str().unwrap(),
            "continue",
            "--handoff",
            third.to_str().unwrap(),
            "--context",
            context.to_str().unwrap(),
            "--through",
            "notify.send",
            "--handoff-out",
            fourth.to_str().unwrap(),
        ])
        .assert()
        .success();
    Command::new(&binary)
        .env("V8_CI_RUNNER", &runner)
        .env("V8_CI_DESIGNER", &runner)
        .args([
            "--policy",
            policy.to_str().unwrap(),
            "continue",
            "--context",
            context.to_str().unwrap(),
            "--through",
            "v8.cleanup",
        ])
        .assert()
        .success();

    let run = find_file_option(&temp.path().join("state"), "run.json").unwrap();
    let record: serde_json::Value = serde_json::from_slice(&fs::read(run).unwrap()).unwrap();
    for step in [
        "v8.prepare",
        "v8.test.yaxunit",
        "report.publish",
        "v8.make.cf",
        "notify.send",
        "v8.cleanup",
    ] {
        assert_eq!(
            record["attempt_history"][step].as_array().unwrap().len(),
            1,
            "{step}"
        );
    }
}

#[test]
fn gitflic_five_jobs_continue_across_changing_ci_job_name_and_unset_job_name() {
    let temp = tempdir().unwrap();
    let workspace = temp.path().join("workspace");
    fs::create_dir_all(&workspace).unwrap();
    let built_binary = std::path::PathBuf::from(Command::cargo_bin("v8-ci").unwrap().get_program());
    let tools = temp.path().join("tools");
    fs::create_dir_all(&tools).unwrap();
    let binary = tools.join(if cfg!(windows) { "v8-ci.exe" } else { "v8-ci" });
    fs::copy(&built_binary, &binary).unwrap();
    let runner = fake_runner(&temp, "success");
    fs::write(workspace.join("seed.1CD"), b"staged-seed").unwrap();
    for directory in ["state", "exports", "locks"] {
        fs::create_dir_all(temp.path().join(directory)).unwrap();
    }
    let slash = |path: &std::path::Path| path.to_string_lossy().replace('\\', "/");
    let policy = temp.path().join("policy.yaml");
    fs::write(
        &policy,
        format!(
            "continuation:\n  managed_state_roots: {{ default: '{}' }}\n  ci_export_roots: ['{}']\n  durable_lock_root: '{}'\n  runner_instance_id: test-runner\n  process_lease: 30s\n  max_handoff_bytes: 1048576\n  max_handoff_files: 64\n  max_handoff_file_bytes: 524288\n  trusted_tool_roots: ['{}']\n",
            slash(&temp.path().join("state")),
            slash(&temp.path().join("exports")),
            slash(&temp.path().join("locks")),
            slash(binary.parent().unwrap()),
        ),
    )
    .unwrap();
    let config = workspace.join("v8ci.yaml");
    fs::write(
        workspace.join("v8project.yaml"),
        "basePath: .\nformat: DESIGNER\nsource-set: [{name: main, type: CONFIGURATION, path: .}]\nworkPath: build\ninfobase:\n  connection: File=placeholder\n",
    )
    .unwrap();
    fs::write(
        &config,
        "version: 2\ndefault_pipeline: ci\ninfobase:\n  type: file\n  seed: seed.1CD\nreport:\n  publish: {}\nrelease:\n  publish: {}\nnotify:\n  send: {}\ncleanup:\n  enabled: true\npipelines:\n  ci:\n    - v8.prepare\n    - v8.test.yaxunit\n    - report.publish\n    - v8.make.cf\n    - release.publish\n    - notify.send\n    - v8.cleanup\n",
    )
    .unwrap();

    let gitflic_env = [
        ("CI_SERVER_URL", "https://gitflic.ru"),
        ("CI_PROJECT_NAMESPACE", "rt-vt"),
        ("CI_PROJECT_NAME", "sppr"),
        ("CI_PIPELINE_ID", "1831"),
        ("CI_PIPELINE_IID", "1831"),
        ("CI_COMMIT_SHA", "0123456789abcdef"),
        ("CI_COMMIT_REF_NAME", "develop"),
        ("CI_COMMIT_TAG", ""),
        ("CI_PIPELINE_SOURCE", "push"),
        ("GITFLIC_USER_LOGIN", "tester"),
    ];

    let first = temp.path().join("exports/first");
    let second = temp.path().join("exports/second");
    let third = temp.path().join("exports/third");
    let fourth = temp.path().join("exports/fourth");

    let mut run_cmd = Command::new(&binary);
    run_cmd
        .env("V8_CI_RUNNER", &runner)
        .env("V8_CI_DESIGNER", &runner)
        .env("CI_JOB_NAME", "v8_ci");
    for (k, v) in gitflic_env {
        run_cmd.env(k, v);
    }
    run_cmd
        .args([
            "--config",
            config.to_str().unwrap(),
            "--policy",
            policy.to_str().unwrap(),
            "run",
            "ci",
            "--through",
            "v8.test.yaxunit",
            "--ci-context",
            "gitflic",
            "--handoff-out",
            first.to_str().unwrap(),
        ])
        .assert()
        .success();

    let exported_context: serde_json::Value =
        serde_json::from_slice(&fs::read(first.join("ci-context.json")).unwrap()).unwrap();
    assert_eq!(exported_context["logical_job_name"], serde_json::Value::Null);

    fs::remove_dir_all(&workspace).unwrap();

    let mut mismatch_cmd = Command::new(&binary);
    mismatch_cmd
        .env("V8_CI_RUNNER", &runner)
        .env("V8_CI_DESIGNER", &runner)
        .env("CI_JOB_NAME", "report_publish");
    for (k, v) in gitflic_env {
        mismatch_cmd.env(k, v);
    }
    mismatch_cmd.env("CI_COMMIT_SHA", "deadbeef12345678");
    let mismatch_out = mismatch_cmd
        .args([
            "--policy",
            policy.to_str().unwrap(),
            "continue",
            "--handoff",
            first.to_str().unwrap(),
            "--ci-context",
            "gitflic",
            "--through",
            "report.publish",
            "--handoff-out",
            second.to_str().unwrap(),
        ])
        .output()
        .unwrap();
    assert!(!mismatch_out.status.success());
    let mismatch_stderr = String::from_utf8_lossy(&mismatch_out.stderr);
    assert!(mismatch_stderr.contains("commit_sha"), "{mismatch_stderr}");
    assert!(
        !mismatch_stderr.contains("deadbeef12345678"),
        "{mismatch_stderr}"
    );

    for (job_name, handoff_in, through, handoff_out) in [
        (
            "report_publish",
            first.as_path(),
            "report.publish",
            Some(second.as_path()),
        ),
        (
            "release_develop",
            second.as_path(),
            "release.publish",
            Some(third.as_path()),
        ),
        (
            "notify_send_develop",
            third.as_path(),
            "notify.send",
            Some(fourth.as_path()),
        ),
    ] {
        let mut cmd = Command::new(&binary);
        cmd.env("V8_CI_RUNNER", &runner)
            .env("V8_CI_DESIGNER", &runner)
            .env("V8_CI_IBCMD", &runner)
            .env("CI_JOB_NAME", job_name);
        for (k, v) in gitflic_env {
            cmd.env(k, v);
        }
        let mut args = vec![
            "--policy",
            policy.to_str().unwrap(),
            "continue",
            "--handoff",
            handoff_in.to_str().unwrap(),
            "--ci-context",
            "gitflic",
            "--through",
            through,
        ];
        if let Some(out) = handoff_out {
            args.push("--handoff-out");
            args.push(out.to_str().unwrap());
        }
        cmd.args(args).assert().success();
    }

    let mut cleanup_cmd = Command::new(&binary);
    cleanup_cmd
        .env("V8_CI_RUNNER", &runner)
        .env("V8_CI_DESIGNER", &runner)
        .env("CI_JOB_NAME", "cleanup_develop");
    for (k, v) in gitflic_env {
        cleanup_cmd.env(k, v);
    }
    cleanup_cmd
        .args([
            "--policy",
            policy.to_str().unwrap(),
            "continue",
            "--ci-context",
            "gitflic",
            "--through",
            "v8.cleanup",
        ])
        .assert()
        .success();

    let run = find_file_option(&temp.path().join("state"), "run.json").unwrap();
    let record: serde_json::Value = serde_json::from_slice(&fs::read(run).unwrap()).unwrap();
    assert_eq!(record["lifecycle"]["phase"], "terminal");
    for step in [
        "v8.prepare",
        "v8.test.yaxunit",
        "report.publish",
        "v8.make.cf",
        "release.publish",
        "notify.send",
        "v8.cleanup",
    ] {
        assert_eq!(
            record["attempt_history"][step].as_array().unwrap().len(),
            1,
            "{step}"
        );
    }

    // Also verify a GitFlic run when CI_JOB_NAME is unset across jobs.
    let workspace_unset = temp.path().join("workspace-unset");
    fs::create_dir_all(&workspace_unset).unwrap();
    fs::write(workspace_unset.join("seed.1CD"), b"staged-seed").unwrap();
    fs::write(
        workspace_unset.join("v8project.yaml"),
        "basePath: .\nformat: DESIGNER\nsource-set: [{name: main, type: CONFIGURATION, path: .}]\nworkPath: build\ninfobase:\n  connection: File=placeholder\n",
    )
    .unwrap();
    let config_unset = workspace_unset.join("v8ci.yaml");
    fs::write(
        &config_unset,
        "version: 2\ndefault_pipeline: ci\ninfobase:\n  type: file\n  seed: seed.1CD\ncleanup:\n  enabled: true\npipelines:\n  ci:\n    - v8.prepare\n    - v8.cleanup\n",
    )
    .unwrap();
    let unset_handoff = temp.path().join("exports/unset-first");
    let mut unset_run = Command::new(&binary);
    unset_run
        .env("V8_CI_RUNNER", &runner)
        .env("V8_CI_DESIGNER", &runner)
        .env_remove("CI_JOB_NAME");
    for (k, v) in gitflic_env {
        unset_run.env(k, v);
    }
    unset_run
        .env("CI_PIPELINE_ID", "1832")
        .env("CI_PIPELINE_IID", "1832")
        .args([
            "--config",
            config_unset.to_str().unwrap(),
            "--policy",
            policy.to_str().unwrap(),
            "run",
            "ci",
            "--through",
            "v8.prepare",
            "--ci-context",
            "gitflic",
            "--handoff-out",
            unset_handoff.to_str().unwrap(),
        ])
        .assert()
        .success();

    let mut unset_cleanup = Command::new(&binary);
    unset_cleanup
        .env("V8_CI_RUNNER", &runner)
        .env("V8_CI_DESIGNER", &runner)
        .env_remove("CI_JOB_NAME");
    for (k, v) in gitflic_env {
        unset_cleanup.env(k, v);
    }
    unset_cleanup
        .env("CI_PIPELINE_ID", "1832")
        .env("CI_PIPELINE_IID", "1832")
        .args([
            "--policy",
            policy.to_str().unwrap(),
            "continue",
            "--ci-context",
            "gitflic",
            "--through",
            "v8.cleanup",
        ])
        .assert()
        .success();
}

#[cfg(windows)]
#[test]
fn ctrl_break_cancels_preflight_and_terminalizes_an_existing_run() {
    use std::os::windows::process::CommandExt;
    use windows_sys::Win32::System::Console::GenerateConsoleCtrlEvent;

    const CREATE_NEW_PROCESS_GROUP: u32 = 0x0000_0200;
    const CTRL_BREAK_EVENT: u32 = 1;

    let (temp, config) = minimal_config();
    let runner = fake_runner(&temp, "hang");
    let binary = Command::cargo_bin("v8-ci")
        .expect("v8-ci binary")
        .get_program()
        .to_owned();
    let mut child = StdCommand::new(binary)
        .creation_flags(CREATE_NEW_PROCESS_GROUP)
        .env("V8_CI_RUNNER", &runner)
        .args(["--config", config.to_str().expect("UTF-8 config"), "run"])
        .spawn()
        .expect("spawn v8-ci");
    let deadline = std::time::Instant::now() + std::time::Duration::from_secs(5);
    while !temp.path().join("build/v8-ci").exists() && std::time::Instant::now() < deadline {
        std::thread::sleep(std::time::Duration::from_millis(20));
    }
    std::thread::sleep(std::time::Duration::from_millis(250));
    assert!(unsafe { GenerateConsoleCtrlEvent(CTRL_BREAK_EVENT, child.id()) } != 0);
    let status = loop {
        if let Some(status) = child.try_wait().expect("wait v8-ci") {
            break status;
        }
        if std::time::Instant::now() >= deadline {
            child.kill().expect("kill timed out child");
            panic!("v8-ci did not stop after Ctrl-Break");
        }
        std::thread::sleep(std::time::Duration::from_millis(20));
    };
    assert_eq!(status.code(), Some(130));
    let run = single_run_root(&temp);
    let record: serde_json::Value =
        serde_json::from_slice(&fs::read(run.join("run.json")).expect("run JSON"))
            .expect("valid run JSON");
    assert_eq!(record["terminal_exit"], "cancelled");
}

#[cfg(unix)]
#[test]
fn sigterm_cancels_preflight_and_terminalizes_an_existing_run() {
    let (temp, config) = minimal_config();
    let runner = fake_runner(&temp, "hang");
    let binary = Command::cargo_bin("v8-ci")
        .expect("v8-ci binary")
        .get_program()
        .to_owned();
    let mut child = StdCommand::new(binary)
        .env("V8_CI_RUNNER", &runner)
        .args(["--config", config.to_str().expect("UTF-8 config"), "run"])
        .spawn()
        .expect("spawn v8-ci");
    let deadline = std::time::Instant::now() + std::time::Duration::from_secs(5);
    while !temp.path().join("build/v8-ci").exists() && std::time::Instant::now() < deadline {
        std::thread::sleep(std::time::Duration::from_millis(20));
    }
    std::thread::sleep(std::time::Duration::from_millis(250));
    assert_eq!(unsafe { libc::kill(child.id() as i32, libc::SIGTERM) }, 0);
    let status = loop {
        if let Some(status) = child.try_wait().expect("wait v8-ci") {
            break status;
        }
        if std::time::Instant::now() >= deadline {
            child.kill().expect("kill timed out child");
            panic!("v8-ci did not stop after SIGTERM");
        }
        std::thread::sleep(std::time::Duration::from_millis(20));
    };
    assert_eq!(status.code(), Some(130));
    let run = single_run_root(&temp);
    let record: serde_json::Value =
        serde_json::from_slice(&fs::read(run.join("run.json")).expect("run JSON"))
            .expect("valid run JSON");
    assert_eq!(record["terminal_exit"], "cancelled");
}
#[test]
fn retained_server_cleanup_uses_original_refs_and_does_not_require_runner() {
    let (temp, config) = minimal_config();
    write_server_config(&temp, &config);
    fs::write(
        &config,
        fs::read_to_string(&config).unwrap().replace(
            "  server: cluster.example:1545",
            "  server: cluster.example\n  cluster_host: cluster.example",
        ),
    )
    .unwrap();
    let runner = fake_runner(&temp, "success");
    let server = fake_server_tool(&temp);
    let registry = temp.path().join("registry");
    fs::create_dir(&registry).unwrap();
    let policy = temp.path().join("policy.yaml");
    fs::write(&policy, format!("allowed_env: [PG_PASSWORD]\n{}", "")).unwrap();
    let output = Command::cargo_bin("v8-ci")
        .unwrap()
        .env("V8_CI_RUNNER", runner)
        .env("V8_CI_RAC", &server)
        .env("V8_CI_DESIGNER", &server)
        .env("PG_PASSWORD", "test-password")
        .args([
            "--config",
            config.to_str().unwrap(),
            "--policy",
            policy.to_str().unwrap(),
            "run",
            "--only-stage",
            "v8.prepare",
        ])
        .assert()
        .success()
        .get_output()
        .clone();
    let result: serde_json::Value = serde_json::from_slice(&output.stdout).unwrap();
    let id = result["run_id"].as_str().unwrap();
    let original_yaml = fs::read_to_string(&config).unwrap();
    fs::write(
        &config,
        original_yaml
            .replace(
                "server: cluster.example\n",
                "server: cluster.example:1541\n",
            )
            .replace("ci_prepare", "CI_PREPARE"),
    )
    .unwrap();
    Command::cargo_bin("v8-ci")
        .unwrap()
        .env("V8_CI_RUNNER", fake_runner(&temp, "success"))
        .env("V8_CI_RAC", &server)
        .env("V8_CI_DESIGNER", &server)
        .env("PG_PASSWORD", "test-password")
        .args([
            "--config",
            config.to_str().unwrap(),
            "--policy",
            policy.to_str().unwrap(),
            "run",
            "--only-stage",
            "v8.prepare",
        ])
        .assert()
        .success();
    fs::write(&config, original_yaml).unwrap();
    let yaml = fs::read_to_string(&config)
        .unwrap()
        .replace("ci_prepare", "foreign_new_prepare");
    fs::write(&config, yaml).unwrap();
    fs::write(temp.path().join("server-calls.log"), "").unwrap();
    Command::cargo_bin("v8-ci")
        .unwrap()
        .env("V8_CI_RAC", &server)
        .env_remove("PG_PASSWORD")
        .args([
            "--config",
            config.to_str().unwrap(),
            "--policy",
            policy.to_str().unwrap(),
            "cleanup",
            "--local",
            "--run-id",
            id,
        ])
        .assert()
        .failure();
    fs::remove_file(temp.path().join("server-session-terminated")).unwrap();
    Command::cargo_bin("v8-ci")
        .unwrap()
        .env("V8_CI_RAC", &server)
        .env("PG_PASSWORD", "test-password")
        .args([
            "--config",
            config.to_str().unwrap(),
            "--policy",
            policy.to_str().unwrap(),
            "cleanup",
            "--local",
            "--run-id",
            id,
        ])
        .assert()
        .failure();
    let pending: serde_json::Value = serde_json::from_slice(
        &fs::read(temp.path().join("build/v8-ci").join(id).join("run.json")).unwrap(),
    )
    .unwrap();
    assert_eq!(pending["server_resources"]["released"], false);
    assert!(
        !fs::read_to_string(temp.path().join("server-calls.log"))
            .unwrap()
            .contains("session terminate")
    );
    fs::write(temp.path().join("server-session-terminated"), "").unwrap();
    Command::cargo_bin("v8-ci")
        .unwrap()
        .env("V8_CI_RUNNER", "missing-runner")
        .env("V8_CI_RAC", &server)
        .env("PG_PASSWORD", "test-password")
        .args([
            "--config",
            config.to_str().unwrap(),
            "--policy",
            policy.to_str().unwrap(),
            "cleanup",
            "--local",
            "--run-id",
            id,
        ])
        .assert()
        .success();
    let trace = fs::read_to_string(temp.path().join("server-calls.log")).unwrap();
    assert!(
        trace.contains("session list")
            && trace.contains("--infobase=aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"),
        "{trace}"
    );
    assert!(!trace.contains("foreign_new_prepare"));
    assert!(!trace.contains("infobase drop"));
    let state =
        fs::read_to_string(temp.path().join("build/v8-ci").join(id).join("run.json")).unwrap();
    assert!(!state.contains("test-password"));
}

#[test]
fn retained_local_cleanup_uses_original_payload_after_yaml_changes() {
    use v8_ci::{
        config::RedactionSet,
        domain::AppExitCode,
        run_store::{DatabasePayloadKind, RunStore},
    };
    let (temp, config) = minimal_config();
    let build = temp.path().join("build");
    let mut store = RunStore::create(&build, RedactionSet::default()).unwrap();
    let id = store
        .root()
        .file_name()
        .unwrap()
        .to_str()
        .unwrap()
        .to_owned();
    let payload = store.root().join("prepared/prepared.dt");
    fs::create_dir_all(payload.parent().unwrap()).unwrap();
    fs::write(&payload, b"original").unwrap();
    store
        .register_infobase(DatabasePayloadKind::PreparedDump, &payload)
        .unwrap();
    store
        .finish_with_retention(AppExitCode::Success, true)
        .unwrap();
    drop(store);
    let foreign = temp.path().join("new-base.1CD");
    fs::write(&foreign, b"new config target").unwrap();
    fs::write(&config, "this is no longer the original YAML").unwrap();
    Command::cargo_bin("v8-ci")
        .unwrap()
        .args([
            "--config",
            config.to_str().unwrap(),
            "cleanup",
            "--local",
            "--run-id",
            &id,
        ])
        .assert()
        .success();
    assert!(!payload.exists());
    assert_eq!(fs::read(foreign).unwrap(), b"new config target");
    Command::cargo_bin("v8-ci")
        .unwrap()
        .args([
            "--config",
            config.to_str().unwrap(),
            "cleanup",
            "--local",
            "--run-id",
            &id,
        ])
        .assert()
        .success();
}

#[test]
fn ordinary_server_run_accepts_existing_policy_and_literal_password_without_registry() {
    let (temp, config) = minimal_config();
    write_server_config(&temp, &config);
    fs::write(
        &config,
        fs::read_to_string(&config)
            .unwrap()
            .replace("${PG_PASSWORD}", "literal-fixture-only")
            .replace(
                "server: cluster.example:1545",
                "server: cluster.example\n  cluster_host: cluster.example",
            ),
    )
    .unwrap();
    let server = fake_server_tool(&temp);
    for partial in [false, true] {
        let mut command = Command::cargo_bin("v8-ci").unwrap();
        command.args(["--config", config.to_str().unwrap(), "run"]);
        if partial {
            command.args(["--only-stage", "v8.prepare"]);
        }
        let output = command
            .env("V8_CI_RUNNER", fake_runner(&temp, "success"))
            .env("V8_CI_RAC", &server)
            .env("V8_CI_DESIGNER", &server)
            .env_remove("PG_PASSWORD")
            .assert()
            .success()
            .get_output()
            .clone();
        assert!(!String::from_utf8_lossy(&output.stderr).contains("resource_registry_root"));
        let result: serde_json::Value = serde_json::from_slice(&output.stdout).unwrap();
        let run = temp
            .path()
            .join("build/v8-ci")
            .join(result["run_id"].as_str().unwrap());
        let journal = fs::read_to_string(run.join("run.json")).unwrap();
        assert!(!journal.contains("literal-fixture-only"));
        let record: serde_json::Value = serde_json::from_str(&journal).unwrap();
        assert_eq!(record["server_resources"]["version"], 2);
        if !partial {
            continue;
        }
        let original = fs::read_to_string(&config).unwrap();
        fs::write(
            &config,
            original.replace("server: cluster.example\n", "server: foreign.example\n"),
        )
        .unwrap();
        Command::cargo_bin("v8-ci")
            .unwrap()
            .env("V8_CI_RAC", &server)
            .args([
                "--config",
                config.to_str().unwrap(),
                "cleanup",
                "--local",
                "--run-id",
                result["run_id"].as_str().unwrap(),
            ])
            .assert()
            .failure();
        fs::write(
            &config,
            original
                .replace("ci_prepare", "foreign_new_prepare")
                .replace(
                    "cluster_host: cluster.example",
                    "cluster_host: foreign-cluster.example\n  ras_port: 2999",
                ),
        )
        .unwrap();
        fs::write(temp.path().join("server-session-terminated"), "").unwrap();
        fs::write(temp.path().join("server-calls.log"), "").unwrap();
        Command::cargo_bin("v8-ci")
            .unwrap()
            .env("V8_CI_RUNNER", "missing-runner")
            .env("V8_CI_RAC", &server)
            .env_remove("PG_PASSWORD")
            .args([
                "--config",
                config.to_str().unwrap(),
                "cleanup",
                "--local",
                "--run-id",
                result["run_id"].as_str().unwrap(),
            ])
            .assert()
            .success();
        let trace = fs::read_to_string(temp.path().join("server-calls.log")).unwrap();
        assert!(trace.contains("session list"), "{trace}");
        assert!(!trace.contains("foreign_new_prepare"));
        assert!(!trace.contains("infobase drop"));
        assert!(!trace.contains(":2999"), "{trace}");
        assert!(
            !fs::read_to_string(run.join("run.json"))
                .unwrap()
                .contains("literal-fixture-only")
        );
        fs::write(&config, original).unwrap();
    }
}
