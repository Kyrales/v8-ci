use async_trait::async_trait;
use camino::Utf8Path;
use semver::Version;
use std::collections::{BTreeMap, BTreeSet};
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex};
use tokio_util::sync::CancellationToken;
use url::Url;
use v8_ci::config::{
    load_config, parse_seed, resolve_config, validate_runtime, validate_static, ConfigError,
    DbmsKind, DockerExecutorConfig, EnvSource, ExecutorConfig, HostPolicy, InfobaseConfig,
    InfobaseSource, PublishMode, RuntimeProbe, RuntimeVersion, SecretString, SeedScope, Selection,
    ServerInfobaseConfig, StepKind, StepSpec,
};

#[derive(Clone, Default)]
struct TestEnv {
    values: BTreeMap<String, String>,
    reads: Arc<Mutex<Vec<String>>>,
}

impl TestEnv {
    fn new(values: &[(&str, &str)]) -> Self {
        Self {
            values: values
                .iter()
                .map(|(name, value)| ((*name).to_owned(), (*value).to_owned()))
                .collect(),
            reads: Arc::default(),
        }
    }

    fn reads(&self) -> Vec<String> {
        self.reads.lock().expect("read trace lock").clone()
    }
}

impl EnvSource for TestEnv {
    fn get(&self, name: &str) -> Option<String> {
        self.reads
            .lock()
            .expect("read trace lock")
            .push(name.to_owned());
        self.values.get(name).cloned()
    }

    fn clone_box(&self) -> Box<dyn EnvSource> {
        Box::new(self.clone())
    }
}

fn fixture(name: &str) -> PathBuf {
    Path::new(env!("CARGO_MANIFEST_DIR"))
        .join("tests/fixtures/config")
        .join(name)
}

fn env_for_fixtures() -> TestEnv {
    TestEnv::new(&[
        (
            "FILE_SEED",
            fixture("base.1CD").to_str().expect("utf-8 path"),
        ),
        ("FILE_PASSWORD", "file-secret"),
        ("V8_CI_IMAGE", "registry.example/v8-ci@sha256:1234"),
        (
            "SERVER_SEED",
            fixture("base.dt").to_str().expect("utf-8 path"),
        ),
        ("SERVER_PASSWORD_1C", "one-secret"),
        ("SERVER_PASSWORD_PG", "db-secret"),
        ("CLUSTER_PASSWORD_1C", "cluster-secret"),
        ("GITFLIC_TOKEN", "gitflic-secret"),
        ("TELEGRAM_TOKEN", "telegram-secret"),
    ])
}

fn allowed_names() -> BTreeSet<String> {
    [
        "FILE_SEED",
        "FILE_PASSWORD",
        "V8_CI_IMAGE",
        "SERVER_SEED",
        "SERVER_PASSWORD_1C",
        "SERVER_PASSWORD_PG",
        "CLUSTER_PASSWORD_1C",
        "GITFLIC_TOKEN",
        "TELEGRAM_TOKEN",
    ]
    .into_iter()
    .map(str::to_owned)
    .collect()
}

fn trusted_origins() -> BTreeSet<Url> {
    [
        "https://allure.example",
        "https://gitflic.example",
        "https://api.telegram.example",
    ]
    .into_iter()
    .map(|value| Url::parse(value).expect("valid test origin"))
    .collect()
}

fn policy() -> HostPolicy {
    HostPolicy {
        allowed_env: allowed_names(),
        mount_roots: vec![fixture("")],
        trusted_endpoint_origins: trusted_origins(),
        trusted_pipeline: true,
        approved_shared_lock_roots: BTreeSet::new(),
    }
}

fn resolved(name: &str) -> v8_ci::config::ResolvedConfig {
    let env = env_for_fixtures();
    let raw = load_config(&fixture(name), &env).expect("fixture loads");
    resolve_config(raw, Selection::default(), &policy()).expect("fixture resolves")
}

