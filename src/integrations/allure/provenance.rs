use super::{AllurePublisher, git::valid_branch, urlencoding};
use crate::ci_context::CiContext;
use reqwest::Method;
use serde::Deserialize;
use std::collections::BTreeSet;
use std::path::Path;
use tokio::io::AsyncReadExt;
use tokio::time::Instant;
use tokio_util::sync::CancellationToken;

const KEY: &str = "v8ci.provenance.v1";
const UNKNOWN: &str = "unknown";
const PROPERTIES: &str = "environment.properties";
const MAX_PROPERTIES: u64 = 512 * 1024;
const MAX_HISTORY: usize = 100;

#[derive(Clone, Debug, Eq, PartialEq)]
pub(crate) struct Provenance {
    pub(crate) repository: String,
    pub(crate) branch: String,
}

impl Provenance {
    pub(super) fn marker(&self) -> String {
        let hex = |value: &str| {
            value
                .bytes()
                .map(|b| format!("{b:02x}"))
                .collect::<String>()
        };
        format!("auto:{}:{}", hex(&self.repository), hex(&self.branch))
    }

    fn parse(value: &str) -> Option<Self> {
        fn decode(value: &str) -> Option<String> {
            if value.len() > 2048 || value.len() % 2 != 0 || !value.is_ascii() {
                return None;
            }
            String::from_utf8(
                (0..value.len())
                    .step_by(2)
                    .map(|index| u8::from_str_radix(&value[index..index + 2], 16).ok())
                    .collect::<Option<Vec<_>>>()?,
            )
            .ok()
        }
        let (repository, branch) = value.strip_prefix("auto:")?.split_once(':')?;
        let value = Self {
            repository: decode(repository)?,
            branch: decode(branch)?,
        };
        (valid_branch(&value.branch)
            && !value.repository.is_empty()
            && value.marker() == value_string(repository, branch))
        .then_some(value)
    }
}

fn value_string(repository: &str, branch: &str) -> String {
    format!("auto:{repository}:{branch}")
}

pub(super) async fn attach(path: Option<&Path>, evidence: Option<&Provenance>) -> Option<Vec<u8>> {
    let mut bytes = vec![];
    if let Some(path) = path {
        let mut file = tokio::fs::File::open(path)
            .await
            .ok()?
            .take(MAX_PROPERTIES + 1);
        file.read_to_end(&mut bytes).await.ok()?;
        if bytes.len() as u64 > MAX_PROPERTIES {
            return None;
        }
    }
    let marker = evidence.map(Provenance::marker);
    // Two newlines keep a trailing Java properties continuation from consuming the marker.
    bytes.extend_from_slice(
        format!("\n\n{KEY}={}\n", marker.as_deref().unwrap_or(UNKNOWN)).as_bytes(),
    );
    Some(bytes)
}

pub(super) fn is_properties(path: &Path) -> bool {
    path.file_name().is_some_and(|name| name == PROPERTIES)
}

pub(super) const fn properties_name() -> &'static str {
    PROPERTIES
}

#[derive(Deserialize)]
struct ProjectDetail {
    data: ProjectDetailData,
}

#[derive(Deserialize)]
struct ProjectDetailData {
    project: ProjectReports,
}

#[derive(Deserialize)]
struct ProjectReports {
    id: String,
    reports_id: Vec<String>,
}

#[derive(Deserialize)]
struct Property {
    name: String,
    values: Vec<String>,
}

impl AllurePublisher {
    pub(crate) async fn project_provenance(
        &self,
        id: &str,
        cancel: &CancellationToken,
        deadline: Instant,
    ) -> Option<Provenance> {
        self.project_evidence(id, cancel, deadline)
            .await
            .map(|(_, evidence)| evidence)
    }

    pub(super) async fn project_evidence(
        &self,
        id: &str,
        cancel: &CancellationToken,
        deadline: Instant,
    ) -> Option<(u64, Provenance)> {
        if !valid_project_id(id) {
            return None;
        }
        let base = format!("allure-docker-service/projects/{}", urlencoding(id));
        let details = self
            .expect_success(Method::GET, &base, None, cancel, deadline)
            .await
            .ok()?;
        let detail = serde_json::from_slice::<ProjectDetail>(&details)
            .ok()?
            .data
            .project;
        if detail.id != id || !valid_history(&detail.reports_id) {
            return None;
        }
        let report_number = detail
            .reports_id
            .iter()
            .filter_map(|id| id.parse::<u64>().ok())
            .max()?;
        let mut evidence = None;
        for report in detail.reports_id {
            let path = format!("{base}/reports/{report}/widgets/environment.json");
            let body = self
                .expect_success(Method::GET, &path, None, cancel, deadline)
                .await
                .ok()?;
            let latest = parse_environment(&body)?;
            if CiContext::slug_for_ref(&latest.branch) != id
                || evidence
                    .as_ref()
                    .is_some_and(|previous| previous != &latest)
            {
                return None;
            }
            evidence = Some(latest);
        }
        Some((report_number, evidence?))
    }
}

