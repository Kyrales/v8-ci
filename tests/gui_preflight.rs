#[path = "fixtures/gui/tree_snapshot.rs"]
mod tree_snapshot;
use std::collections::BTreeMap;
use std::path::{Path, PathBuf};

struct Fixture {
    root: tempfile::TempDir,
    cli: PathBuf,
    runner: PathBuf,
}
impl Fixture {
    fn new() -> Self {
        let root = tempfile::tempdir().unwrap();
        for name in ["state", "exports", "locks", "tools"] {
            std::fs::create_dir(root.path().join(name)).unwrap();
        }
        let cli = root
            .path()
            .join("tools")
            .join(if cfg!(windows) { "v8-ci.exe" } else { "v8-ci" });
        std::fs::copy(assert_cmd::cargo::cargo_bin("v8-ci"), &cli).unwrap();
        let source = root.path().join("tools/runner.rs");
        std::fs::write(&source, r#"fn main() {
            if std::env::args().any(|arg| arg == "version") {
                println!("{}", "{\"ok\":true,\"command\":\"version\",\"duration_ms\":1,\"data\":{\"name\":\"v8-runner\",\"version\":\"0.11.2\"},\"warnings\":[],\"steps\":[]}");
            } else { std::fs::write("mutating-call", "unexpected").unwrap(); std::process::exit(3); }
        }"#).unwrap();
        let runner = root.path().join("tools").join(if cfg!(windows) {
            "runner.exe"
        } else {
            "runner"
        });
        assert!(
            std::process::Command::new("rustc")
                .args(["--edition=2024", "-o"])
                .arg(&runner)
                .arg(&source)
                .status()
                .unwrap()
                .success()
        );
        std::fs::write(root.path().join("seed.1CD"), b"seed").unwrap();
        std::fs::write(
            root.path().join("v8project.yaml"),
            "basePath: .\nformat: DESIGNER\nsource-set: [{name: main, type: CONFIGURATION, path: .}]\nworkPath: build\ninfobase:\n  connection: File=unused\n",
        )
        .unwrap();
        std::fs::write(root.path().join("v8ci.yaml"), "version: 2\ndefault_pipeline: ci\ninfobase:\n  type: file\n  seed: seed.1CD\ncleanup:\n  enabled: true\npipelines:\n  ci:\n    - v8.prepare\n    - v8.cleanup\n").unwrap();
        let slash = |path: &Path| path.to_string_lossy().replace('\\', "/");
        std::fs::write(root.path().join("policy.yaml"), format!(
            "continuation:\n  managed_state_roots: {{ default: '{}' }}\n  ci_export_roots: ['{}']\n  durable_lock_root: '{}'\n  runner_instance_id: test-runner\n  process_lease: 30s\n  max_handoff_bytes: 1048576\n  max_handoff_files: 64\n  max_handoff_file_bytes: 524288\n  trusted_tool_roots: ['{}']\n",
            slash(&root.path().join("state")), slash(&root.path().join("exports")), slash(&root.path().join("locks")), slash(cli.parent().unwrap())
        )).unwrap();
        std::fs::write(root.path().join("context.json"), serde_json::to_vec(&serde_json::json!({
            "provider":"gitflic", "project":"https://gitflic.ru/company/gui-fixture", "pipeline_id":"42", "pipeline_number":"42", "logical_job_name":"test", "commit_sha":"0123456789abcdef", "ref_name":"develop", "ref_kind":"branch", "source":"push", "actor":"tester", "pipeline_url":"https://gitflic.ru/company/gui-fixture/pipeline/42"
        })).unwrap()).unwrap();
        Self { root, cli, runner }
    }
    fn invoke(&self, extra: &[&str]) -> std::process::Output {
        let output = self
            .root
            .path()
            .join("exports/handoff")
            .to_string_lossy()
            .into_owned();
        std::process::Command::new(&self.cli)
            .current_dir(self.root.path())
            .env("V8_CI_RUNNER", &self.runner)
            .args([
                "--gui-events",
                "--policy",
                "policy.yaml",
                "validate",
                "--staged",
                "--pipeline",
                "ci",
                "--through",
                "v8.prepare",
                "--context",
                "context.json",
                "--handoff-out",
                &output,
            ])
            .args(extra)
            .output()
            .unwrap()
    }
    fn tree(&self) -> BTreeMap<PathBuf, String> {
        tree_snapshot::snapshot(self.root.path())
    }
    fn cleanup_preflight(&self) -> std::process::Output {
        std::process::Command::new(&self.cli)
            .current_dir(self.root.path())
            .env("V8_CI_RUNNER", &self.runner)
            .args([
                "--gui-events",
                "--policy",
                "policy.yaml",
                "validate",
                "--staged",
                "--through",
                "v8.cleanup",
                "--context",
                "context.json",
            ])
            .output()
            .unwrap()
    }
}

