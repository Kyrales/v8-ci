use async_trait::async_trait;
use camino::Utf8PathBuf;
use semver::Version;
use std::collections::{BTreeMap, BTreeSet, VecDeque};
use std::ffi::OsString;
use std::fs;
use std::path::{Path, PathBuf};
use std::sync::Mutex;
use std::time::Duration;
use tempfile::tempdir;
use tokio_util::sync::CancellationToken;
use v8_ci::config::{HostPolicy, LocalExecutorConfig, RedactionSet, SecretString};
use v8_ci::executor::{ExecutorContext, ExecutorLayout, LocalExecutor, RunnerIdentity};
use v8_ci::process::{
    CapturedOutput, ProcessError, ProcessOutput, ProcessPort, ProcessRequest, ProcessStatus,
};
use v8_ci::run_store::RunStore;
use v8_ci::runner::{
    AssignedDbms, AssignedInfobase, CommandOutcome, EffectiveConfigBuilder, RunnerClient,
    RunnerClientError, RunnerCommand, UnsupportedContract, classify,
};

const FIXTURES: &str = concat!(env!("CARGO_MANIFEST_DIR"), "/tests/fixtures/runner");

#[test]
fn syntax_contract_clean() {
    let bytes = load("syntax-clean.json");
    assert_eq!(
        classify(
            RunnerCommand::Syntax,
            ProcessStatus::Exited(0),
            &bytes,
            &identity("0.11.2")
        )
        .unwrap(),
        CommandOutcome::Succeeded
    );
    let report = v8_ci::runner::parse_syntax_report(&bytes).unwrap();
    assert!(report.completed);
    assert!(report.issues.is_empty());
}

#[test]
fn syntax_contract_issues() {
    let bytes = load("syntax-issues.json");
    assert_eq!(
        classify(
            RunnerCommand::Syntax,
            ProcessStatus::Exited(3),
            &bytes,
            &identity("0.11.2")
        )
        .unwrap(),
        CommandOutcome::TestFailed
    );
    let report = v8_ci::runner::parse_syntax_report(&bytes).unwrap();
    assert!(report.completed);
    assert_eq!(report.issues[0].object, "МодульУправляемогоПриложения");
    assert!(report.issues[0].full_text.contains("UnknownProcedure"));
}

#[test]
fn syntax_contract_rejects_unknown_or_contradictory_result() {
    let clean: serde_json::Value = serde_json::from_slice(&load("syntax-clean.json")).unwrap();
    let mut cases = Vec::new();
    for (key, value) in [
        ("status", serde_json::json!("planned")),
        ("status", serde_json::json!("unknown")),
        ("provider_dispatched", serde_json::json!(false)),
        ("check_name", serde_json::json!("edt")),
        ("log_read_warning", serde_json::json!("truncated log")),
        (
            "summary",
            serde_json::json!({"errors":1,"warnings":0,"info":0}),
        ),
    ] {
        let mut value_case = clean.clone();
        value_case["data"][key] = value;
        cases.push(value_case);
    }
    let mut missing = clean.clone();
    missing["data"].as_object_mut().unwrap().remove("status");
    cases.push(missing);
    for case in cases {
        assert!(
            !matches!(
                classify(
                    RunnerCommand::Syntax,
                    ProcessStatus::Exited(0),
                    &serde_json::to_vec(&case).unwrap(),
                    &identity("0.11.2")
                ),
                Ok(CommandOutcome::Succeeded | CommandOutcome::TestFailed)
            ),
            "accepted {case}"
        );
    }
    assert!(
        classify(
            RunnerCommand::Syntax,
            ProcessStatus::Exited(3),
            &serde_json::to_vec(&clean).unwrap(),
            &identity("0.11.2")
        )
        .is_err()
    );
    let mut old = clean;
    old["data"]
        .as_object_mut()
        .unwrap()
        .remove("provider_dispatched");
    assert_eq!(
        classify(
            RunnerCommand::Syntax,
            ProcessStatus::Exited(0),
            &serde_json::to_vec(&old).unwrap(),
            &identity("0.11.2")
        )
        .unwrap(),
        CommandOutcome::Succeeded
    );
}

#[test]
fn syntax_contract_tool_failure_is_never_a_diagnostic() {
    let bytes = load("syntax-tool-failed.json");
    assert_eq!(
        classify(
            RunnerCommand::Syntax,
            ProcessStatus::Exited(3),
            &bytes,
            &identity("0.11.2")
        )
        .unwrap(),
        CommandOutcome::InfraFailed
    );
    assert!(
        !v8_ci::runner::parse_syntax_report(&bytes)
            .unwrap()
            .completed
    );
}

#[test]
fn successful_0112_test_allows_omitted_empty_execution_diagnostics() {
    let bytes = br#"{"ok":true,"command":"test","duration_ms":20,"data":{"ok":true,"target":"all","mode":"compact","error_kind":null,"diagnostics":[],"retained_paths":null,"report":{"summary":{"total":17,"passed":17,"failed":0,"skipped":0,"errors":0}},"execution":{"status":"succeeded","metrics":{"total":17,"passed":17,"failed":0,"skipped":0,"errors":0},"payload":{"summary":{"total":17,"passed":17,"failed":0,"skipped":0,"errors":0},"suites":[],"extracted_errors":[]}}},"warnings":[],"steps":[]}"#;
    assert_eq!(
        classify(
            RunnerCommand::TestYaxunit,
            ProcessStatus::Exited(0),
            bytes,
            &identity("0.11.2")
        )
        .expect("actual 0.11.2 success omits empty execution diagnostics"),
        CommandOutcome::Succeeded
    );
}

#[test]
fn exact_0112_version_and_launch_envelopes_are_strictly_classified() {
    let verified_identity = identity("0.11.2");
    for (command, fixture) in [
        (RunnerCommand::Version, "version-ok.json"),
        (RunnerCommand::Launch, "launch-ok.json"),
    ] {
        assert_eq!(
            classify(
                command,
                ProcessStatus::Exited(0),
                &load(fixture),
                &verified_identity
            )
            .expect("verified contract"),
            CommandOutcome::Succeeded
        );
    }
    assert!(matches!(
        classify(
            RunnerCommand::Version,
            ProcessStatus::Exited(0),
            &load("version-ok.json"),
            &identity("0.5.5")
        ),
        Err(UnsupportedContract::Version { .. })
    ));
}

#[test]
fn a_matching_push_envelope_does_not_authorize_an_unknown_runner_version() {
    assert_eq!(
        classify(
            RunnerCommand::Push,
            ProcessStatus::Exited(0),
            &load("push-ok.json"),
            &identity("0.11.3")
        )
        .unwrap(),
        CommandOutcome::Succeeded
    );
    for version in ["0.12.0", "0.19.14", "1.0.0"] {
        assert!(matches!(
            classify(
                RunnerCommand::Push,
                ProcessStatus::Exited(0),
                &load("push-ok.json"),
                &identity(version)
            ),
            Err(UnsupportedContract::Version { .. })
        ));
    }
}

#[test]
fn v01914_version_receipt_alone_does_not_identify_a_compatible_build() {
    assert!(matches!(
        classify(
            RunnerCommand::Version,
            ProcessStatus::Exited(0),
            &load("version-01914.json"),
            &identity("0.19.14")
        ),
        Err(UnsupportedContract::Version { .. })
    ));
}

#[test]
fn launch_requires_successful_external_epf_wait() {
    for fixture in [
        "launch-missing-wait.json",
        "launch-exit-1.json",
        "launch-timeout.json",
    ] {
        assert!(matches!(
            classify(
                RunnerCommand::Launch,
                ProcessStatus::Exited(1),
                &load(fixture),
                &identity("0.11.2")
            ),
            Err(UnsupportedContract::LaunchWait { .. })
        ));
    }
}

#[test]
fn command_matrix_distinguishes_test_infra_and_cancelled_outcomes() {
    for (command, fixture, status, expected) in [
        (
            RunnerCommand::Push,
            "push-ok.json",
            0,
            CommandOutcome::Succeeded,
        ),
        (
            RunnerCommand::Push,
            "push-platform-failed.json",
            1,
            CommandOutcome::InfraFailed,
        ),
        (
            RunnerCommand::Push,
            "push-validation-failed.json",
            1,
            CommandOutcome::InfraFailed,
        ),
        (
            RunnerCommand::Make,
            "make-ok.json",
            0,
            CommandOutcome::Succeeded,
        ),
        (
            RunnerCommand::TestYaxunit,
            "test-ok.json",
            0,
            CommandOutcome::Succeeded,
        ),
        (
            RunnerCommand::TestYaxunit,
            "test-failed.json",
            1,
            CommandOutcome::TestFailed,
        ),
        (
            RunnerCommand::TestVa,
            "test-infra.json",
            1,
            CommandOutcome::InfraFailed,
        ),
        (
            RunnerCommand::TestVa,
            "test-cancelled.json",
            1,
            CommandOutcome::Cancelled,
        ),
    ] {
        assert_eq!(
            classify(
                command,
                ProcessStatus::Exited(status),
                &load(fixture),
                &identity("0.11.2")
            )
            .expect(fixture),
            expected,
            "{fixture}"
        );
    }
}

