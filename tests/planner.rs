use std::collections::{BTreeMap, BTreeSet};
use std::path::{Path, PathBuf};
use std::time::Duration;

use v8_ci::config::{
    AllureConfig, EnvError, EnvSource, ExecSpec, HostPolicy, LockConfig, LockMode, PipelineConfig,
    PublishMode, SecretString, Selection, StepKind, StepSpec, load_config, resolve_config,
};
use v8_ci::domain::{
    ArtifactKind, Completion, Dependency, ExecutablePlanSnapshotV1, StepId, StepPayload,
};
use v8_ci::planner::{Planner, PlannerError};

fn built_in(step: StepKind) -> StepSpec {
    StepSpec::BuiltIn {
        needs: None,
        va_selection: None,
        extensions: None,
        step,
        timeout: None,
        retry: 0,
    }
}

#[test]
fn sonar_graph_is_independent_of_prepare_and_make_cf() {
    let mut config = pipeline(vec![
        built_in(StepKind::Prepare),
        built_in(StepKind::SonarScan),
        built_in(StepKind::MakeCf),
    ]);
    config.pipelines.get_mut("ci").unwrap().execution_mode =
        v8_ci::config::PipelineExecutionMode::Graph;
    if let StepSpec::BuiltIn { needs, .. } = &mut config.pipelines.get_mut("ci").unwrap().steps[1] {
        *needs = Some(vec![]);
    }
    let plan = Planner::build(&config, "ci").unwrap();
    let sonar = plan
        .nodes()
        .iter()
        .find(|n| n.id().as_str() == "sonar.scan")
        .unwrap();
    assert!(sonar.dependencies().is_empty());
    let make = plan
        .nodes()
        .iter()
        .find(|n| n.id().as_str() == "v8.make.cf")
        .unwrap();
    assert!(!make.dependencies().iter().any(
        |d| matches!(d,Dependency::Artifact { producer,.. } if producer.as_str()=="sonar.scan")
    ));
}

#[test]
fn sonar_explicit_report_dependencies_and_terminal_cleanup_are_preserved() {
    let config = graph_config(vec![
        built_in(StepKind::Prepare),
        built_in(StepKind::Yaxunit),
        needs_step(StepKind::SonarScan, &["v8.test.yaxunit"]),
        built_in(StepKind::NotifySend),
        built_in(StepKind::Cleanup),
    ]);
    let plan = Planner::build(&config, "ci").unwrap();
    assert!(plan.dependencies(&id("sonar.scan")).unwrap().iter().any(|d| matches!(d, Dependency::PipelineTerminal { nodes } if nodes.contains(&id("v8.test.yaxunit")))));
    for stage in ["notify.send", "v8.cleanup"] {
        assert!(plan.dependencies(&id(stage)).unwrap().iter().any(|d| matches!(d, Dependency::PipelineTerminal { nodes } if nodes.contains(&id("sonar.scan")))));
    }
}

#[test]
fn sonar_is_not_required_when_only_cleanup_is_selected() {
    let yaml = "version: 2\ndefault_pipeline: ci\nexecutor: {type: docker, image: '${UNAVAILABLE}'}\nsonar: {server_url: '${UNAVAILABLE}', scanner: {image: '${UNAVAILABLE}'}}\npipelines:\n  ci: [v8.prepare, sonar.scan, v8.cleanup]\n";
    let structure = selection_structure(yaml).unwrap();
    let catalog = Planner::catalog(&structure).unwrap();
    let selected = only(&["v8.cleanup"]);
    let config = v8_ci::config::resolve_config_for_selection(
        serde_yaml::from_str(yaml).unwrap(),
        Selection::default(),
        &catalog,
        &selected,
        &HostPolicy::deny_all(),
    )
    .unwrap();
    assert!(config.sonar.is_none());
    assert_eq!(
        Planner::build_selected(&config, &structure, &selected)
            .unwrap()
            .nodes()
            .len(),
        1
    );
}

#[test]
fn sonar_preserves_legacy_order_and_does_not_count_as_test_for_reports() {
    let config = pipeline(vec![
        built_in(StepKind::Prepare),
        built_in(StepKind::SonarScan),
        built_in(StepKind::Syntax),
        built_in(StepKind::Cleanup),
    ]);
    let plan = Planner::build(&config, "ci").unwrap();
    let ids = plan
        .nodes()
        .iter()
        .map(|n| n.id().as_str())
        .collect::<Vec<_>>();
    assert_eq!(ids, ["v8.prepare", "sonar.scan", "v8.syntax", "v8.cleanup"]);
    let config = graph_config(vec![
        built_in(StepKind::Prepare),
        built_in(StepKind::SonarScan),
        built_in(StepKind::ReportPublish),
        built_in(StepKind::Cleanup),
    ]);
    assert!(Planner::build(&config, "ci").is_err());
}

fn selection_structure(
    yaml: &str,
) -> Result<v8_ci::config::PipelineStructure, v8_ci::config::ConfigError> {
    let raw = serde_yaml::from_str(yaml).unwrap();
    v8_ci::config::validate_structure(&raw, &Selection::default())
}

#[test]
fn release_requires_all_declared_builders() {
    let structure = selection_structure(
        "version: 2\ndefault_pipeline: ci\npipelines:\n  ci: [v8.make.cf, v8.make.cfe, release.publish]\n",
    )
    .unwrap();
    let catalog = Planner::catalog(&structure).unwrap();
    assert!(
        catalog
            .validate(&only(&["v8.make.cf", "v8.make.cfe", "release.publish"]))
            .is_ok()
    );
    assert!(
        catalog
            .validate(&only(&["v8.make.cf", "release.publish"]))
            .is_err()
    );
    assert!(
        catalog
            .validate(&only(&["v8.make.cfe", "release.publish"]))
            .is_err()
    );
}

#[test]
fn executable_plan_round_trips_cfe_options() {
    let raw = serde_yaml::from_str(
        "version: 2\ninfobase: {type: file}\npipelines:\n  ci: [{step: v8.make.cfe, extensions: [Колонтитулы], timeout: 6m}, release.publish]\n",
    )
    .unwrap();
    let config = resolve_config(raw, Selection::default(), &HostPolicy::deny_all()).unwrap();
    let plan = Planner::build(&config, "ci").unwrap();
    let bytes =
        serde_json::to_vec(&v8_ci::domain::ExecutablePlanSnapshot::from_plan(&plan)).unwrap();
    let restored = v8_ci::domain::ExecutablePlanSnapshot::decode_strict(&bytes)
        .unwrap()
        .into_plan()
        .unwrap();
    assert_eq!(
        restored.node(&id("v8.make.cfe")).unwrap().extensions(),
        Some(&["Колонтитулы".to_owned()][..])
    );
    assert_eq!(
        restored.dependencies(&id("release.publish")).unwrap(),
        [Dependency::artifact(
            id("v8.make.cfe"),
            ArtifactKind::CfeArtifacts
        )]
    );
}

