use std::{
    fs,
    io::Write,
    process::{Command, Stdio},
};

#[test]
fn plan_checks_unsaved_draft_without_running_steps_or_changing_saved_config() {
    let root = tempfile::tempdir().unwrap();
    let config = root.path().join("v8ci.yaml");
    let saved = "version: 2\ninfobase: {type: file}\npipelines: {release: [v8.make.cf]}\n";
    fs::write(&config, saved).unwrap();
    let draft = "version: 2\ninfobase: {type: file}\nscheduling: {max_parallel: 1}\npipelines:\n  draft:\n    steps:\n      - {id: prep, step: v8.prepare}\n      - {id: syntax, step: v8.syntax, needs: [prep]}\n      - {id: unit, step: v8.test.yaxunit, needs: [prep]}\n      - {id: cleanup, step: v8.cleanup}\n";
    let check = |text: &str| {
        let mut child = Command::new(env!("CARGO_BIN_EXE_v8-ci"))
            .arg("--config")
            .arg(&config)
            .args(["plan", "draft", "--draft-stdin"])
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .stderr(Stdio::piped())
            .spawn()
            .unwrap();
        child.stdin.take().unwrap().write_all(text.as_bytes()).unwrap();
        child.wait_with_output().unwrap()
    };
    let valid = check(draft);
    assert!(valid.status.success(), "{}", String::from_utf8_lossy(&valid.stderr));
    let report: serde_json::Value = serde_json::from_slice(&valid.stdout).unwrap();
    assert_eq!(report["draft_plan_built"], true);
    assert_eq!(report["parallel_limit_exceeded"], true);
    let invalid = check(&draft.replace("needs: [prep]", "needs: [unknown]"));
    assert_eq!(invalid.status.code(), Some(2));
    assert!(String::from_utf8_lossy(&invalid.stderr).contains("references missing node unknown"));
    assert_eq!(fs::read_to_string(&config).unwrap(), saved);
    assert_eq!(fs::read_dir(root.path()).unwrap().count(), 1);
}

#[test]
fn gateway_end_to_end_draft_matches_saved_catalog() {
    let root = tempfile::tempdir().unwrap();
    let config = root.path().join("v8ci.yaml");
    let yaml = include_str!("fixtures/config/pipeline-gateway.yaml");
    fs::write(&config, yaml).unwrap();
    let command = || {
        let mut cli = Command::new(env!("CARGO_BIN_EXE_v8-ci"));
        cli.arg("--config").arg(&config).args(["plan", "ci", "--catalog-only"]);
        cli
    };
    let saved = command().output().unwrap();
    let mut child = command().arg("--draft-stdin").stdin(Stdio::piped()).stdout(Stdio::piped()).stderr(Stdio::piped()).spawn().unwrap();
    child.stdin.take().unwrap().write_all(yaml.as_bytes()).unwrap();
    let draft = child.wait_with_output().unwrap();
    let catalog = |output: std::process::Output| {
        assert!(output.status.success(), "{}", String::from_utf8_lossy(&output.stderr));
        serde_json::from_slice::<serde_json::Value>(&output.stdout).unwrap()
    };
    let saved = catalog(saved);
    assert_eq!(catalog(draft), saved);
    let nodes = saved["selection_catalog"]["nodes"].as_array().unwrap();
    let gateway = nodes.iter().find(|node| node["id"] == "gate1").unwrap();
    assert_eq!(gateway["step"]["yes"], serde_json::json!(["va"]));
    assert_eq!(gateway["step"]["no"], serde_json::json!([]));
}

#[test]
fn gateway_split_from_an_ordinary_stage_is_rejected_in_draft_and_run() {
    let root = tempfile::tempdir().unwrap();
    let config = root.path().join("v8ci.yaml");
    let yaml = r#"
version: 2
infobase: {type: file}
pipelines:
  ci:
    steps:
      - {id: prep, step: v8.prepare}
      - {id: syntax, step: v8.syntax, needs: [prep]}
      - {id: choose-check, step: gateway, phase: checks, needs: [syntax], then: [unit], else: [va]}
      - {id: unit, step: v8.test.yaxunit}
      - {id: va-first, step: v8.test.va, block: va}
      - {id: va-second, step: v8.test.va, block: va}
      - {id: report, step: report.publish}
      - {id: choose-build, step: gateway, phase: result, needs: [report], then: [build]}
      - {id: build, step: v8.make.cf}
      - {id: cleanup, step: v8.cleanup}
"#;
    let invalid = yaml.replace("needs: [report]", "needs: [va, report]");
    fs::write(&config, yaml).unwrap();
    let command = || {
        let mut cli = Command::new(env!("CARGO_BIN_EXE_v8-ci"));
        cli.arg("--config").arg(&config).current_dir(root.path());
        cli
    };
    let valid = command().args(["plan", "ci", "--catalog-only"]).output().unwrap();
    assert!(valid.status.success(), "{valid:?}");
    let mut child = command().args(["plan", "ci", "--draft-stdin"])
        .stdin(Stdio::piped()).stdout(Stdio::piped()).stderr(Stdio::piped()).spawn().unwrap();
    child.stdin.take().unwrap().write_all(invalid.as_bytes()).unwrap();
    let draft = child.wait_with_output().unwrap();
    let error = "stage va has multiple outgoing routes: choose-build, report";
    assert_eq!(draft.status.code(), Some(2));
    assert!(String::from_utf8_lossy(&draft.stderr).contains(error), "{draft:?}");
    assert_eq!(fs::read_to_string(&config).unwrap(), yaml);
    fs::write(&config, &invalid).unwrap();
    let check = command().args(["validate", "--pipeline", "ci"]).output().unwrap();
    assert_eq!(check.status.code(), Some(2));
    assert!(String::from_utf8_lossy(&check.stderr).contains(error), "{check:?}");
    let run = command().args(["run", "ci"]).output().unwrap();
    assert_eq!(run.status.code(), Some(2));
    assert!(String::from_utf8_lossy(&run.stderr).contains(error), "{run:?}");
    assert_eq!(fs::read_dir(root.path()).unwrap().count(), 1);
}
