use semver::Version;
use std::collections::BTreeMap;
use std::fs;
use std::path::{Path, PathBuf};
use std::time::Duration;
use v8_ci::ci_context::ProjectIdentity;
use v8_ci::config::{
    ContinuationPolicy, EnvError, EnvSource, HostPolicy, RedactionSet, SecretString, Selection,
    load_config, resolve_config,
};
use v8_ci::continuation::{
    GenerationStore, HandoffExporter, HandoffImporter, RunIdentity, TrustedBinaryIdentity,
};
use v8_ci::domain::{StepId, StepState};
use v8_ci::planner::Planner;

#[derive(Clone)]
struct NoEnv;

impl EnvSource for NoEnv {
    fn get(&self, _name: &str) -> Result<Option<String>, EnvError> {
        Ok(None)
    }

    fn clone_box(&self) -> Box<dyn EnvSource> {
        Box::new(self.clone())
    }
}

fn policy(root: &Path) -> ContinuationPolicy {
    ContinuationPolicy {
        managed_state_roots: BTreeMap::from([("default".to_owned(), root.join("state"))]),
        ci_export_roots: vec![root.join("exports")],
        durable_lock_root: root.join("locks"),
        runner_instance_id: "runner-1".to_owned(),
        process_lease: Duration::from_secs(30),
        max_handoff_bytes: 1024 * 1024,
        max_handoff_files: 32,
        max_handoff_file_bytes: 512 * 1024,
        trusted_tool_roots: vec![root.join("tools")],
    }
}

fn identity() -> RunIdentity {
    RunIdentity {
        project: ProjectIdentity::new("https://gitflic.ru", "Kyrales", "otus_JenkinsExample_EDT")
            .unwrap(),
        pipeline_id: "412".to_owned(),
        commit_sha: "a".repeat(40),
        runner_instance_id: "runner-1".to_owned(),
        run_id: uuid::Uuid::new_v4().to_string(),
        ci_context_sha256: "b".repeat(64),
        config_fingerprint: "c".repeat(64),
        plan_sha256: "d".repeat(64),
        binary: TrustedBinaryIdentity {
            product: "v8-ci".to_owned(),
            version: Version::parse("0.1.5").unwrap(),
            sha256: "e".repeat(64),
            canonical_path: std::env::current_exe().unwrap(),
        },
    }
}

fn plan(root: &Path) -> v8_ci::domain::Plan {
    let path = root.join("v8ci.yaml");
    fs::write(
        &path,
        "version: 1\ninfobase: { type: file }\npipelines: { ci: [v8.prepare, v8.test.yaxunit, report.publish] }\n",
    )
    .unwrap();
    let raw = load_config(&path, &NoEnv).unwrap();
    let config = resolve_config(raw, Selection::default(), &HostPolicy::deny_all()).unwrap();
    Planner::build(&config, "ci").unwrap()
}

