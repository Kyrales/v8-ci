use async_trait::async_trait;
use camino::Utf8Path;
use semver::Version;
use std::collections::{BTreeMap, BTreeSet};
#[cfg(any(unix, windows))]
use std::fs;
use std::path::{Path, PathBuf};
#[cfg(windows)]
use std::process::Command;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use tokio_util::sync::CancellationToken;
use v8_ci::ci_context::{CiContext, CiProvider, ProjectIdentity, RefKind};
use v8_ci::config::{CanonicalConfigSnapshot, ResourceProvenance, SecretRef};
use v8_ci::config::{
    ConfigError, ContinuationPolicy, DbmsKind, DockerExecutorConfig, EnvError, EnvSource,
    ExecutorConfig, HostPolicy, InfobaseConfig, InfobaseSource, PublishMode, RawCredentials,
    RawDbmsConfig, RawGitFlicConfig, RawInfobaseConfig, RawTelegramConfig, RuntimeProbe,
    RuntimeVersion, SecretString, SeedScope, Selection, ServerInfobaseConfig, StepKind, StepSpec,
    load_config, parse_seed, resolve_config, resolve_config_for_segment, validate_runtime,
    validate_static,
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
    fn get(&self, name: &str) -> Result<Option<String>, EnvError> {
        self.reads
            .lock()
            .expect("read trace lock")
            .push(name.to_owned());
        Ok(self.values.get(name).cloned())
    }

    fn clone_box(&self) -> Box<dyn EnvSource> {
        Box::new(self.clone())
    }
}

#[test]
fn allure_auth_only_resolves_enabled_references_and_redacts_values() {
    let dir = tempfile::tempdir().unwrap();
    let path = dir.path().join("v8ci.yaml");
    let env = TestEnv::new(&[
        ("LOGIN", "TAdmin"),
        ("CUSTOM", "private-value"),
        ("EMPTY", " "),
    ]);
    let mut policy = HostPolicy::deny_all();
    policy
        .allowed_env
        .extend(["LOGIN".into(), "CUSTOM".into(), "EMPTY".into()]);
    for version in [1, 2] {
        let config = |auth: &str| {
            let prefix = if version == 1 {
                "allure:"
            } else {
                "report:\n  publish:\n    allure:"
            };
            let indent = if version == 1 { "  " } else { "      " };
            fs::write(&path, format!(
                "version: {version}\ninfobase: {{type: file}}\n{prefix}\n{indent}service_url: https://allure.example.org/\n{indent}project_id: main\n{indent}request_timeout: 30s\n{indent}{auth}\npipelines: {{ci: [v8.prepare, v8.test.yaxunit, report.publish]}}"
            )).unwrap();
            load_config(&path, &env)
        };
        let resolve = |auth| resolve_config(config(auth)?, Selection::default(), &policy);
        let before = env.reads();
        for auth in [
            "",
            "auth: {enabled: false}",
            "auth: {enabled: false, password: null}",
            "auth: {enabled: false, username: '${ABSENT}', password: '${MISSING}'}",
        ] {
            resolve(auth).expect("no auth reads");
        }
        assert_eq!(env.reads(), before);
        let literal = resolve("auth: {enabled: true, username: admin, password: '${CUSTOM}'}")
            .expect("literal Allure username");
        let auth = literal.allure.unwrap().auth.unwrap();
        assert_eq!(auth.username.expose_secret(), "admin");
        assert_eq!(auth.password.expose_secret(), "private-value");
        let on = "auth: {enabled: true, username: '${LOGIN}', password: '${CUSTOM}'}";
        let resolved = resolve(on).expect("valid auth");
        assert_eq!(resolved.redactions.redact("private-value"), "[REDACTED]");
        assert!(!format!("{:?}", resolved.allure).contains("private-value"));
        if version == 2 {
            let snapshot = config(on)
                .unwrap()
                .canonical_snapshot(&Selection {
                    pipeline: Some("ci".to_owned()),
                    profile: None,
                })
                .unwrap();
            assert!(
                !serde_json::to_string(&snapshot)
                    .unwrap()
                    .contains("private-value")
            );
        }
        for auth in [
            "auth: {enabled: true}",
            "auth: {enabled: true, username: admin, password: null}",
            "auth: {enabled: false, password: literal}",
            "auth: {enabled: true, username: admin, password: literal}",
            "auth: {enabled: true, username: ' ', password: '${CUSTOM}'}",
            "auth: {enabled: true, username: '${DENIED}', password: '${CUSTOM}'}",
            "auth: {enabled: true, username: '${LOGIN}', password: '${EMPTY}'}",
            "auth: {enabled: true, username: '${LOGIN}', password: '${DENIED}'}",
        ] {
            assert!(resolve(auth).is_err(), "{auth}");
        }
    }
}

fn fixture(name: &str) -> PathBuf {
    Path::new(env!("CARGO_MANIFEST_DIR"))
        .join("tests/fixtures/config")
        .join(name)
}

