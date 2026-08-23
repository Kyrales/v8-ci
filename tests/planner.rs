use std::collections::{BTreeMap, BTreeSet};
use std::path::{Path, PathBuf};
use std::time::Duration;

use v8_ci::config::{
    load_config, resolve_config, EnvError, EnvSource, ExecSpec, HostPolicy, PipelineConfig,
    SecretString, Selection, StepKind, StepSpec,
};
use v8_ci::domain::{ArtifactKind, Completion, Dependency, StepId, StepPayload};
use v8_ci::planner::{Planner, PlannerError};

fn built_in(step: StepKind) -> StepSpec {
    StepSpec::BuiltIn {
        step,
        timeout: None,
        retry: 0,
    }
}

fn pipeline(steps: Vec<StepSpec>) -> PipelineConfig {
    PipelineConfig { steps }
}

fn id(value: &str) -> StepId {
    StepId::new(value)
}

#[derive(Clone)]
struct PlannerEnv(BTreeMap<String, String>);

impl EnvSource for PlannerEnv {
    fn get(&self, name: &str) -> Result<Option<String>, EnvError> {
        Ok(self.0.get(name).cloned())
    }

    fn clone_box(&self) -> Box<dyn EnvSource> {
        Box::new(self.clone())
    }
}

fn resolved_config() -> v8_ci::config::ResolvedConfig {
    let fixture_root = Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/fixtures/config");
    let seed = fixture_root.join("base.1CD");
    let env = PlannerEnv(BTreeMap::from([
        ("FILE_SEED".to_owned(), seed.to_string_lossy().into_owned()),
        ("FILE_PASSWORD".to_owned(), "config-secret".to_owned()),
    ]));
    let mut policy = HostPolicy::deny_all();
    policy.allowed_env = BTreeSet::from(["FILE_SEED".to_owned(), "FILE_PASSWORD".to_owned()]);
    let raw = load_config(&fixture_root.join("minimal-file.yaml"), &env).expect("load config");
    resolve_config(raw, Selection::default(), &policy).expect("resolve config")
}

#[test]
fn selects_an_explicit_named_pipeline_and_rejects_unknown_names() {
    let config = resolved_config();

    assert!(Planner::build(&config, "ci").is_ok());
    assert!(matches!(
        Planner::build(&config, "missing"),
        Err(PlannerError::UnknownPipeline { name }) if name == "missing"
    ));
}

#[test]
fn plans_parallel_tests_and_terminal_report_fan_in() {
    let plan = Planner::build_pipeline(&pipeline(vec![
        built_in(StepKind::Prepare),
        built_in(StepKind::Yaxunit),
        built_in(StepKind::Va),
        built_in(StepKind::ReportPublish),
    ]))
    .expect("valid CI graph");

    assert_eq!(
        plan.dependencies(&id("v8.test.yaxunit")),
        Some(
            &[Dependency::artifact(
                id("v8.prepare"),
                ArtifactKind::PreparedInfobase,
            )][..]
        )
    );
    assert_eq!(
        plan.dependencies(&id("v8.test.va")),
        Some(
            &[Dependency::artifact(
                id("v8.prepare"),
                ArtifactKind::PreparedInfobase,
            )][..]
        )
    );
    assert_eq!(
        plan.ready_after(&[Completion::artifact_succeeded(id("v8.prepare"))]),
        vec![id("v8.test.yaxunit"), id("v8.test.va")]
    );
    assert!(!plan
        .ready_after(&[
            Completion::artifact_succeeded(id("v8.prepare")),
            Completion::terminal(id("v8.test.yaxunit")),
        ])
        .contains(&id("report.publish")));
    assert!(plan
        .ready_after(&[
            Completion::artifact_succeeded(id("v8.prepare")),
            Completion::terminal(id("v8.test.yaxunit")),
            Completion::terminal(id("v8.test.va")),
        ])
        .contains(&id("report.publish")));
}

#[test]
fn ordinal_orders_ready_tests_without_creating_a_dependency() {
    let plan = Planner::build_pipeline(&pipeline(vec![
        built_in(StepKind::Prepare),
        built_in(StepKind::Yaxunit),
        built_in(StepKind::Va),
    ]))
    .expect("valid test graph");

    assert_eq!(
        plan.ready_after(&[Completion::artifact_succeeded(id("v8.prepare"))]),
        vec![id("v8.test.yaxunit"), id("v8.test.va")]
    );
    assert!(!plan
        .dependencies(&id("v8.test.va"))
        .unwrap_or_default()
        .contains(&Dependency::artifact(
            id("v8.test.yaxunit"),
            ArtifactKind::PreparedInfobase
        )));
}

