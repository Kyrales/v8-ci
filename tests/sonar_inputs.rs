use std::fs;
use v8_ci::{config::HostPolicy, steps::sonar::SonarInputs};

fn project(properties: &str) -> (tempfile::TempDir, HostPolicy) {
    let root = tempfile::tempdir().unwrap();
    fs::create_dir_all(root.path().join("src/with space")).unwrap();
    fs::write(
        root.path().join("src/with space/Module.bsl"),
        "Процедура Тест()\nКонецПроцедуры\n",
    )
    .unwrap();
    fs::write(root.path().join("sonar-project.properties"), properties).unwrap();
    let mut policy = HostPolicy::deny_all();
    policy.mount_roots.push(root.path().to_owned());
    (root, policy)
}

#[test]
fn project_properties_cannot_override_runtime_branch_or_pull_request_context() {
    for key in [
        "sonar.branch.name",
        "sonar.pullrequest.key",
        "sonar.pullrequest.branch",
        "sonar.pullrequest.base",
        "sonar.pullrequest.provider",
        "sonar.br\\u0061nch.name",
    ] {
        let (root, policy) = project(&format!(
            "sonar.projectKey=test\n{key}=stale-branch-or-pr\n"
        ));
        let result = SonarInputs::collect(
            root.path(),
            &root.path().join("sonar-project.properties"),
            &policy,
        );
        assert!(
            result.is_err(),
            "runtime-controlled property accepted: {key}"
        );
    }
}

#[test]
fn credential_files_never_enter_copy_or_a_mount_view() {
    let (root, policy) = project("sonar.projectKey=test\nsonar.sources=src\n");
    let credentials = [
        ".npmrc",
        ".netrc",
        "_netrc",
        ".git-credentials",
        ".pypirc",
        "credentials.json",
        "service-account.json",
        ".docker/config.json",
        ".config/gcloud/application_default_credentials.json",
    ];
    for name in credentials {
        let path = root.path().join(name);
        fs::create_dir_all(path.parent().unwrap()).unwrap();
        fs::write(path, "private-credential-canary").unwrap();
    }
    let inputs = SonarInputs::collect(
        root.path(),
        &root.path().join("sonar-project.properties"),
        &policy,
    )
    .unwrap();
    let copy = tempfile::tempdir().unwrap();
    inputs.stage_copy(copy.path()).unwrap();
    for name in credentials {
        assert!(
            !copy.path().join(name).exists(),
            "credential copied: {name}"
        );
    }
    assert!(!inputs.mount_eligible().unwrap());
}

#[test]
fn input_copy_preserves_properties_and_source_paths_without_build_or_credentials() {
    let properties = "sonar.projectKey=example\nsonar.sources=src/with space\n";
    let (root, policy) = project(properties);
    fs::create_dir(root.path().join("build")).unwrap();
    fs::write(root.path().join("build/base.1CD"), "database").unwrap();
    fs::write(root.path().join(".env"), "SONAR_TOKEN=secret").unwrap();
    let inputs = SonarInputs::collect(
        root.path(),
        &root.path().join("sonar-project.properties"),
        &policy,
    )
    .unwrap();
    let copy = tempfile::tempdir().unwrap();
    inputs.stage_copy(copy.path()).unwrap();
    assert_eq!(
        fs::read_to_string(copy.path().join("sonar-project.properties")).unwrap(),
        properties
    );
    assert!(copy.path().join("src/with space/Module.bsl").is_file());
    assert!(!copy.path().join("build").exists());
    assert!(!copy.path().join(".env").exists());
}

#[test]
fn explicitly_referenced_build_report_is_included() {
    let (root, policy) =
        project("sonar.projectKey=example\nsonar.coverageReportPaths=build/coverage.xml\n");
    fs::create_dir(root.path().join("build")).unwrap();
    fs::write(root.path().join("build/coverage.xml"), "<coverage/>").unwrap();
    fs::write(root.path().join("build/other.bin"), "unrelated").unwrap();
    let inputs = SonarInputs::collect(
        root.path(),
        &root.path().join("sonar-project.properties"),
        &policy,
    )
    .unwrap();
    assert!(inputs.manifest().contains_key("build/coverage.xml"));
    assert!(!inputs.manifest().contains_key("build/other.bin"));
}