#[test]
fn resolves_short_and_extended_steps_and_redacts_secrets() {
    let cfg = resolved("server.yaml");
    let steps = &cfg.pipeline("ci").expect("ci pipeline").steps;
    assert!(matches!(
        steps[0],
        StepSpec::BuiltIn {
            step: StepKind::Prepare,
            timeout: None,
            retry: 0
        }
    ));
    assert!(matches!(
        steps[1],
        StepSpec::BuiltIn {
            step: StepKind::Yaxunit,
            timeout: Some(duration),
            retry: 1
        } if duration.as_secs() == 1_200
    ));
    let debug = format!("{cfg:?}");
    assert!(!debug.contains("one-secret"));
    assert!(!debug.contains("db-secret"));
    assert_eq!(format!("{}", SecretString::new("hidden")), "[REDACTED]");

    let env = TestEnv::default();
    let raw = load_config(&fixture("literal-secret.yaml"), &env).expect("load fixture");
    assert!(!format!("{raw:?}").contains("literal-password"));
}

#[test]
fn raw_yaml_round_trips_every_dto_group() {
    let env = env_for_fixtures();
    let raw = load_config(&fixture("integrations.yaml"), &env).expect("load fixture");
    let yaml = serde_yaml::to_string(&raw).expect("serialize raw config");
    let first: serde_yaml::Value = serde_yaml::from_str(&yaml).expect("serialized yaml");
    let decoded: v8_ci::config::RawConfig =
        serde_yaml::from_str(&yaml).expect("deserialize raw config");
    let encoded = serde_yaml::to_string(&decoded).expect("re-serialize raw config");
    let reparsed: serde_yaml::Value = serde_yaml::from_str(&encoded).expect("round-trip yaml");
    assert_eq!(first, reparsed);
    let cfg = resolve_config(raw, Selection::default(), &policy()).expect("resolve fixture");
    assert!(matches!(cfg.executor, ExecutorConfig::Docker(_)));
    assert!(matches!(cfg.infobase, InfobaseConfig::File(_)));
    assert_eq!(cfg.prepare.after.len(), 1);
    assert!(cfg.allure.is_some());
    assert!(cfg.gitflic.is_some());
    assert!(cfg.telegram.is_some());
}

#[test]
fn file_server_image_and_integration_fixtures_resolve() {
    let file = resolved("minimal-file.yaml");
    assert!(matches!(
        file.infobase,
        InfobaseConfig::File(ref config)
            if matches!(config.seed, InfobaseSource::File1Cd(_))
    ));

    let server = resolved("server.yaml");
    assert!(matches!(
        server.infobase,
        InfobaseConfig::Server(ref config)
            if config.dbms.kind == DbmsKind::Postgresql
                && config.databases.prepare == "sppr_ci_prepare"
    ));

    let image = resolved("image.yaml");
    assert!(matches!(
        image.infobase,
        InfobaseConfig::File(ref config)
            if matches!(config.seed, InfobaseSource::DumpDt(ref seed)
                if seed.scope() == SeedScope::Image)
    ));

    let integrations = resolved("integrations.yaml");
    assert_eq!(
        integrations.allure.expect("allure").publish_mode,
        PublishMode::Disabled
    );
    assert_eq!(
        integrations.gitflic.expect("gitflic").publish_mode,
        PublishMode::Disabled
    );
    assert_eq!(
        integrations.telegram.expect("telegram").publish_mode,
        PublishMode::Disabled
    );
}