#[test]
fn rejects_invalid_registry_graphs_with_typed_errors() {
    assert!(matches!(
        Planner::build_pipeline(&pipeline(vec![
            built_in(StepKind::Prepare),
            built_in(StepKind::Prepare),
        ])),
        Err(PlannerError::DuplicateIdentity { .. })
    ));
    assert!(matches!(
        Planner::build_pipeline(&pipeline(vec![built_in(StepKind::Yaxunit)])),
        Err(PlannerError::MissingArtifactProducer { .. })
    ));
    assert!(matches!(
        Planner::build_pipeline(&pipeline(vec![built_in(StepKind::ReportPublish)])),
        Err(PlannerError::ReportWithoutTests)
    ));
    assert!(matches!(
        Planner::build_pipeline(&pipeline(vec![built_in(StepKind::ReleasePublish)])),
        Err(PlannerError::ReleaseWithoutArtifact)
    ));
}

#[test]
fn retains_explicit_exec_payload_with_unique_identity_and_no_dependencies() {
    let first = ExecSpec {
        command: PathBuf::from("tools/first"),
        args: vec!["--first".to_owned()],
        cwd: PathBuf::from("project"),
        env: BTreeMap::new(),
        timeout: Some(Duration::from_secs(5)),
    };
    let second = ExecSpec {
        command: PathBuf::from("tools/second"),
        args: vec!["--second".to_owned()],
        cwd: PathBuf::from("project/subdir"),
        env: BTreeMap::new(),
        timeout: None,
    };
    let plan = Planner::build_pipeline(&pipeline(vec![
        StepSpec::Exec(first),
        built_in(StepKind::MakeCf),
        StepSpec::Exec(second),
    ]))
    .expect("exec nodes are independent");

    assert_eq!(
        plan.ready_after(&[]),
        vec![id("exec.0"), id("v8.make.cf"), id("exec.2")]
    );
    let exec = plan.node(&id("exec.2")).expect("second exec node");
    assert!(exec.dependencies().is_empty());
    match exec.payload() {
        StepPayload::Exec(spec) => {
            assert_eq!(spec.command, PathBuf::from("tools/second"));
            assert_eq!(spec.args, ["--second"]);
            assert_eq!(spec.cwd, PathBuf::from("project/subdir"));
            assert_eq!(spec.timeout, None);
        }
        StepPayload::BuiltIn { .. } => panic!("expected retained exec payload"),
    }
}

#[test]
fn notify_waits_for_terminal_outcomes_of_all_preceding_nodes() {
    let plan = Planner::build_pipeline(&pipeline(vec![
        built_in(StepKind::Prepare),
        built_in(StepKind::Yaxunit),
        built_in(StepKind::NotifySend),
    ]))
    .expect("valid notification graph");

    assert_eq!(
        plan.dependencies(&id("notify.send")),
        Some(
            &[Dependency::pipeline_terminal(vec![
                id("v8.prepare"),
                id("v8.test.yaxunit"),
            ])][..]
        )
    );
    assert!(!plan
        .ready_after(&[Completion::terminal(id("v8.prepare"))])
        .contains(&id("notify.send")));
    assert!(plan
        .ready_after(&[
            Completion::terminal(id("v8.prepare")),
            Completion::terminal(id("v8.test.yaxunit")),
        ])
        .contains(&id("notify.send")));
}

#[test]
fn repeated_json_is_identical_and_contains_no_exec_secrets() {
    let mut env = BTreeMap::new();
    env.insert("TOKEN".to_owned(), SecretString::new("env-secret"));
    let config = pipeline(vec![StepSpec::Exec(ExecSpec {
        command: PathBuf::from("command-secret"),
        args: vec!["argument-secret".to_owned()],
        cwd: PathBuf::from("cwd-secret"),
        env,
        timeout: Some(Duration::from_secs(7)),
    })]);

    let plan = Planner::build_pipeline(&config).expect("first plan");
    let first = serde_json::to_vec(&plan).expect("serialize first plan");
    let second = serde_json::to_vec(&Planner::build_pipeline(&config).expect("second plan"))
        .expect("serialize second plan");
    let debug = format!("{plan:?}");

    assert_eq!(first, second);
    for secret in [
        "command-secret",
        "argument-secret",
        "cwd-secret",
        "env-secret",
    ] {
        assert!(!String::from_utf8_lossy(&first).contains(secret));
        assert!(!debug.contains(secret));
    }
}
