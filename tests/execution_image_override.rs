use clap::Parser;
use v8_ci::{
    cli::Cli,
    config::{RawConfig, RawExecutorConfig},
};

#[derive(Clone)]
struct EmptyEnvironment;
impl v8_ci::config::EnvSource for EmptyEnvironment {
    fn get(&self, _: &str) -> Result<Option<String>, v8_ci::config::EnvError> {
        Ok(None)
    }
    fn clone_box(&self) -> Box<dyn v8_ci::config::EnvSource> {
        Box::new(self.clone())
    }
}

#[test]
fn execution_image_override_changes_docker_only_without_rewriting_source() {
    let source = "version: 2\nexecutor: {type: docker, image: 'old:tag'}\nprofiles:\n  native: {executor: {type: local}}\n  other: {executor: {type: docker, image: 'other:tag'}}\npipelines: {ci: []}\n";
    let mut raw: RawConfig = serde_yaml::from_str(source).unwrap();
    raw.override_execution_image(Some("local/new:tag")).unwrap();
    let RawConfig::V2(value) = raw else { panic!() };
    assert!(
        matches!(value.executor,Some(RawExecutorConfig::Docker{image,..}) if image=="local/new:tag")
    );
    assert!(matches!(
        value.profiles["native"].executor,
        Some(RawExecutorConfig::Local { .. })
    ));
    assert!(
        matches!(&value.profiles["other"].executor,Some(RawExecutorConfig::Docker{image,..}) if image=="local/new:tag")
    );
    assert!(source.contains("old:tag"));
}

#[test]
fn cli_accepts_explicit_image_and_invalid_reference_is_rejected() {
    let cli = Cli::try_parse_from(["v8-ci", "run", "--execution-image", "local/new:tag"]).unwrap();
    assert_eq!(cli.execution_image.as_deref(), Some("local/new:tag"));
    let plan = Cli::try_parse_from([
        "v8-ci",
        "--config",
        "v8ci.yaml",
        "--gui-events",
        "--gui-control",
        "plan",
        "ci",
        "--profile",
        "file",
        "--execution-image",
        "local/new:tag",
    ])
    .unwrap();
    assert_eq!(plan.execution_image.as_deref(), Some("local/new:tag"));
    let mut raw: RawConfig = serde_yaml::from_str("version: 2\npipelines: {ci: []}\n").unwrap();
    assert!(
        raw.override_execution_image(Some("bad image;command"))
            .is_err()
    );
}

#[test]
fn execution_image_override_preserves_scanner_and_freezes_selected_snapshot() {
    let source = "version: 2\nexecutor: {type: docker, image: 'old:tag'}\nsonar:\n  server_url: http://localhost:9000\n  scanner: {image: 'scanner:fixed'}\npipelines: {ci: []}\n";
    let directory = tempfile::tempdir().unwrap();
    let path = directory.path().join("v8ci.yaml");
    std::fs::write(&path, source).unwrap();
    let mut raw = v8_ci::config::load_config(&path, &EmptyEnvironment).unwrap();
    raw.override_execution_image(Some("local/chosen:tag"))
        .unwrap();
    let RawConfig::V2(value) = &raw else { panic!() };
    let serialized = serde_yaml::to_string(value).unwrap();
    assert!(serialized.contains("scanner:fixed"));
    let snapshot = raw
        .canonical_snapshot(&v8_ci::config::Selection {
            profile: None,
            pipeline: Some("ci".into()),
        })
        .unwrap();
    let encoded = serde_json::to_string(&snapshot).unwrap();
    assert!(encoded.contains("local/chosen:tag"));
    assert!(!encoded.contains("old:tag"));
}

#[tokio::test]
async fn execution_image_override_is_rejected_for_continuation_and_cleanup() {
    for arguments in [
        vec!["continue", "--through", "v8.cleanup"],
        vec![
            "cleanup",
            "--run-id",
            "00000000-0000-0000-0000-000000000001",
        ],
    ] {
        let mut args = vec!["v8-ci", "--execution-image", "local/chosen:tag"];
        args.extend(arguments);
        let cli = Cli::try_parse_from(args).unwrap();
        let error = v8_ci::run_cli(cli).await.unwrap_err().to_string();
        assert!(error.contains("execution-image"), "{error}");
    }
}

#[test]
fn execution_image_override_does_not_bypass_mount_policy() {
    let directory = tempfile::tempdir().unwrap();
    let path = directory.path().join("v8ci.yaml");
    std::fs::write(&path,"version: 2\nexecutor:\n  type: docker\n  image: 'old:tag'\n  mounts: [{source: 'C:/not-approved', target: /data}]\ninfobase: {type: file, seed: 'image:/opt/onec-ci/base-ib/1Cv8.1CD'}\npipelines: {ci: [v8.prepare, v8.cleanup]}\n").unwrap();
    let mut raw = v8_ci::config::load_config(&path, &EmptyEnvironment).unwrap();
    raw.override_execution_image(Some("local/chosen:tag"))
        .unwrap();
    let error = v8_ci::config::resolve_config(
        raw,
        v8_ci::config::Selection {
            profile: None,
            pipeline: Some("ci".into()),
        },
        &v8_ci::config::HostPolicy::deny_all(),
    )
    .unwrap_err();
    assert!(error.to_string().contains("mount"), "{error}");
}
