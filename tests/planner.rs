use std::collections::BTreeMap;
use std::path::PathBuf;
use std::time::Duration;

use v8_ci::config::{ExecSpec, PipelineConfig, SecretString, StepKind, StepSpec};
use v8_ci::domain::{
    ArtifactKind, Completion, Dependency, Plan, PlanNode, StepId, StepOrdinal, StepPayload,
};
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

#[test]
fn plans_parallel_tests_and_terminal_report_fan_in() {
    let plan = Planner::build(&pipeline(vec![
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
    let plan = Planner::build(&pipeline(vec![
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
        Planner::build(&pipeline(vec![
            built_in(StepKind::Prepare),
            built_in(StepKind::Prepare),
        ])),
        Err(PlannerError::DuplicateIdentity { .. })
    ));
    assert!(matches!(
        Planner::build(&pipeline(vec![built_in(StepKind::Yaxunit)])),
        Err(PlannerError::MissingArtifactProducer { .. })
    ));
    assert!(matches!(
        Planner::build(&pipeline(vec![built_in(StepKind::ReportPublish)])),
        Err(PlannerError::ReportWithoutTests)
    ));
    assert!(matches!(
        Planner::build(&pipeline(vec![built_in(StepKind::ReleasePublish)])),
        Err(PlannerError::ReleaseWithoutArtifact)
    ));
}

#[test]
fn graph_constructor_detects_cycles() {
    let first = PlanNode::new(
        id("first"),
        StepOrdinal::new(0),
        StepPayload::BuiltIn {
            kind: StepKind::Prepare,
            timeout: None,
            retry: 0,
        },
        vec![Dependency::artifact(
            id("second"),
            ArtifactKind::PreparedInfobase,
        )],
    );
    let second = PlanNode::new(
        id("second"),
        StepOrdinal::new(1),
        StepPayload::BuiltIn {
            kind: StepKind::Yaxunit,
            timeout: None,
            retry: 0,
        },
        vec![Dependency::artifact(
            id("first"),
            ArtifactKind::PreparedInfobase,
        )],
    );

    assert!(matches!(
        Plan::try_new(vec![first, second]),
        Err(PlannerError::Cycle)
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
    let plan = Planner::build(&pipeline(vec![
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
    let plan = Planner::build(&pipeline(vec![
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
    env.insert("TOKEN".to_owned(), SecretString::new("do-not-leak"));
    let config = pipeline(vec![StepSpec::Exec(ExecSpec {
        command: PathBuf::from("tools/check"),
        args: vec!["do-not-leak".to_owned()],
        cwd: PathBuf::from("project"),
        env,
        timeout: Some(Duration::from_secs(7)),
    })]);

    let first = serde_json::to_vec(&Planner::build(&config).expect("first plan"))
        .expect("serialize first plan");
    let second = serde_json::to_vec(&Planner::build(&config).expect("second plan"))
        .expect("serialize second plan");

    assert_eq!(first, second);
    assert!(!String::from_utf8_lossy(&first).contains("do-not-leak"));
}

#[test]
fn graph_constructor_rejects_a_missing_node_reference() {
    let node = PlanNode::new(
        id("consumer"),
        StepOrdinal::new(0),
        StepPayload::BuiltIn {
            kind: StepKind::Yaxunit,
            timeout: None,
            retry: 0,
        },
        vec![Dependency::artifact(
            id("missing"),
            ArtifactKind::PreparedInfobase,
        )],
    );

    assert!(matches!(
        Plan::try_new(vec![node]),
        Err(PlannerError::MissingNodeReference { .. })
    ));
}