#[test]
fn push_0112_receipts_and_shared_refusals_are_classified() {
    let identity = identity("0.11.2");
    for (data, status, expected) in [
        (
            serde_json::json!({"ok":true,"provider_dispatched":true,"provider":{"origin":{"kind":"default"},"selected":"designer","skipped":[]},"steps":[{"source_set":"main","mode":"full","ok":true,"duration_ms":10}],"duration_ms":10}),
            0,
            CommandOutcome::Succeeded,
        ),
        (
            serde_json::json!({"ok":true,"provider_dispatched":false,"provider":null,"steps":[{"source_set":"main","mode":"skipped","ok":true,"duration_ms":0}],"duration_ms":0}),
            0,
            CommandOutcome::Succeeded,
        ),
        (
            serde_json::json!({"ok":false,"provider_dispatched":true,"provider":{"origin":{"kind":"default"},"selected":"designer","skipped":[]},"steps":[{"source_set":"main","mode":"full","ok":false,"duration_ms":10}],"duration_ms":10}),
            1,
            CommandOutcome::InfraFailed,
        ),
    ] {
        let error = (status != 0).then(|| serde_json::json!({"code":"runtime_failure","kind":"runtime","message":"push failed"}));
        let bytes = serde_json::to_vec(&serde_json::json!({"ok":status==0,"command":"push","duration_ms":10,"data":data,"warnings":[],"steps":[],"error":error})).unwrap();
        assert_eq!(
            classify(
                RunnerCommand::Push,
                ProcessStatus::Exited(status),
                &bytes,
                &identity
            )
            .unwrap(),
            expected
        );
    }
    for command in [
        RunnerCommand::Push,
        RunnerCommand::TestYaxunit,
        RunnerCommand::Make,
        RunnerCommand::Launch,
    ] {
        let name = match command {
            RunnerCommand::Push => "push",
            RunnerCommand::TestYaxunit => "test",
            RunnerCommand::Make => "make",
            RunnerCommand::Launch => "launch",
            _ => unreachable!(),
        };
        let bytes = serde_json::to_vec(&serde_json::json!({"ok":false,"command":name,"duration_ms":0,"data":{"message":"invalid configuration"},"warnings":[],"steps":[],"error":{"code":"invalid_argument","kind":"validation","message":"invalid configuration"}})).unwrap();
        assert_eq!(
            classify(command, ProcessStatus::Exited(2), &bytes, &identity).unwrap(),
            CommandOutcome::InfraFailed
        );
        assert!(classify(command, ProcessStatus::Exited(0), &bytes, &identity).is_err());
    }
}

#[test]
fn junit_export_failure_overrides_test_failure_classification() {
    let mut value: serde_json::Value = serde_json::from_slice(&load("test-failed.json")).unwrap();
    value["data"]["execution"]["errors"] = serde_json::json!([
        {"code":"test_failures","message":"tests failed"},
        {"code":"junit_export_failed","message":"cannot write report"}
    ]);
    let bytes = serde_json::to_vec(&value).unwrap();
    assert_eq!(
        classify(
            RunnerCommand::TestYaxunit,
            ProcessStatus::Exited(1),
            &bytes,
            &identity("0.11.2")
        )
        .unwrap(),
        CommandOutcome::InfraFailed
    );
}

#[test]
fn malformed_unknown_and_process_disagreement_are_rejected() {
    assert!(matches!(
        classify(
            RunnerCommand::Push,
            ProcessStatus::Exited(0),
            b"{",
            &identity("0.11.2")
        ),
        Err(UnsupportedContract::MalformedJson { .. })
    ));
    assert!(matches!(
        classify(
            RunnerCommand::TestVa,
            ProcessStatus::Exited(1),
            &load("unknown-enum.json"),
            &identity("0.11.2")
        ),
        Err(UnsupportedContract::Envelope { .. })
    ));
    assert!(matches!(
        classify(
            RunnerCommand::Push,
            ProcessStatus::Exited(1),
            &load("push-ok.json"),
            &identity("0.11.2")
        ),
        Err(UnsupportedContract::ProcessDisagreement { .. })
    ));
}

#[test]
fn effective_config_rewrites_assignment_and_guard_deletes_private_file() {
    let temp = tempdir().expect("temp dir");
    let step_root = temp.path().join("run/steps/prepare");
    fs::create_dir_all(&step_root).expect("step root");
    let path = {
        let guard = EffectiveConfigBuilder::for_step(
            fixture("effective/v8project.yaml"),
            &step_root,
            AssignedInfobase::Server {
                connection: "Srvr=cluster;Ref=assigned".to_owned(),
                database_name: "assigned_db".to_owned(),
                dbms: AssignedDbms {
                    kind: "PostgreSQL".to_owned(),
                    server: "postgresql".to_owned(),
                    user: "pg1cv8".to_owned(),
                    password: SecretString::new("db-secret"),
                },
            },
        )
        .build_with_mapper(|path: &Path| {
            Some(Utf8PathBuf::from(format!(
                "/mapped/{}",
                path.file_name()?.to_string_lossy()
            )))
        })
        .expect("effective config");
        let yaml: serde_yaml::Value =
            serde_yaml::from_slice(&fs::read(guard.path()).expect("effective yaml")).expect("yaml");
        let local: serde_yaml::Value = serde_yaml::from_slice(
            &fs::read(guard.path().with_file_name("v8project.local.yaml")).expect("local yaml"),
        )
        .expect("yaml");
        let origin = &local["infobases"]["origin"];
        assert_eq!(origin["connection"], "Srvr=cluster;Ref=assigned");
        assert_eq!(origin["dbms"]["kind"], "PostgreSQL");
        assert_eq!(origin["dbms"]["server"], "postgresql");
        assert_eq!(origin["dbms"]["name"], "assigned_db");
        assert_eq!(origin["dbms"]["user"], "pg1cv8");
        assert_eq!(origin["dbms"]["password"], "db-secret");
        assert_eq!(yaml["workPath"], "/mapped/prepare");
        assert_eq!(origin["password"], "local-secret");
        assert_eq!(local["tools"]["va"]["epf_path"], "/mapped/va.epf");
        assert_eq!(
            local["tests"]["va"]["profiles"]["smoke"]["filter_tags"][0],
            "local"
        );
        assert!(yaml.get("basePath").is_none());
        assert!(yaml.get("infobases").is_none());
        assert_eq!(yaml["providers"]["push"], "ibcmd");
        for keys in [
            &["source-set", "0", "path"][..],
            &["tools", "platform", "path"],
            &["tools", "edt_cli", "path"],
            &["tools", "client_mcp", "extension", "source", "path"],
            &["tools", "client_mcp", "extension", "artifact", "path"],
            &["tests", "va", "params_path"],
            &["tests", "va", "profiles", "smoke", "feature_path"],
            &["tests", "va", "profiles", "smoke", "features_to_run", "0"],
            &["tests", "va", "profiles", "smoke", "features_to_run", "1"],
        ] {
            let value = yaml_at(&yaml, keys).as_str().expect("mapped path");
            assert!(
                value.starts_with("/mapped/"),
                "{} was not mapped",
                keys.join(".")
            );
        }
        assert!(guard.path().starts_with(step_root.join("private")));
        assert_private(guard.path());
        guard.path().to_path_buf()
    };
    assert!(!path.exists());
}

#[test]
fn effective_config_creates_step_root_before_executor_mapping() {
    let temp = tempdir().expect("temp dir");
    let project = temp.path().join("project");
    let step_root = temp.path().join("run/steps/prepare/build");
    fs::create_dir_all(&project).expect("project");
    fs::write(
        project.join("v8project.yaml"),
        "infobase:\n  connection: File=old\n",
    )
    .expect("primary config");

    let guard = EffectiveConfigBuilder::for_step(
        project.join("v8project.yaml"),
        &step_root,
        AssignedInfobase::Server {
            connection: "Srvr=cluster;Ref=assigned".to_owned(),
            database_name: "assigned_db".to_owned(),
            dbms: assigned_dbms(),
        },
    )
    .build_with_mapper(|path| {
        path.exists()
            .then(|| Utf8PathBuf::from_path_buf(path.to_path_buf()).ok())
            .flatten()
    })
    .expect("builder must materialize the step root before Docker-style canonical mapping");

    assert!(step_root.is_dir());
    assert!(guard.path().is_file());
}

#[test]
fn syntax_effective_config_forces_designer_only_for_attempt() {
    let temp = tempdir().unwrap();
    let primary = temp.path().join("v8project.yaml");
    let overlay = temp.path().join("v8project.local.yaml");
    let original = b"format: EDT\nsource-set:\n  - name: main\n    type: CONFIGURATION\n    path: absent-edt-project\nproviders: { syntax: edt }\ntests: { va: { params_path: absent-params.json } }\ntools:\n  edt_cli: { path: absent-edt }\n  platform: { version: 8.5.1.1522 }\n";
    let local = b"providers: { syntax: edt }\ntools: { va: { epf_path: absent-va.epf } }\n";
    fs::write(&primary, original).unwrap();
    fs::write(&overlay, local).unwrap();
    let step_root = temp.path().join("steps/syntax/attempt-1");
    let database = step_root.join("infobase/1Cv8.1CD");
    let guard =
        EffectiveConfigBuilder::for_step(&primary, &step_root, AssignedInfobase::File { database })
            .for_syntax()
            .without_credentials()
            .build_with_mapper(|path| Utf8PathBuf::from_path_buf(path.to_owned()).ok())
            .unwrap();
    let yaml: serde_yaml::Value = serde_yaml::from_slice(&fs::read(guard.path()).unwrap()).unwrap();
    let local_yaml: serde_yaml::Value = serde_yaml::from_slice(
        &fs::read(guard.path().with_file_name("v8project.local.yaml")).unwrap(),
    )
    .unwrap();
    assert_eq!(yaml["format"], "DESIGNER");
    let provider = local_yaml["providers"]["syntax"]
        .as_str()
        .or_else(|| yaml["providers"]["syntax"].as_str());
    assert_eq!(
        provider, None,
        "runner rejects an override for this single-provider operation"
    );
    assert!(yaml.get("tests").is_none());
    assert!(local_yaml.get("tests").is_none());
    assert!(yaml["tools"].get("edt_cli").is_none());
    assert!(local_yaml["tools"].get("va").is_none());
    assert!(
        local_yaml["infobases"]["origin"]["connection"]
            .as_str()
            .unwrap()
            .contains("infobase")
    );
    assert_eq!(fs::read(primary).unwrap(), original);
    assert_eq!(fs::read(overlay).unwrap(), local);
}

