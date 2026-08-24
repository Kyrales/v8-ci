#![cfg(feature = "live-1c")]

use sha2::{Digest, Sha256};
use std::fs;
use std::path::{Path, PathBuf};
use std::process::Command;
use tempfile::TempDir;

const REQUIRED: [&str; 4] = [
    "V8_CI_ACCEPTANCE_EDT_PROJECT",
    "V8_CI_ACCEPTANCE_XML_PROJECT",
    "V8_CI_ACCEPTANCE_SEED",
    "V8_CI_ACCEPTANCE_IMAGE",
];

struct AcceptanceInputs {
    edt: PathBuf,
    xml: PathBuf,
    seed: PathBuf,
    image: String,
}

fn inputs() -> Option<AcceptanceInputs> {
    let values = REQUIRED
        .iter()
        .map(|name| std::env::var(name).ok())
        .collect::<Vec<_>>();
    let configured = values.iter().filter(|value| value.is_some()).count();
    if configured == 0 {
        eprintln!(
            "live-1c acceptance skipped: none of {} are set",
            REQUIRED.join(", ")
        );
        return None;
    }
    assert_eq!(
        configured,
        REQUIRED.len(),
        "live-1c acceptance variables must be set all-or-none: {}",
        REQUIRED.join(", ")
    );
    let values = values.into_iter().map(Option::unwrap).collect::<Vec<_>>();
    Some(AcceptanceInputs {
        edt: PathBuf::from(&values[0]),
        xml: PathBuf::from(&values[1]),
        seed: PathBuf::from(&values[2]),
        image: values[3].clone(),
    })
}

#[test]
fn edt_prepare_and_full_ci_cleanup_twice() {
    let Some(inputs) = inputs() else { return };
    assert_acceptance_inputs(&inputs);
    let seed_before = sha256(&inputs.seed);
    let source_before = tree_hash(&inputs.edt);
    let fixture = acceptance_fixture(&inputs, &inputs.edt);
    let ids = vec![
        run_cli(&fixture, &inputs.image),
        run_cli(&fixture, &inputs.image),
    ];
    assert_ne!(ids[0], ids[1], "two CLI runs must have distinct run IDs");
    assert_eq!(seed_before, sha256(&inputs.seed));
    assert_eq!(source_before, tree_hash(&inputs.edt));
    assert_no_database_payloads(&fixture.temp);
    assert_effective_connections(&fixture.temp, 3);
    assert_no_owned_containers(&ids);
}

#[test]
fn designer_prepare_uses_same_seed_copy_and_cleans_it() {
    let Some(inputs) = inputs() else { return };
    assert_acceptance_inputs(&inputs);
    let seed_before = sha256(&inputs.seed);
    let source_before = tree_hash(&inputs.xml);
    let temp = tempfile::tempdir().expect("Designer copy root");
    let copied = temp.path().join("designer-project");
    copy_tree(&inputs.xml, &copied);
    stage_designer_tools(&inputs.edt, &copied);
    let copied_before = tree_hash(&copied);
    let fixture = acceptance_fixture_in(temp, &inputs, &copied, false);
    let run_id = run_cli(&fixture, &inputs.image);
    assert_eq!(seed_before, sha256(&inputs.seed));
    assert_eq!(source_before, tree_hash(&inputs.xml));
    assert_eq!(copied_before, tree_hash(&copied));
    assert_no_database_payloads(&fixture.temp);
    assert_effective_connections(&fixture.temp, 1);
    assert_no_owned_containers(&[run_id]);
}

struct AcceptanceFixture {
    temp: TempDir,
    config: PathBuf,
    policy: PathBuf,
}

fn acceptance_fixture(inputs: &AcceptanceInputs, project: &Path) -> AcceptanceFixture {
    acceptance_fixture_in(
        tempfile::tempdir().expect("acceptance root"),
        inputs,
        project,
        true,
    )
}

