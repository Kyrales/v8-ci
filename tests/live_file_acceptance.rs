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

#[cfg(windows)]
#[test]
fn docker_prepare_edt_then_host_consumer_preserves_migration_and_logs() {
    let Some(inputs) = inputs() else { return };
    assert_acceptance_inputs(&inputs);
    let temp = tempfile::Builder::new()
        .prefix("v8-ci-volume-live-")
        .tempdir()
        .unwrap();
    let copied = temp.path().join("project");
    copy_project_tree(&inputs.edt, &copied);
    let fixture = acceptance_fixture_in(temp, &inputs, &copied, true);
    let config = fs::read_to_string(&fixture.config).unwrap().replace(
        "    - step: v8.test.va\n      timeout: 20m\n      retry: 1\n",
        "",
    );
    let close = copied.join("tools/ЗакрытьПредприятие.epf");
    assert!(
        close.is_file(),
        "live migration fixture requires existing close EPF"
    );
    let config = config.replace(
        "infobase:\n",
        &format!(
            "prepare:\n  migration:\n    close_epf: '{}'\n    timeout: 10m\ninfobase:\n",
            slash(&close)
        ),
    );
    fs::write(&fixture.config, config).unwrap();
    eprintln!("LIVE evidence directory: {}", fixture.temp.path().display());
    let run_id = match std::panic::catch_unwind(|| run_cli(&fixture, &inputs.image)) {
        Ok(id) => id,
        Err(error) => {
            eprintln!(
                "FAILED live evidence preserved: {}",
                fixture.temp.keep().display()
            );
            std::panic::resume_unwind(error);
        }
    };
    let run = fixture.temp.path().join("build/v8-ci").join(&run_id);
    let record: serde_json::Value =
        serde_json::from_slice(&fs::read(run.join("run.json")).unwrap()).unwrap();
    assert_eq!(record["prepare_workspace"]["state"], "removed");
    let marker = fs::read(run.join("steps/v8-prepare/result.exit")).unwrap();
    // The plain fixture EPF writes UTF-8 with a BOM. Production BSP validation
    // still requires exact b"0" before publication and is covered separately.
    assert_eq!(
        marker.strip_prefix(b"\xef\xbb\xbf").unwrap_or(&marker),
        b"0"
    );
    assert!(run.join("v8_prepare.log").is_file());
    assert_effective_connections(&fixture.temp, 2);
    assert_no_database_payloads(&fixture.temp);
    assert_no_owned_containers(&[run_id]);
    let evidence = fixture.temp.keep();
    eprintln!(
        "LIVE Windows Docker prepare, migration and ordinary host-base consumer executed; evidence: {}",
        evidence.display()
    );
}

#[test]
fn edt_prepare_and_full_ci_cleanup_twice() {
    let Some(inputs) = inputs() else { return };
    assert_acceptance_inputs(&inputs);
    let seed_before = sha256(&inputs.seed);
    let source_before = tree_hash(&inputs.edt);
    let temp = tempfile::tempdir().expect("EDT copy root");
    let copied = temp.path().join("edt-project");
    copy_project_tree(&inputs.edt, &copied);
    configure_ci_va_params(&copied);
    let fixture = acceptance_fixture_in(temp, &inputs, &copied, true);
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
    let fixture = acceptance_fixture_in(temp, &inputs, &copied, false);
    let run_id = run_cli(&fixture, &inputs.image);
    assert_eq!(seed_before, sha256(&inputs.seed));
    assert_eq!(source_before, tree_hash(&inputs.xml));
    assert_no_database_payloads(&fixture.temp);
    assert_effective_connections(&fixture.temp, 1);
    assert_no_owned_containers(&[run_id]);
}

struct AcceptanceFixture {
    temp: TempDir,
    config: PathBuf,
    policy: PathBuf,
}

