use std::{collections::BTreeMap, fs, path::Path};
use v8_ci::config::{
    EnvError, EnvSource, HostPolicy, Selection, StepKind, load_config, resolve_config,
};

#[derive(Clone)]
struct Environment(BTreeMap<String, String>);
impl EnvSource for Environment {
    fn get(&self, name: &str) -> Result<Option<String>, EnvError> {
        Ok(self.0.get(name).cloned())
    }
    fn clone_box(&self) -> Box<dyn EnvSource> {
        Box::new(self.clone())
    }
}

fn load(
    root: &Path,
    sonar: &str,
    allowed: bool,
) -> Result<v8_ci::config::ResolvedConfig, v8_ci::config::ConfigError> {
    fs::write(
        root.join("sonar-project.properties"),
        "sonar.projectKey=example\n",
    )
    .unwrap();
    fs::write(root.join("v8ci.yaml"), format!("version: 2\nexecutor: {{type: local}}\ninfobase: {{type: file}}\ndefault_pipeline: scan\npipelines:\n  scan: [sonar.scan]\n{sonar}\n")).unwrap();
    let env = Environment(BTreeMap::from([(
        "SONAR_TOKEN".into(),
        "private-analysis-token".into(),
    )]));
    let mut policy = HostPolicy::deny_all();
    policy.mount_roots.push(root.to_path_buf());
    if allowed {
        policy.allowed_env.insert("SONAR_TOKEN".into());
    }
    resolve_config(
        load_config(&root.join("v8ci.yaml"), &env)?,
        Selection::default(),
        &policy,
    )
}

const SONAR: &str = "sonar:\n  server_url: http://192.0.2.59:9000\n  scanner:\n    image: sonarsource/sonar-scanner-cli@sha256:47956b669bf486bdad919e1cbd0533223515aa0b6d1d31763e5a3754942df6d7";

#[test]
fn selected_sonar_stage_accepts_another_valid_default_pipeline() {
    let root = tempfile::tempdir().unwrap();
    fs::write(
        root.path().join("sonar-project.properties"),
        "sonar.projectKey=test\n",
    )
    .unwrap();
    fs::write(root.path().join("v8ci.yaml"), format!("version: 2\ndefault_pipeline: ci-local\npipelines:\n  ci-local: [v8.prepare, sonar.scan, v8.cleanup]\n  ci-linux: [v8.prepare, sonar.scan, v8.cleanup]\n{SONAR}\n")).unwrap();
    let env = Environment(BTreeMap::from([(
        "SONAR_TOKEN".into(),
        "private-token".into(),
    )]));
    let raw = load_config(&root.path().join("v8ci.yaml"), &env).unwrap();
    let request = Selection {
        profile: None,
        pipeline: Some("ci-linux".into()),
    };
    let structure = v8_ci::config::validate_structure(&raw, &request).unwrap();
    let catalog = v8_ci::planner::Planner::catalog(&structure).unwrap();
    let selected = v8_ci::domain::StageSelection {
        ids: [v8_ci::domain::StepId::new("sonar.scan")]
            .into_iter()
            .collect(),
    };
    let mut policy = HostPolicy::deny_all();
    policy.allowed_env.insert("SONAR_TOKEN".into());
    let config =
        v8_ci::config::resolve_config_for_selection(raw, request, &catalog, &selected, &policy)
            .unwrap();
    assert!(!config.requires_runner());
    v8_ci::config::validate_static(&config).unwrap();
    let plan = v8_ci::planner::Planner::build(&config, "ci-linux").unwrap();
    assert_eq!(plan.nodes().len(), 1);
    assert_eq!(plan.nodes()[0].id().as_str(), "sonar.scan");
}

#[test]
fn sonar_only_pipeline_requires_neither_infobase_nor_runner_even_with_another_pipeline() {
    let root = tempfile::tempdir().unwrap();
    fs::write(
        root.path().join("sonar-project.properties"),
        "sonar.projectKey=test\n",
    )
    .unwrap();
    fs::write(root.path().join("v8ci.yaml"),format!("version: 2\ndefault_pipeline: scan\npipelines:\n  scan: [sonar.scan]\n  build: [v8.prepare, v8.cleanup]\n{SONAR}\n")).unwrap();
    let env = Environment(BTreeMap::from([(
        "SONAR_TOKEN".into(),
        "private-token".into(),
    )]));
    let mut policy = HostPolicy::deny_all();
    policy.allowed_env.insert("SONAR_TOKEN".into());
    let config = resolve_config(
        load_config(&root.path().join("v8ci.yaml"), &env).unwrap(),
        Selection::default(),
        &policy,
    )
    .unwrap();
    assert!(!config.requires_runner());
    v8_ci::config::validate_static(&config).unwrap();
    let plan = v8_ci::planner::Planner::build(&config, "scan").unwrap();
    assert_eq!(plan.nodes().len(), 1);
    assert_eq!(plan.nodes()[0].id().as_str(), "sonar.scan");
}