fn source(root: &Path) -> PathBuf {
    let source = root.join("source");
    fs::create_dir(&source).unwrap();
    fs::write(source.join("run.json"), r#"{"state":"running"}"#).unwrap();
    fs::write(source.join("plan.json"), r#"{"nodes":[]}"#).unwrap();
    fs::write(source.join("ci-context.json"), r#"{"provider":"gitflic"}"#).unwrap();
    let report = source.join("results/publications/report.publish/report.html");
    fs::create_dir_all(report.parent().unwrap()).unwrap();
    fs::write(&report, "<html>report</html>").unwrap();
    source
}

fn setup() -> (tempfile::TempDir, ContinuationPolicy, PathBuf, RunIdentity) {
    let temp = tempfile::tempdir().unwrap();
    for directory in ["state", "exports", "locks", "tools"] {
        fs::create_dir(temp.path().join(directory)).unwrap();
    }
    let policy = policy(temp.path());
    let source = source(temp.path());
    (temp, policy, source, identity())
}

#[test]
fn sonar_handoff_carries_verified_result_without_sources_or_work_volumes() {
    let (temp, policy, source, identity) = setup();
    let path = "results/sonar/sonar.scan/result.json";
    fs::create_dir_all(source.join("results/sonar/sonar.scan")).unwrap();
    let bytes = br#"{"status":"submitted","dashboard_url":"http://sonar/dashboard?id=project"}"#;
    fs::write(source.join(path), bytes).unwrap();
    let output = temp.path().join("exports/sonar");
    HandoffExporter::export(
        &policy,
        &source,
        &output,
        &identity,
        1,
        uuid::Uuid::new_v4().to_string(),
        StepId::new("report.publish"),
        BTreeMap::new(),
        &[PathBuf::from(path)],
        &RedactionSet::default(),
    )
    .unwrap();
    let imported =
        HandoffImporter::import(&policy, &output, &identity, &plan(temp.path())).unwrap();
    assert_eq!(imported.bytes(path).unwrap(), bytes);
    fs::write(output.join(path), b"tampered").unwrap();
    assert!(HandoffImporter::import(&policy, &output, &identity, &plan(temp.path())).is_err());
    fs::write(
        source.join("results/sonar/sonar.scan/SONAR_TOKEN"),
        b"secret",
    )
    .unwrap();
    assert!(
        HandoffExporter::export(
            &policy,
            &source,
            &temp.path().join("exports/forbidden-sonar"),
            &identity,
            1,
            uuid::Uuid::new_v4().to_string(),
            StepId::new("report.publish"),
            BTreeMap::new(),
            &[PathBuf::from("results/sonar/sonar.scan/SONAR_TOKEN")],
            &RedactionSet::default()
        )
        .is_err()
    );
}

#[test]
fn syntax_handoff_transfers_only_frozen_input_and_results_with_hash_checks() {
    let (temp, policy, source, identity) = setup();
    fs::create_dir_all(source.join("inputs")).unwrap();
    fs::create_dir_all(source.join("results/tests/syntax/attempt-1")).unwrap();
    fs::write(source.join("inputs/syntax-exceptions.txt"), "known\n").unwrap();
    fs::write(source.join("inputs/other.txt"), "private").unwrap();
    fs::write(
        source.join("results/tests/syntax/attempt-1/junit.xml"),
        "<testsuite/>",
    )
    .unwrap();
    let output = temp.path().join("exports/syntax-handoff");
    let paths = [
        PathBuf::from("inputs/syntax-exceptions.txt"),
        PathBuf::from("results/tests/syntax/attempt-1/junit.xml"),
    ];
    HandoffExporter::export(
        &policy,
        &source,
        &output,
        &identity,
        1,
        uuid::Uuid::new_v4().to_string(),
        StepId::new("report.publish"),
        BTreeMap::new(),
        &paths,
        &RedactionSet::default(),
    )
    .unwrap();
    let imported =
        HandoffImporter::import(&policy, &output, &identity, &plan(temp.path())).unwrap();
    assert_eq!(
        imported.bytes("inputs/syntax-exceptions.txt").unwrap(),
        b"known\n"
    );
    fs::write(output.join("inputs/syntax-exceptions.txt"), "changed").unwrap();
    assert!(HandoffImporter::import(&policy, &output, &identity, &plan(temp.path())).is_err());
    assert!(
        HandoffExporter::export(
            &policy,
            &source,
            &temp.path().join("exports/forbidden"),
            &identity,
            1,
            uuid::Uuid::new_v4().to_string(),
            StepId::new("report.publish"),
            BTreeMap::new(),
            &[PathBuf::from("inputs/other.txt")],
            &RedactionSet::default()
        )
        .is_err()
    );
}

#[test]
fn handoff_preserves_original_docker_image_id() {
    let (temp, policy, source, identity) = setup();
    fs::write(source.join("run.json"), r#"{"docker_identity":{"context":"receiver","endpoint":"tcp://receiver:2376","image_id":"sha256:original"}}"#).unwrap();
    let output = temp.path().join("exports/docker-handoff");
    let manifest = HandoffExporter::export(
        &policy,
        &source,
        &output,
        &identity,
        1,
        uuid::Uuid::new_v4().to_string(),
        StepId::new("report.publish"),
        BTreeMap::new(),
        &[],
        &RedactionSet::default(),
    )
    .unwrap();
    assert_eq!(manifest.docker_image_id.as_deref(), Some("sha256:original"));
    let imported =
        HandoffImporter::import(&policy, &output, &identity, &plan(temp.path())).unwrap();
    assert_eq!(
        imported.manifest().docker_image_id.as_deref(),
        Some("sha256:original")
    );
}

#[test]
fn handoff_round_trips_exact_whitelist_without_database_archive_or_secret() {
    let (temp, policy, source, identity) = setup();
    let plan = plan(temp.path());
    let output = temp.path().join("exports/handoff-1");
    let redactions = RedactionSet::from_secrets([SecretString::new("secret-value")]);
    HandoffExporter::export(
        &policy,
        &source,
        &output,
        &identity,
        1,
        uuid::Uuid::new_v4().to_string(),
        StepId::new("report.publish"),
        BTreeMap::from([(StepId::new("v8.prepare"), StepState::Succeeded)]),
        &[PathBuf::from(
            "results/publications/report.publish/report.html",
        )],
        &redactions,
    )
    .unwrap();

    let manifest = fs::read_to_string(output.join("handoff.json")).unwrap();
    for forbidden in ["1Cv8.1CD", "prepared.dt", "secret-value", ".zip", ".cf"] {
        assert!(!manifest.contains(forbidden));
    }
    let imported = HandoffImporter::import(&policy, &output, &identity, &plan).unwrap();
    fs::write(
        output.join("results/publications/report.publish/report.html"),
        "swapped-after-import",
    )
    .unwrap();
    assert_eq!(
        imported
            .bytes("results/publications/report.publish/report.html")
            .unwrap(),
        b"<html>report</html>"
    );
    assert_eq!(imported.paths().count(), 4);
}

#[cfg(windows)]
#[test]
fn exporter_rejects_reparse_final_file() {
    use std::os::windows::fs::symlink_file;

    let (temp, policy, source, identity) = setup();
    let report = source.join("results/publications/report.publish/report.html");
    let outside = temp.path().join("outside-report.html");
    fs::write(&outside, "outside").unwrap();
    fs::remove_file(&report).unwrap();
    if symlink_file(&outside, &report).is_err() {
        return;
    }
    let output = temp.path().join("exports/handoff-reparse");
    assert!(
        HandoffExporter::export(
            &policy,
            &source,
            &output,
            &identity,
            1,
            uuid::Uuid::new_v4().to_string(),
            StepId::new("report.publish"),
            BTreeMap::new(),
            &[PathBuf::from(
                "results/publications/report.publish/report.html",
            )],
            &RedactionSet::default(),
        )
        .is_err()
    );
    fs::remove_file(report).unwrap();
}

#[test]
fn importer_rejects_tampered_foreign_unknown_and_unexpected_handoff() {
    let (temp, policy, source, identity) = setup();
    let plan = plan(temp.path());
    let output = temp.path().join("exports/handoff-1");
    HandoffExporter::export(
        &policy,
        &source,
        &output,
        &identity,
        1,
        uuid::Uuid::new_v4().to_string(),
        StepId::new("report.publish"),
        BTreeMap::new(),
        &[PathBuf::from(
            "results/publications/report.publish/report.html",
        )],
        &RedactionSet::default(),
    )
    .unwrap();

    let report = output.join("results/publications/report.publish/report.html");
    let original_report = fs::read(&report).unwrap();
    fs::write(&report, "tampered").unwrap();
    assert!(HandoffImporter::import(&policy, &output, &identity, &plan).is_err());
    fs::write(&report, original_report).unwrap();

    let mut foreign = identity.clone();
    foreign.commit_sha = "f".repeat(40);
    assert!(HandoffImporter::import(&policy, &output, &foreign, &plan).is_err());

    let manifest_path = output.join("handoff.json");
    let original_manifest = fs::read(&manifest_path).unwrap();
    let mut manifest: serde_json::Value = serde_json::from_slice(&original_manifest).unwrap();
    manifest["version"] = serde_json::json!(2);
    fs::write(&manifest_path, serde_json::to_vec(&manifest).unwrap()).unwrap();
    assert!(HandoffImporter::import(&policy, &output, &identity, &plan).is_err());
    fs::write(&manifest_path, original_manifest).unwrap();

    fs::write(output.join("unexpected.txt"), "unexpected").unwrap();
    assert!(HandoffImporter::import(&policy, &output, &identity, &plan).is_err());
}

#[test]
fn exporter_rejects_forbidden_secret_and_protocol_caps_cannot_be_raised() {
    let (temp, policy, source, identity) = setup();
    fs::write(
        source.join("results/publications/report.publish/report.html"),
        "secret-value",
    )
    .unwrap();
    let output = temp.path().join("exports/handoff-secret");
    assert!(
        HandoffExporter::export(
            &policy,
            &source,
            &output,
            &identity,
            1,
            uuid::Uuid::new_v4().to_string(),
            StepId::new("report.publish"),
            BTreeMap::new(),
            &[PathBuf::from(
                "results/publications/report.publish/report.html",
            )],
            &RedactionSet::from_secrets([SecretString::new("secret-value")]),
        )
        .is_err()
    );
    assert!(!output.exists());

    let mut raised = policy.clone();
    raised.max_handoff_bytes = ContinuationPolicy::PROTOCOL_MAX_HANDOFF_BYTES + 1;
    assert!(raised.validate().is_err());
    raised = policy;
    raised.max_handoff_files = ContinuationPolicy::PROTOCOL_MAX_HANDOFF_FILES + 1;
    assert!(raised.validate().is_err());
}

#[test]
fn cfe_binary_is_excluded_even_under_a_portable_path() {
    let (temp, policy, source, identity) = setup();
    let relative = PathBuf::from("results/publications/report.publish/extension.cfe");
    fs::write(source.join(&relative), b"extension").unwrap();
    let output = temp.path().join("exports/handoff-cfe");
    assert!(
        HandoffExporter::export(
            &policy,
            &source,
            &output,
            &identity,
            1,
            uuid::Uuid::new_v4().to_string(),
            StepId::new("report.publish"),
            BTreeMap::new(),
            &[relative],
            &RedactionSet::default(),
        )
        .is_err()
    );
}

#[test]
fn handoff_generation_nonce_is_claimed_exactly_once() {
    let (temp, policy, source, identity) = setup();
    let plan = plan(temp.path());
    let generation_root = temp.path().join("generation");
    fs::create_dir(&generation_root).unwrap();
    let ready = GenerationStore::initialize(&generation_root).unwrap();
    let generations = GenerationStore::open(&generation_root).unwrap();
    let output = temp.path().join("exports/handoff-generation");
    HandoffExporter::export(
        &policy,
        &source,
        &output,
        &identity,
        ready.generation,
        ready.nonce,
        StepId::new("report.publish"),
        BTreeMap::new(),
        &[],
        &RedactionSet::default(),
    )
    .unwrap();

    assert!(
        HandoffImporter::import_and_claim(
            &policy,
            &output,
            &identity,
            &plan,
            &generations,
            Duration::from_secs(30),
        )
        .is_ok()
    );
    assert!(
        HandoffImporter::import_and_claim(
            &policy,
            &output,
            &identity,
            &plan,
            &generations,
            Duration::from_secs(30),
        )
        .is_err()
    );
}