#[test]
fn interpolation_is_full_form_policy_gated_and_lazy() {
    let env = env_for_fixtures();
    let raw = load_config(&fixture("minimal-file.yaml"), &env).expect("load fixture");
    let error = resolve_config(raw, Selection::default(), &HostPolicy::deny_all())
        .expect_err("environment must be denied");
    assert!(matches!(error, ConfigError::EnvNotAllowed { ref name } if name == "FILE_SEED"));
    assert!(
        env.reads().is_empty(),
        "denied environment must not be read"
    );

    let partial = TestEnv::new(&[(
        "FILE_SEED",
        fixture("base.1CD").to_str().expect("utf-8 path"),
    )]);
    let raw = load_config(&fixture("minimal-file.yaml"), &partial).expect("load fixture");
    let error = resolve_config(raw, Selection::default(), &policy())
        .expect_err("missing password must be reported");
    assert!(matches!(error, ConfigError::MissingEnv { ref name } if name == "FILE_PASSWORD"));

    let raw = load_config(&fixture("invalid-interpolation.yaml"), &env).expect("load fixture");
    assert!(matches!(
        resolve_config(raw, Selection::default(), &policy()),
        Err(ConfigError::InvalidInterpolation { .. })
    ));
}

#[test]
fn repository_mount_must_be_allowed_by_host_policy() {
    let env = env_for_fixtures();
    let raw = load_config(&fixture("mount.yaml"), &env).expect("load fixture");
    let error = resolve_config(raw, Selection::default(), &policy())
        .expect_err("mount outside allowed root must fail");
    assert!(matches!(error, ConfigError::MountDenied { .. }));
}

#[test]
fn accepts_only_absolute_image_seed_and_rejects_it_for_local_executor() {
    assert_eq!(
        parse_seed("image:/opt/seeds/base.dt")
            .expect("absolute image seed")
            .scope(),
        SeedScope::Image
    );
    assert!(matches!(
        parse_seed("image:relative/base.dt"),
        Err(ConfigError::InvalidImagePath { .. })
    ));

    let env = TestEnv::default();
    let raw = load_config(&fixture("image-local.yaml"), &env).expect("load fixture");
    assert!(matches!(
        resolve_config(raw, Selection::default(), &HostPolicy::deny_all()),
        Err(ConfigError::ImageSeedWithLocalExecutor)
    ));

    let raw = load_config(&fixture("image-epf-local.yaml"), &env).expect("load fixture");
    assert!(matches!(
        resolve_config(raw, Selection::default(), &HostPolicy::deny_all()),
        Err(ConfigError::ImageSeedWithLocalExecutor)
    ));
}

#[test]
fn rejects_live_publication_without_trusted_origin_or_pipeline() {
    let env = env_for_fixtures();
    let raw = load_config(&fixture("live.yaml"), &env).expect("load fixture");
    let mut untrusted_pipeline = policy();
    untrusted_pipeline.trusted_pipeline = false;
    assert!(matches!(
        resolve_config(raw, Selection::default(), &untrusted_pipeline),
        Err(ConfigError::UntrustedPublication { .. })
    ));

    let raw = load_config(&fixture("live.yaml"), &env).expect("reload fixture");
    let mut untrusted_origin = policy();
    untrusted_origin.trusted_endpoint_origins.clear();
    assert!(matches!(
        resolve_config(raw, Selection::default(), &untrusted_origin),
        Err(ConfigError::UntrustedPublication { .. })
    ));
}

#[test]
fn named_schema_and_policy_errors_are_preserved() {
    let env = env_for_fixtures();
    let cases = [
        ("invalid-retry.yaml", "retry"),
        ("unknown-step.yaml", "step"),
        ("overlapping-targets.yaml", "target"),
        ("unknown-default.yaml", "default"),
        ("server-1cd.yaml", "server-seed"),
        ("shared-lock.yaml", "lock"),
    ];
    for (fixture_name, expected) in cases {
        let raw = load_config(&fixture(fixture_name), &env).expect("load error fixture");
        let error = resolve_config(raw, Selection::default(), &policy())
            .expect_err("fixture must be rejected");
        let matched = matches!(
            (expected, error),
            ("retry", ConfigError::InvalidRetry { .. })
                | ("step", ConfigError::UnknownStep { .. })
                | ("target", ConfigError::OverlappingDockerTarget { .. })
                | ("default", ConfigError::UnknownDefaultPipeline { .. })
                | ("server-seed", ConfigError::ServerSeedMustBeDump)
                | ("lock", ConfigError::UnapprovedSharedLockRoot { .. })
        );
        assert!(matched, "unexpected error for {fixture_name}");
    }
}