pub(crate) fn valid_project_id(id: &str) -> bool {
    !id.is_empty()
        && id.len() <= 128
        && id
            .bytes()
            .all(|b| b.is_ascii_lowercase() || b.is_ascii_digit() || b == b'-')
}

fn valid_history(history: &[String]) -> bool {
    if history.len() < 2 || history.len() > MAX_HISTORY {
        return false;
    }
    let unique = history.iter().collect::<BTreeSet<_>>();
    unique.len() == history.len()
        && history.iter().any(|id| id == "latest")
        && history.iter().all(|id| {
            id == "latest"
                || (!id.starts_with('0')
                    && id.bytes().all(|b| b.is_ascii_digit())
                    && id.parse::<u64>().is_ok())
        })
}

fn parse_environment(body: &[u8]) -> Option<Provenance> {
    let properties = serde_json::from_slice::<Vec<Property>>(body).ok()?;
    let mut matches = properties.iter().filter(|property| property.name == KEY);
    let property = matches.next()?;
    let [value] = property.values.as_slice() else {
        return None;
    };
    if matches.next().is_some() {
        return None;
    }
    Provenance::parse(value)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::config::{LockMode, PublishMode};
    use crate::integrations::{ReportPublisher, ReportRequest};
    use std::time::Duration;

    #[tokio::test]
    #[ignore = "requires an isolated Allure Docker Service 2.44.0 at V8CI_TEST_ALLURE_URL"]
    async fn repeated_publication_preserves_metadata_and_unknown_origin() {
        let endpoint = std::env::var("V8CI_TEST_ALLURE_URL")
            .unwrap()
            .parse()
            .unwrap();
        let dir = tempfile::tempdir().unwrap();
        let id = format!("v8ci35-origin-{}", std::process::id());
        let path = dir.path().join(PROPERTIES);
        std::fs::write(&path, "custom.setting=keep\n").unwrap();
        let base = AllurePublisher::new(
            endpoint,
            id.clone(),
            dir.path().join("locks"),
            Duration::from_secs(15),
            Duration::from_secs(3),
        )
        .unwrap()
        .with_lock_mode(LockMode::Local);
        let source = super::super::git::BranchSource::new(
            dir.path(),
            Some("https://git.example/group/project.git".into()),
        );
        let cancel = CancellationToken::new();
        let deadline = || Instant::now() + Duration::from_secs(90);
        let mut observed = vec![];
        for index in 0..4 {
            let publisher = base
                .clone()
                .with_provenance(source.clone(), (index != 2).then(|| id.clone()));
            let request = ReportRequest {
                results_root: dir.path().into(),
                results: vec![path.clone()],
            };
            publisher
                .publish(request, PublishMode::Live, cancel.clone(), deadline())
                .await
                .unwrap();
            let evidence = base.project_provenance(&id, &cancel, deadline()).await;
            let body = base.expect_success(Method::GET,
                &format!("allure-docker-service/projects/{id}/reports/latest/widgets/environment.json"),
                None, &cancel, deadline()).await.unwrap();
            let entries: Vec<Property> = serde_json::from_slice(&body).unwrap();
            observed.push((
                evidence.is_some(),
                entries
                    .iter()
                    .any(|entry| entry.name == "custom.setting" && entry.values == ["keep"]),
            ));
        }
        base.expect_success(
            Method::DELETE,
            &format!("allure-docker-service/projects/{id}"),
            None,
            &cancel,
            deadline(),
        )
        .await
        .unwrap();
        assert_eq!(
            observed,
            [(true, true), (true, true), (false, true), (false, true)]
        );
    }

    #[tokio::test]
    async fn append_preserves_user_bytes_and_only_canonical_unambiguous_marker_is_accepted() {
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join(PROPERTIES);
        let input = b"userProperty=hello\nlastProperty=ends with slash\\";
        std::fs::write(&path, input).unwrap();
        let evidence = Provenance {
            repository: "git.example/team/repo".into(),
            branch: "feature/Тест".into(),
        };
        let bytes = attach(Some(&path), Some(&evidence)).await.unwrap();
        assert!(bytes.starts_with(input));
        let properties = serde_json::json!([{ "name": KEY, "values": [evidence.marker()] }]);
        assert_eq!(
            parse_environment(&serde_json::to_vec(&properties).unwrap()),
            Some(evidence)
        );
        let mixed = serde_json::json!([{ "name": KEY, "values": ["unknown"] }]);
        assert_eq!(
            parse_environment(&serde_json::to_vec(&mixed).unwrap()),
            None
        );
        assert_eq!(
            valid_history(&["latest".into(), "2".into(), "1".into()]),
            true
        );
        assert!(!valid_history(&["latest".into(), "../1".into()]));
        assert!(!valid_history(&["latest".into(), "1".into(), "1".into()]));
    }
}
