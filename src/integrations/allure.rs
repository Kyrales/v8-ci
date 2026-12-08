use super::{
    BoundedHttpClient, EmailableReport, EmailableUnavailableReason, IntegrationError,
    PublicationEvidence, ReportPublication, ReportPublisher, ReportRequest, reject_reparse_chain,
};
use crate::config::{LockMode, PublishMode};
use crate::infobase::lock::{
    DatabaseLockKey, LockAccessMode, LockError, LockOwner, acquire_with_mode,
    verify_exclusive_semantics_with_mode,
};
use async_trait::async_trait;
use reqwest::Method;
use reqwest::multipart::{Form, Part};
use serde::Serialize;
use sha2::{Digest, Sha256};
use std::collections::BTreeSet;
use std::fs;
use std::path::{Path, PathBuf};
use std::time::Duration;
use tokio::time::Instant;
use tokio_util::io::ReaderStream;
use tokio_util::sync::CancellationToken;
use url::Url;

pub struct AllurePublisher {
    client: BoundedHttpClient,
    project_id: String,
    lock_root: PathBuf,
    lock_timeout: Duration,
    lock_mode: LockMode,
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
            client: BoundedHttpClient::new(allure_api_base(endpoint), connect_timeout)?,
            project_id,
            lock_root,
            lock_timeout,
            lock_mode: LockMode::Shared,
        })
    }

    pub fn with_lock_mode(mut self, mode: LockMode) -> Self {
        self.lock_mode = mode;
        self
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
            client: BoundedHttpClient::for_local_test(allure_api_base(endpoint), connect_timeout)?,
            project_id,
            lock_root,
            lock_timeout,
            lock_mode: LockMode::Local,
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
                let bytes = serde_json::to_vec_pretty(&DryRunEvidence {
                    action: "allure-report",
                    project_id: &self.project_id,
                    files: file_names(&files),
                })?;
                return Ok(ReportPublication::DryRun {
                    evidence: PublicationEvidence {
                        file_name: "allure-dry-run.json".to_owned(),
                        bytes,
                    },
                });
            }
            PublishMode::Live => {}
        }
        let lock_root = self.lock_root.clone();
        let access_mode = LockAccessMode::from(self.lock_mode);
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
            if access_mode == LockAccessMode::Shared {
                validate_shared_lock_root(&lock_root)?;
                verify_exclusive_semantics_with_mode(&lock_root, LockAccessMode::Shared)?;
            }
            acquire_with_mode(
                &lock_root,
                &key,
                &owner,
                timeout,
                Some(&worker_cancel),
                access_mode,
            )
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
        self.ensure_project(&cancellation, deadline).await?;
        let project = urlencoding(&self.project_id);
        self.expect_success(
            Method::GET,
            &format!("allure-docker-service/clean-results?project_id={project}"),
            None,
            &cancellation,
            deadline,
        )
        .await?;
        for batch in files.chunks(100) {
            let mut form = Form::new();
            for path in batch {
                let name = result_file_name(path);
                let length = fs::metadata(path)?.len();
                let file = tokio::fs::File::open(path).await?;
                let body = reqwest::Body::wrap_stream(ReaderStream::new(file));
                let part = Part::stream_with_length(body, length).file_name(name);
                form = form.part("files[]", part);
            }
            self.expect_multipart_success(
                &format!(
                    "allure-docker-service/send-results?project_id={project}&force_project_creation=true"
                ),
                form,
                &cancellation,
                deadline,
            )
            .await?;
        }
        let body = self
            .expect_success(
                Method::GET,
                &format!("allure-docker-service/generate-report?project_id={project}"),
                None,
                &cancellation,
                deadline,
            )
            .await?;
        let report_url = serde_json::from_slice::<serde_json::Value>(&body)
            .ok()
            .and_then(|value| {
                value
                    .pointer("/data/report_url")
                    .and_then(|value| value.as_str())
                    .filter(|value| !value.trim().is_empty())
                    .map(str::to_owned)
            })
            .ok_or(IntegrationError::InvalidResponse("missing data.report_url"))?;
        let emailable = self
            .fetch_emailable(&project, &cancellation, deadline)
            .await;
        drop(lease);
        Ok(ReportPublication::Published {
            project_id: self.project_id.clone(),
            report_url,
            files: file_names(&files),
            emailable,
        })
    }
}