#[test]
fn syntax_effective_config_real_runner_checks_prepared_copy_without_edt_sources() {
    let (Some(runner), Some(database), Some(platform)) = (
        std::env::var_os("V8_RUNNER_REAL"),
        std::env::var_os("V8_CI_SYNTAX_PROBE_DATABASE"),
        std::env::var_os("V8_CI_SYNTAX_PROBE_PLATFORM"),
    ) else {
        return;
    };
    let temp = tempdir().unwrap();
    let primary = temp.path().join("v8project.yaml");
    fs::write(
        &primary,
        serde_yaml::to_string(&serde_json::json!({
            "format": "EDT",
            "source-set": [{"name": "main", "type": "CONFIGURATION", "path": "missing-edt"}],
            "tools": {"platform": {"path": platform.to_string_lossy()}},
        }))
        .unwrap(),
    )
    .unwrap();
    let attempt = temp.path().join("attempt-1");
    let copied = attempt.join("infobase/1Cv8.1CD");
    fs::create_dir_all(copied.parent().unwrap()).unwrap();
    fs::copy(database, &copied).unwrap();
    let guard = EffectiveConfigBuilder::for_step(
        &primary,
        &attempt,
        AssignedInfobase::File { database: copied },
    )
    .for_syntax()
    .without_credentials()
    .build_with_mapper(|path| Utf8PathBuf::from_path_buf(path.to_owned()).ok())
    .unwrap();
    let output = std::process::Command::new(runner)
        .args([
            "--config",
            guard.path().to_str().unwrap(),
            "--json-message",
            "syntax",
            "--thin-client",
        ])
        .output()
        .unwrap();
    let response: serde_json::Value = serde_json::from_slice(&output.stdout).unwrap();
    assert_eq!(response["command"], "check", "{response}");
    assert!(
        matches!(
            response["data"]["status"].as_str(),
            Some("clean" | "issues_found")
        ),
        "{response}"
    );
    assert_eq!(response["data"]["check_name"], "designer-config");
    assert!(!temp.path().join("missing-edt").exists());
}

#[test]
fn effective_config_0112_writes_private_primary_and_local_pair() {
    let temp = tempdir().unwrap();
    let project = temp.path().join("project");
    fs::create_dir_all(&project).unwrap();
    let primary = project.join("v8project.yaml");
    let local = project.join("v8project.local.yaml");
    let primary_bytes = b"format: DESIGNER\nbuilder: IBCMD\nbuild:\n  partialLoadThreshold: 20\ninfobase:\n  connection: File=old\n  user: old\n";
    let local_bytes = b"infobases:\n  origin:\n    password: local-secret\n  unrelated:\n    connection: File=other\npush:\n  partialLoadThreshold: 30\n";
    fs::write(&primary, primary_bytes).unwrap();
    fs::write(&local, local_bytes).unwrap();
    let step_root = temp.path().join("run/steps/prepare");
    let guard = EffectiveConfigBuilder::for_step(
        &primary,
        &step_root,
        AssignedInfobase::Server {
            connection: "Srvr=cluster;Ref=assigned".to_owned(),
            database_name: "assigned".to_owned(),
            dbms: assigned_dbms(),
        },
    )
    .build_with_mapper(|path| Utf8PathBuf::from_path_buf(path.to_path_buf()).ok())
    .unwrap();
    let main: serde_yaml::Value = serde_yaml::from_slice(&fs::read(guard.path()).unwrap()).unwrap();
    let private_local_path = guard.path().parent().unwrap().join("v8project.local.yaml");
    let overlay: serde_yaml::Value =
        serde_yaml::from_slice(&fs::read(&private_local_path).unwrap()).unwrap();
    assert!(main.get("infobase").is_none());
    assert!(main.get("infobases").is_none());
    assert!(main.get("builder").is_none());
    assert_eq!(main["push"]["partialLoadThreshold"], 30);
    assert_eq!(main["providers"]["push"], "ibcmd");
    assert_eq!(
        overlay["infobases"]["origin"]["connection"],
        "Srvr=cluster;Ref=assigned"
    );
    assert_eq!(overlay["infobases"]["origin"]["password"], "local-secret");
    assert!(
        overlay["infobases"]
            .as_mapping()
            .unwrap()
            .get("unrelated")
            .is_none()
    );
    assert_eq!(main["push"]["partialLoadThreshold"], 30);
    assert!(overlay.get("push").is_none());
    assert_eq!(fs::read(&primary).unwrap(), primary_bytes);
    assert_eq!(fs::read(&local).unwrap(), local_bytes);
    drop(guard);
    assert!(!private_local_path.exists());
}

#[test]
fn effective_config_0112_rejects_ambiguous_legacy_keys_in_one_layer() {
    let temp = tempdir().unwrap();
    let primary = temp.path().join("v8project.yaml");
    for body in [
        "infobase: {}\ninfobases:\n  origin: {}\n",
        "build: {}\npush: {}\n",
        "builder: IBCMD\nproviders:\n  push: designer\n",
    ] {
        fs::write(&primary, body).unwrap();
        let result = EffectiveConfigBuilder::for_step(
            &primary,
            temp.path().join("step"),
            AssignedInfobase::File {
                database: temp.path().join("database/1Cv8.1CD"),
            },
        )
        .build_with_mapper(|path| Utf8PathBuf::from_path_buf(path.to_path_buf()).ok());
        assert!(result.is_err(), "accepted ambiguous input: {body}");
    }
}

#[test]
fn effective_config_0112_real_runner_parses_file_and_server_pairs() {
    let Some(runner) = std::env::var_os("V8_RUNNER_REAL") else {
        return;
    };
    let version = std::process::Command::new(&runner)
        .args(["--json-message", "version"])
        .output()
        .expect("real runner version");
    let version: serde_json::Value = serde_json::from_slice(&version.stdout).unwrap();
    assert_eq!(version["data"]["version"], "0.11.2");
    for assigned in [
        AssignedInfobase::File {
            database: PathBuf::from("database/1Cv8.1CD"),
        },
        AssignedInfobase::Server {
            connection: "Srvr=127.0.0.1;Ref=missing".to_owned(),
            database_name: "missing".to_owned(),
            dbms: assigned_dbms(),
        },
    ] {
        let temp = tempdir().unwrap();
        let primary = temp.path().join("v8project.yaml");
        fs::write(&primary, "format: DESIGNER\nbuilder: DESIGNER\n").unwrap();
        let guard = EffectiveConfigBuilder::for_step(&primary, temp.path().join("step"), assigned)
            .build_with_mapper(|path| Utf8PathBuf::from_path_buf(path.to_path_buf()).ok())
            .unwrap();
        let output = std::process::Command::new(&runner)
            .args([
                "--config",
                guard.path().to_str().unwrap(),
                "--json-message",
                "push",
            ])
            .output()
            .expect("real runner push validation");
        let response: serde_json::Value = serde_json::from_slice(&output.stdout).unwrap();
        assert_eq!(response["command"], "push");
        let message = response["data"]["message"].as_str().unwrap_or_default();
        assert_eq!(
            message,
            "config validation failed: source-set must contain at least one supported entry"
        );
    }
}

#[test]
fn effective_config_io_error_identifies_the_missing_path() {
    let temp = tempdir().expect("temp dir");
    let missing = temp.path().join("missing/v8project.yaml");
    let error = EffectiveConfigBuilder::for_step(
        &missing,
        temp.path().join("run/steps/prepare"),
        AssignedInfobase::Server {
            connection: "Srvr=cluster;Ref=assigned".to_owned(),
            database_name: "assigned_db".to_owned(),
            dbms: assigned_dbms(),
        },
    )
    .build_with_mapper(|path| Utf8PathBuf::from_path_buf(path.to_path_buf()).ok())
    .err()
    .expect("missing primary config must fail");

    assert!(
        error.to_string().contains(&missing.display().to_string()),
        "I/O diagnostic must identify the failing path: {error}"
    );
}

#[test]
fn server_va_uses_a_private_params_copy_with_hardware_license_search_disabled() {
    let temp = tempdir().expect("temp dir");
    let project = temp.path().join("project");
    let step_root = temp.path().join("run/steps/va/attempt-1");
    fs::create_dir_all(project.join("tools")).expect("tools");
    fs::create_dir_all(&step_root).expect("step root");
    fs::write(
        project.join("v8project.yaml"),
        "basePath: .\nworkPath: old\ninfobase:\n  connection: File=old\ntests:\n  va:\n    params_path: tools/VAParams.json\n",
    )
    .expect("config");
    let original = serde_json::json!({
        "КлиентТестирования": {
            "ДополнительныеПараметрыЗапускаКлиентаТестирования": ""
        }
    });
    fs::write(
        project.join("tools/VAParams.json"),
        serde_json::to_vec(&original).expect("params"),
    )
    .expect("params");

    let guard = EffectiveConfigBuilder::for_step(
        project.join("v8project.yaml"),
        &step_root,
        AssignedInfobase::Server {
            connection: "Srvr=cluster;Ref=assigned".to_owned(),
            database_name: "assigned".to_owned(),
            dbms: assigned_dbms(),
        },
    )
    .with_server_va_licenses_disabled()
    .build_with_mapper(|path| Utf8PathBuf::from_path_buf(path.to_path_buf()).ok())
    .expect("server VA config");

    let yaml: serde_yaml::Value =
        serde_yaml::from_slice(&fs::read(guard.path()).expect("effective yaml")).expect("yaml");
    let params_path = PathBuf::from(
        yaml["tests"]["va"]["params_path"]
            .as_str()
            .expect("private params path"),
    );
    assert!(params_path.starts_with(step_root.join("private")));
    let params: serde_json::Value =
        serde_json::from_slice(&fs::read(params_path).expect("private params")).expect("json");
    assert_eq!(
        params["КлиентТестирования"]["ДополнительныеПараметрыЗапускаКлиентаТестирования"],
        "/UseHwLicenses-"
    );
    let unchanged: serde_json::Value = serde_json::from_slice(
        &fs::read(project.join("tools/VAParams.json")).expect("original params"),
    )
    .expect("json");
    assert_eq!(unchanged, original);
}