#[test]
fn sonar_defaults_keep_project_settings_in_properties_and_redact_token() {
    let temp = tempfile::tempdir().unwrap();
    let config = load(temp.path(), SONAR, true).unwrap();
    let sonar = config.sonar.as_ref().unwrap();
    assert_eq!(
        sonar.properties_file,
        temp.path().join("sonar-project.properties")
    );
    assert_eq!(sonar.token_env, "SONAR_TOKEN");
    assert_eq!(sonar.scanner.timeout.as_secs(), 600);
    assert_eq!(sonar.scanner.transport, v8_ci::config::SonarTransport::Auto);
    assert!(!format!("{config:?}").contains("private-analysis-token"));
    assert_eq!(
        StepKind::from_identity("sonar.scan").unwrap().identity(),
        "sonar.scan"
    );
}

#[test]
fn sonar_stage_requires_its_configuration() {
    let temp = tempfile::tempdir().unwrap();
    assert!(load(temp.path(), "", true).is_err());
}

#[test]
fn sonar_token_must_be_permitted_by_policy() {
    let temp = tempfile::tempdir().unwrap();
    let error = load(temp.path(), SONAR, false).unwrap_err().to_string();
    assert!(error.contains("SONAR_TOKEN"), "{error}");
    assert!(!error.contains("private-analysis-token"));
}

#[test]
fn sonar_accepts_tagged_images_and_rejects_malformed_digest_or_credential_url() {
    let temp = tempfile::tempdir().unwrap();
    let pinned = "sonarsource/sonar-scanner-cli@sha256:47956b669bf486bdad919e1cbd0533223515aa0b6d1d31763e5a3754942df6d7";
    for image in [
        "sonarsource/sonar-scanner-cli:latest",
        "registry.example:5000/tools/custom:ci",
        "[2001:db8::1]:5000/tools/custom:ci",
        "custom-scanner",
    ] {
        let config = SONAR.replace(pinned, &format!("'{image}'"));
        assert!(load(temp.path(), &config, true).is_ok(), "{image}");
    }
    for image in ["scanner@sha256:123", "--help", "scanner latest"] {
        assert!(load(temp.path(), &SONAR.replace(pinned, image), true).is_err(), "{image}");
    }
    assert!(
        load(
            temp.path(),
            &SONAR.replace("http://192.0.2.59", "http://user:pass@192.0.2.59"),
            true
        )
        .is_err()
    );
}

#[test]
fn sonar_snapshot_keeps_only_the_secret_reference() {
    let temp = tempfile::tempdir().unwrap();
    load(temp.path(), SONAR, true).unwrap();
    let env = Environment(BTreeMap::from([(
        "SONAR_TOKEN".into(),
        "private-analysis-token".into(),
    )]));
    let raw = load_config(&temp.path().join("v8ci.yaml"), &env).unwrap();
    let snapshot = raw.canonical_snapshot(&Selection::default()).unwrap();
    let encoded = serde_json::to_string(&snapshot).unwrap();
    assert!(encoded.contains("SONAR_TOKEN"));
    assert!(!encoded.contains("private-analysis-token"));
    assert!(
        snapshot
            .secret_refs
            .iter()
            .any(|item| item.env_name() == "SONAR_TOKEN")
    );
}

#[test]
fn sonar_remote_mapping_is_authorized_in_daemon_path_namespace() {
    use v8_ci::config::{SonarMountGrant, sonar_mount_permitted};
    let grants = vec![SonarMountGrant {
        endpoint: "ssh://root@192.0.2.59".into(),
        root: "/srv/checkouts".into(),
    }];
    assert!(sonar_mount_permitted(
        &grants,
        "ssh://root@192.0.2.59",
        "/srv/checkouts/project"
    ));
    assert!(!sonar_mount_permitted(
        &grants,
        "ssh://other",
        "/srv/checkouts/project"
    ));
    assert!(!sonar_mount_permitted(
        &grants,
        "ssh://root@192.0.2.59",
        "/srv/checkouts-other/project"
    ));
    assert!(!sonar_mount_permitted(
        &grants,
        "ssh://root@192.0.2.59",
        "/srv/checkouts/../database"
    ));
}