impl AllurePublisher {
    async fn fetch_emailable(
        &self,
        project: &str,
        cancellation: &CancellationToken,
        deadline: Instant,
    ) -> EmailableReport {
        const MAX_EMAILABLE_HTML: usize = 10 * 1024 * 1024;
        let response = self
            .client
            .request_bounded_with_content_type(
                Method::GET,
                &format!("allure-docker-service/emailable-report/export?project_id={project}"),
                MAX_EMAILABLE_HTML,
                cancellation.clone(),
                deadline,
            )
            .await;
        let (status, content_type, bytes) = match response {
            Ok(response) => response,
            Err(IntegrationError::BodyTooLarge) => {
                return EmailableReport::Unavailable {
                    reason: EmailableUnavailableReason::Oversized,
                };
            }
            Err(IntegrationError::Cancelled) => {
                return EmailableReport::Unavailable {
                    reason: EmailableUnavailableReason::Cancelled,
                };
            }
            Err(IntegrationError::Deadline) => {
                return EmailableReport::Unavailable {
                    reason: EmailableUnavailableReason::Deadline,
                };
            }
            Err(_) => {
                return EmailableReport::Unavailable {
                    reason: EmailableUnavailableReason::HttpStatus,
                };
            }
        };
        if !status.is_success() {
            return EmailableReport::Unavailable {
                reason: EmailableUnavailableReason::HttpStatus,
            };
        }
        if !content_type.as_deref().is_some_and(|value| {
            value.eq_ignore_ascii_case("text/html")
                || value.to_ascii_lowercase().starts_with("text/html;")
        }) {
            return EmailableReport::Unavailable {
                reason: EmailableUnavailableReason::ContentType,
            };
        }
        if bytes.is_empty() {
            return EmailableReport::Unavailable {
                reason: EmailableUnavailableReason::Empty,
            };
        }
        EmailableReport::Available {
            bytes,
            artifact: None,
        }
    }

    async fn ensure_project(
        &self,
        cancellation: &CancellationToken,
        deadline: Instant,
    ) -> Result<(), IntegrationError> {
        let body = self
            .expect_success(
                Method::GET,
                "allure-docker-service/projects",
                None,
                cancellation,
                deadline,
            )
            .await?;
        let exists = serde_json::from_slice::<serde_json::Value>(&body)
            .ok()
            .and_then(|value| value.pointer("/data/projects").cloned())
            .and_then(|projects| projects.as_object().cloned())
            .is_some_and(|projects| projects.contains_key(&self.project_id));
        if exists {
            return Ok(());
        }
        let payload = serde_json::to_vec(&serde_json::json!({ "id": self.project_id }))?;
        let (status, _) = self
            .client
            .request_json(
                Method::POST,
                "allure-docker-service/projects",
                payload,
                cancellation.clone(),
                deadline,
            )
            .await?;
        if !status.is_success() {
            return Err(IntegrationError::Remote(status));
        }
        Ok(())
    }

    async fn expect_multipart_success(
        &self,
        path: &str,
        form: Form,
        cancellation: &CancellationToken,
        deadline: Instant,
    ) -> Result<Vec<u8>, IntegrationError> {
        let (status, body) = self
            .client
            .request_multipart(Method::POST, path, form, cancellation.clone(), deadline)
            .await?;
        if !status.is_success() {
            return Err(IntegrationError::Remote(status));
        }
        Ok(body)
    }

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
        if !path.starts_with(&root) || !metadata.is_file() || metadata.file_type().is_symlink() {
            return Err(IntegrationError::UnsafeResult(candidate.clone()));
        }
        let name = result_file_name(&path);
        if !names.insert(name.clone()) {
            return Err(IntegrationError::DuplicateResult(name));
        }
        result.push(path);
    }
    Ok(result)
}

fn file_names(files: &[PathBuf]) -> Vec<String> {
    files.iter().map(|path| result_file_name(path)).collect()
}

fn result_file_name(path: &Path) -> String {
    let name = path.file_name().unwrap().to_string_lossy().into_owned();
    // Allure receives a flat directory; each JUnit retry must keep its own XML.
    // Keep other names intact because Allure JSON can reference attachments by name.
    if name == "junit.xml" {
        let digest = Sha256::digest(path.as_os_str().as_encoded_bytes());
        format!("junit-{digest:x}.xml")
    } else {
        name
    }
}
fn urlencoding(value: &str) -> String {
    url::form_urlencoded::byte_serialize(value.as_bytes()).collect()
}

fn allure_api_base(mut endpoint: Url) -> Url {
    if !endpoint.path().ends_with('/') {
        let path = format!("{}/", endpoint.path());
        endpoint.set_path(&path);
    }
    endpoint
}

fn validate_shared_lock_root(root: &Path) -> Result<(), LockError> {
    #[cfg(unix)]
    if !root.is_absolute() {
        return Err(LockError::Io {
            operation: "validate shared lock root",
            path: root.to_path_buf(),
            source: std::io::Error::new(
                std::io::ErrorKind::InvalidInput,
                "shared lock root must be an absolute path",
            ),
        });
    }
    let metadata = fs::symlink_metadata(root).map_err(|source| LockError::Io {
        operation: "inspect shared lock root",
        path: root.to_path_buf(),
        source,
    })?;
    if metadata.file_type().is_symlink() {
        return Err(LockError::UnsafeObject {
            operation: "inspect shared lock root",
            path: root.to_path_buf(),
            reason: "shared lock root must not be a symbolic link".into(),
        });
    }
    if !metadata.is_dir() {
        return Err(LockError::UnsafeObject {
            operation: "inspect shared lock root",
            path: root.to_path_buf(),
            reason: "shared lock root must be a directory".into(),
        });
    }
    Ok(())
}

