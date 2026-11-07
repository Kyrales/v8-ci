use super::SonarError;
use serde::{Deserialize, Serialize};
use std::collections::BTreeMap;
use url::Url;

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct SonarSubmission {
    pub dashboard_url: Url,
    pub ce_task_id: String,
    pub ce_task_url: Url,
}

pub fn parse_metadata(bytes: &[u8], expected_server: &Url) -> Result<SonarSubmission, SonarError> {
    if bytes.is_empty() || bytes.len() > 64 * 1024 {
        return Err(SonarError("missing or oversized scanner metadata".into()));
    }
    let bytes = bytes.strip_prefix(b"\xEF\xBB\xBF").unwrap_or(bytes);
    let text = std::str::from_utf8(bytes)
        .map_err(|_| SonarError("scanner metadata is not UTF-8".into()))?;
    let mut fields = BTreeMap::new();
    for line in text.lines().filter(|line| !line.trim().is_empty()) {
        let (key, value) = line
            .split_once('=')
            .ok_or_else(|| SonarError("malformed scanner metadata".into()))?;
        if fields.insert(key, value).is_some() {
            return Err(SonarError("duplicate scanner metadata key".into()));
        }
    }
    let get = |key| {
        fields
            .get(key)
            .copied()
            .filter(|value| !value.is_empty())
            .ok_or_else(|| SonarError(format!("scanner metadata missing {key}")))
    };
    if let Some(server) = fields.get("serverUrl") {
        let reported =
            Url::parse(server).map_err(|_| SonarError("invalid scanner server URL".into()))?;
        if reported.as_str().trim_end_matches('/') != expected_server.as_str().trim_end_matches('/')
        {
            return Err(SonarError("scanner metadata server mismatch".into()));
        }
    }
    let dashboard_url = validated_url(get("dashboardUrl")?, expected_server)?;
    let ce_task_url = validated_url(get("ceTaskUrl")?, expected_server)?;
    let ce_task_id = get("ceTaskId")?.to_owned();
    if !ce_task_id
        .bytes()
        .all(|c| c.is_ascii_alphanumeric() || matches!(c, b'-' | b'_'))
    {
        return Err(SonarError("invalid scanner task ID".into()));
    }
    let expected_path = format!(
        "{}/api/ce/task",
        expected_server.path().trim_end_matches('/')
    );
    let ids = ce_task_url
        .query_pairs()
        .filter(|(k, _)| k == "id")
        .map(|(_, v)| v.into_owned())
        .collect::<Vec<_>>();
    if ce_task_url.path() != expected_path || ids != [ce_task_id.clone()] {
        return Err(SonarError(
            "scanner task URL does not identify the reported task".into(),
        ));
    }
    Ok(SonarSubmission {
        dashboard_url,
        ce_task_id,
        ce_task_url,
    })
}

fn validated_url(value: &str, server: &Url) -> Result<Url, SonarError> {
    if value.chars().any(char::is_control) {
        return Err(SonarError("control character in scanner URL".into()));
    }
    let url = Url::parse(value).map_err(|_| SonarError("invalid scanner URL".into()))?;
    let base = server.path().trim_end_matches('/');
    let inside = url.path() == base
        || url
            .path()
            .strip_prefix(base)
            .is_some_and(|tail| tail.starts_with('/'));
    if !matches!(url.scheme(), "http" | "https")
        || url.origin() != server.origin()
        || !url.username().is_empty()
        || url.password().is_some()
        || url.fragment().is_some()
        || !inside
    {
        return Err(SonarError("untrusted scanner result URL".into()));
    }
    Ok(url)
}