#[test]
fn preflight_does_not_allocate() {
    let fixture = Fixture::new();
    let before = fixture.tree();
    let output = fixture.invoke(&[]);
    assert!(
        output.status.success(),
        "{}",
        String::from_utf8_lossy(&output.stderr)
    );
    assert_eq!(before, fixture.tree());
    let events = String::from_utf8(output.stdout)
        .unwrap()
        .lines()
        .map(|line| serde_json::from_str::<serde_json::Value>(line).unwrap())
        .collect::<Vec<_>>();
    assert_eq!(events.len(), 1);
    assert_eq!(events[0]["event"], "invocation-finished");
    assert!(events[0].get("run_id").is_none());
}

#[test]
fn external_projectbound_path_rejected() {
    let fixture = Fixture::new();
    let other = tempfile::tempdir().unwrap();
    let project = other.path().join("v8project.yaml");
    std::fs::write(&project, "basePath: .\n").unwrap();
    let config = fixture.root.path().join("v8ci.yaml");
    let original = std::fs::read_to_string(&config).unwrap();
    std::fs::write(
        config,
        format!(
            "project: '{}'\n{}",
            project.to_string_lossy().replace('\\', "/"),
            original
        ),
    )
    .unwrap();
    let before = fixture.tree();
    let output = fixture.invoke(&[]);
    assert_eq!(output.status.code(), Some(2));
    assert_eq!(before, fixture.tree());
}

#[test]
fn invalid_handoff_rejected() {
    let fixture = Fixture::new();
    let input = fixture.root.path().join("exports/broken");
    std::fs::create_dir(&input).unwrap();
    std::fs::write(input.join("handoff.json"), "{}").unwrap();
    let before = fixture.tree();
    let output = fixture.invoke(&["--handoff-in", input.to_str().unwrap()]);
    assert!(!output.status.success());
    assert!(String::from_utf8_lossy(&output.stderr).contains("handoff"));
    assert_eq!(before, fixture.tree());
}

#[test]
fn runner_overlay_external_source_rejected_without_writes() {
    let fixture = Fixture::new();
    let outside = tempfile::tempdir().unwrap();
    std::fs::write(
        fixture.root.path().join("v8project.local.yaml"),
        format!(
            "source-set:\n  main:\n    path: '{}'\n",
            outside.path().to_string_lossy().replace('\\', "/")
        ),
    )
    .unwrap();
    let before = fixture.tree();
    let output = fixture.invoke(&[]);
    assert_eq!(
        output.status.code(),
        Some(2),
        "{}",
        String::from_utf8_lossy(&output.stderr)
    );
    assert!(String::from_utf8_lossy(&output.stderr).contains("ProjectBound"));
    assert_eq!(before, fixture.tree());
}

#[test]
fn missing_secret_reference_rejected() {
    let fixture = Fixture::new();
    let path = fixture.root.path().join("v8ci.yaml");
    let text = std::fs::read_to_string(&path).unwrap().replace(
        "  seed: seed.1CD",
        "  seed: seed.1CD\n  password: '${V8_CI_PREFLIGHT_MISSING_SECRET}'",
    );
    std::fs::write(path, text).unwrap();
    let before = fixture.tree();
    let output = fixture.invoke(&[]);
    assert_eq!(output.status.code(), Some(2));
    assert_eq!(before, fixture.tree());
}

#[test]
fn cleanup_without_handoff_requires_an_indexed_run() {
    let fixture = Fixture::new();
    let before = fixture.tree();
    let output = fixture.cleanup_preflight();
    assert_eq!(output.status.code(), Some(3));
    assert!(String::from_utf8_lossy(&output.stderr).contains("cleanup preflight"));
    assert_eq!(fixture.tree(), before);
}

#[test]
fn provisional_cleanup_preflight_uses_index_without_loading_broken_config() {
    let fixture = Fixture::new();
    std::fs::write(fixture.root.path().join("v8ci.yaml"), "version: 999\n").unwrap();
    let output = fixture
        .root
        .path()
        .join("exports/first")
        .to_string_lossy()
        .into_owned();
    let failed = std::process::Command::new(&fixture.cli)
        .current_dir(fixture.root.path())
        .args([
            "--policy",
            "policy.yaml",
            "run",
            "ci",
            "--through",
            "v8.prepare",
            "--context",
            "context.json",
            "--handoff-out",
            &output,
        ])
        .output()
        .unwrap();
    assert_eq!(
        failed.status.code(),
        Some(2),
        "{}",
        String::from_utf8_lossy(&failed.stderr)
    );
    let before = fixture.tree();
    let preflight = fixture.cleanup_preflight();
    assert!(
        preflight.status.success(),
        "{}",
        String::from_utf8_lossy(&preflight.stderr)
    );
    assert_eq!(fixture.tree(), before);
}