#[derive(Serialize)]
struct DryRunEvidence<'a> {
    action: &'static str,
    project_id: &'a str,
    files: Vec<String>,
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::{Read, Write};
    use std::net::TcpListener;
    use std::sync::{Arc, Mutex};

    fn idle_recording_server() -> (Url, Arc<Mutex<Vec<String>>>) {
        let listener = TcpListener::bind("127.0.0.1:0").unwrap();
        listener.set_nonblocking(true).unwrap();
        let addr = listener.local_addr().unwrap();
        let trace = Arc::new(Mutex::new(Vec::new()));
        let trace_clone = Arc::clone(&trace);
        std::thread::spawn(move || {
            for _ in 0..40 {
                if let Ok((mut stream, _)) = listener.accept() {
                    let mut buf = [0_u8; 1024];
                    let n = stream.read(&mut buf).unwrap_or(0);
                    trace_clone
                        .lock()
                        .unwrap()
                        .push(String::from_utf8_lossy(&buf[..n]).into_owned());
                    let _ = stream.write_all(
                        b"HTTP/1.1 500 Internal Server Error\r\nContent-Length: 0\r\n\r\n",
                    );
                    break;
                }
                std::thread::sleep(Duration::from_millis(10));
            }
        });
        (Url::parse(&format!("http://{addr}")).unwrap(), trace)
    }

    #[tokio::test]
    async fn allure_shared_lock_validates_root_before_http_requests() {
        let temp = tempfile::tempdir().unwrap();
        let result = temp.path().join("result.json");
        fs::write(&result, b"{}").unwrap();
        let request = ReportRequest {
            results_root: temp.path().to_path_buf(),
            results: vec![result],
        };

        let missing_root = temp.path().join("missing-shared-locks");
        let (endpoint, trace) = idle_recording_server();
        let publisher = AllurePublisher::new(
            endpoint,
            "shared-project".into(),
            missing_root.clone(),
            Duration::from_secs(1),
            Duration::from_secs(1),
        )
        .unwrap();

        assert_eq!(
            publisher
                .publish(
                    request.clone(),
                    PublishMode::Disabled,
                    CancellationToken::new(),
                    Instant::now() + Duration::from_secs(2),
                )
                .await
                .unwrap(),
            ReportPublication::Disabled
        );
        assert!(matches!(
            publisher
                .publish(
                    request.clone(),
                    PublishMode::DryRun,
                    CancellationToken::new(),
                    Instant::now() + Duration::from_secs(2),
                )
                .await
                .unwrap(),
            ReportPublication::DryRun { .. }
        ));
        assert!(!missing_root.exists());
        assert!(trace.lock().unwrap().is_empty());

        let err = publisher
            .publish(
                request.clone(),
                PublishMode::Live,
                CancellationToken::new(),
                Instant::now() + Duration::from_secs(2),
            )
            .await
            .expect_err("missing shared lock root must fail before HTTP calls");
        assert!(
            err.to_string().contains("missing-shared-locks"),
            "error must include path: {err}"
        );
        assert!(
            !missing_root.exists(),
            "shared Allure publish must not create missing lock root"
        );
        assert!(
            trace.lock().unwrap().is_empty(),
            "no HTTP requests may be issued when shared lock validation fails"
        );

        let file_root = temp.path().join("file-shared-locks");
        fs::write(&file_root, b"not-a-dir").unwrap();
        let file_publisher = AllurePublisher::new(
            Url::parse("http://127.0.0.1:9").unwrap(),
            "shared-project".into(),
            file_root,
            Duration::from_secs(1),
            Duration::from_secs(1),
        )
        .unwrap();
        let err = file_publisher
            .publish(
                request.clone(),
                PublishMode::Live,
                CancellationToken::new(),
                Instant::now() + Duration::from_secs(2),
            )
            .await
            .expect_err("non-directory shared lock root must fail");
        assert!(err.to_string().contains("file-shared-locks"), "{err}");

        #[cfg(unix)]
        {
            use std::os::unix::fs::PermissionsExt;
            let perm_root = temp.path().join("perm-shared-locks");
            fs::create_dir_all(&perm_root).unwrap();
            let key = DatabaseLockKey::new("allure", "shared-project").unwrap();
            let lock_file = perm_root.join(format!("{}.lock", key.file_name()));
            fs::write(&lock_file, b"").unwrap();
            fs::set_permissions(&lock_file, fs::Permissions::from_mode(0o600)).unwrap();
            let (perm_endpoint, perm_trace) = idle_recording_server();
            let perm_publisher = AllurePublisher::for_local_test(
                perm_endpoint,
                "shared-project".into(),
                perm_root,
                Duration::from_secs(1),
                Duration::from_secs(1),
            )
            .unwrap()
            .with_lock_mode(LockMode::Shared);
            let err = perm_publisher
                .publish(
                    request,
                    PublishMode::Live,
                    CancellationToken::new(),
                    Instant::now() + Duration::from_secs(2),
                )
                .await
                .expect_err("0600 existing shared lock file must fail before HTTP");
            assert!(err.to_string().contains(key.file_name()), "{err}");
            assert!(perm_trace.lock().unwrap().is_empty());
        }
    }
}