fn acceptance_fixture_in(
    temp: TempDir,
    inputs: &AcceptanceInputs,
    project: &Path,
    include_tests: bool,
) -> AcceptanceFixture {
    let project_config = project.join("v8project.yaml");
    assert!(
        project_config.is_file(),
        "project must contain v8project.yaml"
    );
    let config = temp.path().join("v8ci.yaml");
    let test_steps = if include_tests {
        "    - step: v8.test.yaxunit\n      timeout: 1h\n    - step: v8.test.va\n      timeout: 1h\n"
    } else {
        ""
    };
    fs::write(
        &config,
        format!(
            "version: 1\ndefault_pipeline: ci\nproject: '{}'\nexecutor:\n  type: docker\n  image: '{}'\n  mounts:\n    - source: '{}'\n      target: /v8-ci-seed/1Cv8.1CD\n      read_only: true\ninfobase:\n  type: file\n  seed: '{}'\n  user: Admin\npipelines:\n  ci:\n    - step: v8.prepare\n      timeout: 1h\n{}",
            slash(&project_config),
            inputs.image.replace('\\', "\\\\").replace('\'', "''"),
            slash(&inputs.seed),
            slash(&inputs.seed),
            test_steps,
        ),
    )
    .expect("acceptance config");
    let policy = temp.path().join("policy.yaml");
    fs::write(
        &policy,
        format!(
            "mount_roots: ['{}', '{}']\n",
            slash(project),
            slash(inputs.seed.parent().expect("seed parent"))
        ),
    )
    .expect("acceptance policy");
    AcceptanceFixture {
        temp,
        config,
        policy,
    }
}

fn run_cli(fixture: &AcceptanceFixture, image: &str) -> String {
    let output = Command::new(env!("CARGO_BIN_EXE_v8-ci"))
        .env("V8_CI_IMAGE", image)
        .args([
            "--config",
            fixture.config.to_str().unwrap(),
            "--policy",
            fixture.policy.to_str().unwrap(),
            "run",
        ])
        .output()
        .expect("execute v8-ci acceptance contour");
    assert!(
        output.status.success(),
        "v8-ci acceptance run failed: {}",
        String::from_utf8_lossy(&output.stderr)
    );
    let json: serde_json::Value =
        serde_json::from_slice(&output.stdout).expect("v8-ci run JSON output");
    json["run_id"]
        .as_str()
        .expect("run_id in JSON output")
        .to_owned()
}

fn assert_no_database_payloads(temp: &TempDir) {
    const PAYLOAD_NAMES: [&str; 2] = ["1Cv8.1CD", "ibcmd-data"];
    fn visit(path: &Path) {
        for entry in fs::read_dir(path).expect("scan run") {
            let entry = entry.expect("entry");
            assert!(
                !PAYLOAD_NAMES.iter().any(|name| entry.file_name() == *name)
                    && entry.path().extension().and_then(|value| value.to_str()) != Some("dt"),
                "database payload leaked: {}",
                entry.path().display()
            );
            if entry.file_type().expect("type").is_dir() {
                visit(&entry.path());
            }
        }
    }
    visit(&temp.path().join("build/v8-ci"));
}

fn assert_effective_connections(temp: &TempDir, expected: usize) {
    let roots = fs::read_dir(temp.path().join("build/v8-ci")).expect("run roots");
    for root in roots
        .filter_map(Result::ok)
        .filter(|entry| entry.file_name() != ".leases")
    {
        let mut connections = Vec::new();
        visit_effective(&root.path(), &mut connections);
        assert!(
            connections.len() >= expected,
            "at least {expected} effective connections are required"
        );
        let unique = connections
            .iter()
            .collect::<std::collections::BTreeSet<_>>();
        assert_eq!(
            unique.len(),
            connections.len(),
            "each effective connection must use its own database"
        );
    }
}