// The supplied module is modified only inside a disposable project copy.
// It must be a server CommonModule included by the project's source set.
#[test]
fn edt_syntax_clean_error_and_exception_on_host_and_docker() {
    let Some(inputs) = inputs() else { return };
    let Some(module) = std::env::var_os("V8_CI_ACCEPTANCE_SYNTAX_MODULE") else {
        eprintln!("syntax matrix skipped: V8_CI_ACCEPTANCE_SYNTAX_MODULE is not set");
        return;
    };
    assert_acceptance_inputs(&inputs);
    let relative = PathBuf::from(module);
    assert!(
        relative
            .components()
            .all(|part| matches!(part, std::path::Component::Normal(_))),
        "syntax module must be a relative path without traversal"
    );
    let source = inputs.edt.join(&relative);
    assert!(source.is_file(), "syntax module must exist");
    let original_hash = sha256(&source);
    let seed_hash = sha256(&inputs.seed);
    for docker in [false, true] {
        for scenario in ["clean", "error", "excluded"] {
            let temp = tempfile::Builder::new()
                .prefix("v8-ci-syntax-live-")
                .tempdir()
                .unwrap();
            let project = temp.path().join("project");
            copy_project_tree(&inputs.edt, &project);
            if scenario != "clean" {
                use std::io::Write;
                let mut module = fs::OpenOptions::new()
                    .append(true)
                    .open(project.join(&relative))
                    .unwrap();
                writeln!(module, "\nПроцедура V8CiSyntaxAcceptanceProbe()\n    V8CiSyntaxAcceptanceMissingProcedure();\nКонецПроцедуры").unwrap();
            }
            let fixture = acceptance_fixture_in(temp, &inputs, &project, true);
            let mut config: serde_yaml::Value =
                serde_yaml::from_slice(&fs::read(&fixture.config).unwrap()).unwrap();
            config["version"] = 2.into();
            if !docker {
                config["executor"] = serde_yaml::from_str("type: local").unwrap();
            }
            let exception = fixture.temp.path().join("exceptions.txt");
            fs::write(
                &exception,
                if scenario == "excluded" {
                    "V8CiSyntaxAcceptanceMissingProcedure\n"
                } else {
                    ""
                },
            )
            .unwrap();
            config["syntax"] = serde_yaml::from_str(&format!(
                "modes: [server]\nexception_file: '{}'\n",
                slash(&exception)
            ))
            .unwrap();
            config["pipelines"]["ci"] = serde_yaml::from_str("- step: v8.prepare\n  timeout: 1h\n- step: v8.syntax\n  needs: [v8.prepare]\n  timeout: 20m\n- v8.cleanup\n").unwrap();
            fs::write(&fixture.config, serde_yaml::to_string(&config).unwrap()).unwrap();
            let evidence = fixture.temp.path().to_owned();
            eprintln!(
                "LIVE syntax docker={docker}, scenario={scenario}, evidence={}",
                evidence.display()
            );
            let result = std::panic::catch_unwind(|| {
                let output = Command::new(env!("CARGO_BIN_EXE_v8-ci"))
                    .args([
                        "--config",
                        fixture.config.to_str().unwrap(),
                        "--policy",
                        fixture.policy.to_str().unwrap(),
                        "run",
                    ])
                    .output()
                    .unwrap();
                assert_eq!(
                    output.status.code(),
                    Some(if scenario == "error" { 1 } else { 0 }),
                    "unexpected syntax exit: {}\n{}",
                    String::from_utf8_lossy(&output.stderr),
                    failure_evidence(&fixture.temp)
                );
                let json: serde_json::Value = serde_json::from_slice(&output.stdout).unwrap();
                let run = fixture
                    .temp
                    .path()
                    .join("build/v8-ci")
                    .join(json["run_id"].as_str().unwrap());
                let summary: serde_json::Value = serde_json::from_slice(
                    &fs::read(run.join("results/diagnostics/syntax/attempt-1/summary.json"))
                        .unwrap(),
                )
                .unwrap();
                assert_eq!(summary["completed"], true);
                if scenario == "clean" {
                    assert_eq!(
                        summary["original"], 0,
                        "baseline must have no syntax diagnostics"
                    );
                } else if scenario == "error" {
                    assert!(summary["remaining"].as_u64().unwrap() > 0);
                } else {
                    assert!(summary["excluded"].as_u64().unwrap() > 0);
                    assert_eq!(summary["remaining"], 0);
                }
                let junit =
                    fs::read_to_string(run.join("results/tests/syntax/attempt-1/junit.xml"))
                        .unwrap();
                assert_eq!(junit.contains("<failure"), scenario == "error");
                let state: serde_json::Value =
                    serde_json::from_slice(&fs::read(run.join("run.json")).unwrap()).unwrap();
                assert_eq!(
                    state["attempt_history"]["v8.prepare"]
                        .as_array()
                        .unwrap()
                        .len(),
                    1
                );
                assert_eq!(
                    state["attempt_history"]["v8.syntax"]
                        .as_array()
                        .unwrap()
                        .len(),
                    1
                );
                assert_no_database_payloads(&fixture.temp);
            });
            // Preserve actual evidence even for a passing opt-in run.
            let _ = fixture.temp.keep();
            if let Err(error) = result {
                std::panic::resume_unwind(error);
            }
        }
    }
    assert_eq!(sha256(&source), original_hash, "source project changed");
    assert_eq!(sha256(&inputs.seed), seed_hash, "seed changed");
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
        "    - step: v8.test.yaxunit\n      timeout: 1h\n    - step: v8.test.va\n      timeout: 20m\n      retry: 1\n"
    } else {
        ""
    };
    let has_hasp_server = std::env::var_os("ONEC_HASP_SERVER").is_some();
    let executor_env = if has_hasp_server {
        "  env: [ONEC_HASP_SERVER]\n"
    } else {
        ""
    };
    let designer_source_mount = if include_tests {
        String::new()
    } else {
        format!(
            "    - source: '{}'\n      target: /v8-ci-designer-src\n      read_only: false\n",
            slash(&project.join("src"))
        )
    };
    fs::write(
        &config,
        format!(
            "version: 1\ndefault_pipeline: ci\nproject: '{}'\nexecutor:\n  type: docker\n  image: '{}'\n{}  mounts:\n    - source: '{}'\n      target: /v8-ci-seed/1Cv8.1CD\n      read_only: true\n{}infobase:\n  type: file\n  seed: '{}'\n  user: Admin\npipelines:\n  ci:\n    - step: v8.prepare\n      timeout: 1h\n{}",
            slash(&project_config),
            inputs.image.replace('\\', "\\\\").replace('\'', "''"),
            executor_env,
            slash(&inputs.seed),
            designer_source_mount,
            slash(&inputs.seed),
            test_steps,
        ),
    )
    .expect("acceptance config");
    let policy = temp.path().join("policy.yaml");
    let policy_env = if has_hasp_server {
        "allowed_env: [ONEC_HASP_SERVER]\n"
    } else {
        ""
    };
    fs::write(
        &policy,
        format!(
            "{}mount_roots: ['{}', '{}']\n",
            policy_env,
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
        "v8-ci acceptance run failed with {:?}\nstdout:\n{}\nstderr:\n{}\nevidence:\n{}",
        output.status.code(),
        String::from_utf8_lossy(&output.stdout),
        String::from_utf8_lossy(&output.stderr),
        failure_evidence(&fixture.temp),
    );
    let json: serde_json::Value =
        serde_json::from_slice(&output.stdout).expect("v8-ci run JSON output");
    json["run_id"]
        .as_str()
        .expect("run_id in JSON output")
        .to_owned()
}

