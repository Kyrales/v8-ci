use std::collections::BTreeMap;
use v8_ci::config::{EnvError, EnvSource};
use v8_ci::steps::sonar::{SonarContext, resolve_sonar_context};

fn metadata(dashboard: &str) -> Vec<u8> {
    format!("projectKey=test\nserverUrl=http://sonar:9000\ndashboardUrl={dashboard}\nceTaskId=task-12\nceTaskUrl=http://sonar:9000/api/ce/task?id=task-12\n").into_bytes()
}

#[test]
fn metadata_preserves_encoded_branch_url_and_rejects_untrusted_urls_and_duplicate_keys() {
    use v8_ci::steps::sonar::parse_metadata;
    let server = "http://sonar:9000".parse().unwrap();
    let url = "http://sonar:9000/dashboard?id=test&branch=feature%2Fbranch";
    assert_eq!(
        parse_metadata(&metadata(url), &server)
            .unwrap()
            .dashboard_url
            .as_str(),
        url
    );
    for url in [
        "https://evil/dashboard?id=test",
        "javascript:alert(1)",
        "http://user:pass@sonar:9000/dashboard?id=test",
        "http://sonar:9000/dashboard?id=x\nceTaskId=other",
    ] {
        assert!(parse_metadata(&metadata(url), &server).is_err(), "{url}");
    }
    assert!(parse_metadata(b"", &server).is_err());
    assert!(parse_metadata(&vec![b'x'; 65537], &server).is_err());
    let mut duplicate = metadata(url);
    duplicate.extend_from_slice(b"ceTaskId=task-12\n");
    assert!(parse_metadata(&duplicate, &server).is_err());
}

#[test]
fn metadata_accepts_optional_utf8_bom_without_bypassing_validation() {
    use v8_ci::steps::sonar::parse_metadata;
    let server = "http://sonar:9000".parse().unwrap();
    let valid = b"dashboardUrl=http://sonar:9000/dashboard?id=test\nceTaskId=task-12\nceTaskUrl=http://sonar:9000/api/ce/task?id=task-12\n";
    let expected = parse_metadata(valid, &server).unwrap();
    for prefix in [b"".as_slice(), b"\xEF\xBB\xBF".as_slice()] {
        assert_eq!(
            parse_metadata(&[prefix, valid].concat(), &server).unwrap(),
            expected
        );
        for invalid in [
            b"".as_slice(),
            b"\xFF",
            b"dashboardUrl=https://evil/dashboard\nceTaskId=task-12\nceTaskUrl=http://sonar:9000/api/ce/task?id=task-12\n",
            b"dashboardUrl=http://sonar:9000/dashboard\nceTaskId=task-12\nceTaskId=task-12\nceTaskUrl=http://sonar:9000/api/ce/task?id=task-12\n",
        ] {
            assert!(parse_metadata(&[prefix, invalid].concat(), &server).is_err());
        }
    }
}

#[test]
fn metadata_submission_requires_current_successful_attempt() {
    use v8_ci::{
        config::SonarTransport, executor::sonar::SonarContainerOutput, steps::sonar::SonarResult,
    };
    let mut output = SonarContainerOutput {
        exit_code: 0,
        metadata: metadata("http://sonar:9000/dashboard?id=test"),
        log: String::new(),
        transport: SonarTransport::Copy,
        warnings: vec![],
        attempt: 2,
    };
    let server = "http://sonar:9000".parse().unwrap();
    let hash = "a".repeat(64);
    assert!(SonarResult::submitted(&output, &server, &hash, 1).is_err());
    output.exit_code = 1;
    assert!(SonarResult::submitted(&output, &server, &hash, 2).is_err());
    output.exit_code = 0;
    let result = SonarResult::submitted(&output, &server, &hash, 2).unwrap();
    let json = serde_json::to_value(result).unwrap();
    assert_eq!(json["status"], "submitted");
    assert_eq!(json["input_manifest_sha256"], hash);
}

#[test]
fn gitlab_annotations_and_dotenv_use_actual_submission_url() {
    use v8_ci::steps::sonar::{parse_metadata, render_gitlab_reports};
    let url = "http://sonar:9000/dashboard?id=test&branch=feature%2Fbranch";
    let submission = parse_metadata(&metadata(url), &"http://sonar:9000".parse().unwrap()).unwrap();
    let reports = render_gitlab_reports(&submission).unwrap();
    let json: serde_json::Value = serde_json::from_slice(&reports.annotations).unwrap();
    assert_eq!(json["sonarqube"][0]["external_link"]["label"], "SonarQube");
    assert_eq!(json["sonarqube"][0]["external_link"]["url"], url);
    assert_eq!(
        String::from_utf8(reports.dotenv).unwrap(),
        format!("V8_CI_SONAR_URL={url}\n")
    );
}

#[test]
fn gitlab_export_clears_previous_success_and_rejects_outside_root() {
    use v8_ci::steps::sonar::{GitLabSonarExport, parse_metadata};
    let root = tempfile::tempdir().unwrap();
    let outside = tempfile::tempdir().unwrap();
    assert!(GitLabSonarExport::new(root.path(), outside.path()).is_err());
    let export = GitLabSonarExport::new(root.path(), &root.path().join("build/sonar")).unwrap();
    let submission = parse_metadata(
        &metadata("http://sonar:9000/dashboard?id=test"),
        &"http://sonar:9000".parse().unwrap(),
    )
    .unwrap();
    export.publish(&submission).unwrap();
    assert!(root.path().join("build/sonar/annotations.json").is_file());
    export.clear().unwrap();
    assert!(!root.path().join("build/sonar/annotations.json").exists());
    assert!(!root.path().join("build/sonar/sonar.env").exists());
}