fn visit_effective(path: &Path, connections: &mut Vec<String>) {
    for entry in fs::read_dir(path).expect("scan effective evidence") {
        let entry = entry.expect("effective entry");
        let child = entry.path();
        if entry.file_type().expect("effective type").is_dir() {
            visit_effective(&child, connections);
        } else if entry.file_name() == "effective-connection.json" {
            let evidence: serde_json::Value =
                serde_json::from_slice(&fs::read(child).expect("effective evidence"))
                    .expect("effective evidence JSON");
            assert!(evidence["connection"]
                .as_str()
                .is_some_and(|value| value.starts_with("File=/v8-ci-run/")));
            assert_eq!(evidence["user"], "Admin");
            assert_eq!(evidence["password_present"], false);
            connections.push(evidence["connection"].as_str().unwrap().to_owned());
        }
    }
}

fn assert_no_owned_containers(run_ids: &[String]) {
    let output = Command::new("docker")
        .args([
            "ps",
            "-a",
            "--filter",
            "label=v8-ci.run",
            "--format",
            "{{.Labels}}",
        ])
        .output()
        .expect("query Docker cleanup");
    assert!(output.status.success(), "docker ps failed");
    let labels = String::from_utf8_lossy(&output.stdout);
    for run_id in run_ids {
        assert!(
            !labels.contains(run_id),
            "owned container leaked for {run_id}"
        );
    }
}

fn copy_tree(source: &Path, target: &Path) {
    fs::create_dir_all(target).expect("create target");
    for entry in fs::read_dir(source).expect("read source") {
        let entry = entry.expect("source entry");
        let destination = target.join(entry.file_name());
        let kind = entry.file_type().expect("source type");
        assert!(
            !kind.is_symlink(),
            "acceptance source must not contain symlinks"
        );
        if kind.is_dir() {
            copy_tree(&entry.path(), &destination);
        } else {
            fs::copy(entry.path(), destination).expect("copy source file");
        }
    }
}

fn stage_designer_tools(edt_project: &Path, designer_project: &Path) {
    let source = edt_project.join("tools/vanessa-automation-single.epf");
    assert!(source.is_file(), "EDT project must provide the VA EPF");
    let target = designer_project.join("build/tools/vanessa-automation-single.epf");
    fs::create_dir_all(target.parent().expect("VA target parent")).expect("create VA tools");
    fs::copy(source, target).expect("stage VA EPF in the disposable Designer project");
}

fn tree_hash(root: &Path) -> String {
    let mut files = Vec::new();
    fn collect(root: &Path, current: &Path, files: &mut Vec<PathBuf>) {
        for entry in fs::read_dir(current).expect("read tree") {
            let entry = entry.expect("tree entry");
            if entry.file_type().expect("tree type").is_dir() {
                collect(root, &entry.path(), files);
            } else {
                files.push(entry.path().strip_prefix(root).unwrap().to_path_buf());
            }
        }
    }
    collect(root, root, &mut files);
    files.sort();
    let mut digest = Sha256::new();
    for relative in files {
        digest.update(relative.to_string_lossy().as_bytes());
        digest.update(fs::read(root.join(relative)).expect("tree file"));
    }
    format!("{:x}", digest.finalize())
}

fn slash(path: &Path) -> String {
    path.to_string_lossy()
        .replace('\\', "/")
        .replace('\'', "''")
}

fn assert_acceptance_inputs(inputs: &AcceptanceInputs) {
    assert!(inputs.edt.is_dir(), "EDT project must exist");
    assert!(inputs.xml.is_dir(), "Designer project must exist");
    assert!(inputs.seed.is_file(), "acceptance seed must exist");
    assert!(
        !inputs.image.trim().is_empty(),
        "execution image is required"
    );
}

fn sha256(path: &Path) -> String {
    let bytes = fs::read(path).expect("read acceptance seed");
    Sha256::digest(bytes)
        .iter()
        .map(|byte| format!("{byte:02x}"))
        .collect()
}