#[derive(Clone, Debug, PartialEq, Eq)]
enum ProbeCall {
    Version,
    ServerRef(String),
    ImagePath(String),
}

#[derive(Default)]
struct FakeProbe {
    calls: Mutex<Vec<ProbeCall>>,
}

impl FakeProbe {
    fn calls(&self) -> Vec<ProbeCall> {
        self.calls.lock().expect("probe trace lock").clone()
    }
}

#[async_trait]
impl RuntimeProbe for FakeProbe {
    async fn runner_version(
        &self,
        _executor: &ExecutorConfig,
        _cancellation: CancellationToken,
    ) -> Result<RuntimeVersion, ConfigError> {
        self.calls
            .lock()
            .expect("probe trace lock")
            .push(ProbeCall::Version);
        Ok(RuntimeVersion {
            name: "v8-runner".to_owned(),
            version: Version::new(0, 5, 5),
        })
    }

    async fn server_ref_exists(
        &self,
        _config: &ServerInfobaseConfig,
        reference: &str,
        _cancellation: CancellationToken,
    ) -> Result<bool, ConfigError> {
        self.calls
            .lock()
            .expect("probe trace lock")
            .push(ProbeCall::ServerRef(reference.to_owned()));
        Ok(true)
    }

    async fn image_path_exists(
        &self,
        _executor: &DockerExecutorConfig,
        path: &Utf8Path,
        _cancellation: CancellationToken,
    ) -> Result<bool, ConfigError> {
        self.calls
            .lock()
            .expect("probe trace lock")
            .push(ProbeCall::ImagePath(path.as_str().to_owned()));
        Ok(true)
    }
}

#[test]
fn static_validation_has_no_runtime_side_effects_and_checks_graph_inputs() {
    let probe = FakeProbe::default();
    validate_static(&resolved("integrations.yaml")).expect("valid static config");
    assert!(probe.calls().is_empty());

    let cfg = resolved("missing-prepare.yaml");
    assert!(matches!(
        validate_static(&cfg),
        Err(ConfigError::InvalidGraphInput { .. })
    ));
}

#[tokio::test]
async fn runtime_probe_contract_covers_version_server_refs_and_image_paths() {
    let server_probe = FakeProbe::default();
    validate_runtime(
        &resolved("server.yaml"),
        &server_probe,
        CancellationToken::new(),
    )
    .await
    .expect("server runtime validates");
    assert_eq!(
        server_probe.calls(),
        vec![
            ProbeCall::Version,
            ProbeCall::ServerRef("sppr_ci_prepare".to_owned()),
            ProbeCall::ServerRef("sppr_ci_yaxunit".to_owned()),
            ProbeCall::ServerRef("sppr_ci_va".to_owned()),
        ]
    );

    let image_probe = FakeProbe::default();
    validate_runtime(
        &resolved("image.yaml"),
        &image_probe,
        CancellationToken::new(),
    )
    .await
    .expect("image runtime validates");
    assert_eq!(
        image_probe.calls(),
        vec![
            ProbeCall::Version,
            ProbeCall::ImagePath("/opt/seeds/base.dt".to_owned()),
            ProbeCall::ImagePath("/opt/tools/close.epf".to_owned()),
        ]
    );
}

#[tokio::test]
async fn runtime_validation_honors_pre_cancelled_token() {
    let probe = FakeProbe::default();
    let cancellation = CancellationToken::new();
    cancellation.cancel();
    assert!(matches!(
        validate_runtime(&resolved("minimal-file.yaml"), &probe, cancellation).await,
        Err(ConfigError::Cancelled)
    ));
    assert!(probe.calls().is_empty());
}