#[test]
fn file_va_sets_workspace_root_without_emitting_private_base_path() {
    let temp = tempfile::Builder::new()
        .prefix("v8-ci-relative-primary-")
        .tempdir_in(".")
        .expect("relative temp dir");
    let relative_temp = temp
        .path()
        .strip_prefix(std::env::current_dir().expect("current dir"))
        .expect("temp dir below current dir");
    let project = relative_temp.join("project");
    let step_root = temp.path().join("run/steps/va/attempt-1");
    fs::create_dir_all(&project).expect("project");
    fs::create_dir_all(&step_root).expect("step root");
    fs::write(
        project.join("v8project.yaml"),
        "workPath: old\ninfobase:\n  connection: File=old\ntests:\n  va:\n    params_path: VAParams.json\n",
    )
    .expect("config");
    let original = serde_json::json!({
        "ДелатьОтчетВФорматеАллюр": false,
        "ОтчетAllure": {
            "КаталогВыгрузкиAllure": "outside",
            "КаталогВыгрузкиAllureБазовый": "outside"
        }
    });
    fs::write(
        project.join("VAParams.json"),
        serde_json::to_vec(&original).expect("params"),
    )
    .expect("params");

    let mapped_project = project.clone();
    let mapped_run = temp.path().join("run");
    let guard = EffectiveConfigBuilder::for_step(
        project.join("v8project.yaml"),
        &step_root,
        AssignedInfobase::File {
            database: temp.path().join("project/database/1Cv8.1CD"),
        },
    )
    .with_va_params()
    .build_with_mapper(|path| {
        if let Ok(relative) = path.strip_prefix(&mapped_project) {
            Some(if relative.as_os_str().is_empty() {
                Utf8PathBuf::from("/workspace")
            } else {
                Utf8PathBuf::from("/workspace").join(relative.to_string_lossy().replace('\\', "/"))
            })
        } else if let Ok(relative) = path.strip_prefix(&mapped_run) {
            Some(
                Utf8PathBuf::from("/v8-ci-run").join(relative.to_string_lossy().replace('\\', "/")),
            )
        } else {
            Utf8PathBuf::from_path_buf(path.to_path_buf()).ok()
        }
    })
    .expect("file VA config");

    let yaml: serde_yaml::Value =
        serde_yaml::from_slice(&fs::read(guard.path()).expect("effective yaml")).expect("yaml");
    assert!(yaml.get("basePath").is_none());
    assert_eq!(
        yaml["tests"]["va"]["params_path"]
            .as_str()
            .expect("private params path")
            .replace('\\', "/"),
        "/v8-ci-run/steps/va/attempt-1/private/va-params.json"
    );
    let params_path = step_root.join("private/va-params.json");
    let params: serde_json::Value =
        serde_json::from_slice(&fs::read(params_path).expect("private params")).expect("json");
    assert_eq!(params["WorkspaceRoot"], "/workspace");
    assert_eq!(params["ДелатьОтчетВФорматеАллюр"], true);
    assert_eq!(
        params["ОтчетAllure"]["КаталогВыгрузкиAllure"]
            .as_str()
            .expect("Allure directory")
            .replace('\\', "/"),
        "/v8-ci-run/steps/va/attempt-1/private/build/out/allure/bdd"
    );
    assert_eq!(
        params["ОтчетAllure"]["КаталогВыгрузкиAllureБазовый"]
            .as_str()
            .expect("base Allure directory")
            .replace('\\', "/"),
        "/v8-ci-run/steps/va/attempt-1/private/build/out/allure/bdd"
    );
    let unchanged: serde_json::Value =
        serde_json::from_slice(&fs::read(project.join("VAParams.json")).expect("original params"))
            .expect("json");
    assert_eq!(unchanged, original);
}

#[test]
fn file_va_maps_optional_output_directories_to_private_attempt() {
    let params = materialize_file_va_params(serde_json::json!({
        "ИмяКаталогаЛогОшибок": "outside/errors",
        "КаталогВыгрузкиСкриншотов": "outside/screenshots",
        "КаталогДляЗаписиВидеоВыполненияТестов": "outside/video",
        "КлиентТестирования": {
            "КаталогФайловВыводаСлужебныхСообщений": "outside/testclient"
        },
        "ОтчетCucumber": {
            "КаталогВыгрузкиCucumberJson": "outside/cucumber"
        },
        "ОтчетOtusJenkinsExampleEDT": {
            "КаталогВыгрузкиOtusJenkinsExampleEDT": "outside/example-project"
        },
        "ИнструкцияHTML": {
            "КаталогВыгрузкиИнструкцийHTML": "outside/html"
        },
        "ИнструкцияMarkdown": {
            "КаталогВыгрузкиИнструкцийMarkdown": "outside/markdown"
        },
        "ЗаписьВидео": {
            "КаталогВыгрузкиИнструкцийВидео": "outside/video-instructions"
        }
    }));

    let mapped = |path: &[&str]| {
        let mut value = &params;
        for key in path {
            value = &value[*key];
        }
        value
            .as_str()
            .expect("mapped output directory")
            .replace('\\', "/")
    };
    assert_eq!(
        mapped(&["ИмяКаталогаЛогОшибок"]),
        "/v8-ci-run/steps/va/attempt-1/private/build/out/errors"
    );
    assert_eq!(
        mapped(&["КаталогВыгрузкиСкриншотов"]),
        "/v8-ci-run/steps/va/attempt-1/private/build/out/screenshots"
    );
    assert_eq!(
        mapped(&["КаталогДляЗаписиВидеоВыполненияТестов"]),
        "/v8-ci-run/steps/va/attempt-1/private/build/out/video"
    );
    assert_eq!(
        mapped(&[
            "КлиентТестирования",
            "КаталогФайловВыводаСлужебныхСообщений",
        ]),
        "/v8-ci-run/steps/va/attempt-1/private/build/out/testclient"
    );
    assert_eq!(
        mapped(&["ОтчетCucumber", "КаталогВыгрузкиCucumberJson"]),
        "/v8-ci-run/steps/va/attempt-1/private/build/out/cucumber"
    );
    assert_eq!(
        mapped(&[
            "ОтчетOtusJenkinsExampleEDT",
            "КаталогВыгрузкиOtusJenkinsExampleEDT",
        ]),
        "/v8-ci-run/steps/va/attempt-1/private/build/out/example-project"
    );
    assert_eq!(
        mapped(&["ИнструкцияHTML", "КаталогВыгрузкиИнструкцийHTML"]),
        "/v8-ci-run/steps/va/attempt-1/private/build/out/instructions/html"
    );
    assert_eq!(
        mapped(&["ИнструкцияMarkdown", "КаталогВыгрузкиИнструкцийMarkdown",]),
        "/v8-ci-run/steps/va/attempt-1/private/build/out/instructions/markdown"
    );
    assert_eq!(
        mapped(&["ЗаписьВидео", "КаталогВыгрузкиИнструкцийВидео"]),
        "/v8-ci-run/steps/va/attempt-1/private/build/out/instructions/video"
    );
}

#[test]
fn file_va_preserves_empty_optional_output_directories() {
    let params = materialize_file_va_params(serde_json::json!({
        "ИмяКаталогаЛогОшибок": "",
        "КаталогВыгрузкиСкриншотов": "",
        "КаталогДляЗаписиВидеоВыполненияТестов": "",
        "КлиентТестирования": {
            "КаталогФайловВыводаСлужебныхСообщений": ""
        },
        "ОтчетCucumber": {
            "КаталогВыгрузкиCucumberJson": ""
        },
        "ОтчетOtusJenkinsExampleEDT": {
            "КаталогВыгрузкиOtusJenkinsExampleEDT": ""
        },
        "ИнструкцияHTML": {
            "КаталогВыгрузкиИнструкцийHTML": ""
        },
        "ИнструкцияMarkdown": {
            "КаталогВыгрузкиИнструкцийMarkdown": ""
        },
        "ЗаписьВидео": {
            "КаталогВыгрузкиИнструкцийВидео": ""
        }
    }));

    for path in [
        &["ИмяКаталогаЛогОшибок"][..],
        &["КаталогВыгрузкиСкриншотов"],
        &["КаталогДляЗаписиВидеоВыполненияТестов"],
        &[
            "КлиентТестирования",
            "КаталогФайловВыводаСлужебныхСообщений",
        ],
        &["ОтчетCucumber", "КаталогВыгрузкиCucumberJson"],
        &[
            "ОтчетOtusJenkinsExampleEDT",
            "КаталогВыгрузкиOtusJenkinsExampleEDT",
        ],
        &["ИнструкцияHTML", "КаталогВыгрузкиИнструкцийHTML"],
        &["ИнструкцияMarkdown", "КаталогВыгрузкиИнструкцийMarkdown"],
        &["ЗаписьВидео", "КаталогВыгрузкиИнструкцийВидео"],
    ] {
        let mut value = &params;
        for key in path {
            value = &value[*key];
        }
        assert_eq!(value, "", "{} must remain empty", path.join("."));
    }
}

#[test]
fn docker_effective_config_drops_an_unmappable_host_edt_override() {
    let temp = tempdir().expect("temp dir");
    let step_root = temp.path().join("run/steps/prepare");
    fs::create_dir_all(&step_root).expect("step root");

    let guard = EffectiveConfigBuilder::for_step(
        fixture("effective/v8project.yaml"),
        &step_root,
        AssignedInfobase::Server {
            connection: "Srvr=cluster;Ref=assigned".to_owned(),
            database_name: "assigned_db".to_owned(),
            dbms: assigned_dbms(),
        },
    )
    .build_with_mapper(|path| {
        if path.ends_with("tools/edt") {
            None
        } else {
            Some(Utf8PathBuf::from(format!(
                "/mapped/{}",
                path.file_name()?.to_string_lossy()
            )))
        }
    })
    .expect("Docker uses its image-default EDT CLI when host override is unmappable");

    let yaml: serde_yaml::Value =
        serde_yaml::from_slice(&fs::read(guard.path()).expect("effective yaml")).expect("yaml");
    assert!(
        yaml["tools"]["edt_cli"].is_null(),
        "host EDT override must not be passed into Docker"
    );
}