#[test]
fn make_cfe_options_are_scoped_to_schema_v2_step() {
    for (version, steps, valid) in [
        (
            2,
            "[{step: v8.make.cfe, extensions: [Колонтитулы], timeout: 6m}]",
            true,
        ),
        (2, "[v8.make.cfe, release.publish]", true),
        (2, "[v8.make.cf, release.publish]", true),
        (
            2,
            "[v8.make.cf, v8.make.cfe, release.publish, v8.cleanup]",
            true,
        ),
        (2, "[release.publish]", false),
        (2, "[v8.make.cf, release.publish, v8.make.cfe]", false),
        (2, "[v8.make.cfe, v8.prepare, v8.cleanup]", false),
        (2, "[{step: v8.make.cfe, extensions: []}]", false),
        (
            2,
            "[{step: v8.make.cfe, extensions: [Колонтитулы, Колонтитулы]}]",
            false,
        ),
        (2, "[{step: v8.make.cf, extensions: [Колонтитулы]}]", false),
        (1, "[v8.make.cfe]", false),
    ] {
        let yaml =
            format!("version: {version}\ninfobase: {{type: file}}\npipelines:\n  ci: {steps}\n");
        let outcome = serde_yaml::from_str(&yaml)
            .map_err(|err| err.to_string())
            .and_then(|raw| {
                resolve_config(raw, Selection::default(), &HostPolicy::deny_all())
                    .map_err(|err| err.to_string())
            })
            .and_then(|config| validate_static(&config).map_err(|err| err.to_string()));
        assert_eq!(outcome.is_ok(), valid, "{steps}: {outcome:?}");
    }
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

fn policy() -> HostPolicy {
    HostPolicy {
        sonar_mounts: Vec::new(),
        allowed_env: allowed_names(),
        mount_roots: vec![fixture("")],
        approved_shared_lock_roots: BTreeSet::new(),
        allure_recovery: None,
        continuation: ContinuationPolicy::disabled(),
    }
}

fn resolved(name: &str) -> v8_ci::config::ResolvedConfig {
    let env = env_for_fixtures();
    let raw = load_config(&fixture(name), &env).expect("fixture loads");
    resolve_config(raw, Selection::default(), &policy()).expect("fixture resolves")
}

#[test]
fn syntax_needs_examples_have_both_profiles_and_expected_graphs() {
    let env = TestEnv::new(&[
        ("V8_CI_FILE_SEED", fixture("base.1CD").to_str().unwrap()),
        ("V8_CI_SERVER_SEED", fixture("base.dt").to_str().unwrap()),
        ("V8_CI_DB_PASSWORD", "test-password"),
        ("V8_CI_TELEGRAM_TOKEN", "test-token"),
    ]);
    let mut host = HostPolicy::deny_all();
    host.allowed_env.extend(env.values.keys().cloned());
    for (name, sequential) in [("sequential", true), ("parallel", false)] {
        let path = Path::new(env!("CARGO_MANIFEST_DIR"))
            .join(format!("examples/syntax-needs/v8ci-{name}.yaml"));
        for profile in ["file", "server"] {
            let raw = load_config(&path, &env).expect("example loads");
            let config = resolve_config(
                raw,
                Selection {
                    profile: Some(profile.into()),
                    pipeline: Some("ci".into()),
                },
                &host,
            )
            .expect("example resolves");
            validate_static(&config).unwrap();
            let plan = v8_ci::planner::Planner::build(&config, "ci").unwrap();
            let prefix = plan
                .prefix_through(&v8_ci::domain::StepId::new("v8.test.va"))
                .unwrap();
            assert_eq!(
                prefix
                    .nodes
                    .iter()
                    .any(|node| node.id().as_str() == "v8.test.yaxunit"),
                sequential
            );
            assert!(
                !prefix
                    .nodes
                    .iter()
                    .any(|node| node.id().as_str() == "v8.syntax")
            );
            assert_eq!(plan.execution().max_parallel, 4);
        }
    }
}

#[test]
fn repository_example_is_valid_schema_v2() {
    let path = Path::new(env!("CARGO_MANIFEST_DIR")).join("v8ci.example.yaml");
    let seed = fixture("base.1CD");
    let env = TestEnv::new(&[
        ("V8_CI_FILE_SEED", seed.to_str().unwrap()),
        ("V8_CI_GITFLIC_TOKEN", "gitflic-secret"),
        ("V8_CI_GITFLIC_REGISTRY_TOKEN", "registry-secret"),
        ("V8_CI_TELEGRAM_CHAT_ID", "chat"),
        ("V8_CI_TELEGRAM_TOKEN", "telegram-secret"),
    ]);
    let raw = load_config(&path, &env).expect("example loads");
    let mut host = policy();
    host.allowed_env.extend([
        "V8_CI_FILE_SEED".into(),
        "V8_CI_GITFLIC_TOKEN".into(),
        "V8_CI_GITFLIC_REGISTRY_TOKEN".into(),
        "V8_CI_TELEGRAM_CHAT_ID".into(),
        "V8_CI_TELEGRAM_TOKEN".into(),
    ]);
    let config = resolve_config(
        raw,
        Selection {
            profile: Some("file".into()),
            pipeline: Some("ci-develop".into()),
        },
        &host,
    )
    .expect("example resolves");
    validate_static(&config).expect("example is statically valid");
}

#[test]
fn gitlab_context_maps_pipeline_url_and_optional_actor() {
    let mut values = BTreeMap::from([
        ("CI_SERVER_URL", "https://gitlab.kpkrs.ru"),
        ("CI_PROJECT_NAMESPACE", "otus"),
        ("CI_PROJECT_NAME", "v8_ci_gitlab"),
        (
            "CI_PROJECT_URL",
            "https://gitlab.kpkrs.ru/otus/v8_ci_gitlab",
        ),
        ("CI_PIPELINE_ID", "42"),
        ("CI_PIPELINE_IID", "7"),
        ("CI_JOB_NAME", "v8_ci"),
        ("CI_COMMIT_SHA", "0123456789abcdef"),
        ("CI_COMMIT_REF_NAME", "develop"),
        ("CI_PIPELINE_SOURCE", "push"),
        (
            "CI_PIPELINE_URL",
            "https://gitlab.kpkrs.ru/otus/v8_ci_gitlab/-/pipelines/42",
        ),
    ]);
    let context = CiContext::from_gitlab(|name| values.get(name).map(|value| (*value).to_owned()))
        .expect("GitLab context");
    values.insert("CI_JOB_NAME", "report_publish");
    let continuation =
        CiContext::from_gitlab(|name| values.get(name).map(|value| (*value).to_owned()))
            .expect("continuation context");
    assert_eq!(
        context, continuation,
        "job changes must preserve pipeline identity"
    );
    assert_eq!(context.provider, CiProvider::Gitlab);
    assert_eq!(
        context.project.as_str(),
        "https://gitlab.kpkrs.ru/otus/v8_ci_gitlab"
    );
    assert_eq!(
        context.pipeline_url.unwrap().as_str(),
        "https://gitlab.kpkrs.ru/otus/v8_ci_gitlab/-/pipelines/42"
    );
    assert_eq!(context.actor, None);
}

#[test]
fn gitlab_context_rejects_mismatched_tag_and_foreign_project_url() {
    let mut values = BTreeMap::from([
        ("CI_SERVER_URL", "https://gitlab.kpkrs.ru"),
        ("CI_PROJECT_NAMESPACE", "otus"),
        ("CI_PROJECT_NAME", "v8_ci_gitlab"),
        (
            "CI_PROJECT_URL",
            "https://gitlab.kpkrs.ru/otus/v8_ci_gitlab",
        ),
        ("CI_PIPELINE_ID", "42"),
        ("CI_COMMIT_SHA", "0123456789abcdef"),
        ("CI_COMMIT_REF_NAME", "release"),
    ]);
    values.insert("CI_COMMIT_TAG", "other");
    assert!(matches!(
        CiContext::from_gitlab(|name| values.get(name).map(|value| (*value).to_owned())),
        Err(v8_ci::ci_context::CiContextError::InvalidRefKind)
    ));
    values.insert("CI_COMMIT_TAG", "release");
    values.insert("CI_PROJECT_URL", "https://gitlab.kpkrs.ru/other/project");
    assert!(matches!(
        CiContext::from_gitlab(|name| values.get(name).map(|value| (*value).to_owned())),
        Err(v8_ci::ci_context::CiContextError::InvalidProjectIdentity)
    ));
}

#[test]
fn selected_pipeline_does_not_resolve_unused_telegram_secrets() {
    let env = TestEnv::new(&[("TELEGRAM_TOKEN", "telegram-secret")]);
    let temp = tempfile::tempdir().expect("config directory");
    let path = temp.path().join("v8ci.yaml");
    fs::write(
        &path,
        format!(
        "version: 1\ninfobase:\n  type: file\n  seed: '{}'\ntelegram:\n  api_url: https://api.telegram.org/\n  chat_id: chat\n  token: ${{TELEGRAM_TOKEN}}\n  request_timeout: 1m\npipelines:\n  ci: [v8.prepare]\n  ci-linux: [v8.prepare, notify.send]\n",
        fixture("base.1CD").display()
        ),
    )
    .expect("write config");
    let raw = load_config(&path, &env).expect("load config");

    let config = resolve_config(
        raw,
        Selection {
            profile: None,
            pipeline: Some("ci".to_owned()),
        },
        &HostPolicy::deny_all(),
    )
    .expect("unused Telegram integration must not be resolved");

    assert!(config.telegram.is_none());
    assert!(!env.reads().iter().any(|name| name == "TELEGRAM_TOKEN"));
}

#[test]
fn schema_v2_resolves_nested_providers_and_rejects_mixed_v1_v2() {
    let env = env_for_fixtures();
    let raw = load_config(&fixture("schema-v2.yaml"), &env).expect("schema v2 loads");
    let config = resolve_config(
        raw,
        Selection {
            profile: None,
            pipeline: Some("ci-develop".to_owned()),
        },
        &policy(),
    )
    .expect("schema v2 resolves");

    assert_eq!(config.version, 2);
    assert!(config.providers.report_publish.is_some());
    assert!(config.providers.release_publish.gitflic.is_some());
    assert!(config.providers.notify_send.telegram.is_some());

    let temp = tempfile::tempdir().expect("config directory");
    let mixed = temp.path().join("mixed.yaml");
    fs::write(
        &mixed,
        "version: 2\ninfobase: { type: file }\npipelines: { ci: [v8.prepare] }\ngitflic:\n  api_url: https://gitflic.example/api\n  project: group/project\n  token: legacy\n  connect_timeout: 1s\n  request_timeout: 1s\nrelease:\n  publish:\n    gitflic:\n      api_url: https://gitflic.example/api\n      project: group/project\n      token: nested\n      connect_timeout: 1s\n      request_timeout: 1s\n",
    )
    .expect("write mixed config");

    assert!(load_config(&mixed, &env).is_err());
}

#[test]
fn initial_segment_does_not_resolve_later_provider_secrets() {
    let initial_env = TestEnv::default();
    let raw = load_config(&fixture("schema-v2.yaml"), &initial_env).expect("schema v2 loads");
    resolve_config_for_segment(
        raw,
        Selection {
            profile: None,
            pipeline: Some("ci-develop".to_owned()),
        },
        &[StepKind::Prepare],
        &policy(),
    )
    .expect("initial segment must not need later provider secrets");
    assert!(
        !initial_env
            .reads()
            .iter()
            .any(|name| { matches!(name.as_str(), "GITFLIC_TOKEN" | "TELEGRAM_TOKEN") })
    );

    for (step, expected_secret) in [
        (StepKind::ReleasePublish, "GITFLIC_TOKEN"),
        (StepKind::NotifySend, "TELEGRAM_TOKEN"),
    ] {
        let env = TestEnv::default();
        let raw = load_config(&fixture("schema-v2.yaml"), &env).expect("schema v2 loads");
        assert!(
            resolve_config_for_segment(
                raw,
                Selection {
                    profile: None,
                    pipeline: Some("ci-develop".to_owned()),
                },
                &[step],
                &policy(),
            )
            .is_err(),
            "provider segment without {expected_secret} must fail"
        );
        assert!(env.reads().iter().any(|name| name == expected_secret));
    }
}

fn env_prepare_config() -> (tempfile::TempDir, PathBuf) {
    let temp = tempfile::tempdir().expect("prepare config directory");
    let path = temp.path().join("v8ci.yaml");
    fs::write(
        &path,
        "version: 2\ninfobase:\n  type: file\n  seed: ${PREPARE_SEED}\nprepare:\n  migration:\n    close_epf: ${CLOSE_EPF}\n  after:\n    - command: after-tool\n      env: [AFTER_TOKEN]\nreport:\n  publish: {}\ncleanup:\n  enabled: true\npipelines:\n  ci: [v8.prepare, v8.test.yaxunit, report.publish, v8.cleanup]\n",
    )
    .expect("write prepare config");
    (temp, path)
}

#[test]
fn post_prepare_segment_skips_prepare_inputs_and_their_environment() {
    let (_temp, path) = env_prepare_config();
    let env = TestEnv::default();
    let raw = load_config(&path, &env).expect("load prepare config");

    let config = resolve_config_for_segment(
        raw,
        Selection {
            profile: None,
            pipeline: Some("ci".into()),
        },
        &[StepKind::ReportPublish],
        &HostPolicy::deny_all(),
    )
    .expect("post-prepare resolution must skip prepare inputs");

    assert!(matches!(
        config.infobase,
        InfobaseConfig::File(ref file) if matches!(file.seed, InfobaseSource::Empty)
    ));
    assert!(config.prepare.migration.close_epf.is_none());
    assert!(config.prepare.after.is_empty());
    assert!(env.reads().is_empty());
}

#[test]
fn prepare_segment_resolves_and_validates_prepare_inputs() {
    let (_temp, path) = env_prepare_config();
    let seed = path.parent().unwrap().join("seed.1CD");
    let close_epf = path.parent().unwrap().join("close.epf");
    fs::write(&seed, b"seed").unwrap();
    fs::write(&close_epf, b"epf").unwrap();
    let env = TestEnv::new(&[
        ("PREPARE_SEED", seed.to_str().unwrap()),
        ("CLOSE_EPF", close_epf.to_str().unwrap()),
        ("AFTER_TOKEN", "secret"),
    ]);
    let mut host = HostPolicy::deny_all();
    host.allowed_env.extend(
        ["PREPARE_SEED", "CLOSE_EPF", "AFTER_TOKEN"]
            .into_iter()
            .map(str::to_owned),
    );

    let resolved = resolve_config_for_segment(
        load_config(&path, &env).unwrap(),
        Selection {
            profile: None,
            pipeline: Some("ci".into()),
        },
        &[StepKind::Prepare],
        &host,
    )
    .expect("prepare inputs resolve");
    assert!(matches!(
        resolved.infobase,
        InfobaseConfig::File(ref file) if matches!(file.seed, InfobaseSource::File1Cd(_))
    ));
    assert!(resolved.prepare.migration.close_epf.is_some());
    assert_eq!(resolved.prepare.after.len(), 1);
    assert!(resolved.prepare.after[0].env.contains_key("AFTER_TOKEN"));

    fs::remove_file(&seed).unwrap();
    assert!(matches!(
        resolve_config_for_segment(
            load_config(&path, &env).unwrap(),
            Selection {
                profile: None,
                pipeline: Some("ci".into()),
            },
            &[StepKind::Prepare],
            &host,
        ),
        Err(ConfigError::InvalidHostSeed { .. })
    ));

    fs::write(&seed, b"seed").unwrap();
    fs::remove_file(&close_epf).unwrap();
    assert!(matches!(
        resolve_config_for_segment(
            load_config(&path, &env).unwrap(),
            Selection {
                profile: None,
                pipeline: Some("ci".into()),
            },
            &[StepKind::Prepare],
            &host,
        ),
        Err(ConfigError::InvalidHostSeed { .. })
    ));
}

#[test]
fn post_prepare_segment_clears_file_and_server_host_seeds_after_checkout_is_removed() {
    for (kind, infobase) in [
        ("file", "  type: file\n  seed: seed.1CD\n".to_owned()),
        (
            "server",
            "  type: server\n  seed: seed.dt\n  server: onec.example\n  user: Admin\n  password: one-secret\n  dbms:\n    kind: postgresql\n    server: postgres.example\n    user: postgres\n    password: db-secret\n  cluster_auth:\n    user: cluster-admin\n    password: cluster-secret\n  databases:\n    prepare: ci_prepare\n    yaxunit: ci_yaxunit\n    va: ci_va\n  locks:\n    mode: local\n    root: locks\n    timeout: 30s\n"
                .to_owned(),
        ),
    ] {
        let temp = tempfile::tempdir().unwrap();
        let checkout = temp.path().join(kind);
        fs::create_dir(&checkout).unwrap();
        fs::write(checkout.join(if kind == "file" { "seed.1CD" } else { "seed.dt" }), b"seed")
            .unwrap();
        fs::write(checkout.join("close.epf"), b"epf").unwrap();
        let path = checkout.join("v8ci.yaml");
        fs::write(
            &path,
            format!(
                "version: 2\ninfobase:\n{infobase}prepare:\n  migration:\n    close_epf: close.epf\nreport:\n  publish: {{}}\ncleanup:\n  enabled: true\npipelines:\n  ci: [v8.prepare, v8.test.yaxunit, report.publish, v8.cleanup]\n"
            ),
        )
        .unwrap();
        let raw = load_config(&path, &TestEnv::default()).unwrap();
        fs::remove_dir_all(&checkout).unwrap();

        let config = resolve_config_for_segment(
            raw,
            Selection {
                profile: None,
                pipeline: Some("ci".into()),
            },
            &[StepKind::ReportPublish],
            &HostPolicy::deny_all(),
        )
        .expect("post-prepare host resources are not required");
        assert!(config.prepare.migration.close_epf.is_none());
        match config.infobase {
            InfobaseConfig::File(file) => {
                assert_eq!(kind, "file");
                assert!(matches!(file.seed, InfobaseSource::Empty));
            }
            InfobaseConfig::Server(server) => {
                assert_eq!(kind, "server");
                assert!(matches!(server.seed, InfobaseSource::Empty));
                assert_eq!(server.server, "onec.example");
                assert_eq!(server.user, "Admin");
                assert!(server.password.is_some());
                assert_eq!(server.dbms.server, "postgres.example");
                assert!(server.cluster_auth.is_some());
                assert_eq!(server.databases.prepare, "ci_prepare");
            }
        }
    }
}

#[test]
fn post_prepare_segment_clears_image_inputs_before_local_executor_validation() {
    let yaml = "version: 2\nexecutor: { type: local }\ninfobase:\n  type: file\n  seed: image:/opt/seeds/base.1CD\nprepare:\n  migration:\n    close_epf: image:/opt/tools/close.epf\nreport:\n  publish: {}\ncleanup:\n  enabled: true\npipelines:\n  ci: [v8.prepare, v8.test.yaxunit, report.publish, v8.cleanup]\n";
    let selection = Selection {
        profile: None,
        pipeline: Some("ci".into()),
    };
    let raw = serde_yaml::from_str(yaml).unwrap();
    let config = resolve_config_for_segment(
        raw,
        selection.clone(),
        &[StepKind::ReportPublish],
        &HostPolicy::deny_all(),
    )
    .expect("post-prepare image inputs are cleared");
    assert!(matches!(
        config.infobase,
        InfobaseConfig::File(ref file) if matches!(file.seed, InfobaseSource::Empty)
    ));
    assert!(config.prepare.migration.close_epf.is_none());

    let raw = serde_yaml::from_str(yaml).unwrap();
    assert!(matches!(
        resolve_config(raw, selection.clone(), &HostPolicy::deny_all()),
        Err(ConfigError::ImageLocatorWithLocalExecutor)
    ));
    let raw = serde_yaml::from_str(yaml).unwrap();
    assert!(matches!(
        resolve_config_for_segment(
            raw,
            selection,
            &[StepKind::Prepare],
            &HostPolicy::deny_all(),
        ),
        Err(ConfigError::ImageLocatorWithLocalExecutor)
    ));
}

#[test]
fn empty_segment_scope_skips_deleted_prepare_resources() {
    let temp = tempfile::tempdir().unwrap();
    let checkout = temp.path().join("checkout");
    fs::create_dir(&checkout).unwrap();
    fs::write(checkout.join("seed.1CD"), b"seed").unwrap();
    fs::write(checkout.join("close.epf"), b"epf").unwrap();
    let path = checkout.join("v8ci.yaml");
    fs::write(
        &path,
        "version: 2\ninfobase: { type: file, seed: seed.1CD }\nprepare:\n  migration: { close_epf: close.epf }\n  after:\n    - command: after-tool\ncleanup: { enabled: true }\npipelines:\n  ci: [v8.prepare, v8.cleanup]\n",
    )
    .unwrap();
    let raw = load_config(&path, &TestEnv::default()).unwrap();
    fs::remove_dir_all(&checkout).unwrap();

    let config = resolve_config_for_segment(
        raw,
        Selection {
            profile: None,
            pipeline: Some("ci".into()),
        },
        &[],
        &HostPolicy::deny_all(),
    )
    .expect("recovery and cleanup do not require prepare resources");
    assert!(matches!(
        config.infobase,
        InfobaseConfig::File(ref file) if matches!(file.seed, InfobaseSource::Empty)
    ));
    assert!(config.prepare.migration.close_epf.is_none());
    assert!(config.prepare.after.is_empty());
}

#[test]
fn initial_resolution_scope_intersects_providers_with_selected_pipeline() {
    let yaml = "version: 2\ninfobase: { type: file }\nreport:\n  publish:\n    allure:\n      service_url: https://allure.example/api\n      project_id: project\n      request_timeout: 30s\n      locks: { mode: local, root: locks, timeout: 30s }\nrelease:\n  publish:\n    gitflic:\n      api_url: https://gitflic.example/api\n      project: group/project\n      token: ${GITFLIC_TOKEN}\n      connect_timeout: 5s\n      request_timeout: 30s\nnotify:\n  send:\n    telegram:\n      api_url: https://api.telegram.example\n      chat_id: chat\n      token: ${TELEGRAM_TOKEN}\n      request_timeout: 30s\ncleanup: { enabled: true }\npipelines:\n  release: [v8.prepare, v8.make.cf, release.publish, v8.cleanup]\n";
    let temp = tempfile::tempdir().unwrap();
    let path = temp.path().join("v8ci.yaml");
    fs::write(&path, yaml).unwrap();
    let mut host = HostPolicy::deny_all();
    host.allowed_env.extend(
        ["GITFLIC_TOKEN", "TELEGRAM_TOKEN"]
            .into_iter()
            .map(str::to_owned),
    );
    let selection = Selection {
        profile: None,
        pipeline: Some("release".into()),
    };
    let env = TestEnv::default();
    let raw = load_config(&path, &env).unwrap();
    let config = resolve_config_for_segment(
        raw,
        selection.clone(),
        &[StepKind::Prepare, StepKind::ReportPublish],
        &host,
    )
    .expect("providers outside the selected pipeline are ignored");
    assert!(config.providers.report_publish.is_none());
    assert!(config.providers.release_publish.gitflic.is_none());
    assert!(config.providers.notify_send.telegram.is_none());
    assert!(env.reads().is_empty());

    let env = TestEnv::default();
    let raw = load_config(&path, &env).unwrap();
    assert!(matches!(
        resolve_config_for_segment(
            raw,
            selection,
            &[StepKind::Prepare, StepKind::ReleasePublish],
            &host,
        ),
        Err(ConfigError::MissingEnv { ref name }) if name == "GITFLIC_TOKEN"
    ));
    assert_eq!(env.reads(), vec!["GITFLIC_TOKEN"]);
}

#[test]
fn schema_v2_requires_ordered_prepare_make_release_and_terminal_cleanup() {
    let env = env_for_fixtures();
    let raw = load_config(&fixture("schema-v2.yaml"), &env).expect("schema v2 loads");
    let valid = resolve_config(
        raw,
        Selection {
            profile: None,
            pipeline: Some("ci-develop".to_owned()),
        },
        &policy(),
    )
    .expect("schema v2 resolves");
    validate_static(&valid).expect("valid v2 ordering");

    for steps in [
        "[v8.prepare]",
        "[v8.prepare, v8.cleanup, notify.send]",
        "[v8.make.cf, v8.prepare, v8.cleanup]",
        "[v8.prepare, release.publish, v8.cleanup]",
    ] {
        let temp = tempfile::tempdir().unwrap();
        let path = temp.path().join("v8ci.yaml");
        fs::write(
            &path,
            format!("version: 2\ninfobase: {{ type: file }}\npipelines: {{ ci: {steps} }}\n"),
        )
        .unwrap();
        let raw = load_config(&path, &TestEnv::default()).unwrap();
        let config = resolve_config(raw, Selection::default(), &HostPolicy::deny_all()).unwrap();
        assert!(validate_static(&config).is_err(), "accepted {steps}");
    }
}

#[test]
fn expanded_pipeline_accepts_implicit_finalization_without_cleanup_step() {
    let temp = tempfile::tempdir().unwrap();
    let path = temp.path().join("v8ci.yaml");
    fs::write(&path, "version: 2\ndefault_pipeline: ci\ninfobase: {type: file}\npipelines:\n  ci:\n    steps:\n      - {id: prep, step: v8.prepare}\n      - {id: syntax, step: v8.syntax, needs: [prep]}\n").unwrap();
    let raw = load_config(&path, &TestEnv::default()).unwrap();
    let structure = v8_ci::config::validate_structure(&raw, &Selection::default()).unwrap();
    v8_ci::planner::Planner::catalog(&structure).expect("structural plan without explicit cleanup");
    let config = resolve_config(raw, Selection::default(), &HostPolicy::deny_all()).unwrap();
    validate_static(&config).expect("expanded pipeline without explicit cleanup");
    let plan = v8_ci::planner::Planner::build(&config, "ci")
        .expect("execution plan without explicit cleanup");
    use v8_ci::{
        config::RedactionSet,
        domain::AppExitCode,
        run_store::{DatabasePayloadKind, RunStore},
    };
    let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
    store.set_execution_intent(&plan).unwrap();
    let payload = store.root().join("prepared/prepared.dt");
    fs::create_dir_all(payload.parent().unwrap()).unwrap();
    fs::write(&payload, b"prepared database").unwrap();
    store.register_infobase(DatabasePayloadKind::PreparedDump, &payload).unwrap();
    store.finish_with_retention(AppExitCode::Success, false).unwrap();
    assert!(payload.exists(), "without cleanup the prepared database is retained");
    store.cleanup_retained_run().unwrap();
    assert!(!payload.exists(), "manual cleanup can still remove retained data");
}

#[test]
fn ci_context_normalizes_stable_project_identity_and_validates_required_fields() {
    let project = ProjectIdentity::new(
        "HTTPS://GitFlic.RU:443/",
        "Kyrales",
        "example-project",
    )
    .expect("project identity");
    assert_eq!(
        project.as_str(),
        "https://gitflic.ru/kyrales/example-project"
    );

    let context = CiContext {
        provider: CiProvider::Gitflic,
        project,
        pipeline_id: "412".to_owned(),
        pipeline_number: Some("412".to_owned()),
        logical_job_name: Some("v8_ci".to_owned()),
        commit_sha: "aed7619e2995".to_owned(),
        ref_name: "develop".to_owned(),
        ref_kind: RefKind::Branch,
        source: Some("push".to_owned()),
        actor: Some("karataev-oa".to_owned()),
        pipeline_url: Some(
            "https://gitflic.ru/project/Kyrales/example-project/pipeline/412"
                .parse()
                .unwrap(),
        ),
    };
    context.validate().expect("valid context");

    let mut invalid = context;
    invalid.commit_sha = "not-a-sha".to_owned();
    assert!(invalid.validate().is_err());
}

#[test]
fn gitflic_context_is_built_from_predefined_variables_without_shell_json() {
    let variables = std::collections::BTreeMap::from([
        ("CI_SERVER_URL", "https://gitflic.ru"),
        ("CI_PROJECT_NAMESPACE", "Kyrales"),
        ("CI_PROJECT_NAME", "example-project"),
        ("CI_PIPELINE_ID", "pipeline-42"),
        ("CI_PIPELINE_IID", "314"),
        ("CI_COMMIT_SHA", "0123456789abcdef"),
        ("CI_COMMIT_REF_NAME", "Feature/Новая ветка"),
        ("CI_COMMIT_TAG", ""),
        ("CI_PIPELINE_SOURCE", "push"),
        ("GITFLIC_USER_LOGIN", "example-user"),
    ]);
    let context = v8_ci::ci_context::CiContext::from_gitflic(|name| {
        variables.get(name).map(|value| (*value).to_owned())
    })
    .expect("GitFlic context");

    assert_eq!(
        context.project.as_str(),
        "https://gitflic.ru/kyrales/example-project"
    );
    assert_eq!(context.pipeline_id, "pipeline-42");
    assert_eq!(context.pipeline_number.as_deref(), Some("314"));
    assert_eq!(context.actor.as_deref(), Some("example-user"));
    assert_eq!(context.ref_kind, v8_ci::ci_context::RefKind::Branch);
    assert_eq!(context.ref_slug(), "feature");
}

#[test]
fn gitflic_tag_context_uses_exact_tag_kind_and_rejects_missing_identity() {
    let mut variables = std::collections::BTreeMap::from([
        ("CI_SERVER_URL", "https://gitflic.ru"),
        ("CI_PROJECT_NAMESPACE", "Kyrales"),
        ("CI_PROJECT_NAME", "example-project"),
        ("CI_PIPELINE_ID", "pipeline-43"),
        ("CI_COMMIT_SHA", "0123456789abcdef"),
        ("CI_COMMIT_REF_NAME", "v1.1.1.2"),
        ("CI_COMMIT_TAG", "v1.1.1.2"),
    ]);
    let context = v8_ci::ci_context::CiContext::from_gitflic(|name| {
        variables.get(name).map(|value| (*value).to_owned())
    })
    .expect("tag context");
    assert_eq!(context.ref_kind, v8_ci::ci_context::RefKind::Tag);
    assert_eq!(context.ref_slug(), "v1-1-1-2");

    variables.remove("CI_PROJECT_NAMESPACE");
    assert!(
        v8_ci::ci_context::CiContext::from_gitflic(|name| {
            variables.get(name).map(|value| (*value).to_owned())
        })
        .is_err()
    );
}

#[test]
fn gitflic_context_ignores_ci_job_name_across_pipeline_jobs() {
    let mut variables = std::collections::BTreeMap::from([
        ("CI_SERVER_URL", "https://gitflic.ru"),
        ("CI_PROJECT_NAMESPACE", "rt-vt"),
        ("CI_PROJECT_NAME", "sppr"),
        ("CI_PIPELINE_ID", "1831"),
        ("CI_PIPELINE_IID", "1831"),
        ("CI_JOB_NAME", "v8_ci"),
        ("CI_COMMIT_SHA", "0123456789abcdef"),
        ("CI_COMMIT_REF_NAME", "develop"),
        ("CI_COMMIT_TAG", ""),
        ("CI_PIPELINE_SOURCE", "push"),
        ("GITFLIC_USER_LOGIN", "example-user"),
    ]);
    let initial = v8_ci::ci_context::CiContext::from_gitflic(|name| {
        variables.get(name).map(|value| (*value).to_owned())
    })
    .expect("initial GitFlic context");
    assert_eq!(
        initial.logical_job_name, None,
        "per-job CI_JOB_NAME must not be part of immutable pipeline context"
    );

    variables.insert("CI_JOB_NAME", "report_publish");
    let continuation = v8_ci::ci_context::CiContext::from_gitflic(|name| {
        variables.get(name).map(|value| (*value).to_owned())
    })
    .expect("continuation GitFlic context");
    assert_eq!(initial, continuation);

    variables.insert("CI_JOB_NAME", "");
    let empty_job = v8_ci::ci_context::CiContext::from_gitflic(|name| {
        variables.get(name).map(|value| (*value).to_owned())
    })
    .expect("empty job GitFlic context");
    assert_eq!(initial, empty_job);

    variables.remove("CI_JOB_NAME");
    let unset_job = v8_ci::ci_context::CiContext::from_gitflic(|name| {
        variables.get(name).map(|value| (*value).to_owned())
    })
    .expect("unset job GitFlic context");
    assert_eq!(initial, unset_job);
}

#[test]
fn canonical_snapshot_fingerprint_is_stable_and_contains_refs_not_secrets() {
    let first = serde_json::json!({
        "notify": { "token": "${TELEGRAM_TOKEN}" },
        "pipeline": "ci-develop"
    });
    let second = serde_json::json!({
        "pipeline": "ci-develop",
        "notify": { "token": "${TELEGRAM_TOKEN}" }
    });
    let snapshot = CanonicalConfigSnapshot::new(
        2,
        fixture(""),
        Some("file".to_owned()),
        "ci-develop".to_owned(),
        first,
        [SecretRef::new("TELEGRAM_TOKEN").unwrap()],
        [(
            "project".to_owned(),
            ResourceProvenance::ProjectBound {
                canonical_path: fixture("v8project.yaml"),
            },
        )],
    )
    .expect("snapshot");
    let reordered = CanonicalConfigSnapshot::new(
        2,
        fixture(""),
        Some("file".to_owned()),
        "ci-develop".to_owned(),
        second,
        [SecretRef::new("TELEGRAM_TOKEN").unwrap()],
        [(
            "project".to_owned(),
            ResourceProvenance::ProjectBound {
                canonical_path: fixture("v8project.yaml"),
            },
        )],
    )
    .expect("reordered snapshot");

    let serialized = serde_json::to_string(&snapshot).unwrap();
    assert!(serialized.contains("TELEGRAM_TOKEN"));
    assert!(!serialized.contains("telegram-secret"));
    assert_eq!(snapshot.fingerprint(), reordered.fingerprint());

    let mut changed = reordered;
    changed.selected_pipeline = "ci-linux".to_owned();
    assert_ne!(snapshot.fingerprint(), changed.fingerprint());
}

#[test]
fn raw_v2_snapshot_collects_secret_refs_without_reading_environment() {
    let env = TestEnv::new(&[
        ("GITFLIC_TOKEN", "gitflic-secret"),
        ("TELEGRAM_TOKEN", "telegram-secret"),
    ]);
    let raw = load_config(&fixture("schema-v2.yaml"), &env).expect("schema v2 loads");
    let snapshot = raw
        .canonical_snapshot(&Selection {
            profile: None,
            pipeline: Some("ci-develop".to_owned()),
        })
        .expect("canonical snapshot");

    let json = serde_json::to_string(&snapshot).unwrap();
    assert!(json.contains("GITFLIC_TOKEN"));
    assert!(json.contains("TELEGRAM_TOKEN"));
    assert!(!json.contains("gitflic-secret"));
    assert!(!json.contains("telegram-secret"));
    assert!(env.reads().is_empty());
    assert!(matches!(
        snapshot.resources.get("project"),
        Some(ResourceProvenance::ProjectBound { .. })
    ));
}

#[test]
fn canonical_snapshot_rejects_literal_provider_secrets() {
    let temp = tempfile::tempdir().unwrap();
    let path = temp.path().join("v8ci.yaml");
    let yaml = fs::read_to_string(fixture("schema-v2.yaml"))
        .unwrap()
        .replace("${GITFLIC_TOKEN}", "literal-gitflic-secret");
    fs::write(&path, yaml).unwrap();
    let raw = load_config(&path, &TestEnv::default()).expect("schema v2 loads");

    let error = raw
        .canonical_snapshot(&Selection {
            profile: None,
            pipeline: Some("ci-develop".to_owned()),
        })
        .expect_err("literal provider secret must not reach durable state");

    assert!(error.to_string().contains("environment reference"));

    let yaml = fs::read_to_string(fixture("schema-v2.yaml"))
        .unwrap()
        .replace(
            "      token: ${GITFLIC_TOKEN}",
            "      token: ${GITFLIC_TOKEN}\n      registry_token: literal-registry-secret",
        );
    fs::write(&path, yaml).unwrap();
    let raw = load_config(&path, &TestEnv::default()).expect("schema v2 loads");
    assert!(
        raw.canonical_snapshot(&Selection {
            profile: None,
            pipeline: Some("ci-develop".to_owned()),
        })
        .expect_err("literal registry secret must not reach durable state")
        .to_string()
        .contains("environment reference")
    );
}

#[test]
fn snapshot_rejects_checkout_locator_disguised_as_managed_resource() {
    let snapshot = CanonicalConfigSnapshot::new(
        2,
        fixture(""),
        None,
        "ci".to_owned(),
        serde_json::json!({}),
        [],
        [(
            "database".to_owned(),
            ResourceProvenance::Managed {
                resource_id: "C:/project/build/database".to_owned(),
            },
        )],
    );
    assert!(snapshot.is_err());
}

#[test]
fn continuation_policy_is_disabled_by_default_and_rejects_unbounded_layout() {
    assert!(!ContinuationPolicy::disabled().is_enabled());

    let invalid = ContinuationPolicy {
        managed_state_roots: BTreeMap::new(),
        ci_export_roots: Vec::new(),
        durable_lock_root: PathBuf::new(),
        runner_instance_id: "runner-1".to_owned(),
        process_lease: std::time::Duration::ZERO,
        max_handoff_bytes: 0,
        max_handoff_files: 0,
        max_handoff_file_bytes: 0,
        trusted_tool_roots: Vec::new(),
    };
    assert!(invalid.validate().is_err());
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
            retry: 0,
            ..
        }
    ));
    assert!(matches!(
        steps[1],
        StepSpec::BuiltIn {
            step: StepKind::Yaxunit,
            timeout: Some(duration),
            retry: 1,
            ..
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
fn redaction_replaces_prefix_overlapping_secrets_longest_first() {
    let env = TestEnv::new(&[
        (
            "SERVER_SEED",
            fixture("base.dt").to_str().expect("utf-8 path"),
        ),
        ("V8_CI_IMAGE", "registry.example/v8-ci@sha256:1234"),
        ("SERVER_PASSWORD_1C", "token"),
        ("SERVER_PASSWORD_PG", "token-secret"),
        ("CLUSTER_PASSWORD_1C", "cluster-secret"),
    ]);
    let raw = load_config(&fixture("server.yaml"), &env).expect("load fixture");
    let cfg = resolve_config(raw, Selection::default(), &policy()).expect("resolve fixture");

    assert_eq!(
        cfg.redactions.redact("token-secret and token"),
        "[REDACTED] and [REDACTED]"
    );
}

#[test]
fn nested_raw_secret_dtos_and_malformed_secret_errors_are_redacted() {
    let credentials: RawCredentials =
        serde_yaml::from_str("user: admin\npassword: literal-password\n").expect("credentials");
    let dbms: RawDbmsConfig = serde_yaml::from_str(
        "kind: postgresql\nserver: localhost\nuser: postgres\npassword: db-password\n",
    )
    .expect("dbms");
    let gitflic: RawGitFlicConfig = serde_yaml::from_str(
        "api_url: https://gitflic.example\nproject: group/project\ntoken: git-token\nregistry_token: registry-token\nconnect_timeout: 5s\nrequest_timeout: 30s\n",
    )
    .expect("gitflic");
    let telegram: RawTelegramConfig = serde_yaml::from_str(
        "api_url: https://api.telegram.example\nchat_id: chat\ntoken: telegram-token\nrequest_timeout: 30s\n",
    )
    .expect("telegram");
    let infobase: RawInfobaseConfig =
        serde_yaml::from_str("type: file\nuser: user\npassword: infobase-password\n")
            .expect("infobase");
    for (debug, secret) in [
        (format!("{credentials:?}"), "literal-password"),
        (format!("{dbms:?}"), "db-password"),
        (format!("{gitflic:?}"), "git-token"),
        (format!("{telegram:?}"), "telegram-token"),
        (format!("{infobase:?}"), "infobase-password"),
    ] {
        assert!(!debug.contains(secret), "nested DTO leaked {secret}");
        assert!(debug.contains("[REDACTED]"));
    }
    assert!(!format!("{gitflic:?}").contains("registry-token"));

    let raw: v8_ci::config::RawConfig = serde_yaml::from_str(
        "version: 1\ninfobase:\n  type: file\n  password: literal-${BROKEN}-password\npipelines:\n  ci: [v8.prepare]\n",
    )
    .expect("raw config");
    let error = resolve_config(raw, Selection::default(), &HostPolicy::deny_all())
        .expect_err("malformed secret interpolation must fail");
    let diagnostic = error.to_string();
    assert!(matches!(error, ConfigError::InvalidInterpolation { .. }));
    assert!(diagnostic.contains("password"));
    assert!(!diagnostic.contains("literal-${BROKEN}-password"));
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
                && config.ras_port == 1545
                && config.databases.prepare == "example-project_ci_prepare"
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
fn server_ras_port_defaults_to_1545_and_accepts_override() {
    let default = resolved("server.yaml");
    assert!(matches!(
        default.infobase,
        InfobaseConfig::Server(ref config) if config.ras_port == 1545
    ));

    let yaml = serde_yaml::to_string(
        &load_config(&fixture("server.yaml"), &env_for_fixtures()).expect("load server fixture"),
    )
    .expect("serialize server fixture")
    .replace("ras_port: 1545", "ras_port: 2545");
    let temp = tempfile::tempdir().expect("server override tempdir");
    let path = temp.path().join("v8ci.yaml");
    fs::write(&path, yaml).expect("write server override");
    let raw = load_config(&path, &env_for_fixtures()).expect("load server override");
    let overridden =
        resolve_config(raw, Selection::default(), &policy()).expect("resolve server override");
    assert!(matches!(
        overridden.infobase,
        InfobaseConfig::Server(ref config) if config.ras_port == 2545
    ));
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
fn local_executor_env_rejects_denied_name_before_reading_environment() {
    let temp = tempfile::tempdir().expect("config directory");
    let path = temp.path().join("v8ci.yaml");
    fs::write(
        &path,
        "version: 1\nexecutor:\n  type: local\n  env: [ALLOWED, DENIED]\ninfobase: { type: file }\npipelines: { ci: [v8.prepare] }\n",
    )
    .expect("local executor config");
    let env = TestEnv::new(&[("ALLOWED", "allowed-value"), ("DENIED", "denied-value")]);
    let raw = load_config(&path, &env).expect("load local executor config");
    let mut host_policy = HostPolicy::deny_all();
    host_policy.allowed_env.insert("ALLOWED".to_owned());

    let error = resolve_config(raw, Selection::default(), &host_policy)
        .expect_err("denied executor env must fail");
    assert!(matches!(error, ConfigError::EnvNotAllowed { ref name } if name == "DENIED"));
    assert!(env.reads().is_empty(), "environment must not be read");
}

#[test]
fn docker_executor_env_rejects_denied_name_before_reading_environment() {
    let temp = tempfile::tempdir().expect("config directory");
    let path = temp.path().join("v8ci.yaml");
    fs::write(
        &path,
        "version: 1\nexecutor:\n  type: docker\n  image: example/image@sha256:1234\n  env: [ALLOWED, DENIED]\ninfobase: { type: file }\npipelines: { ci: [v8.prepare] }\n",
    )
    .expect("Docker executor config");
    let env = TestEnv::new(&[("ALLOWED", "allowed-value"), ("DENIED", "denied-value")]);
    let raw = load_config(&path, &env).expect("load Docker executor config");
    let mut host_policy = HostPolicy::deny_all();
    host_policy.allowed_env.insert("ALLOWED".to_owned());

    let error = resolve_config(raw, Selection::default(), &host_policy)
        .expect_err("denied executor env must fail");
    assert!(matches!(error, ConfigError::EnvNotAllowed { ref name } if name == "DENIED"));
    assert!(env.reads().is_empty(), "environment must not be read");
}

#[test]
fn docker_extra_hosts_accept_only_dns_names_mapped_to_ip_addresses() {
    let temp = tempfile::tempdir().expect("config directory");
    let path = temp.path().join("v8ci.yaml");
    fs::write(
        &path,
        "version: 1\nexecutor:\n  type: docker\n  image: example/image@sha256:1234\n  extra_hosts: { kantor2: 192.0.2.42 }\ninfobase: { type: file }\npipelines: { ci: [v8.prepare] }\n",
    )
    .unwrap();
    let raw = load_config(&path, &TestEnv::default()).unwrap();
    let resolved = resolve_config(raw, Selection::default(), &HostPolicy::deny_all()).unwrap();
    let ExecutorConfig::Docker(executor) = resolved.executor else {
        panic!("Docker executor");
    };
    assert_eq!(executor.extra_hosts["kantor2"], "192.0.2.42");

    fs::write(
        &path,
        "version: 1\nexecutor:\n  type: docker\n  image: example/image@sha256:1234\n  extra_hosts: { '../escape': host-gateway }\ninfobase: { type: file }\npipelines: { ci: [v8.prepare] }\n",
    )
    .unwrap();
    let raw = load_config(&path, &TestEnv::default()).unwrap();
    assert!(matches!(
        resolve_config(raw, Selection::default(), &HostPolicy::deny_all()),
        Err(ConfigError::InvalidHostMapping { .. })
    ));
}

#[derive(Clone)]
struct AccessErrorEnv;

impl EnvSource for AccessErrorEnv {
    fn get(&self, _name: &str) -> Result<Option<String>, EnvError> {
        Err(EnvError::new("environment backend unavailable"))
    }

    fn clone_box(&self) -> Box<dyn EnvSource> {
        Box::new(self.clone())
    }
}

#[test]
fn environment_backend_access_error_is_distinct_from_missing() {
    let raw: v8_ci::config::RawConfig = serde_yaml::from_str(
        "version: 1\ninfobase:\n  type: file\n  password: ${PASSWORD}\npipelines: { ci: [v8.prepare] }\n",
    )
    .expect("environment config");
    let yaml = serde_yaml::to_string(&raw).expect("serialize environment config");
    let path = std::env::temp_dir().join(format!("v8-ci-env-{}.yaml", std::process::id()));
    std::fs::write(&path, yaml).expect("write environment config");
    let loaded = load_config(&path, &AccessErrorEnv).expect("load environment config");
    std::fs::remove_file(path).expect("remove environment config");
    let mut host_policy = HostPolicy::deny_all();
    host_policy.allowed_env.insert("PASSWORD".to_owned());

    assert!(matches!(
        resolve_config(loaded, Selection::default(), &host_policy),
        Err(ConfigError::EnvAccess { ref name, .. }) if name == "PASSWORD"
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
fn mount_and_shared_lock_use_canonical_filesystem_identity() {
    let mount_raw: v8_ci::config::RawConfig = serde_yaml::from_str(
        "version: 1\nexecutor:\n  type: docker\n  image: image\n  mounts:\n    - source: .\n      target: /workspace\ninfobase: { type: file }\npipelines: { ci: [v8.prepare] }\n",
    )
    .expect("mount config");
    let mut mount_policy = HostPolicy::deny_all();
    mount_policy.mount_roots = vec![
        std::env::current_dir()
            .expect("current directory")
            .join("."),
    ];
    let mount_cfg = resolve_config(mount_raw, Selection::default(), &mount_policy)
        .expect("canonical mount equality");
    let ExecutorConfig::Docker(docker) = mount_cfg.executor else {
        panic!("expected Docker executor");
    };
    assert_eq!(
        docker.mounts[0].source,
        std::env::current_dir()
            .expect("current directory")
            .canonicalize()
            .expect("canonical current directory")
    );

    let lock_temp = tempfile::tempdir().expect("lock tempdir");
    let lock_dir = lock_temp.path().join("shared-locks");
    std::fs::create_dir_all(&lock_dir).expect("create shared locks dir");
    #[cfg(unix)]
    {
        use std::os::unix::fs::PermissionsExt;
        std::fs::set_permissions(&lock_dir, std::fs::Permissions::from_mode(0o700))
            .expect("set 0700");
    }
    let lock_raw: v8_ci::config::RawConfig = serde_yaml::from_str(&format!(
        "version: 1\ninfobase: {{ type: file }}\npipelines: {{ ci: [v8.prepare] }}\nallure:\n  service_url: https://allure.example\n  project_id: project\n  request_timeout: 30s\n  locks: {{ mode: shared, root: '{}' }}\n",
        lock_dir.join(".").display()
    ))
    .expect("lock config");
    let mut lock_policy = HostPolicy::deny_all();
    lock_policy.approved_shared_lock_roots.insert(
        lock_dir.join("."),
    );
    let lock_cfg = resolve_config(lock_raw, Selection::default(), &lock_policy)
        .expect("canonical lock equality");
    assert_eq!(
        lock_cfg.allure.expect("allure").locks.root,
        lock_dir
            .canonicalize()
            .expect("canonical lock directory")
    );
}

#[test]
fn missing_configured_policy_root_is_a_typed_error() {
    let raw: v8_ci::config::RawConfig = serde_yaml::from_str(
        "version: 1\nexecutor:\n  type: docker\n  image: image\n  mounts:\n    - source: .\n      target: /workspace\ninfobase: { type: file }\npipelines: { ci: [v8.prepare] }\n",
    )
    .expect("mount config");
    let missing = std::env::current_dir()
        .expect("current directory")
        .join("missing-policy-root");
    let mut host_policy = HostPolicy::deny_all();
    host_policy.mount_roots.push(missing.clone());

    assert!(matches!(
        resolve_config(raw, Selection::default(), &host_policy),
        Err(ConfigError::PolicyPathUnavailable { ref path, .. }) if path == &missing
    ));
}

#[cfg(unix)]
#[test]
fn mount_symlink_cannot_escape_approved_root() {
    use std::os::unix::fs::symlink;

    let base = std::env::temp_dir().join(format!("v8-ci-policy-{}", std::process::id()));
    let approved = base.join("approved");
    let outside = base.join("outside");
    let link = approved.join("escape");
    let _ = fs::remove_dir_all(&base);
    fs::create_dir_all(&approved).expect("approved root");
    fs::create_dir_all(&outside).expect("outside root");
    symlink(&outside, &link).expect("escape symlink");
    let yaml = format!(
        "version: 1\nexecutor:\n  type: docker\n  image: image\n  mounts:\n    - source: {}\n      target: /workspace\ninfobase: {{ type: file }}\npipelines: {{ ci: [v8.prepare] }}\n",
        link.display()
    );
    let raw = serde_yaml::from_str(&yaml).expect("mount config");
    let mut host_policy = HostPolicy::deny_all();
    host_policy.mount_roots.push(approved);

    let result = resolve_config(raw, Selection::default(), &host_policy);
    fs::remove_dir_all(base).expect("remove test tree");
    assert!(matches!(result, Err(ConfigError::MountDenied { .. })));
}

#[cfg(windows)]
#[test]
fn mount_junction_cannot_escape_approved_root() {
    let base = std::env::temp_dir().join(format!("v8-ci-junction-policy-{}", std::process::id()));
    let approved = base.join("approved");
    let outside =
        std::env::temp_dir().join(format!("v8-ci-junction-target-{}", std::process::id()));
    let sentinel = outside.join("sentinel.txt");
    let junction = approved.join("escape");
    let _ = fs::remove_dir(&junction);
    let _ = fs::remove_dir_all(&base);
    let _ = fs::remove_dir_all(&outside);
    fs::create_dir_all(&approved).expect("approved root");
    fs::create_dir_all(&outside).expect("outside root");
    fs::write(&sentinel, b"must survive junction cleanup").expect("outside sentinel");

    let creation = Command::new("cmd")
        .args(["/C", "mklink", "/J"])
        .arg(&junction)
        .arg(&outside)
        .output()
        .unwrap_or_else(|error| {
            fs::remove_dir_all(&base).expect("remove test tree after junction command failure");
            fs::remove_dir_all(&outside)
                .expect("remove target tree after junction command failure");
            panic!("failed to run cmd /C mklink /J: {error}");
        });
    if !creation.status.success() {
        fs::remove_dir_all(&base).expect("remove test tree after junction creation failure");
        fs::remove_dir_all(&outside).expect("remove target tree after junction creation failure");
        panic!(
            "junction creation failed: {}",
            String::from_utf8_lossy(&creation.stderr)
        );
    }

    let yaml = format!(
        "version: 1\nexecutor:\n  type: docker\n  image: image\n  mounts:\n    - source: {}\n      target: /workspace\ninfobase: {{ type: file }}\npipelines: {{ ci: [v8.prepare] }}\n",
        junction.display()
    );
    let raw = serde_yaml::from_str(&yaml).expect("mount config");
    let mut host_policy = HostPolicy::deny_all();
    host_policy.mount_roots.push(approved);
    let result = resolve_config(raw, Selection::default(), &host_policy);

    fs::remove_dir(&junction).expect("remove junction");
    fs::remove_dir_all(&base).expect("remove test tree");
    assert_eq!(
        fs::read(&sentinel).expect("junction cleanup must preserve target"),
        b"must survive junction cleanup"
    );
    fs::remove_dir_all(&outside).expect("remove target tree");
    assert!(matches!(result, Err(ConfigError::MountDenied { .. })));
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
        Err(ConfigError::ImageLocatorWithLocalExecutor)
    ));

    let raw = load_config(&fixture("image-epf-local.yaml"), &env).expect("load fixture");
    assert!(matches!(
        resolve_config(raw, Selection::default(), &HostPolicy::deny_all()),
        Err(ConfigError::ImageLocatorWithLocalExecutor)
    ));
}

#[test]
fn live_publication_does_not_require_network_trust_policy() {
    let env = env_for_fixtures();
    let raw = load_config(&fixture("live.yaml"), &env).expect("load fixture");
    resolve_config(raw, Selection::default(), &HostPolicy::deny_all())
        .expect("live publication must be controlled by publish_mode only");
}

#[test]
fn integrations_accept_http_and_https_without_credentials_or_fragments() {
    for invalid_url in [
        "mailto:allure@example.com",
        "https://user:password@allure.example",
        "https://allure.example/results#fragment",
    ] {
        let yaml = format!(
            "version: 1\ninfobase: {{ type: file }}\npipelines: {{ ci: [v8.prepare] }}\nallure:\n  service_url: {invalid_url}\n  project_id: project\n  request_timeout: 30s\n  locks: {{ mode: local, root: . }}\n"
        );
        let raw = serde_yaml::from_str(&yaml).expect("integration config");
        assert!(
            resolve_config(raw, Selection::default(), &HostPolicy::deny_all()).is_err(),
            "accepted invalid integration URL {invalid_url}"
        );
    }

    for valid_url in [
        "http://192.0.2.145:5050",
        "https://allure.example:443/results",
    ] {
        let yaml = format!(
            "version: 1\ninfobase: {{ type: file }}\npipelines: {{ ci: [v8.prepare] }}\nallure:\n  service_url: {valid_url}\n  project_id: project\n  request_timeout: 30s\n  locks: {{ mode: local, root: . }}\n"
        );
        let raw = serde_yaml::from_str(&yaml).expect("integration config");
        resolve_config(raw, Selection::default(), &HostPolicy::deny_all())
            .unwrap_or_else(|error| panic!("rejected valid integration URL {valid_url}: {error}"));
    }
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
            (expected, &error),
            ("retry", ConfigError::InvalidRetry { .. })
                | ("step", ConfigError::UnknownStep { .. })
                | ("target", ConfigError::OverlappingDockerTarget { .. })
                | ("default", ConfigError::UnknownDefaultPipeline { .. })
                | ("server-seed", ConfigError::ServerSeedMustBeDump)
                | ("lock", ConfigError::UnapprovedSharedLockRoot { .. })
        ) || (cfg!(unix)
            && expected == "lock"
            && matches!(error, ConfigError::HostPathUnavailable { .. })
            && matches!(
                resolve_config(
                    {
                        let mut abs = load_config(&fixture("shared-lock.yaml"), &env)
                            .expect("load error fixture");
                        let root = std::env::current_dir()
                            .expect("current directory")
                            .display()
                            .to_string();
                        match &mut abs {
                            v8_ci::config::RawConfig::V1(data) => {
                                if let Some(RawInfobaseConfig::Server { locks, .. }) =
                                    data.infobase.as_mut()
                                {
                                    locks.root = root;
                                }
                            }
                            v8_ci::config::RawConfig::V2(data) => {
                                if let Some(RawInfobaseConfig::Server { locks, .. }) =
                                    data.infobase.as_mut()
                                {
                                    locks.root = root;
                                }
                            }
                        }
                        abs
                    },
                    Selection::default(),
                    &policy(),
                ),
                Err(ConfigError::UnapprovedSharedLockRoot { .. })
            ));
        assert!(matched, "unexpected error for {fixture_name}");
    }
}

#[test]
fn extended_steps_reject_fields_from_the_other_step_kind() {
    let cases = [
        ("exec", "retry: 1", "retry"),
        ("exec", "retry: null", "retry"),
        ("v8.prepare", "command: tool", "command"),
        ("v8.prepare", "command: null", "command"),
        ("v8.prepare", "args: [one]", "args"),
        ("v8.prepare", "args: null", "args"),
        ("v8.prepare", "cwd: work", "cwd"),
        ("v8.prepare", "cwd: null", "cwd"),
        ("v8.prepare", "env: [TOKEN]", "env"),
        ("v8.prepare", "env: null", "env"),
    ];
    for (step, field_yaml, expected_field) in cases {
        let yaml = format!(
            "version: 1\ninfobase: {{ type: file }}\npipelines:\n  ci:\n    - step: {step}\n      {field_yaml}\n{}",
            if step == "exec" {
                "      command: tool\n"
            } else {
                ""
            }
        );
        let raw = serde_yaml::from_str(&yaml).expect("step config");
        let error = resolve_config(raw, Selection::default(), &HostPolicy::deny_all())
            .expect_err("invalid field combination must fail");
        assert!(matches!(
            error,
            ConfigError::InvalidStepFields { ref fields, .. }
                if fields == &[expected_field.to_owned()]
        ));
    }

    for yaml in [
        "version: 1\ninfobase: { type: file }\npipelines:\n  ci:\n    - step: exec\n      command: tool\n",
        "version: 1\ninfobase: { type: file }\npipelines:\n  ci:\n    - step: v8.prepare\n",
    ] {
        let raw = serde_yaml::from_str(yaml).expect("step config with omitted fields");
        resolve_config(raw, Selection::default(), &HostPolicy::deny_all())
            .expect("omitted cross-kind fields remain valid");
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
    version: Option<Version>,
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
            version: self
                .version
                .clone()
                .unwrap_or_else(|| Version::new(0, 11, 2)),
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
            ProbeCall::ServerRef("example-project_ci_prepare".to_owned()),
            ProbeCall::ServerRef("example-project_ci_yaxunit".to_owned()),
            ProbeCall::ServerRef("example-project_ci_va".to_owned()),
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

struct UnsupportedVersionProbe;

#[async_trait]
impl RuntimeProbe for UnsupportedVersionProbe {
    async fn runner_version(
        &self,
        _executor: &ExecutorConfig,
        _cancellation: CancellationToken,
    ) -> Result<RuntimeVersion, ConfigError> {
        Ok(RuntimeVersion {
            name: "v8-runner".to_owned(),
            version: Version::new(0, 5, 5),
        })
    }

    async fn server_ref_exists(
        &self,
        _config: &ServerInfobaseConfig,
        _reference: &str,
        _cancellation: CancellationToken,
    ) -> Result<bool, ConfigError> {
        panic!("unsupported runner must stop validation before server probes")
    }

    async fn image_path_exists(
        &self,
        _executor: &DockerExecutorConfig,
        _path: &Utf8Path,
        _cancellation: CancellationToken,
    ) -> Result<bool, ConfigError> {
        panic!("unsupported runner must stop validation before image probes")
    }
}

#[tokio::test]
async fn runtime_validation_rejects_runner_below_minimum_version() {
    let error = validate_runtime(
        &resolved("minimal-file.yaml"),
        &UnsupportedVersionProbe,
        CancellationToken::new(),
    )
    .await
    .expect_err("unsupported runner version");
    assert_eq!(
        error.to_string(),
        format!("unsupported v8-runner version 0.5.5; supported versions: {}", v8_ci::executor::SUPPORTED_RUNNER_VERSIONS)
    );
}

#[tokio::test]
async fn runtime_validation_rejects_an_unrecognized_runner_contract() {
    let version = Version::parse("0.19.14-rc.1").unwrap();
    let probe = FakeProbe {
        version: Some(version.clone()),
        ..Default::default()
    };
    assert!(matches!(
        validate_runtime(&resolved("minimal-file.yaml"), &probe, CancellationToken::new()).await,
        Err(ConfigError::UnsupportedRunnerVersion { actual, .. }) if actual == version
    ));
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

struct CancellingVersionProbe;

#[async_trait]
impl RuntimeProbe for CancellingVersionProbe {
    async fn runner_version(
        &self,
        _executor: &ExecutorConfig,
        cancellation: CancellationToken,
    ) -> Result<RuntimeVersion, ConfigError> {
        cancellation.cancel();
        Ok(RuntimeVersion {
            name: "v8-runner".to_owned(),
            version: Version::new(0, 11, 2),
        })
    }

    async fn server_ref_exists(
        &self,
        _config: &ServerInfobaseConfig,
        _reference: &str,
        _cancellation: CancellationToken,
    ) -> Result<bool, ConfigError> {
        Ok(true)
    }

    async fn image_path_exists(
        &self,
        _executor: &DockerExecutorConfig,
        _path: &Utf8Path,
        _cancellation: CancellationToken,
    ) -> Result<bool, ConfigError> {
        Ok(true)
    }
}

#[tokio::test]
async fn runtime_version_completion_cannot_beat_simultaneous_cancellation() {
    assert!(matches!(
        validate_runtime(
            &resolved("minimal-file.yaml"),
            &CancellingVersionProbe,
            CancellationToken::new(),
        )
        .await,
        Err(ConfigError::Cancelled)
    ));
}

struct PendingProbe {
    started: Arc<AtomicBool>,
}

#[async_trait]
impl RuntimeProbe for PendingProbe {
    async fn runner_version(
        &self,
        _executor: &ExecutorConfig,
        _cancellation: CancellationToken,
    ) -> Result<RuntimeVersion, ConfigError> {
        self.started.store(true, Ordering::SeqCst);
        std::future::pending().await
    }

    async fn server_ref_exists(
        &self,
        _config: &ServerInfobaseConfig,
        _reference: &str,
        _cancellation: CancellationToken,
    ) -> Result<bool, ConfigError> {
        std::future::pending().await
    }

    async fn image_path_exists(
        &self,
        _executor: &DockerExecutorConfig,
        _path: &Utf8Path,
        _cancellation: CancellationToken,
    ) -> Result<bool, ConfigError> {
        std::future::pending().await
    }
}

#[tokio::test]
async fn runtime_validation_cancels_a_non_cooperative_pending_probe() {
    let started = Arc::new(AtomicBool::new(false));
    let probe = PendingProbe {
        started: Arc::clone(&started),
    };
    let cancellation = CancellationToken::new();
    let task_cancellation = cancellation.clone();
    let task = tokio::spawn(async move {
        validate_runtime(&resolved("minimal-file.yaml"), &probe, task_cancellation).await
    });
    while !started.load(Ordering::SeqCst) {
        tokio::task::yield_now().await;
    }

    cancellation.cancel();
    for _ in 0..10 {
        tokio::task::yield_now().await;
    }
    if !task.is_finished() {
        task.abort();
        panic!("validation remained blocked on a non-cooperative probe");
    }
    assert!(matches!(
        task.await.expect("validation task joins"),
        Err(ConfigError::Cancelled)
    ));
}

fn resolve_va_yaml(steps: &str) -> Result<v8_ci::config::ResolvedConfig, ConfigError> {
    let temp = tempfile::tempdir().unwrap();
    let path = temp.path().join("v8ci.yaml");
    fs::write(
        &path,
        format!(
            "version: 1\ninfobase:\n  type: file\n  seed: '{}'\npipelines:\n  ci:\n{}",
            fixture("base.1CD").display(),
            steps
        ),
    )
    .unwrap();
    let raw = load_config(&path, &TestEnv::default())?;
    let cfg = resolve_config(raw, Selection::default(), &HostPolicy::deny_all())?;
    validate_static(&cfg)?;
    Ok(cfg)
}

#[test]
fn syntax_defaults_and_explicit_modes() {
    let cfg = resolve_va_yaml("    - v8.prepare\n    - v8.syntax\n").unwrap();
    assert_eq!(
        cfg.syntax.modes,
        [
            "thin-client",
            "server",
            "unreference-procedures",
            "handlers-existence",
            "empty-handlers",
            "extended-modules-check"
        ]
    );
    assert_eq!(cfg.scheduling.max_parallel, 4);
    assert_eq!(
        cfg.pipeline("ci").unwrap().execution_mode,
        v8_ci::config::PipelineExecutionMode::Legacy
    );
}

#[test]
fn syntax_database_required_only_for_selected_pipeline() {
    let temp = tempfile::tempdir().unwrap();
    let path = temp.path().join("v8ci.yaml");
    let text = fs::read_to_string(fixture("server.yaml")).unwrap();
    let mut yaml: serde_yaml::Value = serde_yaml::from_str(&text).unwrap();
    yaml["pipelines"]["syntax-ci"] = serde_yaml::from_str("[v8.prepare, v8.syntax]").unwrap();
    for (pipeline, database, succeeds) in [
        ("ci", None, true),
        ("syntax-ci", None, false),
        ("syntax-ci", Some(""), false),
        (
            "syntax-ci",
            Some("example-project_CI_PREPARE"),
            false,
        ),
        ("syntax-ci", Some("ci_syntax"), true),
    ] {
        if let Some(database) = database {
            yaml["profiles"]["server"]["infobase"]["databases"]["syntax"] = database.into();
        }
        fs::write(&path, serde_yaml::to_string(&yaml).unwrap()).unwrap();
        let raw = load_config(&path, &env_for_fixtures()).unwrap();
        let result = resolve_config(
            raw,
            Selection {
                profile: None,
                pipeline: Some(pipeline.into()),
            },
            &policy(),
        );
        assert_eq!(
            result.is_ok(),
            succeeds,
            "pipeline={pipeline}, database={database:?}: {result:?}"
        );
    }
}

#[test]
fn needs_presence_selects_graph_mode() {
    let cfg =
        resolve_va_yaml("    - v8.prepare\n    - step: v8.syntax\n      needs: []\n").unwrap();
    assert_eq!(
        cfg.pipeline("ci").unwrap().execution_mode,
        v8_ci::config::PipelineExecutionMode::Graph
    );
    assert!(
        matches!(&cfg.pipeline("ci").unwrap().steps[1], StepSpec::BuiltIn { needs: Some(needs), .. } if needs.is_empty())
    );
    assert!(
        resolve_va_yaml("    - v8.prepare\n    - step: v8.syntax\n      needs: null\n").is_err()
    );
    assert!(resolve_va_yaml("    - step: exec\n      command: echo\n      needs: []\n").is_err());
}

fn syntax_yaml(root: &Path, settings: &str) -> Result<v8_ci::config::ResolvedConfig, ConfigError> {
    let path = root.join("v8ci.yaml");
    fs::write(&path, format!("version: 2\ninfobase:\n  type: file\n  seed: '{}'\n{settings}\npipelines:\n  ci:\n    - v8.prepare\n    - step: v8.syntax\n      needs: [v8.prepare]\n    - v8.cleanup\n", fixture("base.1CD").display())).unwrap();
    let raw = load_config(&path, &TestEnv::default())?;
    let cfg = resolve_config(raw, Selection::default(), &HostPolicy::deny_all())?;
    validate_static(&cfg)?;
    Ok(cfg)
}

#[test]
fn syntax_rejects_empty_unknown_modes_and_invalid_limits() {
    let root = tempfile::tempdir().unwrap();
    for settings in [
        "syntax:\n  modes: []",
        "syntax:\n  modes: [arbitrary-command]",
        "scheduling:\n  max_parallel: 0",
        "syntax:\n  modes: [check-use-modality]",
    ] {
        assert!(
            syntax_yaml(root.path(), settings).is_err(),
            "accepted {settings}"
        );
    }
    let cfg = syntax_yaml(root.path(), "syntax:\n  modes: [server]").unwrap();
    assert_eq!(cfg.syntax.modes, ["server"]);
}

#[test]
fn syntax_exception_file_must_be_readable_bounded_and_project_local() {
    let root = tempfile::tempdir().unwrap();
    assert!(syntax_yaml(root.path(), "syntax:\n  exception_file: missing.txt").is_err());
    fs::write(
        root.path().join("exceptions.txt"),
        "\u{feff}known message\r\n",
    )
    .unwrap();
    let cfg = syntax_yaml(root.path(), "syntax:\n  exception_file: exceptions.txt").unwrap();
    assert_eq!(
        cfg.syntax.exception_file.unwrap().file_name().unwrap(),
        "exceptions.txt"
    );
    fs::write(
        root.path().join("large.txt"),
        vec![b'a'; 4 * 1024 * 1024 + 1],
    )
    .unwrap();
    assert!(syntax_yaml(root.path(), "syntax:\n  exception_file: large.txt").is_err());
    let outside = tempfile::NamedTempFile::new().unwrap();
    assert!(
        syntax_yaml(
            root.path(),
            &format!("syntax:\n  exception_file: '{}'", outside.path().display())
        )
        .is_err()
    );
}

#[test]
fn syntax_snapshot_keeps_platform_overlay_without_sources_or_credentials() {
    let root = tempfile::tempdir().unwrap();
    syntax_yaml(root.path(), "").unwrap();
    fs::write(root.path().join("v8project.yaml"), "format: EDT\nworkPath: build\ntools:\n  platform:\n    path: tools/onec\n    version: 8.3.27\ninfobase:\n  password: private-password\nsource-set:\n  - name: main\n    type: CONFIGURATION\n    path: src\n").unwrap();
    fs::write(root.path().join("v8project.local.yaml"), "tools:\n  platform:\n    version: 8.5.1\ntests:\n  va:\n    params_path: private-va.json\n").unwrap();
    let selection = Selection {
        profile: None,
        pipeline: Some("ci".into()),
    };
    let snapshot = load_config(&root.path().join("v8ci.yaml"), &TestEnv::default())
        .unwrap()
        .canonical_snapshot(&selection)
        .unwrap();
    assert_eq!(
        snapshot.syntax_platform,
        Some(serde_json::json!({"tools":{"platform":{"path":"tools/onec","version":"8.5.1"}}}))
    );
    fs::write(
        root.path().join("v8project.local.yaml"),
        "tools:\n  platform:\n    version: 8.5.2\n",
    )
    .unwrap();
    let changed = load_config(&root.path().join("v8ci.yaml"), &TestEnv::default())
        .unwrap()
        .canonical_snapshot(&selection)
        .unwrap();
    assert_ne!(snapshot.fingerprint(), changed.fingerprint());
    fs::remove_file(root.path().join("v8project.yaml")).unwrap();
    fs::remove_file(root.path().join("v8project.local.yaml")).unwrap();
    let restored = snapshot.rehydrate(Box::new(TestEnv::default())).unwrap();
    resolve_config(restored, selection, &HostPolicy::deny_all()).unwrap();
}

#[test]
fn syntax_exception_snapshot_is_frozen() {
    let root = tempfile::tempdir().unwrap();
    fs::write(root.path().join("exceptions.txt"), "known message\n").unwrap();
    syntax_yaml(root.path(), "syntax:\n  exception_file: exceptions.txt").unwrap();
    let raw = load_config(&root.path().join("v8ci.yaml"), &TestEnv::default()).unwrap();
    let selection = Selection {
        profile: None,
        pipeline: Some("ci".into()),
    };
    let before = raw.canonical_snapshot(&selection).unwrap();
    fs::write(root.path().join("exceptions.txt"), "different message\n").unwrap();
    let changed = load_config(&root.path().join("v8ci.yaml"), &TestEnv::default())
        .unwrap()
        .canonical_snapshot(&selection)
        .unwrap();
    assert_ne!(
        before.fingerprint(),
        changed.fingerprint(),
        "exception bytes participate in identity"
    );
    fs::remove_file(root.path().join("exceptions.txt")).unwrap();
    let restored = before.rehydrate(Box::new(TestEnv::default())).unwrap();
    let cfg = resolve_config(restored, selection, &HostPolicy::deny_all()).unwrap();
    assert_eq!(cfg.syntax.exception_bytes().unwrap(), b"known message\n");
}

#[test]
fn va_steps_normalize_independent_filters_with_tag_priority() {
    let cfg = resolve_va_yaml("    - v8.prepare\n    - step: v8.test.va\n      tag: ' @тег1, тег2,тег1 '\n      untag: 'тег1, тег3'\n    - step: v8.test.va\n      untag: 'тег1,тег2'\n    - step: v8.test.va\n      tag: ''\n").unwrap();
    let steps = &cfg.pipeline("ci").unwrap().steps;
    let StepSpec::BuiltIn {
        va_selection: Some(selection),
        ..
    } = &steps[1]
    else {
        panic!("missing selection")
    };
    assert_eq!(selection.tag, ["тег1", "тег2"]);
    assert_eq!(selection.untag, ["тег3"]);
    assert!(matches!(
        &steps[3],
        StepSpec::BuiltIn {
            va_selection: None,
            ..
        }
    ));
}

#[test]
fn va_block_cannot_be_split_by_any_other_step() {
    assert!(
        resolve_va_yaml(
            "    - v8.prepare\n    - v8.test.va\n    - v8.test.yaxunit\n    - v8.test.va\n"
        )
        .is_err()
    );
}

#[test]
fn va_filters_are_rejected_on_other_steps_and_malformed_entries() {
    for steps in [
        "    - step: v8.prepare\n      tag: test\n",
        "    - step: exec\n      command: echo\n      untag: test\n",
        "    - v8.prepare\n    - step: v8.test.va\n      tag: 'one,,two'\n",
        "    - v8.prepare\n    - step: v8.test.va\n      tag: '@'\n",
    ] {
        assert!(
            matches!(
                resolve_va_yaml(steps),
                Err(ConfigError::InvalidStepFields { .. } | ConfigError::InvalidVaTags { .. })
            ),
            "accepted {steps}"
        );
    }
}

#[test]
fn server_va_assignments_match_selected_pipeline_and_reject_collisions() {
    for (names, expected) in [
        ("va_one, va_two", true),
        ("va_one", false),
        ("va_one,va_two,va_three", true),
        ("va_one,VA_ONE", false),
        ("prepare_ci,va_two", false),
        ("va_one,", false),
    ] {
        let mut raw = load_config(&fixture("server.yaml"), &env_for_fixtures()).unwrap();
        let v8_ci::config::RawConfig::V1(data) = &mut raw else {
            panic!("v1 fixture")
        };
        data.pipelines = serde_yaml::from_str("ci: [v8.prepare, v8.test.va, v8.test.va]").unwrap();
        if let Some(RawInfobaseConfig::Server { databases, .. }) =
            &mut data.profiles.get_mut("server").unwrap().infobase
        {
            databases.prepare = "prepare_ci".into();
            databases.va = names.into();
        } else {
            panic!("server fixture")
        }
        let result = resolve_config(
            raw,
            Selection {
                profile: None,
                pipeline: Some("ci".into()),
            },
            &policy(),
        );
        assert_eq!(
            result.is_ok(),
            expected,
            "names: {names}, result: {result:?}"
        );
    }
}

#[tokio::test]
async fn runtime_does_not_probe_spare_va_databases() {
    let mut config = resolved("server.yaml");
    let InfobaseConfig::Server(server) = &mut config.infobase else {
        panic!("server fixture")
    };
    server.databases.va = "va_first, va_second,va_third".to_owned();
    let probe = FakeProbe::default();
    validate_runtime(&config, &probe, CancellationToken::new())
        .await
        .unwrap();
    assert_eq!(
        &probe.calls()[3..],
        &[ProbeCall::ServerRef("va_first".to_owned())]
    );
}

#[tokio::test]
async fn scoped_runtime_probes_only_original_selected_va_assignment() {
    let mut raw = load_config(&fixture("server.yaml"), &env_for_fixtures()).unwrap();
    let v8_ci::config::RawConfig::V1(data) = &mut raw else {
        panic!("v1 fixture")
    };
    data.pipelines = serde_yaml::from_str(
        "ci: [v8.prepare, v8.test.yaxunit, v8.test.va, v8.test.va, v8.cleanup]",
    )
    .unwrap();
    if let Some(RawInfobaseConfig::Server { databases, .. }) =
        &mut data.profiles.get_mut("server").unwrap().infobase
    {
        databases.va = "va_first,va_second".into();
    }
    let request = Selection {
        profile: None,
        pipeline: Some("ci".into()),
    };
    let structure = v8_ci::config::validate_structure(&raw, &request).unwrap();
    let catalog = v8_ci::planner::Planner::catalog(&structure).unwrap();
    let selected = v8_ci::domain::StageSelection {
        ids: ["v8.prepare", "v8.test.va.2"]
            .into_iter()
            .map(v8_ci::domain::StepId::new)
            .collect(),
    };
    let config =
        v8_ci::config::resolve_config_for_selection(raw, request, &catalog, &selected, &policy())
            .unwrap();
    let plan = v8_ci::planner::Planner::build_selected(&config, &structure, &selected).unwrap();
    assert_eq!(
        plan.node(&v8_ci::domain::StepId::new("v8.test.va.2"))
            .unwrap()
            .va_group()
            .unwrap()
            .database
            .as_deref(),
        Some("va_second")
    );
    let probe = FakeProbe::default();
    validate_runtime(&config, &probe, CancellationToken::new())
        .await
        .unwrap();
    assert_eq!(
        probe.calls(),
        [
            ProbeCall::Version,
            ProbeCall::ServerRef("example-project_ci_prepare".into()),
            ProbeCall::ServerRef("va_second".into())
        ]
    );
}

#[test]
fn combined_release_providers_are_rejected_before_reading_credentials() {
    let temp = tempfile::tempdir().unwrap();
    let path = temp.path().join("v8ci.yaml");
    fs::write(&path, "version: 2\ninfobase: { type: file }\nrelease:\n  publish:\n    gitflic: { api_url: https://gitflic.example/api, project: group/project, token: '${GITFLIC_TOKEN}', connect_timeout: 5s, request_timeout: 30s }\n    gitlab: { api_url: https://gitlab.example/api/v4, project: group/project, token: '${GITLAB_TOKEN}', connect_timeout: 5s, request_timeout: 30s }\npipelines:\n  release: [v8.prepare, v8.make.cf, release.publish, v8.cleanup]\n").unwrap();
    let env = TestEnv::default();
    let raw = load_config(&path, &env).unwrap();
    let error = resolve_config(
        raw,
        Selection {
            profile: None,
            pipeline: Some("release".into()),
        },
        &HostPolicy::deny_all(),
    )
    .unwrap_err();
    assert!(
        error.to_string().contains("only one release provider"),
        "{error}"
    );
    assert!(env.reads().is_empty());
}

#[test]
fn gitlab_tls_bypass_flag_is_accepted_without_reading_credentials() {
    let temp = tempfile::tempdir().unwrap();
    let path = temp.path().join("v8ci.yaml");
    fs::write(
        &path,
        r#"version: 2
infobase:
  type: file
release:
  publish:
    gitlab:
      api_url: https://gitlab.example/api/v4
      project: group/project
      token: '${GITLAB_TOKEN}'
      connect_timeout: 5s
      request_timeout: 30s
      insecure_skip_tls_verify: true
pipelines:
  release: [v8.prepare, v8.make.cf, release.publish, v8.cleanup]
"#,
    )
    .unwrap();

    let env = TestEnv::default();
    let result = load_config(&path, &env);

    assert!(
        env.reads().is_empty(),
        "load_config must not read credentials: {:?}",
        env.reads()
    );
    result.expect("GitLab insecure_skip_tls_verify must be accepted");
}
#[test]
fn gitlab_tls_flag_requires_a_yaml_boolean() {
    use v8_ci::config::RawGitLabConfig;

    let base = "api_url: https://gitlab.example/api/v4\nproject: group/project\ntoken: '${GITLAB_TOKEN}'\nconnect_timeout: 5s\nrequest_timeout: 30s\n";
    for invalid in ["'true'", "'false'", "1", "0", "null"] {
        let yaml = format!("{base}insecure_skip_tls_verify: {invalid}\n");
        assert!(
            serde_yaml::from_str::<RawGitLabConfig>(&yaml).is_err(),
            "accepted {invalid}"
        );
    }
    for (suffix, expected) in [
        ("", false),
        ("insecure_skip_tls_verify: false\n", false),
        ("insecure_skip_tls_verify: true\n", true),
    ] {
        let raw: RawGitLabConfig = serde_yaml::from_str(&format!("{base}{suffix}")).unwrap();
        assert_eq!(raw.insecure_skip_tls_verify, expected);
        let value = serde_json::to_value(&raw).unwrap();
        assert_eq!(
            value.get("insecure_skip_tls_verify"),
            expected.then_some(&serde_json::Value::Bool(true))
        );
        let restored: RawGitLabConfig = serde_json::from_value(value).unwrap();
        assert_eq!(restored.insecure_skip_tls_verify, expected);
    }
}

#[test]
fn gitflic_rejects_gitlab_tls_flag_even_when_false() {
    for value in ["true", "false"] {
        let yaml = format!(
            "api_url: https://gitflic.example/api\nproject: group/project\ntoken: '${{GITFLIC_TOKEN}}'\nconnect_timeout: 5s\nrequest_timeout: 30s\ninsecure_skip_tls_verify: {value}\n"
        );
        assert!(
            serde_yaml::from_str::<RawGitFlicConfig>(&yaml).is_err(),
            "GitFlic accepted {value}"
        );
    }
}

#[test]
fn gitlab_tls_canonical_snapshot_roundtrip_preserves_flag_and_credential_refs() {
    for (flag, expected) in [
        ("", false),
        ("      insecure_skip_tls_verify: false\n", false),
        ("      insecure_skip_tls_verify: true\n", true),
    ] {
        let temp = tempfile::tempdir().unwrap();
        let path = temp.path().join("v8ci.yaml");
        fs::write(&path, format!("version: 2\ndefault_pipeline: release\ninfobase: {{ type: file }}\nrelease:\n  publish:\n    gitlab:\n      api_url: https://gitlab.example/api/v4\n      project: group/project\n      token: '${{GITLAB_TOKEN}}'\n      registry_token: '${{GITLAB_REGISTRY_TOKEN}}'\n      connect_timeout: 5s\n      request_timeout: 30s\n{flag}pipelines:\n  release: [v8.prepare, v8.make.cf, release.publish, v8.cleanup]\n")).unwrap();
        let env = TestEnv::default();
        let raw = load_config(&path, &env).unwrap();
        let snapshot = raw.canonical_snapshot(&Selection::default()).unwrap();
        let value = serde_json::to_value(&snapshot).unwrap();
        let encoded = serde_json::to_string(&value).unwrap();
        assert_eq!(
            encoded.contains("\"insecure_skip_tls_verify\":true"),
            expected
        );
        assert!(!encoded.contains("\"insecure_skip_tls_verify\":false"));
        assert!(encoded.contains("GITLAB_TOKEN"));
        assert!(encoded.contains("GITLAB_REGISTRY_TOKEN"));
        let restored: CanonicalConfigSnapshot = serde_json::from_value(value.clone()).unwrap();
        let v8_ci::config::RawConfig::V2(rehydrated) =
            restored.rehydrate(Box::new(TestEnv::default())).unwrap()
        else {
            panic!("expected v2 snapshot")
        };
        assert_eq!(
            rehydrated
                .release
                .publish
                .gitlab
                .unwrap()
                .insecure_skip_tls_verify,
            expected
        );
        assert_eq!(serde_json::to_value(restored).unwrap(), value);
        assert!(
            env.reads().is_empty(),
            "snapshot must not resolve credentials"
        );
    }
}

#[test]
fn raw_gitlab_debug_redacts_both_credentials() {
    let raw: v8_ci::config::RawGitLabConfig = serde_yaml::from_str("api_url: https://gitlab.example/api/v4\nproject: group/project\ntoken: tls-test-private-token\nregistry_token: tls-test-registry-secret\nconnect_timeout: 5s\nrequest_timeout: 30s\ninsecure_skip_tls_verify: true\n").unwrap();
    let debug = format!("{raw:?}");
    assert!(!debug.contains("tls-test-private-token"));
    assert!(!debug.contains("tls-test-registry-secret"));
}

#[test]
fn gitlab_tls_flag_reaches_resolved_provider_without_affecting_gitflic() {
    for expected in [false, true] {
        let mut raw = load_config(&fixture("schema-v2.yaml"), &env_for_fixtures()).unwrap();
        let v8_ci::config::RawConfig::V2(data) = &mut raw else {
            panic!("v2 fixture")
        };
        let old = data.release.publish.gitflic.take().unwrap();
        let mut value = serde_json::to_value(old).unwrap();
        value["insecure_skip_tls_verify"] = expected.into();
        data.release.publish.gitlab = Some(serde_json::from_value(value).unwrap());
        let config = resolve_config(
            raw,
            Selection {
                profile: None,
                pipeline: Some("ci-develop".into()),
            },
            &policy(),
        )
        .unwrap();
        assert_eq!(
            config
                .providers
                .release_publish
                .gitlab
                .as_ref()
                .unwrap()
                .insecure_skip_tls_verify,
            expected
        );
        assert!(config.providers.release_publish.gitflic.is_none());
    }
    let config = resolved("schema-v2.yaml");
    assert!(
        !config
            .providers
            .release_publish
            .gitflic
            .as_ref()
            .unwrap()
            .insecure_skip_tls_verify
    );
}

#[test]
fn pipeline_forms() {
    use serde_yaml::Value;
    use v8_ci::config::{RawConfig, decode_pipeline};

    let fixture = include_str!("fixtures/config/pipeline-blocks.yaml");
    let source: Value = serde_yaml::from_str(fixture).unwrap();
    let legacy_source: Value = serde_yaml::from_str("# comment\n[v8.prepare, v8.cleanup]").unwrap();
    let legacy = decode_pipeline(legacy_source.clone()).unwrap();
    assert_eq!(legacy.steps.len(), 2);
    assert_eq!(legacy.description, None);
    assert_eq!(serde_yaml::to_value(legacy).unwrap(), legacy_source);

    let rich = decode_pipeline(source["pipelines"]["ci"].clone()).unwrap();
    assert_eq!(rich.steps.len(), 8);
    assert_eq!(rich.description.as_deref(), Some("Проверки перед слиянием"));
    let encoded = serde_yaml::to_value(rich).unwrap();
    assert!(encoded["steps"][2].get("database").is_none());
    assert_eq!(encoded["steps"][5]["database"], Value::Null);
    assert_eq!(encoded["steps"][4]["database"].as_str(), Some("demo_sales"));
    assert!(serde_yaml::from_str::<RawConfig>(fixture).is_ok());
    assert!(serde_yaml::from_str::<RawConfig>(&fixture.replace("version: 2", "version: 1")).is_err());
    let invalid = fixture.replace("id: buy", "id: sales");
    assert!(serde_yaml::from_str::<RawConfig>(&invalid).is_err());
    let invalid = fixture.replace("database: null", "database: null, legacy_va_index: 2");
    assert!(serde_yaml::from_str::<RawConfig>(&invalid).is_err());

    let old = "version: 1\npipelines: {ci: [v8.prepare, v8.cleanup]}";
    let old: RawConfig = serde_yaml::from_str(old).unwrap();
    let snapshot = serde_yaml::to_value(old).unwrap();
    assert_eq!(snapshot["version"].as_u64(), Some(1));
    assert_eq!(snapshot["pipelines"]["ci"].as_sequence().unwrap().len(), 2);
}

#[test]
fn server_assignments() {
    use serde_yaml::Value;
    use v8_ci::config::{assignments, decode_pipeline};

    let fixture = include_str!("fixtures/config/pipeline-blocks.yaml");
    let yaml: Value = serde_yaml::from_str(fixture).unwrap();
    let pipeline = decode_pipeline(yaml["pipelines"]["ci"].clone()).unwrap();
    let mut server = resolved("server.yaml").infobase;
    let InfobaseConfig::Server(config) = &mut server else { unreachable!() };
    config.databases.syntax = Some("profile_syntax".into());
    config.databases.va = "profile_smoke,profile_sales,profile_buy,spare".into();
    assert!(assignments(&pipeline, &resolved("minimal-file.yaml").infobase).unwrap().is_empty());
    let bound = assignments(&pipeline, &server).unwrap();
    assert_eq!(bound["syntax"], "profile_syntax");
    assert_eq!(bound["buy"], "profile_buy");

    let InfobaseConfig::Server(config) = &mut server else { unreachable!() };
    config.databases.va = "profile_smoke,profile_sales, PROFILE_SALES ".into();
    assert!(matches!(assignments(&pipeline, &server),
        Err(ConfigError::DuplicateStageDatabase { stage, first }) if stage == "buy" && first == "sales"));
}

#[test]
fn expanded_catalog_resolves_database_for_selected_profile() {
    use v8_ci::config::{RawConfig, validate_structure};
    use v8_ci::planner::Planner;
    let fixture = include_str!("fixtures/config/pipeline-blocks.yaml");
    let mut document: serde_yaml::Value = serde_yaml::from_str(&fixture
        .replace("database: null", "database: demo_buy, databases_by_profile: {alternate: alt_buy, missing: null}")).unwrap();
    let server: serde_yaml::Value = serde_yaml::from_str(include_str!("fixtures/config/server.yaml")).unwrap();
    for profile in ["server", "alternate", "missing"] {
        document["profiles"][profile] = server["profiles"]["server"].clone();
        let databases = &mut document["profiles"][profile]["infobase"]["databases"];
        databases["syntax"] = "profile_syntax".into();
        databases["va"] = match profile {
            "server" => "first,second,server_buy",
            "alternate" => "alt_first,alt_second,alternate_buy",
            _ => "first,second",
        }.into();
    }
    let raw: RawConfig = serde_yaml::from_value(document).unwrap();
    for (profile, expected) in [("server", "server_buy"), ("alternate", "alternate_buy")] {
        let selection = Selection { pipeline: Some("ci".into()), ..Selection::profile(profile) };
        let structure = validate_structure(&raw, &selection).unwrap();
        let catalog = Planner::catalog(&structure).unwrap();
        let node = catalog.nodes.iter().find(|node| node.id.as_str() == "buy").unwrap();
        assert_eq!(node.database_reference.as_deref(), Some(expected));
    }
    let missing = Selection { pipeline: Some("ci".into()), ..Selection::profile("missing") };
    assert!(matches!(validate_structure(&raw, &missing), Err(ConfigError::StepDatabaseAssignment { stage, .. }) if stage == "buy"));
}

#[test]
fn expanded_catalog_preserves_stage_identity() {
    use v8_ci::config::{RawConfig, validate_structure};
    use v8_ci::domain::StepId;
    use v8_ci::planner::Planner;
    let yaml = include_str!("fixtures/config/pipeline-blocks.yaml");
    let raw: RawConfig = serde_yaml::from_str(yaml).unwrap();
    let selection = Selection { pipeline: Some("ci".into()), ..Selection::default() };
    let structure = validate_structure(&raw, &selection).unwrap();
    let catalog = Planner::catalog(&structure).unwrap();
    let report = catalog.nodes.iter().find(|node| node.id == StepId::new("report")).unwrap();
    for member in ["smoke", "sales", "buy"] {
        assert!(report.required_ids.contains(&StepId::new(member)));
    }
    let smoke = catalog.nodes.iter().find(|node| node.id == StepId::new("smoke")).unwrap();
    assert!(smoke.required_ids.contains(&StepId::new("syntax")));
    assert!(!smoke.required_ids.contains(&StepId::new("unit")));
    assert_eq!(catalog.nodes.iter().filter(|node| !node.selectable).count(), 2);
}

#[test]
fn expanded_catalog_resolves_server_references() {
    use serde_yaml::{Value, to_value};
    use v8_ci::config::{RawConfig, validate_structure};
    use v8_ci::domain::StepId;
    use v8_ci::planner::Planner;
    let yaml = include_str!("fixtures/config/pipeline-blocks.yaml")
        .replace("id: unit, step: v8.test.yaxunit, needs: [prep]", "id: unit, step: v8.test.yaxunit, needs: [prep], database: demo_unit")
        .replace("database: null", "legacy_va_index: 2");
    let mut expanded: Value = serde_yaml::from_str(&yaml).unwrap();
    let mut raw = to_value(load_config(&fixture("server.yaml"), &env_for_fixtures()).unwrap()).unwrap();
    raw["profiles"]["server"]["infobase"]["databases"]["va"] = Value::String("first, second, third".into());
    raw["profiles"]["server"]["infobase"]["databases"]["syntax"] = Value::String("profile_syntax".into());
    expanded["infobase"] = raw["profiles"]["server"]["infobase"].clone();
    let raw: RawConfig = serde_yaml::from_value(expanded).unwrap();
    let selection = Selection { pipeline: Some("ci".into()), ..Selection::default() };
    let structure = validate_structure(&raw, &selection).unwrap();
    let catalog = Planner::catalog(&structure).unwrap();
    let assigned = |id| catalog.nodes.iter().find(|node| node.id == StepId::new(id)).unwrap().database_reference.as_deref();
    assert_eq!(assigned("prep"), Some("example-project_ci_prepare"));
    assert_eq!(assigned("buy"), Some("third"));
}

#[test]
fn expanded_selection_requires_a_test_for_report() {
    use serde_yaml::Value;
    use v8_ci::config::{RawConfig, validate_structure};
    use v8_ci::domain::{SelectionError, StageSelection, StepId};
    use v8_ci::planner::Planner;
    let mut yaml: Value = serde_yaml::from_str(include_str!("fixtures/config/pipeline-blocks.yaml")).unwrap();
    yaml["pipelines"]["ci"]["steps"][6].as_mapping_mut().unwrap().remove("needs");
    let raw: RawConfig = serde_yaml::from_value(yaml).unwrap();
    let request = Selection { pipeline: Some("ci".into()), ..Selection::default() };
    let catalog = Planner::catalog(&validate_structure(&raw, &request).unwrap()).unwrap();
    assert!(matches!(
        catalog.validate(&StageSelection { ids: [StepId::new("report")].into() }),
        Err(SelectionError::ReportWithoutTests)
    ));
}

#[test]
fn expanded_selection_includes_only_its_vanessa_completion() {
    use v8_ci::config::{RawConfig, validate_structure};
    use v8_ci::domain::{StageSelection, StepId};
    use v8_ci::planner::Planner;
    let yaml = include_str!("fixtures/config/pipeline-blocks.yaml");
    let raw: RawConfig = serde_yaml::from_str(yaml).unwrap();
    let request = Selection { pipeline: Some("ci".into()), ..Selection::default() };
    let catalog = Planner::catalog(&validate_structure(&raw, &request).unwrap()).unwrap();
    let subset = StageSelection { ids: ["prep", "syntax", "smoke"].into_iter().map(StepId::new).collect() };
    let included = catalog.execution_ids(&subset).unwrap();
    assert!(included.contains(&StepId::new("v8.test.va.barrier.basic")));
    assert!(!included.contains(&StepId::new("v8.test.va.barrier.business")));
}

#[test]
fn legacy_server_catalog_checks_only_selected_pipeline_assignments() {
    use serde_yaml::Value;
    use v8_ci::config::{RawConfig, validate_structure};
    let mut yaml: Value = serde_yaml::from_str(include_str!("fixtures/config/server.yaml")).unwrap();
    yaml["profiles"]["server"]["infobase"]["databases"]["va"] = Value::String("first, second".into());
    yaml["pipelines"]["parallel"] = serde_yaml::from_str("[v8.prepare, v8.test.va, v8.test.va]").unwrap();
    let raw: RawConfig = serde_yaml::from_value(yaml).unwrap();
    let request = Selection { pipeline: Some("parallel".into()), ..Selection::default() };
    assert!(validate_structure(&raw, &request).is_ok());
    let structure = validate_structure(&raw, &Selection::default()).unwrap();
    let catalog = v8_ci::planner::Planner::catalog(&structure).unwrap();
    let va = catalog.nodes.iter().find(|node| node.id.as_str() == "v8.test.va").unwrap();
    assert_eq!(va.database_reference.as_deref(), Some("first"));
}


#[test]
fn missing_first_va_does_not_move_second_va_database_in_selected_run() {
    use v8_ci::config::{RawConfig, resolve_config_for_selection, validate_structure};
    use v8_ci::domain::{StageSelection, StepId};
    use v8_ci::planner::Planner;
    for expanded in [false, true] {
        let mut yaml: serde_yaml::Value = serde_yaml::from_str(include_str!("fixtures/config/server.yaml")).unwrap();
        yaml["version"] = 2.into();
        yaml["profiles"]["server"]["infobase"]["databases"]["va"] = ", second, spare".into();
        yaml["pipelines"]["ci"] = serde_yaml::from_str(if expanded {
            "steps: [{id: prep, step: v8.prepare}, {id: first, step: v8.test.va, needs: [prep]}, {id: second, step: v8.test.va, needs: [prep]}]"
        } else {
            "[v8.prepare, v8.test.va, v8.test.va, v8.cleanup]"
        }).unwrap();
        let folder = tempfile::tempdir_in(fixture("server.yaml").parent().unwrap()).unwrap();
        let path = folder.path().join("v8ci.yaml");
        std::fs::write(&path, serde_yaml::to_string(&yaml).unwrap()).unwrap();
        let raw: RawConfig = load_config(&path, &env_for_fixtures()).unwrap();
        let request = Selection::default();
        let (prepare, first, second) = if expanded {
            ("prep", "first", "second")
        } else {
            ("v8.prepare", "v8.test.va.1", "v8.test.va.2")
        };
        let full = validate_structure(&raw, &request);
        assert!(matches!(&full,            Err(ConfigError::StepDatabaseAssignment { stage, .. }) if stage == first), "{full:?}");
        // The pure catalog stays available while resolving the selected stages.
        let structure = v8_ci::config::selection_structure(&raw, &request).unwrap();
        let catalog = Planner::catalog(&structure).unwrap();
        let selection = StageSelection { ids: [prepare, second].into_iter().map(StepId::new).collect() };
        let config = resolve_config_for_selection(raw, request, &catalog, &selection, &policy()).unwrap();
        let plan = Planner::build(&config, "ci").unwrap();
        assert_eq!(plan.node(&StepId::new(second)).unwrap().database_reference(), Some("second"));
        assert!(plan.node(&StepId::new(first)).is_none());
    }
}