#[test]
fn catalog_without_runtime_inputs() {
    // Resolving any runtime input, or serializing executable bodies, breaks bootstrap.
    let structure = selection_structure(r#"
version: 2
default_pipeline: ci
executor: { type: docker, image: '${NO_IMAGE}' }
infobase: { type: file, seed: '${NO_SEED}', password: '${NO_PASSWORD}' }
report:
  publish:
    allure: { service_url: '${NO_URL}', project_id: '${NO_PROJECT}', request_timeout: 30s, locks: {root: '${NO_LOCK}'} }
pipelines:
  ci:
    - v8.prepare
    - { step: v8.syntax, needs: [] }
    - { step: exec, command: '${NO_COMMAND}', args: ['private-body'], env: [NO_EXEC_ENV] }
    - report.publish
    - v8.cleanup
"#).unwrap();
    let catalog = Planner::catalog(&structure).unwrap();
    assert_eq!(
        catalog
            .nodes
            .iter()
            .map(|n| n.id.as_str())
            .collect::<Vec<_>>(),
        [
            "v8.prepare",
            "v8.syntax",
            "exec.2",
            "report.publish",
            "v8.cleanup"
        ]
    );
    assert_eq!(catalog.nodes[1].required_ids, [id("v8.prepare")]);
    assert!(catalog.nodes[4].required_ids.is_empty());
    let json = serde_json::to_string(&catalog).unwrap();
    for forbidden in [
        "NO_IMAGE",
        "NO_PASSWORD",
        "NO_EXEC_ENV",
        "private-body",
        "NO_COMMAND",
    ] {
        assert!(!json.contains(forbidden), "leaked {forbidden}");
    }
}

#[test]
fn catalog_rejects_invalid_unselected_structure() {
    for steps in [
        "[{step: v8.prepare, needs: [v8.syntax]}, {step: v8.syntax, needs: [v8.prepare]}, v8.cleanup]",
        "[v8.prepare, {step: v8.syntax, needs: [v8.test.yaxunit]}, v8.cleanup]",
        "[v8.prepare, v8.syntax, v8.syntax, v8.cleanup]",
        "[v8.prepare, v8.test.va, v8.syntax, v8.test.va, v8.cleanup]",
        "[v8.prepare, {step: v8.syntax, command: forbidden}, v8.cleanup]",
        "[v8.prepare, {step: exec, command: cmd, needs: []}, v8.cleanup]",
        "[v8.prepare, {step: exec, command: cmd, timeout: nonsense}, v8.cleanup]",
    ] {
        let yaml = format!("version: 2\ndefault_pipeline: ci\npipelines:\n  ci: {steps}\n");
        assert!(selection_structure(&yaml).is_err(), "accepted {steps}");
    }
}

#[test]
fn catalog_validates_syntax_flags_without_opening_exception_file() {
    let yaml = "version: 2\ndefault_pipeline: ci\nsyntax: {exception_file: missing.txt, modes: [server]}\npipelines:\n  ci: [v8.prepare, v8.syntax, v8.cleanup]\n";
    assert!(selection_structure(yaml).is_ok());
    assert!(selection_structure(&yaml.replace("[server]", "[unsupported]")).is_err());
}

fn only(ids: &[&str]) -> v8_ci::domain::StageSelection {
    v8_ci::domain::StageSelection {
        ids: ids.iter().map(|value| id(value)).collect(),
    }
}

#[test]
fn selection_is_exact_not_closure() {
    use v8_ci::domain::SelectionError;
    let structure = selection_structure(
        "version: 2\ndefault_pipeline: ci\npipelines:\n  ci: [v8.prepare, v8.syntax, v8.cleanup]\n",
    )
    .unwrap();
    let catalog = Planner::catalog(&structure).unwrap();
    let selected = only(&["v8.syntax"]);
    let before = selected.clone();
    assert!(matches!(
        catalog.validate(&selected),
        Err(SelectionError::MissingRequired { .. })
    ));
    assert_eq!(selected, before);
    assert!(catalog.validate(&only(&[])).is_err());
    assert!(catalog.validate(&only(&["unknown"])).is_err());
    assert!(
        catalog
            .validate(&only(&["v8.prepare", "v8.syntax"]))
            .is_ok()
    );
}

#[test]
fn selected_report_waits_only_selected_tests_and_keeps_original_ids() {
    let config = graph_config(vec![
        built_in(StepKind::Prepare),
        needs_step(StepKind::Syntax, &[]),
        built_in(StepKind::Yaxunit),
        built_in(StepKind::Va),
        built_in(StepKind::Va),
        StepSpec::Exec(ExecSpec {
            command: "check".into(),
            args: Vec::new(),
            cwd: ".".into(),
            env: BTreeMap::new(),
            timeout: None,
        }),
        built_in(StepKind::ReportPublish),
        built_in(StepKind::Cleanup),
    ]);
    let selected = only(&["v8.prepare", "v8.test.va.2", "exec.5", "report.publish"]);
    let full = Planner::build(&config, "ci").unwrap();
    let plan = Planner::select(&full, &selected).unwrap();
    assert_eq!(
        plan.nodes()
            .iter()
            .map(|n| n.id().as_str())
            .collect::<Vec<_>>(),
        [
            "v8.prepare",
            "v8.test.va.2",
            "v8.test.va.barrier",
            "exec.5",
            "report.publish"
        ]
    );
    assert_eq!(
        plan.node(&id("v8.test.va.2"))
            .unwrap()
            .va_group()
            .unwrap()
            .index,
        1
    );
    assert_eq!(
        plan.node(&id("exec.5")).unwrap().ordinal(),
        full.node(&id("exec.5")).unwrap().ordinal()
    );
    assert!(plan.dependencies(&id("report.publish")).unwrap().contains(
        &Dependency::all_selected_tests_terminal(vec![id("v8.test.va.2")])
    ));
    assert_eq!(
        plan.dependencies(&id("exec.5")).unwrap(),
        [Dependency::pipeline_terminal(vec![
            id("v8.prepare"),
            id("v8.test.va.2"),
            id("v8.test.va.barrier")
        ])]
    );
}

#[test]
fn selection_preserves_explicit_needs_and_rejects_report_without_tests() {
    let config = graph_config(vec![
        built_in(StepKind::Prepare),
        built_in(StepKind::Yaxunit),
        needs_step(StepKind::Va, &["v8.test.yaxunit"]),
        built_in(StepKind::ReportPublish),
        built_in(StepKind::Cleanup),
    ]);
    let plan = Planner::build(&config, "ci").unwrap();
    assert!(Planner::select(&plan, &only(&["v8.prepare", "v8.test.va"])).is_err());
    assert!(Planner::select(&plan, &only(&["report.publish"])).is_err());
    assert!(Planner::select(&plan, &only(&["v8.cleanup"])).is_ok());
}

#[test]
fn legacy_subset_preserves_original_make_cf_requirement() {
    let mut config = config_with_steps(vec![
        built_in(StepKind::Prepare),
        built_in(StepKind::Yaxunit),
        built_in(StepKind::MakeCf),
        built_in(StepKind::Cleanup),
    ]);
    config.version = 2;
    let plan = Planner::build(&config, "ci").unwrap();
    let selected = Planner::select(&plan, &only(&["v8.prepare", "v8.make.cf"])).unwrap();
    assert!(
        selected
            .dependencies(&id("v8.make.cf"))
            .unwrap()
            .contains(&Dependency::artifact(
                id("v8.prepare"),
                ArtifactKind::PreparedInfobase
            ))
    );
    let v1 = Planner::build(&config_with_steps(vec![built_in(StepKind::MakeCf)]), "ci").unwrap();
    assert!(Planner::select(&v1, &only(&["v8.make.cf"])).is_ok());
}

#[test]
fn scoped_resolution_does_not_read_unselected_exec_or_publication_inputs() {
    let yaml = r#"
version: 2
default_pipeline: ci
infobase: {type: file}
pipelines:
  ci:
    - v8.prepare
    - {step: v8.syntax, needs: []}
    - {step: exec, command: '${UNAVAILABLE_COMMAND}', env: [UNAVAILABLE_SECRET]}
    - report.publish
    - v8.cleanup
report:
  publish:
    allure: {service_url: '${UNAVAILABLE_URL}', project_id: '${UNAVAILABLE_PROJECT}', request_timeout: 30s, locks: {root: '${UNAVAILABLE_LOCK}'}}
"#;
    let structure = selection_structure(yaml).unwrap();
    let catalog = Planner::catalog(&structure).unwrap();
    let selected = only(&["v8.prepare", "v8.syntax"]);
    let config = v8_ci::config::resolve_config_for_selection(
        serde_yaml::from_str(yaml).unwrap(),
        Selection::default(),
        &catalog,
        &selected,
        &HostPolicy::deny_all(),
    )
    .unwrap();
    let plan = Planner::build_selected(&config, &structure, &selected).unwrap();
    assert_eq!(
        plan.nodes()
            .iter()
            .map(|node| node.id().as_str())
            .collect::<Vec<_>>(),
        ["v8.prepare", "v8.syntax"]
    );
    assert!(config.allure.is_none());
    let publication = only(&["v8.prepare", "v8.syntax", "report.publish"]);
    assert!(
        v8_ci::config::resolve_config_for_selection(
            serde_yaml::from_str(yaml).unwrap(),
            Selection::default(),
            &catalog,
            &publication,
            &HostPolicy::deny_all()
        )
        .is_err()
    );
}

#[test]
fn expanded_exec_subset_requires_its_configured_executor() {
    let yaml = r#"
version: 2
default_pipeline: ci
executor: {type: docker, image: ci:stable}
pipelines:
  ci:
    steps:
      - {id: prep, step: v8.prepare}
      - {id: check, step: exec, command: tools/check}
"#;
    let structure = selection_structure(yaml).unwrap();
    let catalog = Planner::catalog(&structure).unwrap();
    let config = v8_ci::config::resolve_config_for_selection(
        serde_yaml::from_str(yaml).unwrap(),
        Selection::default(),
        &catalog,
        &only(&["check"]),
        &HostPolicy::deny_all(),
    )
    .unwrap();
    assert!(matches!(config.executor, v8_ci::config::ExecutorConfig::Docker(_)));
}

#[test]
fn cleanup_only_does_not_require_infobase_or_executor_credentials() {
    let yaml = "version: 2\ndefault_pipeline: ci\nexecutor: {type: docker, image: '${UNAVAILABLE}'}\npipelines:\n  ci: [v8.prepare, v8.syntax, v8.cleanup]\n";
    let structure = selection_structure(yaml).unwrap();
    let catalog = Planner::catalog(&structure).unwrap();
    let selected = only(&["v8.cleanup"]);
    let config = v8_ci::config::resolve_config_for_selection(
        serde_yaml::from_str(yaml).unwrap(),
        Selection::default(),
        &catalog,
        &selected,
        &HostPolicy::deny_all(),
    )
    .unwrap();
    assert_eq!(
        Planner::build_selected(&config, &structure, &selected)
            .unwrap()
            .nodes()
            .len(),
        1
    );
}

#[test]
fn explicit_needs_va_requires_all_original_groups() {
    let config = graph_config(vec![
        built_in(StepKind::Prepare),
        built_in(StepKind::Va),
        built_in(StepKind::Va),
        needs_step(StepKind::ReportPublish, &["v8.test.va"]),
        built_in(StepKind::Cleanup),
    ]);
    let full = Planner::build(&config, "ci").unwrap();
    assert!(
        Planner::select(
            &full,
            &only(&["v8.prepare", "v8.test.va.2", "report.publish"])
        )
        .is_err()
    );
    assert!(
        Planner::select(
            &full,
            &only(&[
                "v8.prepare",
                "v8.test.va.1",
                "v8.test.va.2",
                "report.publish"
            ])
        )
        .is_ok()
    );
    assert!(Planner::select(&full, &only(&["v8.test.va.barrier"])).is_err());
}

#[test]
fn legacy_subset_preserves_order_not_prefix() {
    let config = config_with_steps(vec![
        built_in(StepKind::Prepare),
        built_in(StepKind::Yaxunit),
        built_in(StepKind::Va),
        built_in(StepKind::NotifySend),
        built_in(StepKind::Cleanup),
    ]);
    let full = Planner::build(&config, "ci").unwrap();
    let selected = Planner::select(&full, &only(&["v8.prepare", "v8.test.va"])).unwrap();
    assert_eq!(
        selected
            .nodes()
            .iter()
            .map(|node| node.id().as_str())
            .collect::<Vec<_>>(),
        ["v8.prepare", "v8.test.va"]
    );
    assert!(Planner::select(&full, &only(&["notify.send"])).is_ok());
}

#[test]
fn selected_snapshot_round_trips_sparse_groups_and_preserves_required_gates() {
    use v8_ci::domain::ExecutablePlanSnapshot;
    let config = graph_config(vec![
        built_in(StepKind::Prepare),
        built_in(StepKind::Yaxunit),
        built_in(StepKind::Va),
        built_in(StepKind::Va),
        built_in(StepKind::ReportPublish),
        built_in(StepKind::Cleanup),
    ]);
    let full = Planner::build(&config, "ci").unwrap();
    let plan = Planner::select(
        &full,
        &only(&["v8.prepare", "v8.test.va.2", "report.publish"]),
    )
    .unwrap();
    let json = serde_json::to_value(ExecutablePlanSnapshot::from_plan(&plan)).unwrap();
    assert_eq!(json["schema_version"], 3);
    let bytes = serde_json::to_vec(&json).unwrap();
    let restored = ExecutablePlanSnapshot::decode_strict(&bytes)
        .unwrap()
        .into_plan()
        .unwrap();
    assert_eq!(
        restored
            .nodes()
            .iter()
            .map(|node| node.id().as_str())
            .collect::<Vec<_>>(),
        [
            "v8.prepare",
            "v8.test.va.2",
            "v8.test.va.barrier",
            "report.publish"
        ]
    );
    let mut corrupt = json.clone();
    corrupt["nodes"].as_array_mut().unwrap().remove(0);
    assert!(
        ExecutablePlanSnapshot::decode_strict(&serde_json::to_vec(&corrupt).unwrap())
            .unwrap()
            .into_plan()
            .is_err()
    );
    let mut corrupt = json.clone();
    corrupt["nodes"][1]["va_group"]["index"] = serde_json::json!(0);
    assert!(
        ExecutablePlanSnapshot::decode_strict(&serde_json::to_vec(&corrupt).unwrap())
            .unwrap()
            .into_plan()
            .is_err()
    );
    let mut corrupt = json.clone();
    corrupt["nodes"]
        .as_array_mut()
        .unwrap()
        .retain(|node| node["id"] != "v8.test.va.barrier");
    assert!(
        ExecutablePlanSnapshot::decode_strict(&serde_json::to_vec(&corrupt).unwrap())
            .unwrap()
            .into_plan()
            .is_err()
    );
    let mut corrupt = json;
    corrupt["unexpected"] = serde_json::json!(true);
    assert!(ExecutablePlanSnapshot::decode_strict(&serde_json::to_vec(&corrupt).unwrap()).is_err());
}

#[test]
fn catalog_classifies_edges_and_closes_explicit_va_needs() {
    use v8_ci::domain::DependencyOrigin;
    let structure = selection_structure(
        r#"
version: 2
default_pipeline: ci
pipelines:
  ci:
    - v8.prepare
    - {step: v8.syntax, needs: []}
    - {step: v8.test.va, tag: first, needs: [v8.syntax]}
    - {step: v8.test.va, tag: second, needs: [v8.syntax]}
    - {step: report.publish, needs: [v8.test.va]}
    - v8.cleanup
"#,
    )
    .unwrap();
    let catalog = Planner::catalog(&structure).unwrap();
    let report = catalog
        .nodes
        .iter()
        .find(|n| n.id == id("report.publish"))
        .unwrap();
    assert_eq!(
        report.required_ids,
        [
            id("v8.prepare"),
            id("v8.syntax"),
            id("v8.test.va.1"),
            id("v8.test.va.2")
        ]
    );
    assert!(
        report
            .edges
            .iter()
            .any(|e| e.origin == DependencyOrigin::ExplicitNeeds)
    );
    assert!(
        report
            .edges
            .iter()
            .any(|e| e.origin == DependencyOrigin::AggregateWait)
    );
    let barrier = catalog
        .nodes
        .iter()
        .find(|n| n.id == id("v8.test.va.barrier"))
        .unwrap();
    assert!(!barrier.selectable);
    assert_eq!(barrier.edges[0].origin, DependencyOrigin::VaBarrier);
    assert!(catalog.nodes.last().unwrap().required_ids.is_empty());
}

#[test]
fn legacy_v1_make_cf_catalog_preserves_original_requirements() {
    let structure =
        selection_structure("version: 1\ndefault_pipeline: ci\npipelines:\n  ci: [v8.make.cf]\n")
            .unwrap();
    let catalog = Planner::catalog(&structure).unwrap();
    assert_eq!(catalog.nodes.len(), 1);
    assert!(catalog.nodes[0].required_ids.is_empty());
}

#[test]
fn catalog_has_stable_group_and_exec_ids() {
    let yaml = r#"
version: 2
default_pipeline: ci
infobase: {type: file, seed: base.1CD}
pipelines:
  ci:
    - v8.prepare
    - {step: v8.syntax, needs: []}
    - {step: v8.test.va, tag: first}
    - {step: v8.test.va, tag: second}
    - {step: exec, command: tools/check}
    - report.publish
    - v8.cleanup
"#;
    let structure = selection_structure(yaml).unwrap();
    let catalog = Planner::catalog(&structure).unwrap();
    let seed = Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/fixtures/config/base.1CD");
    let runtime_yaml = yaml.replace("base.1CD", &seed.to_string_lossy().replace('\\', "/"));
    let raw = serde_yaml::from_str(&runtime_yaml).unwrap();
    let resolved = resolve_config(raw, Selection::default(), &HostPolicy::deny_all()).unwrap();
    let plan = Planner::build(&resolved, "ci").unwrap();
    assert_eq!(
        catalog
            .nodes
            .iter()
            .map(|n| (n.id.clone(), n.ordinal))
            .collect::<Vec<_>>(),
        plan.nodes()
            .iter()
            .map(|n| (n.id().clone(), n.ordinal()))
            .collect::<Vec<_>>()
    );
    assert_eq!(catalog.nodes[3].id.as_str(), "v8.test.va.2");
    assert_eq!(catalog.nodes[3].va_group.as_ref().unwrap().index, 1);
    assert_eq!(catalog.nodes[5].id.as_str(), "exec.4");
    let bytes = serde_json::to_vec(&catalog).unwrap();
    assert_eq!(
        bytes,
        serde_json::to_vec(&Planner::catalog(&structure).unwrap()).unwrap()
    );
    assert_eq!(catalog.fingerprint.len(), 64);
    let changed = selection_structure(&yaml.replace("tools/check", "tools/other")).unwrap();
    assert_ne!(
        catalog.fingerprint,
        Planner::catalog(&changed).unwrap().fingerprint
    );
}

fn needs_step(step: StepKind, needs: &[&str]) -> StepSpec {
    let mut spec = built_in(step);
    if let StepSpec::BuiltIn { needs: field, .. } = &mut spec {
        *field = Some(needs.iter().map(|id| StepId::new(*id)).collect());
    }
    spec
}

fn graph_config(steps: Vec<StepSpec>) -> v8_ci::config::ResolvedConfig {
    let mut config = pipeline(steps);
    config.pipelines.get_mut("ci").unwrap().execution_mode =
        v8_ci::config::PipelineExecutionMode::Graph;
    config
}

#[test]
fn needs_graph_keeps_mandatory_prepare() {
    let config = graph_config(vec![
        built_in(StepKind::Prepare),
        needs_step(StepKind::Syntax, &[]),
        built_in(StepKind::Yaxunit),
        built_in(StepKind::ReportPublish),
    ]);
    let plan = Planner::build(&config, "ci").unwrap();
    assert!(
        plan.dependencies(&StepId::new("v8.syntax"))
            .unwrap()
            .contains(&Dependency::artifact(
                StepId::new("v8.prepare"),
                ArtifactKind::PreparedInfobase
            ))
    );
    assert!(
        plan.dependencies(&StepId::new("report.publish"))
            .unwrap()
            .contains(&Dependency::all_selected_tests_terminal(vec![
                StepId::new("v8.syntax"),
                StepId::new("v8.test.yaxunit")
            ]))
    );
    assert_eq!(plan.execution().max_parallel, 4);
}

#[test]
fn graph_prefix_is_dependency_closure() {
    let config = graph_config(vec![
        built_in(StepKind::Prepare),
        needs_step(StepKind::Syntax, &["v8.prepare"]),
        built_in(StepKind::Yaxunit),
        needs_step(StepKind::Va, &["v8.test.yaxunit"]),
    ]);
    let plan = Planner::build(&config, "ci").unwrap();
    let prefix = plan.prefix_through(&StepId::new("v8.test.va")).unwrap();
    assert_eq!(
        prefix
            .nodes
            .iter()
            .map(|n| n.id().as_str())
            .collect::<Vec<_>>(),
        ["v8.prepare", "v8.test.yaxunit", "v8.test.va"]
    );
}

#[test]
fn before_report_selects_both_branches_and_va_barrier() {
    let config = graph_config(vec![
        built_in(StepKind::Prepare),
        needs_step(StepKind::Syntax, &["v8.prepare"]),
        needs_step(StepKind::Yaxunit, &["v8.prepare"]),
        needs_step(StepKind::Va, &["v8.test.yaxunit"]),
        needs_step(StepKind::Va, &["v8.test.yaxunit"]),
        built_in(StepKind::ReportPublish),
    ]);
    let plan = Planner::build(&config, "ci").unwrap();
    let prefix = plan.prefix_before(&id("report.publish")).unwrap();
    assert_eq!(
        prefix
            .nodes
            .iter()
            .map(|node| node.id().as_str())
            .collect::<Vec<_>>(),
        [
            "v8.prepare",
            "v8.syntax",
            "v8.test.yaxunit",
            "v8.test.va.1",
            "v8.test.va.2",
            "v8.test.va.barrier"
        ]
    );
    assert_eq!(prefix.target, &id("v8.test.va.barrier"));
    assert!(plan.prefix_before(&id("v8.prepare")).is_err());
    assert!(plan.prefix_before(&id("missing")).is_err());
    assert!(plan.prefix_before(&id("v8.test.va.1")).is_err());
    let legacy = v2_plan();
    assert_eq!(
        legacy
            .prefix_before(&id("report.publish"))
            .unwrap()
            .nodes
            .len()
            + 1,
        legacy
            .prefix_through(&id("report.publish"))
            .unwrap()
            .nodes
            .len()
    );
}

#[test]
fn before_boundary_rejects_dependency_outside_segment() {
    let config = graph_config(vec![
        built_in(StepKind::Prepare),
        needs_step(StepKind::Syntax, &["v8.test.yaxunit"]),
        needs_step(StepKind::Yaxunit, &["v8.prepare"]),
    ]);
    let plan = Planner::build(&config, "ci").unwrap();
    assert!(plan.prefix_before(&id("v8.test.yaxunit")).is_err());
    let misplaced_report = graph_config(vec![
        built_in(StepKind::Prepare),
        built_in(StepKind::ReportPublish),
        needs_step(StepKind::Syntax, &["v8.prepare"]),
    ]);
    let plan = Planner::build(&misplaced_report, "ci").unwrap();
    assert!(plan.prefix_before(&id("report.publish")).is_err());
}

#[test]
fn needs_forward_constructor_snapshot_prefix() {
    let config = graph_config(vec![
        built_in(StepKind::Prepare),
        needs_step(StepKind::Syntax, &["v8.test.va"]),
        built_in(StepKind::Yaxunit),
        needs_step(StepKind::Va, &["v8.test.yaxunit"]),
    ]);
    let plan = Planner::build(&config, "ci").unwrap();
    let snapshot = v8_ci::domain::ExecutablePlanSnapshot::from_plan(&plan);
    let bytes = serde_json::to_vec(&snapshot).unwrap();
    assert_eq!(
        serde_json::from_slice::<serde_json::Value>(&bytes).unwrap()["schema_version"],
        2
    );
    let restored = v8_ci::domain::ExecutablePlanSnapshot::decode_strict(&bytes)
        .unwrap()
        .into_plan()
        .unwrap();
    assert_eq!(
        restored.execution().mode,
        v8_ci::config::PipelineExecutionMode::Graph
    );
    assert_eq!(
        restored
            .prefix_through(&StepId::new("v8.syntax"))
            .unwrap()
            .nodes
            .len(),
        4
    );
}

#[test]
fn needs_rejects_cycles_and_missing_references() {
    for needs in [
        &["v8.syntax"][..],
        &["v8.test.va"][..],
        &["v8.test.va.1"][..],
    ] {
        let config = graph_config(vec![
            built_in(StepKind::Prepare),
            needs_step(StepKind::Syntax, needs),
        ]);
        assert!(Planner::build(&config, "ci").is_err());
    }
    let config = graph_config(vec![
        built_in(StepKind::Prepare),
        needs_step(StepKind::Syntax, &["v8.test.yaxunit"]),
        needs_step(StepKind::Yaxunit, &["v8.syntax"]),
    ]);
    assert!(Planner::build(&config, "ci").is_err());
}

#[test]
fn needs_va_alias_targets_whole_block_and_rejects_mismatch() {
    let mut config = graph_config(vec![
        built_in(StepKind::Prepare),
        needs_step(StepKind::Syntax, &["v8.test.va"]),
        needs_step(StepKind::Va, &["v8.prepare"]),
        needs_step(StepKind::Va, &["v8.prepare"]),
        built_in(StepKind::ReportPublish),
    ]);
    let plan = Planner::build(&config, "ci").unwrap();
    assert!(
        plan.dependencies(&StepId::new("v8.syntax"))
            .unwrap()
            .contains(&Dependency::pipeline_terminal(vec![StepId::new(
                "v8.test.va.barrier"
            )]))
    );
    assert_eq!(
        plan.prefix_through(&StepId::new("v8.test.va"))
            .unwrap()
            .nodes
            .len(),
        4
    );
    if let StepSpec::BuiltIn { needs, .. } = &mut config.pipelines.get_mut("ci").unwrap().steps[3] {
        *needs = Some(vec![]);
    }
    assert!(matches!(
        Planner::build(&config, "ci"),
        Err(PlannerError::VaNeedsMismatch)
    ));
}

#[test]
fn graph_snapshot_requires_gates_and_rejects_unknown_fields() {
    let config = graph_config(vec![
        built_in(StepKind::Prepare),
        needs_step(StepKind::Syntax, &[]),
        built_in(StepKind::MakeCf),
    ]);
    let plan = Planner::build(&config, "ci").unwrap();
    assert!(
        plan.dependencies(&StepId::new("v8.make.cf"))
            .unwrap()
            .contains(&Dependency::all_selected_tests_succeeded(vec![
                StepId::new("v8.syntax")
            ]))
    );
    let base =
        serde_json::to_value(v8_ci::domain::ExecutablePlanSnapshot::from_plan(&plan)).unwrap();
    let mut modified = base.clone();
    modified["nodes"][1]["dependencies"] = serde_json::json!([]);
    assert!(
        v8_ci::domain::ExecutablePlanSnapshot::decode_strict(
            &serde_json::to_vec(&modified).unwrap()
        )
        .unwrap()
        .into_plan()
        .is_err()
    );
    let mut modified = base.clone();
    modified["execution"]["mode"] = "legacy".into();
    assert!(
        v8_ci::domain::ExecutablePlanSnapshot::decode_strict(
            &serde_json::to_vec(&modified).unwrap()
        )
        .unwrap()
        .into_plan()
        .is_err()
    );
    let mut modified = base;
    modified["execution"]["unknown"] = true.into();
    assert!(
        v8_ci::domain::ExecutablePlanSnapshot::decode_strict(
            &serde_json::to_vec(&modified).unwrap()
        )
        .is_err()
    );
}

fn pipeline(steps: Vec<StepSpec>) -> v8_ci::config::ResolvedConfig {
    config_with_steps(steps)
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

fn config_with_steps(steps: Vec<StepSpec>) -> v8_ci::config::ResolvedConfig {
    let mut config = resolved_config();
    config.pipelines.insert(
        "ci".to_owned(),
        PipelineConfig {
            steps,
            execution_mode: Default::default(),
        },
    );
    config
}

fn v2_plan() -> v8_ci::domain::Plan {
    let mut config = config_with_steps(vec![
        built_in(StepKind::Prepare),
        built_in(StepKind::Yaxunit),
        built_in(StepKind::Va),
        built_in(StepKind::ReportPublish),
        built_in(StepKind::MakeCf),
        built_in(StepKind::ReleasePublish),
        built_in(StepKind::NotifySend),
        built_in(StepKind::Cleanup),
    ]);
    config.version = 2;
    Planner::build(&config, "ci").expect("valid v2 plan")
}

#[test]
fn release_publish_depends_on_cf_artifact() {
    let plan = v2_plan();
    assert_eq!(
        plan.dependencies(&id("v8.make.cf")),
        Some(
            &[
                Dependency::artifact(id("v8.prepare"), ArtifactKind::PreparedInfobase),
                Dependency::all_selected_tests_succeeded(vec![
                    id("v8.test.yaxunit"),
                    id("v8.test.va"),
                ]),
            ][..]
        )
    );
    assert_eq!(
        plan.dependencies(&id("release.publish")),
        Some(
            &[Dependency::artifact(
                id("v8.make.cf"),
                ArtifactKind::CfArtifact,
            )][..]
        )
    );
    assert_eq!(plan.nodes().last().unwrap().id(), &id("v8.cleanup"));
}

#[test]
fn release_publish_accepts_legacy_or_current_artifact_dependency() {
    fn release_dependencies(value: &mut serde_json::Value) -> &mut Vec<serde_json::Value> {
        value["nodes"]
            .as_array_mut()
            .unwrap()
            .iter_mut()
            .find(|node| node["id"] == "release.publish")
            .unwrap()["dependencies"]
            .as_array_mut()
            .unwrap()
    }
    fn accepted(value: &serde_json::Value) -> bool {
        ExecutablePlanSnapshotV1::decode_strict(&serde_json::to_vec(value).unwrap())
            .and_then(ExecutablePlanSnapshotV1::into_plan)
            .is_ok()
    }

    let current = serde_json::to_value(ExecutablePlanSnapshotV1::from_plan(&v2_plan())).unwrap();
    assert!(accepted(&current));

    let mut legacy = current.clone();
    release_dependencies(&mut legacy)[0]["artifact"]["artifact"] =
        serde_json::json!("release-archive");
    assert!(accepted(&legacy));

    let mut missing = current.clone();
    release_dependencies(&mut missing).clear();
    assert!(!accepted(&missing));

    let mut both = current.clone();
    let mut legacy_dependency = release_dependencies(&mut both)[0].clone();
    legacy_dependency["artifact"]["artifact"] = serde_json::json!("release-archive");
    release_dependencies(&mut both).push(legacy_dependency);
    assert!(!accepted(&both));

    let mut wrong = current;
    release_dependencies(&mut wrong)[0]["artifact"]["artifact"] =
        serde_json::json!("prepared-infobase");
    assert!(!accepted(&wrong));
}

#[test]
fn prefix_through_rejects_unknown_target_and_keeps_full_plan_unchanged() {
    let plan = v2_plan();
    let original_len = plan.nodes().len();
    let prefix = plan.prefix_through(&id("report.publish")).unwrap();
    assert_eq!(prefix.nodes.last().unwrap().id(), &id("report.publish"));
    assert_eq!(plan.nodes().len(), original_len);
    assert!(plan.prefix_through(&id("missing")).is_err());
}

#[test]
fn continuation_delta_rejects_unfinished_project_bound_steps() {
    let plan = v2_plan();
    let persisted = [
        Completion::artifact_succeeded(id("v8.prepare")),
        Completion::succeeded(id("v8.test.yaxunit")),
        Completion::succeeded(id("v8.test.va")),
        Completion::artifact_succeeded(id("v8.make.cf")),
    ];
    for target in [
        "report.publish",
        "release.publish",
        "notify.send",
        "v8.cleanup",
    ] {
        let prefix = plan.prefix_through(&id(target)).unwrap();
        plan.validate_continuation_delta(&prefix, &persisted)
            .expect("provider and cleanup delta must not need checkout");
    }

    let unfinished = [Completion::artifact_succeeded(id("v8.prepare"))];
    let prefix = plan.prefix_through(&id("v8.make.cf")).unwrap();
    assert!(
        plan.validate_continuation_delta(&prefix, &unfinished)
            .is_err()
    );
}

#[test]
fn executable_plan_snapshot_round_trips_exec_without_exposing_secret_values() {
    let mut env = BTreeMap::new();
    env.insert("TOKEN".to_owned(), SecretString::new("secret-value"));
    let plan = Planner::build(
        &pipeline(vec![StepSpec::Exec(ExecSpec {
            command: PathBuf::from("tools/check"),
            args: vec!["--strict".to_owned()],
            cwd: PathBuf::from("project"),
            env,
            timeout: Some(Duration::from_secs(7)),
        })]),
        "ci",
    )
    .unwrap();
    let bytes = serde_json::to_vec(&ExecutablePlanSnapshotV1::from_plan(&plan)).unwrap();
    assert!(!String::from_utf8_lossy(&bytes).contains("secret-value"));
    let restored = ExecutablePlanSnapshotV1::decode_strict(&bytes)
        .unwrap()
        .into_plan()
        .unwrap();
    let restored_exec = restored.exec(&id("exec.0")).unwrap();
    let original_exec = plan.exec(&id("exec.0")).unwrap();
    assert_eq!(restored_exec.command, original_exec.command);
    assert_eq!(restored_exec.args, original_exec.args);
}

#[test]
fn executable_plan_snapshot_rejects_unknown_fields_versions_and_invalid_refs() {
    let plan = Planner::build(
        &pipeline(vec![StepSpec::Exec(ExecSpec {
            command: PathBuf::from("tools/check"),
            args: Vec::new(),
            cwd: PathBuf::from("project"),
            env: BTreeMap::from([("TOKEN".to_owned(), SecretString::new("value"))]),
            timeout: None,
        })]),
        "ci",
    )
    .unwrap();
    let mut json = serde_json::to_value(ExecutablePlanSnapshotV1::from_plan(&plan)).unwrap();

    let mut wrong_version = json.clone();
    wrong_version["schema_version"] = serde_json::json!(2);
    assert!(
        ExecutablePlanSnapshotV1::decode_strict(&serde_json::to_vec(&wrong_version).unwrap())
            .is_err()
    );

    json["unexpected"] = serde_json::json!(true);
    assert!(ExecutablePlanSnapshotV1::decode_strict(&serde_json::to_vec(&json).unwrap()).is_err());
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
fn rejects_retry_for_every_non_test_built_in() {
    let cases = [
        (
            StepKind::Prepare,
            vec![built_in_with_retry(StepKind::Prepare, 1)],
        ),
        (
            StepKind::ReportPublish,
            vec![
                built_in(StepKind::Prepare),
                built_in(StepKind::Yaxunit),
                built_in_with_retry(StepKind::ReportPublish, 1),
            ],
        ),
        (
            StepKind::MakeCf,
            vec![built_in_with_retry(StepKind::MakeCf, 1)],
        ),
        (
            StepKind::ReleasePublish,
            vec![
                built_in(StepKind::MakeCf),
                built_in_with_retry(StepKind::ReleasePublish, 1),
            ],
        ),
        (
            StepKind::NotifySend,
            vec![built_in_with_retry(StepKind::NotifySend, 1)],
        ),
    ];

    for (kind, steps) in cases {
        assert!(matches!(
            Planner::build(&config_with_steps(steps), "ci"),
            Err(PlannerError::InvalidRetry { step }) if step == id(kind.identity())
        ));
    }
}

#[test]
fn allows_retry_only_for_yaxunit_and_va() {
    for kind in [StepKind::Yaxunit, StepKind::Va] {
        let config = config_with_steps(vec![
            built_in(StepKind::Prepare),
            built_in_with_retry(kind, 1),
        ]);
        assert!(Planner::build(&config, "ci").is_ok());
    }
}

#[test]
fn exposes_built_in_kind_without_exposing_mutation() {
    let config = config_with_steps(vec![
        built_in(StepKind::Prepare),
        StepSpec::Exec(ExecSpec {
            command: PathBuf::from("tools/check"),
            args: Vec::new(),
            cwd: PathBuf::from("project"),
            env: BTreeMap::new(),
            timeout: None,
        }),
    ]);
    let plan = Planner::build(&config, "ci").expect("valid plan");

    assert_eq!(
        plan.node(&id("v8.prepare"))
            .expect("prepare node")
            .payload()
            .built_in_kind(),
        Some(StepKind::Prepare)
    );
    assert_eq!(
        plan.node(&id("exec.1"))
            .expect("exec node")
            .payload()
            .built_in_kind(),
        None
    );
}

fn built_in_with_retry(step: StepKind, retry: u8) -> StepSpec {
    StepSpec::BuiltIn {
        needs: None,
        va_selection: None,
        extensions: None,
        step,
        timeout: None,
        retry,
    }
}

#[test]
fn plans_parallel_tests_and_terminal_report_fan_in() {
    let plan = Planner::build(
        &pipeline(vec![
            built_in(StepKind::Prepare),
            built_in(StepKind::Yaxunit),
            built_in(StepKind::Va),
            built_in(StepKind::ReportPublish),
        ]),
        "ci",
    )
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
    assert!(
        !plan
            .ready_after(&[
                Completion::artifact_succeeded(id("v8.prepare")),
                Completion::terminal(id("v8.test.yaxunit")),
            ])
            .contains(&id("report.publish"))
    );
    assert!(
        plan.ready_after(&[
            Completion::artifact_succeeded(id("v8.prepare")),
            Completion::terminal(id("v8.test.yaxunit")),
            Completion::terminal(id("v8.test.va")),
        ])
        .contains(&id("report.publish"))
    );
}

#[test]
fn plan_marks_unconfigured_report_publication_as_disabled() {
    let config = pipeline(vec![
        built_in(StepKind::Prepare),
        built_in(StepKind::Yaxunit),
        built_in(StepKind::ReportPublish),
    ]);
    let plan = Planner::build(&config, "ci").expect("valid CI graph");
    let json = serde_json::to_value(plan).expect("plan JSON");

    assert_eq!(json["nodes"][2]["step"]["publish_mode"], "disabled");
    assert!(json["nodes"][0]["step"].get("publish_mode").is_none());
}

#[test]
fn plan_uses_configured_report_publication_mode() {
    let mut config = pipeline(vec![
        built_in(StepKind::Prepare),
        built_in(StepKind::Yaxunit),
        built_in(StepKind::ReportPublish),
    ]);
    config.allure = Some(AllureConfig {
        auth: None,
        branch_context: None,
        service_url: url::Url::parse("https://allure.example/api/").expect("Allure URL"),
        project_id: "example-project".to_owned(),
        request_timeout: Duration::from_secs(30),
        locks: LockConfig {
            mode: LockMode::Local,
            root: PathBuf::from("build/locks/allure"),
            timeout: Duration::from_secs(30),
        },
        publish_mode: PublishMode::DryRun,
    });
    let plan = Planner::build(&config, "ci").expect("valid CI graph");
    let json = serde_json::to_value(plan).expect("plan JSON");

    assert_eq!(json["nodes"][2]["step"]["publish_mode"], "dry-run");
}

#[test]
fn ordinal_orders_ready_tests_without_creating_a_dependency() {
    let plan = Planner::build(
        &pipeline(vec![
            built_in(StepKind::Prepare),
            built_in(StepKind::Yaxunit),
            built_in(StepKind::Va),
        ]),
        "ci",
    )
    .expect("valid test graph");

    assert_eq!(
        plan.ready_after(&[Completion::artifact_succeeded(id("v8.prepare"))]),
        vec![id("v8.test.yaxunit"), id("v8.test.va")]
    );
    assert!(
        !plan
            .dependencies(&id("v8.test.va"))
            .unwrap_or_default()
            .contains(&Dependency::artifact(
                id("v8.test.yaxunit"),
                ArtifactKind::PreparedInfobase
            ))
    );
}

#[test]
fn rejects_invalid_registry_graphs_with_typed_errors() {
    assert!(matches!(
        Planner::build(
            &pipeline(vec![
                built_in(StepKind::Prepare),
                built_in(StepKind::Prepare),
            ]),
            "ci"
        ),
        Err(PlannerError::DuplicateIdentity { .. })
    ));
    assert!(matches!(
        Planner::build(&pipeline(vec![built_in(StepKind::Yaxunit)]), "ci"),
        Err(PlannerError::MissingArtifactProducer { .. })
    ));
    assert!(matches!(
        Planner::build(&pipeline(vec![built_in(StepKind::ReportPublish)]), "ci"),
        Err(PlannerError::ReportWithoutTests)
    ));
    assert!(matches!(
        Planner::build(&pipeline(vec![built_in(StepKind::ReleasePublish)]), "ci"),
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
    let plan = Planner::build(
        &pipeline(vec![
            StepSpec::Exec(first),
            built_in(StepKind::MakeCf),
            StepSpec::Exec(second),
        ]),
        "ci",
    )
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
        StepPayload::BuiltIn { .. } | StepPayload::VaBarrier | StepPayload::Gateway(_) => {
            panic!("expected retained exec payload")
        }
    }
}

#[test]
fn notify_waits_for_terminal_outcomes_of_all_preceding_nodes() {
    let plan = Planner::build(
        &pipeline(vec![
            built_in(StepKind::Prepare),
            built_in(StepKind::Yaxunit),
            built_in(StepKind::NotifySend),
        ]),
        "ci",
    )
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
    assert!(
        !plan
            .ready_after(&[Completion::terminal(id("v8.prepare"))])
            .contains(&id("notify.send"))
    );
    assert!(
        plan.ready_after(&[
            Completion::terminal(id("v8.prepare")),
            Completion::terminal(id("v8.test.yaxunit")),
        ])
        .contains(&id("notify.send"))
    );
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

    let plan = Planner::build(&config, "ci").expect("first plan");
    let first = serde_json::to_vec(&plan).expect("serialize first plan");
    let second = serde_json::to_vec(&Planner::build(&config, "ci").expect("second plan"))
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

#[test]
fn repeated_va_groups_have_stable_ids_and_wait_before_following_exec() {
    let config = config_with_steps(vec![
        built_in(StepKind::Prepare),
        built_in(StepKind::Va),
        built_in(StepKind::Va),
        StepSpec::Exec(ExecSpec {
            command: PathBuf::from("check"),
            args: vec![],
            cwd: PathBuf::from("."),
            env: BTreeMap::new(),
            timeout: None,
        }),
    ]);
    let plan = Planner::build(&config, "ci").unwrap();
    let prefix = plan.prefix_through(&id("v8.test.va")).unwrap();
    assert_eq!(prefix.target.as_str(), "v8.test.va.barrier");
    assert_eq!(
        prefix
            .nodes
            .iter()
            .map(|node| node.id().as_str())
            .collect::<Vec<_>>(),
        [
            "v8.prepare",
            "v8.test.va.1",
            "v8.test.va.2",
            "v8.test.va.barrier"
        ]
    );
    let first = vec![
        Completion::artifact_succeeded(id("v8.prepare")),
        Completion::terminal(id("v8.test.va.1")),
    ];
    assert!(!plan.ready_after(&first).contains(&id("exec.3")));
    let both = [first, vec![Completion::terminal(id("v8.test.va.2"))]].concat();
    assert!(plan.ready_after(&both).contains(&id("v8.test.va.barrier")));
    assert!(!plan.ready_after(&both).contains(&id("exec.3")));
    let complete = [both, vec![Completion::terminal(id("v8.test.va.barrier"))]].concat();
    assert!(plan.ready_after(&complete).contains(&id("exec.3")));
}

#[test]
fn va_group_ids_use_va_ordinal_when_pipeline_has_preceding_steps() {
    let config = config_with_steps(vec![
        built_in(StepKind::Prepare),
        built_in(StepKind::Yaxunit),
        built_in(StepKind::Va),
        built_in(StepKind::Va),
    ]);
    let plan = Planner::build(&config, "ci").unwrap();
    assert!(plan.node(&id("v8.test.va.1")).is_some());
    assert!(plan.node(&id("v8.test.va.2")).is_some());
    assert!(plan.node(&id("v8.test.va.3")).is_none());
    let saved = serde_json::to_string(&ExecutablePlanSnapshotV1::from_plan(&plan)).unwrap();
    let legacy = saved
        .replace("v8.test.va.2", "v8.test.va.3")
        .replace("v8.test.va.1", "v8.test.va.2");
    let restored = ExecutablePlanSnapshotV1::decode_strict(legacy.as_bytes())
        .unwrap()
        .into_plan()
        .unwrap();
    assert!(restored.node(&id("v8.test.va.3")).is_some());
}

#[test]
fn filtered_va_snapshot_retains_selection_and_legacy_id_remains_unchanged() {
    let mut va = built_in(StepKind::Va);
    if let StepSpec::BuiltIn { va_selection, .. } = &mut va {
        *va_selection = Some(v8_ci::config::VaStepSelection {
            tag: vec!["sales".into()],
            untag: vec!["slow".into()],
        });
    }
    let plan = Planner::build(
        &config_with_steps(vec![built_in(StepKind::Prepare), va]),
        "ci",
    )
    .unwrap();
    assert!(plan.node(&id("v8.test.va.1")).is_some());
    let bytes = serde_json::to_vec(&ExecutablePlanSnapshotV1::from_plan(&plan)).unwrap();
    let restored = ExecutablePlanSnapshotV1::decode_strict(&bytes)
        .unwrap()
        .into_plan()
        .unwrap();
    let group = restored
        .node(&id("v8.test.va.1"))
        .unwrap()
        .va_group()
        .unwrap();
    assert_eq!(group.selection.as_ref().unwrap().tag, ["sales"]);
    assert_eq!(group.selection.as_ref().unwrap().untag, ["slow"]);
    assert_eq!(
        restored
            .prefix_through(&id("v8.test.va"))
            .unwrap()
            .target
            .as_str(),
        "v8.test.va.barrier"
    );
    let legacy = Planner::build(
        &config_with_steps(vec![built_in(StepKind::Prepare), built_in(StepKind::Va)]),
        "ci",
    )
    .unwrap();
    assert_eq!(
        legacy
            .prefix_through(&id("v8.test.va"))
            .unwrap()
            .target
            .as_str(),
        "v8.test.va"
    );
    assert_eq!(legacy.nodes().len(), 2);
}

#[test]
fn grouped_snapshot_rejects_partial_frontier_and_corrupt_group_identity() {
    let plan = Planner::build(
        &config_with_steps(vec![
            built_in(StepKind::Prepare),
            built_in(StepKind::Va),
            built_in(StepKind::Va),
        ]),
        "ci",
    )
    .unwrap();
    assert!(plan.prefix_through(&id("v8.test.va.1")).is_err());
    for (field, value) in [
        ("index", serde_json::json!(99)),
        ("database", serde_json::json!("")),
    ] {
        let mut snapshot =
            serde_json::to_value(ExecutablePlanSnapshotV1::from_plan(&plan)).unwrap();
        snapshot["nodes"][1]["va_group"][field] = value;
        assert!(
            ExecutablePlanSnapshotV1::decode_strict(&serde_json::to_vec(&snapshot).unwrap())
                .unwrap()
                .into_plan()
                .is_err()
        );
    }
    let mut snapshot = serde_json::to_value(ExecutablePlanSnapshotV1::from_plan(&plan)).unwrap();
    snapshot["nodes"].as_array_mut().unwrap().pop();
    assert!(
        ExecutablePlanSnapshotV1::decode_strict(&serde_json::to_vec(&snapshot).unwrap())
            .unwrap()
            .into_plan()
            .is_err()
    );
}

#[test]
fn expanded_exec_orders_va_streams_without_changing_their_barrier() {
    let seed = Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/fixtures/config/base.1CD");
    let yaml = r#"
version: 2
default_pipeline: ci
infobase: {type: file, seed: base.1CD}
pipelines:
  ci:
    steps:
      - {id: prep, step: v8.prepare}
      - {id: precheck, step: exec, command: tools/check}
      - {id: smoke, step: v8.test.va, block: checks, needs: [prep]}
      - {id: report, step: report.publish, needs: [checks]}
"#;
    let runtime_yaml = yaml.replace("base.1CD", &seed.to_string_lossy().replace('\\', "/"));
    let raw = serde_yaml::from_str(&runtime_yaml).unwrap();
    let config = resolve_config(raw, Selection::default(), &HostPolicy::deny_all()).unwrap();
    let plan = Planner::build(&config, "ci").unwrap();
    let smoke = plan.node(&id("smoke")).unwrap();
    assert!(
        smoke
            .dependencies()
            .contains(&Dependency::pipeline_terminal(vec![id("precheck")]))
    );
    let barrier = plan.node(&id("v8.test.va.barrier.checks")).unwrap();
    assert_eq!(
        barrier.dependencies(),
        &[Dependency::all_selected_tests_terminal(vec![id("smoke")])]
    );
}

#[test]
fn expanded_executable_plan_keeps_catalog_ids() {
    use serde_yaml::{Value, to_value};
    use v8_ci::config::{RawConfig, validate_static};
    use v8_ci::domain::ExecutablePlanSnapshot;
    let fixture_root = Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/fixtures/config");
    let seed = fixture_root.join("base.1CD");
    let env = PlannerEnv(BTreeMap::new());
    let base = load_config(&fixture_root.join("minimal-file.yaml"), &env).unwrap();
    let mut source: Value = serde_yaml::from_str(include_str!("fixtures/config/pipeline-blocks.yaml")).unwrap();
    let legacy = to_value(base).unwrap();
    source["infobase"] = legacy["infobase"].clone();
    source["infobase"]["seed"] = Value::String(seed.to_string_lossy().into());
    source["infobase"].as_mapping_mut().unwrap().remove("password");
    source["default_pipeline"] = Value::String("ci".into());
    let raw: RawConfig = serde_yaml::from_value(source).unwrap();
    let config = resolve_config(raw, Selection::default(), &HostPolicy::deny_all()).unwrap();
    validate_static(&config).unwrap();
    let plan = Planner::build(&config, "ci").unwrap();
    assert!(plan.node(&StepId::new("prep")).is_some());
    assert!(plan.node(&StepId::new("v8.test.va.barrier.business")).is_some());
    assert_eq!(plan.prefix_through(&StepId::new("v8.cleanup")).unwrap().target.as_str(), "cleanup");
    assert_eq!(plan.prefix_through(&StepId::new("basic")).unwrap().target.as_str(), "v8.test.va.barrier.basic");
    let before_basic = plan.prefix_before(&id("basic")).unwrap();
    assert!(!before_basic.nodes.iter().any(|node| node.id() == &id("smoke")));
    assert!(matches!(plan.prefix_through(&StepId::new("v8.test.va")), Err(PlannerError::UnknownTarget { .. })));
    assert!(plan.prefix_through(&StepId::new("smoke")).is_err());
    let catalog = Planner::catalog_for_plan(&plan);
    let select = v8_ci::domain::StageSelection {
        ids: ["prep", "syntax", "smoke"].into_iter().map(StepId::new).collect(),
    };
    let subset = Planner::select(&plan, &select).unwrap();
    assert!(subset.node(&StepId::new("v8.test.va.barrier.basic")).is_some());
    assert!(subset.node(&StepId::new("v8.test.va.barrier.business")).is_none());
    assert!(catalog.nodes.iter().any(|entry| entry.id == StepId::new("report")));
    let encoded = serde_json::to_vec(&ExecutablePlanSnapshot::from_plan(&plan)).unwrap();
    let restored = ExecutablePlanSnapshot::decode_strict(&encoded).unwrap().into_plan().unwrap();
    assert_eq!(serde_json::to_value(restored).unwrap(), serde_json::to_value(plan).unwrap());
}

#[test]
fn expanded_scoped_snapshot_keeps_its_va_barrier() {
    use serde_yaml::{Value, to_value};
    use v8_ci::config::{RawConfig, resolve_config_for_selection, validate_structure};
    use v8_ci::domain::{ExecutablePlanSnapshot, StageSelection};
    let root = Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/fixtures/config");
    let env = PlannerEnv(BTreeMap::new());
    let base = load_config(&root.join("minimal-file.yaml"), &env).unwrap();
    let mut source: Value = serde_yaml::from_str(include_str!("fixtures/config/pipeline-blocks.yaml")).unwrap();
    source["infobase"] = to_value(base).unwrap()["infobase"].clone();
    source["infobase"]["seed"] = Value::String(root.join("base.1CD").to_string_lossy().into());
    source["infobase"].as_mapping_mut().unwrap().remove("password");
    source["default_pipeline"] = Value::String("ci".into());
    let raw: RawConfig = serde_yaml::from_value(source).unwrap();
    let request = Selection::default();
    let structure = validate_structure(&raw, &request).unwrap();
    let catalog = Planner::catalog(&structure).unwrap();
    let selected = StageSelection { ids: ["prep", "syntax", "smoke"].into_iter().map(StepId::new).collect() };
    let config = resolve_config_for_selection(raw, request, &catalog, &selected, &HostPolicy::deny_all()).unwrap();
    let plan = Planner::build_selected(&config, &structure, &selected).unwrap();
    assert!(plan.node(&StepId::new("v8.test.va.barrier.basic")).is_some());
    assert!(plan.node(&StepId::new("v8.test.va.barrier.business")).is_none());
    let encoded = serde_json::to_vec(&ExecutablePlanSnapshot::from_plan(&plan)).unwrap();
    let restored = ExecutablePlanSnapshot::decode_strict(&encoded).unwrap().into_plan().unwrap();
    assert_eq!(serde_json::to_value(restored).unwrap(), serde_json::to_value(plan).unwrap());
}

#[test]
fn gateway_plan_edges() {
    let source = format!("{}\ninfobase: {{type: file}}\n", include_str!("fixtures/config/pipeline-gateway.yaml"));
    let structure = selection_structure(&source).unwrap();
    let catalog = Planner::catalog(&structure).unwrap();
    let va = catalog.nodes.iter().find(|node| node.id == id("va")).unwrap();
    assert!(va.required_ids.contains(&id("gate1")));
    assert!(va.required_ids.contains(&id("unit")));
    let raw = serde_yaml::from_str(&source).unwrap();
    let config = v8_ci::config::resolve_config_for_selection(
        raw,
        Selection::default(),
        &catalog,
        &only(&["prep", "unit", "gate1", "va"]),
        &HostPolicy::deny_all(),
    ).unwrap();
    let plan = Planner::build(&config, "ci").unwrap();
    let gate = plan.node(&id("gate1")).unwrap();
    let StepPayload::Gateway(definition) = gate.payload() else { panic!("expected gateway") };
    assert_eq!(definition.checked, [id("unit")]);
    let completions = [Completion::artifact_succeeded(id("prep")), Completion::succeeded(id("unit")), Completion::succeeded(id("gate1"))];
    assert!(!plan.ready_after(&completions).contains(&id("va")));
    assert!(plan.ready_after_with_routes(&completions, &BTreeMap::from([(id("gate1"), v8_ci::domain::GatewayBranch::Yes)])).contains(&id("va")));
    v8_ci::domain::ExecutablePlanSnapshot::from_plan(&plan).into_plan().unwrap();
    for invalid in [
        source.replace("then: [va]", "then: [prep]"),
        source.replace("then: [va]", "then: [report]").replace("needs: [unit]", "needs: [report]"),
    ] {
        assert!(selection_structure(&invalid).and_then(|topology| Planner::catalog(&topology).map_err(|error|
            v8_ci::config::ConfigError::InvalidGraphInput { step: "gate1".into(), required: error.to_string() }
        )).is_err());
    }
}

#[test]
fn gateway_end_to_end_continuation_without_infobase() {
    let source = r#"
version: 2
default_pipeline: ci
pipelines:
  ci:
    steps:
      - {id: sonar, step: sonar.scan}
      - {id: gate, step: gateway, phase: result, needs: [sonar], then: [notify]}
      - {id: notify, step: notify.send}
"#;
    let config = v8_ci::config::resolve_config_for_segment(
        serde_yaml::from_str(source).unwrap(),
        Selection::default(),
        &[StepKind::NotifySend],
        &HostPolicy::deny_all(),
    ).unwrap();
    let plan = Planner::build(&config, "ci").unwrap();
    assert!(plan.node(&id("gate")).is_some());
}