#[test]
fn file_assignment_is_resolved_from_primary_and_executor_mapped() {
    let temp = tempdir().expect("temp dir");
    let step_root = temp.path().join("run/steps/file");
    fs::create_dir_all(&step_root).expect("step root");
    let guard = EffectiveConfigBuilder::for_step(
        fixture("effective/v8project.yaml"),
        &step_root,
        AssignedInfobase::File {
            database: PathBuf::from("assigned/1Cv8.1CD"),
        },
    )
    .build_with_mapper(|path| {
        Some(Utf8PathBuf::from(format!(
            "/container/{}",
            path.strip_prefix(Path::new(FIXTURES).join("effective"))
                .unwrap_or(path)
                .to_string_lossy()
                .replace('\\', "/")
        )))
    })
    .expect("file effective config");
    let yaml: serde_yaml::Value = serde_yaml::from_slice(
        &fs::read(guard.path().with_file_name("v8project.local.yaml")).expect("local yaml"),
    )
    .expect("yaml");
    assert_eq!(
        yaml["infobases"]["origin"]["connection"],
        "File=/container/assigned"
    );
    assert!(yaml["infobases"]["origin"]["dbms"].is_null());
}

#[test]
fn empty_file_assignment_can_remove_inherited_credentials() {
    let temp = tempdir().expect("temp dir");
    let step_root = temp.path().join("run/steps/release");
    fs::create_dir_all(&step_root).expect("step root");
    let guard = EffectiveConfigBuilder::for_step(
        fixture("effective/v8project.yaml"),
        &step_root,
        AssignedInfobase::File {
            database: PathBuf::from("empty/1Cv8.1CD"),
        },
    )
    .without_credentials()
    .build_with_mapper(|path| {
        Some(Utf8PathBuf::from(format!(
            "/container/{}",
            path.file_name()?.to_string_lossy()
        )))
    })
    .expect("effective config without inherited credentials");
    let yaml: serde_yaml::Value = serde_yaml::from_slice(
        &fs::read(guard.path().with_file_name("v8project.local.yaml")).expect("local yaml"),
    )
    .expect("yaml");

    assert!(yaml["infobases"]["origin"]["user"].is_null());
    assert!(yaml["infobases"]["origin"]["password"].is_null());
}

