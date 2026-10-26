use std::collections::BTreeMap;
use v8_ci::config::{EnvError, EnvSource};
use v8_ci::steps::sonar::{SonarContext, resolve_sonar_context};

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