fn failure_evidence(temp: &TempDir) -> String {
    fn collect(path: &Path, output: &mut String) {
        let Ok(entries) = fs::read_dir(path) else {
            return;
        };
        for entry in entries.flatten() {
            let child = entry.path();
            if entry.file_type().is_ok_and(|kind| kind.is_dir()) {
                collect(&child, output);
            } else if matches!(
                entry.file_name().to_str(),
                Some("run.json" | "v8-runner.json" | "stderr.log")
            ) {
                output.push_str(&format!("--- {}\n", child.display()));
                match fs::read_to_string(&child) {
                    Ok(content) => output.push_str(&content),
                    Err(error) => output.push_str(&format!("<unreadable: {error}>")),
                }
                output.push('\n');
                if output.len() > 64 * 1024 {
                    let mut boundary = 64 * 1024;
                    while !output.is_char_boundary(boundary) {
                        boundary -= 1;
                    }
                    output.truncate(boundary);
                    output.push_str("\n<truncated>\n");
                    return;
                }
            }
        }
    }

    let mut output = String::new();
    collect(&temp.path().join("build/v8-ci"), &mut output);
    output
}

#[test]
fn failure_evidence_truncates_utf8_safely() {
    let temp = tempfile::tempdir().expect("evidence root");
    let logs = temp.path().join("build/v8-ci/run");
    fs::create_dir_all(&logs).expect("evidence directory");
    fs::write(logs.join("stderr.log"), "ошибка\n".repeat(16 * 1024)).expect("evidence log");

    let evidence = failure_evidence(&temp);

    assert!(evidence.ends_with("<truncated>\n"));
    assert!(evidence.is_char_boundary(evidence.len()));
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
            assert!(
                evidence["connection"]
                    .as_str()
                    .is_some_and(|value| value.starts_with("File=/v8-ci-run/"))
            );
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

fn copy_project_tree(source: &Path, target: &Path) {
    fs::create_dir_all(target).expect("create project target");
    for entry in fs::read_dir(source).expect("read project source") {
        let entry = entry.expect("project source entry");
        let name = entry.file_name();
        if matches!(
            name.to_str(),
            Some(".git" | ".env" | "build" | "v8project.local.yaml")
        ) {
            continue;
        }
        let destination = target.join(&name);
        let kind = entry.file_type().expect("project source type");
        assert!(
            !kind.is_symlink(),
            "acceptance source must not contain symlinks"
        );
        if kind.is_dir() {
            copy_project_tree(&entry.path(), &destination);
        } else {
            fs::copy(entry.path(), destination).expect("copy project source file");
        }
    }
}

fn configure_ci_va_params(project: &Path) {
    let path = project.join("tools/VAParams.json");
    let mut content = fs::read_to_string(&path).expect("read VA params");
    for setting in [
        "ИспользоватьКомпонентуVanessaExt",
        "ИспользоватьПарсерGherkinИзКомпонентыVanessaExt",
        "ПоискКартинокСПомощьюКомпонентыVanessaExt",
    ] {
        let enabled = format!("\"{setting}\": true");
        let disabled = format!("\"{setting}\": false");
        assert!(
            content.contains(&enabled),
            "VA setting must be enabled: {setting}"
        );
        content = content.replace(&enabled, &disabled);
    }
    fs::write(path, content).expect("write CI VA params");
}

fn stage_designer_tools(edt_project: &Path, designer_project: &Path) {
    let source = edt_project.join("tools/vanessa-automation-single.epf");
    assert!(source.is_file(), "EDT project must provide the VA EPF");
    let target = designer_project.join("build/tools/vanessa-automation-single.epf");
    fs::create_dir_all(target.parent().expect("VA target parent")).expect("create VA tools");
    fs::copy(source, target).expect("stage VA EPF in the disposable Designer project");

    let params = edt_project.join("tools/VAParams.json");
    assert!(params.is_file(), "EDT project must provide VA params");
    let params_target = designer_project.join("tools/VAParams.json");
    fs::create_dir_all(params_target.parent().expect("VA params target parent"))
        .expect("create Designer tools directory");
    fs::copy(params, params_target).expect("stage VA params in the disposable Designer project");

    let features = edt_project.join("features");
    assert!(features.is_dir(), "EDT project must provide VA features");
    copy_tree(&features, &designer_project.join("features"));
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