#[test]
fn metadata_result_artifacts_are_registered_and_redact_diagnostics() {
    use v8_ci::{
        config::{RedactionSet, SecretString},
        run_store::RunStore,
        steps::sonar::{SonarResult, publish_sonar_artifacts},
    };
    let temp = tempfile::tempdir().unwrap();
    let secret = "never-persist-this-token";
    let redactions = RedactionSet::from_secrets([SecretString::new(secret)]);
    let mut store = RunStore::create(temp.path(), redactions.clone()).unwrap();
    let result = SonarResult::failed(&format!("scanner error: {secret}"), &redactions, 1);
    publish_sonar_artifacts(&mut store, &result, None, secret, &redactions).unwrap();
    let path = store
        .registered_artifact_path("results/sonar/sonar.scan/result.json")
        .unwrap()
        .unwrap();
    let bytes = std::fs::read_to_string(path).unwrap();
    assert!(!bytes.contains(secret));
    assert!(!bytes.contains("dashboard_url"));
    assert!(
        store
            .artifact_metadata("results/sonar/sonar.scan/scanner.log")
            .is_some()
    );
}

#[test]
fn metadata_failed_retry_removes_previous_portable_submission() {
    use v8_ci::{
        config::{RedactionSet, SonarTransport},
        executor::sonar::SonarContainerOutput,
        run_store::RunStore,
        steps::sonar::{SonarResult, publish_sonar_artifacts},
    };
    let temp = tempfile::tempdir().unwrap();
    let redactions = RedactionSet::default();
    let mut store = RunStore::create(temp.path(), redactions.clone()).unwrap();
    let output = SonarContainerOutput {
        attempt: 1,
        exit_code: 0,
        metadata: metadata("http://sonar:9000/dashboard?id=test"),
        log: String::new(),
        transport: SonarTransport::Copy,
        warnings: vec![],
    };
    let result = SonarResult::submitted(
        &output,
        &"http://sonar:9000".parse().unwrap(),
        &"a".repeat(64),
        1,
    )
    .unwrap();
    publish_sonar_artifacts(&mut store, &result, Some(&output.metadata), "", &redactions).unwrap();
    publish_sonar_artifacts(
        &mut store,
        &SonarResult::failed("failed retry", &redactions, 2),
        None,
        "",
        &redactions,
    )
    .unwrap();
    let path = store
        .registered_artifact_path("results/sonar/sonar.scan/report-task.txt")
        .unwrap()
        .unwrap();
    assert!(std::fs::read(path).unwrap().is_empty());
}

#[cfg(unix)]
#[test]
fn gitlab_export_rejects_symlink_directory() {
    use v8_ci::steps::sonar::GitLabSonarExport;
    let root = tempfile::tempdir().unwrap();
    let outside = tempfile::tempdir().unwrap();
    std::os::unix::fs::symlink(outside.path(), root.path().join("build")).unwrap();
    assert!(GitLabSonarExport::new(root.path(), &root.path().join("build/sonar")).is_err());
    assert!(!outside.path().join("sonar").exists());
}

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
fn env(values: &[(&str, &str)]) -> Environment {
    Environment(
        values
            .iter()
            .map(|(k, v)| (k.to_string(), v.to_string()))
            .collect(),
    )
}

#[test]
fn context_mr_uses_only_pull_request_arguments() {
    let context = resolve_sonar_context(
        None,
        &env(&[
            ("CI_PIPELINE_SOURCE", "merge_request_event"),
            ("CI_MERGE_REQUEST_IID", "12"),
            ("CI_MERGE_REQUEST_SOURCE_BRANCH_NAME", "feature/example"),
            ("CI_MERGE_REQUEST_TARGET_BRANCH_NAME", "main"),
        ]),
    )
    .unwrap();
    assert_eq!(
        context.arguments(),
        vec![
            "-Dsonar.pullrequest.key=12",
            "-Dsonar.pullrequest.branch=feature/example",
            "-Dsonar.pullrequest.base=main"
        ]
    );
}

#[test]
fn context_partial_mr_is_an_error() {
    assert!(
        resolve_sonar_context(
            None,
            &env(&[
                ("CI_PIPELINE_SOURCE", "merge_request_event"),
                ("CI_MERGE_REQUEST_IID", "12")
            ])
        )
        .is_err()
    );
}

#[test]
fn context_tag_does_not_become_a_branch() {
    assert_eq!(
        resolve_sonar_context(
            None,
            &env(&[("CI_COMMIT_TAG", "v1.0"), ("CI_COMMIT_REF_NAME", "v1.0")])
        )
        .unwrap(),
        SonarContext::Main
    );
}

#[test]
fn context_branch_and_absent_context_are_distinct() {
    assert_eq!(
        resolve_sonar_context(None, &env(&[("CI_COMMIT_BRANCH", "develop")]))
            .unwrap()
            .arguments(),
        vec!["-Dsonar.branch.name=develop"]
    );
    assert_eq!(
        resolve_sonar_context(None, &env(&[])).unwrap(),
        SonarContext::Main
    );
}