#[tokio::test]
async fn syntax_reported_platform_log_is_included_in_stage_diagnostics() {
    use v8_ci::config::{EnvError, EnvSource, Selection, load_config, resolve_config};
    use v8_ci::domain::StepId;
    use v8_ci::process::ProcessLogContext;
    use v8_ci::stage_log::StageLogWriter;
    struct Env;
    impl EnvSource for Env {
        fn get(&self, _: &str) -> Result<Option<String>, EnvError> {
            Ok(None)
        }
        fn clone_box(&self) -> Box<dyn EnvSource> {
            Box::new(Env)
        }
    }
    for case in [
        "absolute",
        "relative",
        "outside",
        "parent",
        "junction",
        "incomplete",
    ] {
        let temp = tempdir().unwrap();
        let project = temp.path().join("project");
        fs::create_dir_all(&project).unwrap();
        fs::write(project.join("v8project.yaml"), "basePath: .\n").unwrap();
        let config_file = project.join("v8ci.yaml");
        fs::write(&config_file, "version: 2\ninfobase: {type: file}\npipelines: {ci: [v8.prepare, v8.syntax, v8.cleanup]}\n").unwrap();
        let resolved = resolve_config(
            load_config(&config_file, &Env).unwrap(),
            Selection::default(),
            &HostPolicy::deny_all(),
        )
        .unwrap();
        let plan = v8_ci::planner::Planner::build(&resolved, "ci").unwrap();
        let redactions = RedactionSet::from_secrets([SecretString::new("platform-secret")]);
        let mut store = RunStore::create(temp.path(), redactions.clone()).unwrap();
        store.write_plan(&plan).unwrap();
        store.begin_stage_log(&StepId::new("v8.syntax"), 1).unwrap();
        store.activate_stage_log(&StepId::new("v8.syntax")).unwrap();
        let path = store.root().join("v8_syntax.log");
        let writer = StageLogWriter::open(path.clone(), redactions.clone())
            .await
            .unwrap();
        let attempt = store.root().join("steps/syntax/attempt-1");
        fs::create_dir_all(attempt.join("custom")).unwrap();
        fs::write(
            attempt.join("custom/designer.log"),
            "Первичная ошибка Конфигуратора platform-secret\n",
        )
        .unwrap();
        let mut response: serde_json::Value =
            serde_json::from_slice(&load("syntax-issues.json")).unwrap();
        let reported = match case {
            "relative" => "custom/designer.log".to_owned(),
            "outside" => {
                let outside = temp.path().join("outside.log");
                fs::write(&outside, "PRIVATE OUTSIDE LOG").unwrap();
                outside
                    .to_string_lossy()
                    .trim_start_matches(r"\\?\")
                    .to_owned()
            }
            "parent" => "../outside.log".to_owned(),
            "junction" => {
                let outside = temp.path().join("outside");
                fs::create_dir(&outside).unwrap();
                fs::write(outside.join("designer.log"), "PRIVATE OUTSIDE LOG").unwrap();
                let link = attempt.join("linked");
                #[cfg(unix)]
                std::os::unix::fs::symlink(&outside, &link).unwrap();
                #[cfg(windows)]
                assert!(
                    std::process::Command::new("cmd")
                        .args(["/c", "mklink", "/J"])
                        .arg(&link)
                        .arg(&outside)
                        .output()
                        .unwrap()
                        .status
                        .success()
                );
                "linked/designer.log".to_owned()
            }
            _ => attempt
                .join("custom/designer.log")
                .to_string_lossy()
                .trim_start_matches(r"\\?\")
                .to_owned(),
        };
        response["data"]["platform_log_path"] = serde_json::json!(reported);
        if case == "incomplete" {
            response["data"]["status"] = serde_json::json!("unsupported-status");
        }
        let port = RecordingPort::new([
            Ok(process_output(
                0,
                String::from_utf8(load("version-ok.json")).unwrap(),
                "",
            )),
            Ok(process_output(3, response.to_string(), "")),
        ]);
        let runner = temp.path().join("v8-runner.exe");
        fs::write(&runner, []).unwrap();
        let context = local_context(&port, &project, store.root(), &runner).await;
        let config = effective(&project, attempt);
        let result = RunnerClient::new(&context, &mut store, redactions.clone())
            .with_log(ProcessLogContext {
                stage_id: "v8.syntax".into(),
                process_id: "syntax".into(),
                command: "syntax".into(),
                stage: writer.handle(),
                redactions,
            })
            .syntax("syntax/attempt-1", config, &[], CancellationToken::new())
            .await;
        if case == "incomplete" {
            assert!(result.is_err());
        } else {
            assert_eq!(result.unwrap().outcome, CommandOutcome::TestFailed);
        }
        writer.finish("test-failed").await.unwrap();
        let text = fs::read_to_string(path).unwrap();
        assert_eq!(
            text.contains("Первичная ошибка Конфигуратора"),
            !matches!(case, "outside" | "parent" | "junction"),
            "case={case}: {text}"
        );
        assert!(!text.contains("platform-secret"));
        assert!(!text.contains("PRIVATE OUTSIDE LOG"));
    }
}

#[tokio::test]
async fn syntax_client_uses_existing_alias_and_retains_structured_diagnostics() {
    let temp = tempdir().unwrap();
    let project = temp.path().join("project");
    fs::create_dir_all(&project).unwrap();
    fs::write(project.join("v8project.yaml"), "basePath: .\n").unwrap();
    let runner = temp.path().join("v8-runner.exe");
    fs::write(&runner, []).unwrap();
    let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
    let port = RecordingPort::new([
        Ok(process_output(
            0,
            String::from_utf8(load("version-ok.json")).unwrap(),
            "",
        )),
        Ok(process_output(
            3,
            String::from_utf8(load("syntax-issues.json")).unwrap(),
            "",
        )),
    ]);
    let context = local_context(&port, &project, store.root(), &runner).await;
    let config = effective(&project, store.root().join("steps/syntax/attempt-1"));
    let result = RunnerClient::new(&context, &mut store, RedactionSet::default())
        .syntax(
            "syntax/attempt-1",
            config,
            &["thin-client".into(), "server".into()],
            CancellationToken::new(),
        )
        .await
        .unwrap();
    assert_eq!(result.outcome, CommandOutcome::TestFailed);
    assert!(result.resources_quiescent);
    assert!(result.report.unwrap().completed);
    let argv = port.requests()[1]
        .args
        .iter()
        .map(|arg| arg.to_string_lossy().into_owned())
        .collect::<Vec<_>>();
    assert_eq!(
        &argv[2..],
        [
            "--json-message",
            "--no-color",
            "syntax",
            "--thin-client",
            "--server"
        ]
    );
    assert!(
        store
            .root()
            .join("steps/syntax/attempt-1/v8-runner.json")
            .is_file()
    );
}

#[tokio::test]
async fn client_uses_direct_argv_and_publishes_redacted_hashed_diagnostics() {
    let temp = tempdir().expect("temp dir");
    let project = temp.path().join("project");
    fs::create_dir_all(&project).expect("project");
    fs::write(project.join("v8project.yaml"), "basePath: .\n").expect("primary");
    let runner = temp.path().join("v8-runner.exe");
    fs::write(&runner, []).expect("runner");
    let mut store = RunStore::create(temp.path(), RedactionSet::default()).expect("run store");
    let port = RecordingPort::new([
        Ok(process_output(
            0,
            String::from_utf8(load("version-ok.json")).expect("utf8"),
            "",
        )),
        Ok(process_output(
            0,
            String::from_utf8(load("push-ok.json"))
                .expect("utf8")
                .replace("\"warnings\":[]", "\"warnings\":[\"runner-secret\"]"),
            "runner-secret stderr",
        )),
    ]);
    let context = local_context(&port, &project, store.root(), &runner).await;
    let config = effective(&project, store.root().join("steps/push"));
    let config_path = config.path().to_path_buf();
    let redactions = RedactionSet::from_secrets([SecretString::new("runner-secret")]);
    let runner_timeout = std::time::Duration::from_secs(3600);
    let outcome = RunnerClient::new(&context, &mut store, redactions)
        .with_timeout(runner_timeout)
        .push("push", config, CancellationToken::new())
        .await
        .expect("runner push");
    assert_eq!(outcome, CommandOutcome::Succeeded);
    assert!(
        !config_path.exists(),
        "effective config guard must clean up"
    );

    let requests = port.requests();
    assert_eq!(requests[1].timeout, runner_timeout);
    let argv = requests[1]
        .args
        .iter()
        .map(|arg| arg.to_string_lossy().into_owned())
        .collect::<Vec<_>>();
    assert_eq!(argv[0], "--config");
    let expected_config = config_path.display().to_string();
    #[cfg(windows)]
    let expected_config = expected_config
        .strip_prefix(r"\\?\")
        .unwrap_or(&expected_config)
        .to_owned();
    assert_eq!(argv[1], expected_config);
    assert_eq!(&argv[2..], ["--json-message", "--no-color", "push"]);
    for name in [
        "effective-connection.json",
        "v8-runner.json",
        "stdout.log",
        "stderr.log",
        "result.json",
    ] {
        let path = store.root().join("steps/push").join(name);
        let contents = fs::read_to_string(&path).expect("diagnostic");
        assert!(!contents.contains("runner-secret"), "secret in {name}");
    }
    let connection: serde_json::Value = serde_json::from_slice(
        &fs::read(store.root().join("steps/push/effective-connection.json")).unwrap(),
    )
    .unwrap();
    assert_eq!(connection["connection"], "Srvr=cluster;Ref=assigned");
    let record: serde_json::Value =
        serde_json::from_slice(&fs::read(store.root().join("run.json")).expect("run record"))
            .expect("run json");
    let artifacts = record["artifacts"].as_object().expect("artifacts");
    assert_eq!(artifacts.len(), 5);
    assert!(
        artifacts
            .values()
            .all(|item| item["sha256"].as_str().is_some_and(|hash| hash.len() == 64))
    );
    let result: serde_json::Value = serde_json::from_slice(
        &fs::read(store.root().join("steps/push/result.json")).expect("result diagnostic"),
    )
    .expect("result diagnostic JSON");
    assert_eq!(result["runner_identity"]["version"], "0.11.2");
    assert_eq!(result["command"], "push");
    assert_eq!(result["argv"][4], "push");
    assert!(result["runner_identity"]["executable"].is_string());
    assert!(result["runner_identity"]["image_id"].is_null());
    assert!(
        !fs::read_to_string(store.root().join("run.json"))
            .expect("record")
            .contains("effective.yaml")
    );
}

#[tokio::test]
async fn client_preserves_the_runner_failure_reason_without_exposing_secrets() {
    let temp = tempdir().unwrap();
    let project = temp.path().join("project");
    fs::create_dir_all(&project).unwrap();
    fs::write(project.join("v8project.yaml"), "basePath: .\n").unwrap();
    let runner = temp.path().join("v8-runner.exe");
    fs::write(&runner, b"V8TR_MAINTENANCE_CODE restore-pending retain-junit").unwrap();
    let redactions = RedactionSet::from_secrets([SecretString::new("private-token")]);
    let mut store = RunStore::create(temp.path(), redactions.clone()).unwrap();
    let message = "config validation failed: tools.va.epf_path is required; private-token";
    let reply = serde_json::json!({"ok":false,"command":"push","duration_ms":0,"data":{"message":message},
        "warnings":[],"steps":[],"error":{"code":"invalid_argument","kind":"validation","message":message}});
    let port = RecordingPort::new([
        Ok(process_output(0, String::from_utf8(load("version-01914.json")).unwrap(), "")),
        Ok(process_output(2, reply.to_string(), "")),
    ]);
    let context = local_context(&port, &project, store.root(), &runner).await;
    let config = effective(&project, store.root().join("steps/prepare"));
    let outcome = RunnerClient::new(&context, &mut store, redactions)
        .push("prepare/build", config, CancellationToken::new()).await.unwrap();
    assert_eq!(outcome, CommandOutcome::InfraFailed);
    let saved = fs::read_to_string(store.root().join("run.json")).unwrap();
    assert!(saved.contains("tools.va.epf_path is required"));
    assert!(!saved.contains("private-token"));
}

#[tokio::test]
async fn server_va_disables_hardware_license_search_for_test_manager() {
    for (version, no_push) in [("0.11.2", true), ("0.20.3", false)] {
        let temp = tempdir().expect("temp dir");
        let project = temp.path().join("project");
        fs::create_dir_all(&project).expect("project");
        fs::write(project.join("v8project.yaml"), "basePath: .\n").expect("primary");
        let runner = temp.path().join("v8-runner.exe");
        fs::write(&runner, b"V8TR_MAINTENANCE_CODE restore-pending retain-junit").expect("runner");
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).expect("run store");
        let port = RecordingPort::new([
            Ok(process_output(
                0,
                String::from_utf8(load("version-ok.json")).expect("version fixture").replace("0.11.2", version),
                "",
            )),
            Ok(process_output(
                0,
                String::from_utf8(load("test-ok.json")).expect("test fixture"),
                "",
            )),
        ]);
        let context = local_context(&port, &project, store.root(), &runner).await;
        let config = effective(&project, store.root().join("steps/va"));

        let outcome = RunnerClient::new(&context, &mut store, RedactionSet::default())
            .test_va("va", config, true, CancellationToken::new())
            .await
            .expect("server VA");

        assert_eq!(outcome, CommandOutcome::Succeeded);
        let args = port.requests()[1]
            .args
            .iter()
            .map(|arg| arg.to_string_lossy().into_owned())
            .collect::<Vec<_>>();
        let mut expected = vec!["test"];
        if no_push {
            expected.push("--no-push");
        }
        expected.extend(["--raw-key", "/UseHwLicenses-", "va"]);
        assert_eq!(&args[4..], expected);
    }
}

#[tokio::test]
async fn malformed_and_cancelled_calls_retain_diagnostics_and_cleanup_config() {
    for (result, expected) in [
        (
            Ok(process_output(0, "{".to_owned(), "bad json")),
            ExpectedCall::Unsupported,
        ),
        (Err(ProcessError::Cancelled), ExpectedCall::Cancelled),
    ] {
        let temp = tempdir().expect("temp dir");
        let project = temp.path().join("project");
        fs::create_dir_all(&project).expect("project");
        fs::write(project.join("v8project.yaml"), "basePath: .\n").expect("primary");
        let runner = temp.path().join("v8-runner.exe");
        fs::write(&runner, []).expect("runner");
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).expect("run store");
        let port = RecordingPort::new([
            Ok(process_output(
                0,
                String::from_utf8(load("version-ok.json")).expect("utf8"),
                "",
            )),
            result,
        ]);
        let context = local_context(&port, &project, store.root(), &runner).await;
        let config = effective(&project, store.root().join("steps/check"));
        let config_path = config.path().to_path_buf();
        let actual = RunnerClient::new(&context, &mut store, RedactionSet::default())
            .push("check", config, CancellationToken::new())
            .await;
        match expected {
            ExpectedCall::Unsupported => assert!(matches!(
                actual,
                Err(RunnerClientError::Unsupported(
                    UnsupportedContract::MalformedJson { .. }
                ))
            )),
            ExpectedCall::Cancelled => {
                assert_eq!(actual.expect("cancel outcome"), CommandOutcome::Cancelled)
            }
        }
        assert!(!config_path.exists());
        for name in ["v8-runner.json", "stdout.log", "stderr.log", "result.json"] {
            assert!(
                store.root().join("steps/check").join(name).is_file(),
                "missing {name}"
            );
        }
        let record: serde_json::Value =
            serde_json::from_slice(&fs::read(store.root().join("run.json")).expect("run record"))
                .expect("run record JSON");
        if matches!(expected, ExpectedCall::Unsupported) {
            assert_eq!(record["errors"][0]["code"], "runner.contract");
            assert!(
                record["errors"][0]["message"]
                    .as_str()
                    .unwrap()
                    .contains("malformed v8-runner JSON")
            );
        }
    }
}

#[tokio::test]
async fn timeout_result_persists_redacted_command_and_argv() {
    let temp = tempdir().expect("temp dir");
    let project = temp.path().join("project");
    fs::create_dir_all(&project).expect("project");
    fs::write(project.join("v8project.yaml"), "basePath: .\n").expect("primary");
    let runner = temp.path().join("v8-runner.exe");
    fs::write(&runner, []).expect("runner");
    let mut store = RunStore::create(temp.path(), RedactionSet::default()).expect("run store");
    let port = RecordingPort::new([
        Ok(process_output(
            0,
            String::from_utf8(load("version-ok.json")).expect("utf8"),
            "",
        )),
        Err(ProcessError::Timeout),
    ]);
    let context = local_context(&port, &project, store.root(), &runner).await;
    let config = effective(&project, store.root().join("steps/launch"));
    let secret = "argv-secret";
    let outcome = RunnerClient::new(
        &context,
        &mut store,
        RedactionSet::from_secrets([SecretString::new(secret)]),
    )
    .launch(
        "launch",
        config,
        &[OsString::from("--password"), OsString::from(secret)],
        CancellationToken::new(),
    )
    .await
    .expect("timeout is an infra outcome");
    assert_eq!(outcome, CommandOutcome::InfraFailed);
    let text = fs::read_to_string(store.root().join("steps/launch/result.json")).unwrap();
    assert!(!text.contains(secret));
    let result: serde_json::Value = serde_json::from_str(&text).unwrap();
    assert_eq!(result["command"], "launch");
    assert!(
        result["argv"]
            .as_array()
            .unwrap()
            .iter()
            .any(|arg| arg == "[REDACTED]")
    );
}

#[derive(Clone, Copy)]
enum ExpectedCall {
    Unsupported,
    Cancelled,
}

struct RecordingPort {
    results: Mutex<VecDeque<Result<ProcessOutput, ProcessError>>>,
    requests: Mutex<Vec<ProcessRequest>>,
}

impl RecordingPort {
    fn new(results: impl IntoIterator<Item = Result<ProcessOutput, ProcessError>>) -> Self {
        Self {
            results: Mutex::new(results.into_iter().collect()),
            requests: Mutex::new(Vec::new()),
        }
    }
    fn requests(&self) -> Vec<ProcessRequest> {
        self.requests.lock().expect("requests").clone()
    }
}

#[async_trait]
impl ProcessPort for RecordingPort {
    async fn run(
        &self,
        request: ProcessRequest,
        _: CancellationToken,
    ) -> Result<ProcessOutput, ProcessError> {
        self.requests.lock().expect("requests").push(request);
        self.results
            .lock()
            .expect("results")
            .pop_front()
            .expect("fake output")
    }
}

fn process_output(status: i32, stdout: String, stderr: &str) -> ProcessOutput {
    ProcessOutput {
        status: ProcessStatus::Exited(status),
        stdout: CapturedOutput {
            text: stdout,
            truncated: false,
        },
        stderr: CapturedOutput {
            text: stderr.to_owned(),
            truncated: false,
        },
        duration: Duration::from_millis(1),
    }
}

async fn local_context<'a>(
    port: &'a dyn ProcessPort,
    project: &Path,
    run_root: &Path,
    runner: &Path,
) -> ExecutorContext<'a> {
    ExecutorContext::Local(
        LocalExecutor::prepare(
            LocalExecutorConfig {
                env: BTreeMap::new(),
            },
            HostPolicy {
                sonar_mounts: Vec::new(),
                allowed_env: BTreeSet::new(),
                mount_roots: vec![project.to_path_buf()],
                approved_shared_lock_roots: BTreeSet::new(),
                allure_recovery: None,
                continuation: Default::default(),
            },
            ExecutorLayout {
                project_root: project.to_path_buf(),
                run_root: run_root.to_path_buf(),
                docker_executable: runner.to_path_buf(),
                runner_executable: runner.to_path_buf(),
                run_id: "test-run".to_owned(),
            },
            port,
            CancellationToken::new(),
        )
        .await
        .expect("local executor"),
    )
}

