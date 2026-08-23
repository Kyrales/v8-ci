use assert_cmd::Command;
use std::fs;
use std::process::Command as StdCommand;
use tempfile::tempdir;

fn minimal_config() -> (tempfile::TempDir, std::path::PathBuf) {
    let temp = tempdir().expect("temporary fixture");
    let seed = temp.path().join("seed.1CD");
    fs::write(&seed, b"immutable-seed").expect("seed fixture");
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
        .args(["--edition=2021", "-o"])
        .arg(&executable)
        .arg(&source)
        .status()
        .expect("compile fake runner");
    assert!(status.success(), "fake runner compilation failed");
    executable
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
fn partial_test_failure_continues_to_va_and_exits_one() {
    let (temp, config) = minimal_config();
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
            "version: 1\ndefault_pipeline: ci\ninfobase:\n  type: file\n  seed: '{seed}'\ngitflic:\n  api_url: https://gitflic.example.invalid/api/v1\n  project: example/project\n  token: local-test-token\n  publish_mode: dry-run\n  connect_timeout: 1s\n  request_timeout: 1s\npipelines:\n  ci:\n    - v8.prepare\n    - v8.test.yaxunit\n    - report.publish\n"
        ),
    )
    .expect("dry-run config");
    let policy = temp.path().join("policy.yaml");
    fs::write(
        &policy,
        "trusted_endpoint_origins: [https://gitflic.example.invalid]\n",
    )
    .expect("policy");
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
        fs::read_to_string(single_run_root(&temp).join("results/publication-evidence.json"))
            .expect("dry-run evidence");
    assert!(evidence.contains("dry-run"));
    assert!(!evidence.contains("local-test-token"));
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
