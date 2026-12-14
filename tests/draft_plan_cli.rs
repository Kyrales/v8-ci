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