fn effective(project: &Path, step_root: PathBuf) -> v8_ci::runner::EffectiveConfigGuard {
    EffectiveConfigBuilder::for_step(
        project.join("v8project.yaml"),
        &step_root,
        AssignedInfobase::Server {
            connection: "Srvr=cluster;Ref=assigned".to_owned(),
            database_name: "assigned".to_owned(),
            dbms: assigned_dbms(),
        },
    )
    .build_with_mapper(|path| Utf8PathBuf::from_path_buf(path.to_path_buf()).ok())
    .expect("effective config")
}

fn yaml_at<'a>(mut value: &'a serde_yaml::Value, keys: &[&str]) -> &'a serde_yaml::Value {
    for key in keys {
        value = match key.parse::<usize>() {
            Ok(index) => &value[index],
            Err(_) => &value[*key],
        };
    }
    value
}

fn materialize_file_va_params(original: serde_json::Value) -> serde_json::Value {
    let temp = tempdir().expect("temp dir");
    let project = temp.path().join("project");
    let run_root = temp.path().join("run");
    let step_root = run_root.join("steps/va/attempt-1");
    fs::create_dir_all(&project).expect("project");
    fs::create_dir_all(&step_root).expect("step root");
    fs::write(
        project.join("v8project.yaml"),
        "workPath: old\ninfobase:\n  connection: File=old\ntests:\n  va:\n    params_path: VAParams.json\n",
    )
    .expect("config");
    fs::write(
        project.join("VAParams.json"),
        serde_json::to_vec(&original).expect("params"),
    )
    .expect("params");

    let mapped_project = project.clone();
    let mapped_run = run_root.clone();
    let guard = EffectiveConfigBuilder::for_step(
        project.join("v8project.yaml"),
        &step_root,
        AssignedInfobase::File {
            database: project.join("database/1Cv8.1CD"),
        },
    )
    .with_va_params()
    .build_with_mapper(|path| {
        if let Ok(relative) = path.strip_prefix(&mapped_project) {
            Some(if relative.as_os_str().is_empty() {
                Utf8PathBuf::from("/workspace")
            } else {
                Utf8PathBuf::from("/workspace").join(relative.to_string_lossy().replace('\\', "/"))
            })
        } else if let Ok(relative) = path.strip_prefix(&mapped_run) {
            Some(
                Utf8PathBuf::from("/v8-ci-run").join(relative.to_string_lossy().replace('\\', "/")),
            )
        } else {
            Utf8PathBuf::from_path_buf(path.to_path_buf()).ok()
        }
    })
    .expect("file VA config");

    let params_path = guard
        .path()
        .parent()
        .expect("private directory")
        .join("va-params.json");
    let params = serde_json::from_slice(&fs::read(params_path).expect("private params"))
        .expect("private params json");
    let unchanged: serde_json::Value =
        serde_json::from_slice(&fs::read(project.join("VAParams.json")).expect("original params"))
            .expect("original params json");
    assert_eq!(unchanged, original);
    params
}

fn assigned_dbms() -> AssignedDbms {
    AssignedDbms {
        kind: "PostgreSQL".to_owned(),
        server: "postgresql".to_owned(),
        user: "pg1cv8".to_owned(),
        password: SecretString::new("db-secret"),
    }
}

fn identity(version: &str) -> RunnerIdentity {
    RunnerIdentity {
        executable: Some(PathBuf::from("C:/tools/v8-runner.exe")),
        image_id: None,
        version: Version::parse(version).expect("version"),
    }
}

fn fixture(path: &str) -> PathBuf {
    Path::new(FIXTURES).join(path)
}

fn load(path: &str) -> Vec<u8> {
    fs::read(fixture(path)).expect("fixture")
}

#[cfg(unix)]
fn assert_private(path: &Path) {
    use std::os::unix::fs::PermissionsExt;
    assert_eq!(
        fs::metadata(path).expect("metadata").permissions().mode() & 0o777,
        0o600
    );
}

#[cfg(windows)]
fn assert_private(path: &Path) {
    let acl = std::process::Command::new("icacls")
        .arg(path)
        .output()
        .expect("inspect ACL");
    assert!(acl.status.success());
    let text = String::from_utf8_lossy(&acl.stdout);
    assert!(
        !text.contains("(I)"),
        "inherited ACL entry remained: {text}"
    );
    assert!(
        !text.contains("Everyone") && !text.contains("BUILTIN\\Users"),
        "{text}"
    );
}

struct OverlapPort {
    barrier: tokio::sync::Barrier,
    active: std::sync::atomic::AtomicUsize,
    maximum: std::sync::atomic::AtomicUsize,
}

#[async_trait]
impl ProcessPort for OverlapPort {
    async fn run(
        &self,
        request: ProcessRequest,
        _: CancellationToken,
    ) -> Result<ProcessOutput, ProcessError> {
        if request.args.iter().any(|arg| arg == "version") {
            return Ok(process_output(
                0,
                String::from_utf8(load("version-ok.json")).unwrap(),
                "",
            ));
        }
        let active = self
            .active
            .fetch_add(1, std::sync::atomic::Ordering::SeqCst)
            + 1;
        self.maximum
            .fetch_max(active, std::sync::atomic::Ordering::SeqCst);
        self.barrier.wait().await;
        tokio::task::yield_now().await;
        self.active
            .fetch_sub(1, std::sync::atomic::Ordering::SeqCst);
        Ok(process_output(
            0,
            String::from_utf8(load("push-ok.json")).unwrap(),
            "",
        ))
    }
}

#[tokio::test]
async fn shared_store_clients_overlap_and_retain_both_diagnostics() {
    let temp = tempdir().unwrap();
    let project = temp.path().join("project");
    fs::create_dir_all(&project).unwrap();
    fs::write(project.join("v8project.yaml"), "basePath: .\n").unwrap();
    let runner = temp.path().join("runner.exe");
    fs::write(&runner, []).unwrap();
    let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
    let root = store.root().to_path_buf();
    let port = OverlapPort {
        barrier: tokio::sync::Barrier::new(2),
        active: 0.into(),
        maximum: 0.into(),
    };
    let context = local_context(&port, &project, &root, &runner).await;
    let config_a = effective(&project, root.join("steps/group_a/private"));
    let config_b = effective(&project, root.join("steps/group_b/private"));
    let shared = v8_ci::run_store::SharedRunStore::new(&mut store);
    let mut first =
        RunnerClient::with_store_access(&context, shared.access(), RedactionSet::default());
    let mut second =
        RunnerClient::with_store_access(&context, shared.access(), RedactionSet::default());
    let (a, b) = tokio::time::timeout(Duration::from_secs(2), async {
        tokio::join!(
            first.push("group_a", config_a, CancellationToken::new()),
            second.push("group_b", config_b, CancellationToken::new())
        )
    })
    .await
    .expect("store ownership must not serialize running processes");
    assert_eq!(a.unwrap(), CommandOutcome::Succeeded);
    assert_eq!(b.unwrap(), CommandOutcome::Succeeded);
    assert_eq!(port.maximum.load(std::sync::atomic::Ordering::SeqCst), 2);
    for group in ["group_a", "group_b"] {
        assert!(root.join(format!("steps/{group}/result.json")).is_file());
        assert!(root.join(format!("steps/{group}/v8-runner.json")).is_file());
    }
}