#[test]
fn input_drift_is_rejected_and_new_files_are_detected() {
    let (root, policy) = project("sonar.projectKey=example\n");
    let inputs = SonarInputs::collect(
        root.path(),
        &root.path().join("sonar-project.properties"),
        &policy,
    )
    .unwrap();
    fs::write(root.path().join("src/new.bsl"), "new source").unwrap();
    assert!(inputs.verify_unchanged().is_err());
}

#[test]
fn escaped_secret_properties_and_outside_sources_are_rejected() {
    for properties in [
        "sonar.projectKey=example\nsonar.to\\u006ben=secret\n",
        "sonar.projectKey=example\nsonar.sources=../outside\n",
        "sonar.projectKey=example\nsonar.projectBaseDir=src\n",
    ] {
        let (root, policy) = project(properties);
        assert!(
            SonarInputs::collect(
                root.path(),
                &root.path().join("sonar-project.properties"),
                &policy
            )
            .is_err()
        );
    }
}

#[test]
fn shallow_and_linked_worktree_are_not_silently_treated_as_complete_scm() {
    let (root, policy) = project("sonar.projectKey=example\n");
    fs::create_dir(root.path().join(".git")).unwrap();
    fs::write(root.path().join(".git/shallow"), "1234").unwrap();
    let inputs = SonarInputs::collect(
        root.path(),
        &root.path().join("sonar-project.properties"),
        &policy,
    )
    .unwrap();
    assert!(
        inputs
            .warnings()
            .iter()
            .any(|text| text.contains("shallow"))
    );
    fs::remove_file(root.path().join(".git/shallow")).unwrap();
    fs::remove_dir(root.path().join(".git")).unwrap();
    fs::write(root.path().join(".git"), "gitdir: ../other/.git").unwrap();
    assert!(
        SonarInputs::collect(
            root.path(),
            &root.path().join("sonar-project.properties"),
            &policy
        )
        .is_err()
    );
}

#[test]
fn copied_scm_does_not_include_remote_credentials_or_hooks() {
    let (root, policy) = project("sonar.projectKey=example\n");
    fs::create_dir_all(root.path().join(".git/refs/heads")).unwrap();
    fs::write(root.path().join(".git/HEAD"), "ref: refs/heads/main\n").unwrap();
    fs::write(root.path().join(".git/refs/heads/main"), "1234\n").unwrap();
    fs::write(
        root.path().join(".git/config"),
        "[remote origin]\nurl=https://token@gitlab.example/project\n",
    )
    .unwrap();
    let inputs = SonarInputs::collect(
        root.path(),
        &root.path().join("sonar-project.properties"),
        &policy,
    )
    .unwrap();
    let copy = tempfile::tempdir().unwrap();
    inputs.stage_copy(copy.path()).unwrap();
    assert!(copy.path().join(".git/HEAD").is_file());
    assert!(!copy.path().join(".git/config").exists());
}

#[test]
fn sources_dot_does_not_implicitly_include_generated_build_outputs() {
    let (root, policy) = project("sonar.projectKey=example\nsonar.sources=.\n");
    fs::create_dir(root.path().join("build")).unwrap();
    fs::write(root.path().join("build/generated.bsl"), "generated").unwrap();
    let inputs = SonarInputs::collect(
        root.path(),
        &root.path().join("sonar-project.properties"),
        &policy,
    )
    .unwrap();
    assert!(!inputs.manifest().contains_key("build/generated.bsl"));
}

#[test]
fn git_object_alternates_cannot_reference_untransferred_history() {
    let (root, policy) = project("sonar.projectKey=example\n");
    fs::create_dir_all(root.path().join(".git/objects/info")).unwrap();
    fs::write(
        root.path().join(".git/objects/info/alternates"),
        "/srv/other-project/.git/objects\n",
    )
    .unwrap();
    assert!(
        SonarInputs::collect(
            root.path(),
            &root.path().join("sonar-project.properties"),
            &policy
        )
        .is_err()
    );
}
