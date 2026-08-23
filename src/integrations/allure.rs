use super::{
    reject_reparse_chain, BoundedHttpClient, IntegrationError, ReportPublication, ReportPublisher,
    ReportRequest,
};
use crate::config::PublishMode;
use crate::infobase::lock::{acquire_cancellable, DatabaseLockKey, LockOwner};
use async_trait::async_trait;
use reqwest::Method;
use serde::Serialize;
use std::collections::BTreeSet;
use std::fs;
use std::path::{Path, PathBuf};
use std::time::Duration;
use tokio::time::Instant;
use tokio_util::sync::CancellationToken;
use url::Url;

pub struct AllurePublisher {
    client: BoundedHttpClient,
    project_id: String,
    lock_root: PathBuf,
    lock_timeout: Duration,
}

impl AllurePublisher {
    pub fn new(
        endpoint: Url,
        project_id: String,
        lock_root: PathBuf,
        connect_timeout: Duration,
        lock_timeout: Duration,
    ) -> Result<Self, IntegrationError> {
        Ok(Self {
            client: BoundedHttpClient::new(endpoint, connect_timeout)?,
            project_id,
            lock_root,
            lock_timeout,
        })
    }

    #[doc(hidden)]
    pub fn for_local_test(
        endpoint: Url,
        project_id: String,
        lock_root: PathBuf,
        connect_timeout: Duration,
        lock_timeout: Duration,
    ) -> Result<Self, IntegrationError> {
        Ok(Self {
            client: BoundedHttpClient::for_local_test(endpoint, connect_timeout)?,
            project_id,
            lock_root,
            lock_timeout,
        })
    }
}

#[async_trait]
impl ReportPublisher for AllurePublisher {
    async fn publish(
        &self,
        request: ReportRequest,
        mode: PublishMode,
        cancellation: CancellationToken,
        deadline: Instant,
    ) -> Result<ReportPublication, IntegrationError> {
        let files = collect_result_files(&request.results_root, &request.results)?;
        match mode {
            PublishMode::Disabled => return Ok(ReportPublication::Disabled),
            PublishMode::DryRun => {
                fs::create_dir_all(&request.evidence_root)?;
                let path = request.evidence_root.join("allure-dry-run.json");
                fs::write(
                    &path,
                    serde_json::to_vec_pretty(&DryRunEvidence {
                        action: "allure-report",
                        project_id: &self.project_id,
                        files: file_names(&files),
                    })?,
                )?;
                return Ok(ReportPublication::DryRun { evidence: path });
            }
            PublishMode::Live => {}
        }
        let lock_root = self.lock_root.clone();
        let normalized_project = self.project_id.trim().to_ascii_lowercase();
        let key = DatabaseLockKey::new("allure", &normalized_project)?;
        let owner = LockOwner {
            run_id: format!("allure-{}", std::process::id()),
            host: "local".into(),
        };
        let timeout = self.lock_timeout;
        let lock_cancel = cancellation.child_token();
        let worker_cancel = lock_cancel.clone();
        let mut acquisition = tokio::task::spawn_blocking(move || {
            acquire_cancellable(&lock_root, &key, &owner, timeout, &worker_cancel)
        });
        let lease = tokio::select! {
            _ = cancellation.cancelled() => {
                lock_cancel.cancel();
                return Err(IntegrationError::Cancelled);
            }
            _ = tokio::time::sleep_until(deadline) => {
                lock_cancel.cancel();
                return Err(IntegrationError::Deadline);
            }
            result = &mut acquisition => result.map_err(|_| IntegrationError::LockWorker)??,
        };
        let project = urlencoding(&self.project_id);
        self.expect_success(
            Method::DELETE,
            &format!("clean-results?project_id={project}"),
            None,
            &cancellation,
            deadline,
        )
        .await?;
        let upload_files = files
            .iter()
            .map(|path| {
                Ok(UploadFile {
                    name: path.file_name().unwrap().to_string_lossy().into_owned(),
                    content: fs::read(path)?,
                })
            })
            .collect::<Result<Vec<_>, IntegrationError>>()?;
        let payload = serde_json::to_vec(&Upload {
            files: upload_files,
        })?;
        self.expect_success(
            Method::POST,
            &format!("send-results?project_id={project}"),
            Some(payload),
            &cancellation,
            deadline,
        )
        .await?;
        let body = self
            .expect_success(
                Method::POST,
                &format!("generate-report?project_id={project}"),
                Some(Vec::new()),
                &cancellation,
                deadline,
            )
            .await?;
        drop(lease);
        let report_url = serde_json::from_slice::<serde_json::Value>(&body)
            .ok()
            .and_then(|value| {
                value
                    .get("report_url")
                    .and_then(|value| value.as_str())
                    .map(str::to_owned)
            })
            .unwrap_or_default();
        Ok(ReportPublication::Published {
            report_url,
            files: file_names(&files),
        })
    }
}

impl AllurePublisher {
    async fn expect_success(
        &self,
        method: Method,
        path: &str,
        body: Option<Vec<u8>>,
        cancellation: &CancellationToken,
        deadline: Instant,
    ) -> Result<Vec<u8>, IntegrationError> {
        let (status, body) = self
            .client
            .request(method, path, body, None, cancellation.clone(), deadline)
            .await?;
        if !status.is_success() {
            return Err(IntegrationError::Remote(status));
        }
        Ok(body)
    }
}

pub fn collect_result_files(
    root: &Path,
    candidates: &[PathBuf],
) -> Result<Vec<PathBuf>, IntegrationError> {
    let original_root = root;
    let root = root
        .canonicalize()
        .map_err(|_| IntegrationError::UnsafeResult(root.to_path_buf()))?;
    let mut names = BTreeSet::new();
    let mut result = Vec::new();
    for candidate in candidates {
        reject_reparse_chain(original_root, candidate)?;
        let metadata = fs::symlink_metadata(candidate)
            .map_err(|_| IntegrationError::UnsafeResult(candidate.clone()))?;
        let path = candidate
            .canonicalize()
            .map_err(|_| IntegrationError::UnsafeResult(candidate.clone()))?;
        let extension = path.extension().and_then(|value| value.to_str());
        if !path.starts_with(&root)
            || !metadata.is_file()
            || metadata.file_type().is_symlink()
            || !matches!(extension, Some("json" | "xml"))
        {
            return Err(IntegrationError::UnsafeResult(candidate.clone()));
        }
        let name = path.file_name().unwrap().to_string_lossy().into_owned();
        if !names.insert(name.clone()) {
            return Err(IntegrationError::DuplicateResult(name));
        }
        result.push(path);
    }
    Ok(result)
}

fn file_names(files: &[PathBuf]) -> Vec<String> {
    files
        .iter()
        .map(|path| path.file_name().unwrap().to_string_lossy().into_owned())
        .collect()
}
fn urlencoding(value: &str) -> String {
    url::form_urlencoded::byte_serialize(value.as_bytes()).collect()
}

#[derive(Serialize)]
struct DryRunEvidence<'a> {
    action: &'static str,
    project_id: &'a str,
    files: Vec<String>,
}
#[derive(Serialize)]
struct Upload {
    files: Vec<UploadFile>,
}
#[derive(Serialize)]
struct UploadFile {
    name: String,
    content: Vec<u8>,
}