#[test]
fn step_va_filters_replace_profile_and_template_without_hiding_exports() {
    let temp = tempdir().unwrap();
    let project = temp.path().join("project");
    fs::create_dir_all(project.join("features/exports")).unwrap();
    fs::write(
        project.join("features/exports/library.feature"),
        "@ExportScenarios\nFeature: reusable\n",
    )
    .unwrap();
    fs::write(project.join("v8project.yaml"), "basePath: .\ntests:\n  va:\n    params_path: VAParams.json\n    profile: smoke\n    profiles:\n      smoke:\n        feature_path: features\n        filter_tags: [old]\n        ignore_tags: [sales]\n").unwrap();
    let original = serde_json::json!({"СписокТеговОтбор":["template"], "СписокТеговИсключение":["old"], "КаталогФич":"features", "КаталогиБиблиотек":["features/exports"]});
    fs::write(
        project.join("VAParams.json"),
        serde_json::to_vec(&original).unwrap(),
    )
    .unwrap();
    let step = temp.path().join("run/steps/v8.test.va.1/attempt-1");
    let guard = EffectiveConfigBuilder::for_step(
        project.join("v8project.yaml"),
        &step,
        AssignedInfobase::Server {
            connection: "Srvr=host;Ref=one".into(),
            database_name: "one".into(),
            dbms: assigned_dbms(),
        },
    )
    .with_va_selection(v8_ci::config::VaStepSelection {
        tag: vec!["sales".into()],
        untag: vec!["sales".into(), "slow".into()],
    })
    .build_with_mapper(|path| Utf8PathBuf::from_path_buf(path.to_path_buf()).ok())
    .unwrap();
    let yaml: serde_yaml::Value = serde_yaml::from_slice(&fs::read(guard.path()).unwrap()).unwrap();
    assert_eq!(
        yaml["tests"]["va"]["profiles"]["smoke"]["filter_tags"],
        serde_yaml::from_str::<serde_yaml::Value>("[sales]").unwrap()
    );
    assert_eq!(
        yaml["tests"]["va"]["profiles"]["smoke"]["ignore_tags"],
        serde_yaml::from_str::<serde_yaml::Value>("[slow, IgnoreOnCIMainBuild]").unwrap()
    );
    let params: serde_json::Value = serde_json::from_slice(
        &fs::read(yaml["tests"]["va"]["params_path"].as_str().unwrap()).unwrap(),
    )
    .unwrap();
    assert_eq!(params["СписокТеговОтбор"], serde_json::json!(["sales"]));
    assert_eq!(
        params["СписокТеговИсключение"],
        serde_json::json!(["slow", "IgnoreOnCIMainBuild"])
    );
    assert_eq!(params["КаталогиБиблиотек"], original["КаталогиБиблиотек"]);
    assert!(
        yaml["tests"]["va"]["profiles"]["smoke"]["feature_path"]
            .as_str()
            .unwrap()
            .ends_with("features")
    );
    assert_eq!(
        serde_json::from_slice::<serde_json::Value>(
            &fs::read(project.join("VAParams.json")).unwrap()
        )
        .unwrap(),
        original
    );
}

#[test]
fn untag_only_step_clears_existing_inclusion_filters() {
    let temp = tempdir().unwrap();
    let project = temp.path().join("project");
    fs::create_dir_all(&project).unwrap();
    fs::write(project.join("v8project.yaml"), "tests:\n  va:\n    params_path: VAParams.json\n    profiles:\n      default:\n        filter_tags: [old]\n").unwrap();
    fs::write(
        project.join("VAParams.json"),
        r#"{"СписокТеговОтбор":["old"]}"#,
    )
    .unwrap();
    let guard = EffectiveConfigBuilder::for_step(
        project.join("v8project.yaml"),
        temp.path().join("run/steps/one"),
        AssignedInfobase::Server {
            connection: "Srvr=host;Ref=one".into(),
            database_name: "one".into(),
            dbms: assigned_dbms(),
        },
    )
    .with_va_selection(v8_ci::config::VaStepSelection {
        tag: vec![],
        untag: vec!["slow".into()],
    })
    .build_with_mapper(|path| Utf8PathBuf::from_path_buf(path.to_path_buf()).ok())
    .unwrap();
    let yaml: serde_yaml::Value = serde_yaml::from_slice(&fs::read(guard.path()).unwrap()).unwrap();
    let params: serde_json::Value = serde_json::from_slice(
        &fs::read(yaml["tests"]["va"]["params_path"].as_str().unwrap()).unwrap(),
    )
    .unwrap();
    assert_eq!(params["СписокТеговОтбор"], serde_json::json!([]));
    assert_eq!(
        params["СписокТеговИсключение"],
        serde_json::json!(["slow", "IgnoreOnCIMainBuild"])
    );
    assert_eq!(
        yaml["tests"]["va"]["profiles"]["default"]["filter_tags"],
        serde_yaml::from_str::<serde_yaml::Value>("[]").unwrap()
    );
}

#[test]
fn legacy_va_keeps_filters_and_always_excludes_ci_library_roots_without_duplicates() {
    for ignored in [vec!["draft"], vec!["draft", "@ignoreoncimainbuild"]] {
        let temp = tempdir().unwrap();
        let project = temp.path().join("project");
        fs::create_dir_all(&project).unwrap();
        let yaml = serde_yaml::to_string(&serde_json::json!({"tests":{"va":{"params_path":"VAParams.json","profiles":{"default":{"filter_tags":["smoke"],"ignore_tags":ignored}}}}})).unwrap();
        fs::write(project.join("v8project.yaml"), yaml).unwrap();
        let original = serde_json::json!({"СписокТеговОтбор":["template"],"СписокТеговИсключение":ignored,"КаталогиБиблиотек":["features/exports"]});
        fs::write(
            project.join("VAParams.json"),
            serde_json::to_vec(&original).unwrap(),
        )
        .unwrap();
        let guard = EffectiveConfigBuilder::for_step(
            project.join("v8project.yaml"),
            temp.path().join("run/steps/va"),
            AssignedInfobase::File {
                database: temp.path().join("database/1Cv8.1CD"),
            },
        )
        .with_va_params()
        .build_with_mapper(|path| Utf8PathBuf::from_path_buf(path.to_path_buf()).ok())
        .unwrap();
        let yaml: serde_yaml::Value =
            serde_yaml::from_slice(&fs::read(guard.path()).unwrap()).unwrap();
        let params: serde_json::Value = serde_json::from_slice(
            &fs::read(yaml["tests"]["va"]["params_path"].as_str().unwrap()).unwrap(),
        )
        .unwrap();
        let expected = if ignored.len() == 1 {
            serde_json::json!(["draft", "IgnoreOnCIMainBuild"])
        } else {
            serde_json::json!(ignored)
        };
        assert_eq!(
            serde_json::to_value(&yaml["tests"]["va"]["profiles"]["default"]["ignore_tags"])
                .unwrap(),
            expected
        );
        assert_eq!(params["СписокТеговИсключение"], expected);
        assert_eq!(params["СписокТеговОтбор"], original["СписокТеговОтбор"]);
        assert_eq!(params["КаталогиБиблиотек"], original["КаталогиБиблиотек"]);
        assert_eq!(
            serde_json::from_slice::<serde_json::Value>(
                &fs::read(project.join("VAParams.json")).unwrap()
            )
            .unwrap(),
            original
        );
    }
}

#[test]
fn legacy_va_null_template_exclusion_is_tolerated() {
    let temp = tempdir().unwrap();
    let project = temp.path().join("project");
    fs::create_dir_all(&project).unwrap();
    fs::write(
        project.join("v8project.yaml"),
        "tests:
  va:
    params_path: VAParams.json
    profiles:
      default:
        ignore_tags: []
",
    )
    .unwrap();
    fs::write(
        project.join("VAParams.json"),
        r#"{"СписокТеговИсключение":null}"#,
    )
    .unwrap();
    let guard = EffectiveConfigBuilder::for_step(
        project.join("v8project.yaml"),
        temp.path().join("run/steps/va"),
        AssignedInfobase::File {
            database: temp.path().join("database/1Cv8.1CD"),
        },
    )
    .with_va_params()
    .build_with_mapper(|path| Utf8PathBuf::from_path_buf(path.to_path_buf()).ok())
    .unwrap();
    let yaml: serde_yaml::Value = serde_yaml::from_slice(&fs::read(guard.path()).unwrap()).unwrap();
    assert_eq!(
        yaml["tests"]["va"]["profiles"]["default"]["ignore_tags"]
            .as_sequence()
            .unwrap()
            .len(),
        1
    );
}

#[test]
fn legacy_va_empty_profile_keeps_ci_exclusion_after_runner_overlay() {
    let temp = tempdir().unwrap();
    let project = temp.path().join("project");
    fs::create_dir_all(&project).unwrap();
    fs::write(project.join("v8project.yaml"), "tests:\n  va:\n    params_path: VAParams.json\n    profiles:\n      default:\n        ignore_tags: []\n").unwrap();
    fs::write(
        project.join("VAParams.json"),
        r#"{"СписокТеговИсключение":["draft"]}"#,
    )
    .unwrap();
    let guard = EffectiveConfigBuilder::for_step(
        project.join("v8project.yaml"),
        temp.path().join("run/steps/va"),
        AssignedInfobase::File {
            database: temp.path().join("database/1Cv8.1CD"),
        },
    )
    .with_va_params()
    .build_with_mapper(|path| Utf8PathBuf::from_path_buf(path.to_path_buf()).ok())
    .unwrap();
    let yaml: serde_yaml::Value = serde_yaml::from_slice(&fs::read(guard.path()).unwrap()).unwrap();
    assert_eq!(
        yaml["tests"]["va"]["profiles"]["default"]["ignore_tags"]
            .as_sequence()
            .unwrap(),
        &vec![
            serde_yaml::Value::String("draft".into()),
            serde_yaml::Value::String("IgnoreOnCIMainBuild".into())
        ]
    );
    let params: serde_json::Value = serde_json::from_slice(
        &fs::read(yaml["tests"]["va"]["params_path"].as_str().unwrap()).unwrap(),
    )
    .unwrap();
    assert_eq!(
        params["СписокТеговИсключение"],
        serde_json::json!(["draft", "IgnoreOnCIMainBuild"])
    );
}
