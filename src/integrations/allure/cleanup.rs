use super::{
    AllurePublisher, IntegrationError,
    provenance::{Provenance, valid_project_id},
    urlencoding,
};
use crate::infobase::lock::{
    DatabaseLockKey, DatabaseLockLease, LockAccessMode, LockOwner, acquire_with_mode,
    inspect_shared_lock_dir, inspect_shared_protocol_files, verify_exclusive_semantics_with_mode,
};
use chrono::NaiveDateTime;
use reqwest::{Method, header};
use serde::Deserialize;
use std::{collections::BTreeMap, time::Duration};
use tokio::time::Instant;
use tokio_util::sync::CancellationToken;

const CLEANUP_TIMEOUT: Duration = Duration::from_secs(30);
const MIN_REPORT_AGE: i64 = 86_400;

#[derive(Deserialize)]
struct ProjectList {
    data: ProjectListData,
}

#[derive(Deserialize)]
struct ProjectListData {
    projects: BTreeMap<String, serde_json::Value>,
}

#[derive(Debug, Eq, PartialEq)]
struct ReportStamp {
    number: u64,
    origin: Provenance,
    modified: NaiveDateTime,
    etag: Option<header::HeaderValue>,
}

#[derive(Default)]
struct Summary {
    deleted: usize,
    skipped: usize,
    errors: usize,
}

fn timestamp(value: &str) -> Option<NaiveDateTime> {
    NaiveDateTime::parse_from_str(value, "%a, %d %b %Y %H:%M:%S GMT").ok()
}

fn report_age(server: &str, modified: &str) -> Option<(NaiveDateTime, i64)> {
    let modified = timestamp(modified)?;
    let elapsed = (timestamp(server)? - modified).num_seconds();
    (elapsed >= 0).then_some((modified, elapsed))
}

#[cfg(test)]
fn old_enough(server: &str, modified: &str) -> bool {
    report_age(server, modified).is_some_and(|(_, age)| age > MIN_REPORT_AGE)
}

impl AllurePublisher {
    pub(super) async fn cleanup(&self, cancel: &CancellationToken) {
        let deadline = Instant::now() + CLEANUP_TIMEOUT;
        let mut summary = Summary::default();
        self.cleanup_projects(cancel, deadline, &mut summary).await;
        self.cleanup_message(format!(
            "Очистка Allure. Удалено {}, пропущено {}, ошибок {}.",
            summary.deleted, summary.skipped, summary.errors
        ))
        .await;
    }

    async fn cleanup_projects(
        &self,
        cancel: &CancellationToken,
        deadline: Instant,
        summary: &mut Summary,
    ) {
        let Some((source, _)) = &self.provenance else {
            self.cleanup_message("Очистка Allure пропущена. Нет источника веток.")
                .await;
            return;
        };
        let Some(repository) = source.resolve(cancel, deadline).await else {
            self.cleanup_message(
                "Очистка Allure пропущена. Не удалось определить однозначный Git origin.",
            )
            .await;
            return;
        };
        let Some(mut live) = repository.branch_ids(cancel, deadline).await else {
            summary.errors += 1;
            self.cleanup_message(
                "Очистка Allure пропущена. Git не подтвердил полный список веток.",
            )
            .await;
            return;
        };
        let projects = self
            .expect_success(
                Method::GET,
                "allure-docker-service/projects",
                None,
                cancel,
                deadline,
            )
            .await;
        let Some(projects) = projects
            .ok()
            .and_then(|bytes| serde_json::from_slice::<ProjectList>(&bytes).ok())
        else {
            summary.errors += 1;
            self.cleanup_message(
                "Очистка Allure остановлена. Не удалось получить список проектов.",
            )
            .await;
            return;
        };

        for id in projects.data.projects.keys() {
            if cancel.is_cancelled() || Instant::now() >= deadline {
                self.cleanup_message(
                    "Очистка Allure остановлена. Запуск отменён или истекло время.",
                )
                .await;
                break;
            }
            if !valid_project_id(id) {
                summary.skipped += 1;
                self.cleanup_message("Пропущен проект Allure с неподдерживаемым именем.")
                    .await;
                continue;
            }
            if matches!(id.as_str(), "default" | "local")
                || id == &self.project_id
                || live.contains(id)
            {
                summary.skipped += 1;
                self.cleanup_message(format!("Проект Allure {id} сохранён. Зарезервирован, опубликован сейчас или соответствует ветке Git.")).await;
                continue;
            }
            let original = match self
                .cleanup_stamp(id, &repository.identity, cancel, deadline)
                .await
            {
                Ok(stamp) => stamp,
                Err(reason) => {
                    summary.skipped += 1;
                    self.cleanup_message(format!("Проект Allure {id} сохранён. {reason}"))
                        .await;
                    continue;
                }
            };
            let Some(lease) = self.try_cleanup_lock(id, cancel, deadline).await else {
                summary.skipped += 1;
                self.cleanup_message(format!(
                    "Проект Allure {id} сохранён. Блокировка занята или недоступна."
                ))
                .await;
                continue;
            };
            let Some(refreshed) = repository.branch_ids(cancel, deadline).await else {
                drop(lease);
                summary.skipped += 1;
                summary.errors += 1;
                self.cleanup_message(
                    "Очистка Allure остановлена. Повторный запрос Git не подтвердил список веток.",
                )
                .await;
                break;
            };
            live = refreshed;
            if live.contains(id)
                || self
                    .cleanup_stamp(id, &repository.identity, cancel, deadline)
                    .await
                    .ok()
                    .as_ref()
                    != Some(&original)
            {
                drop(lease);
                summary.skipped += 1;
                self.cleanup_message(format!("Проект Allure {id} сохранён. Ветка появилась, отчёт изменился или не прошёл повторную проверку.")).await;
                continue;
            }
            let path = format!("allure-docker-service/projects/{}", urlencoding(id));
            let removal = async {
                let mut journal = self.open_project_journal(&lease, id)?;
                let owner = uuid::Uuid::new_v4();
                let operation = uuid::Uuid::new_v4();
                if let Some(journal) = &mut journal {
                    journal.begin(
                        owner,
                        operation,
                        super::recovery::AllureMutation::DeleteProject,
                        false,
                    )?;
                }
                let (status, body) = self
                    .client
                    .request(Method::DELETE, &path, None, None, cancel.clone(), deadline)
                    .await?;
                if status.is_success() && journal.is_some() {
                    self.verify_mutation_reply(
                        id,
                        status,
                        &body,
                        super::recovery::AllureMutation::DeleteProject,
                    )?;
                }
                if status.is_success()
                    || matches!(
                        status,
                        reqwest::StatusCode::UNAUTHORIZED | reqwest::StatusCode::FORBIDDEN
                    )
                {
                    if let Some(journal) = &mut journal {
                        journal.finish(owner, operation, status.is_success())?;
                    }
                }
                Ok::<_, IntegrationError>(status.is_success())
            }
            .await;
            drop(lease);
            match removal {
                Ok(true) => {
                    summary.deleted += 1;
                    self.cleanup_message(format!("Проект Allure {id} удалён."))
                        .await;
                }
                Ok(false) => {
                    summary.errors += 1;
                    self.cleanup_message(format!("Allure не подтвердил удаление проекта {id}."))
                        .await;
                }
                Err(error) => {
                    summary.errors += 1;
                    self.cleanup_message(format!(
                        "Удаление проекта Allure {id} не завершено. {error}"
                    ))
                    .await;
                }
            }
        }
    }

    async fn cleanup_stamp(
        &self,
        id: &str,
        repository: &str,
        cancel: &CancellationToken,
        deadline: Instant,
    ) -> Result<ReportStamp, &'static str> {
        let path = format!(
            "allure-docker-service/projects/{}/reports/latest/index.html",
            urlencoding(id)
        );
        let headers = self
            .client
            .head(&path, cancel, deadline)
            .await
            .map_err(|_| "Последний HTML-отчёт недоступен.")?;
        let read = |key| {
            let mut values = headers.get_all(key).iter();
            let value = values.next()?.to_str().ok()?;
            values.next().is_none().then_some(value)
        };
        let (modified, age) = read(header::DATE)
            .zip(read(header::LAST_MODIFIED))
            .and_then(|(server, modified)| report_age(server, modified))
            .ok_or("Сервер не подтвердил дату последнего отчёта.")?;
        if age <= MIN_REPORT_AGE {
            return Err("Последнему отчёту не больше суток.");
        }
        let (number, origin) = self
            .project_evidence(id, cancel, deadline)
            .await
            .filter(|(_, origin)| origin.repository == repository)
            .ok_or("Не подтверждено автоматическое происхождение проекта из этого репозитория.")?;
        Ok(ReportStamp {
            number,
            origin,
            modified,
            etag: headers.get(header::ETAG).cloned(),
        })
    }

    async fn try_cleanup_lock(
        &self,
        id: &str,
        cancel: &CancellationToken,
        deadline: Instant,
    ) -> Option<DatabaseLockLease> {
        let key = DatabaseLockKey::new("allure", id).ok()?;
        let root = self.lock_root.clone();
        let mode = LockAccessMode::from(self.lock_mode);
        let worker_cancel = cancel.child_token();
        let cancel_on_return = worker_cancel.clone().drop_guard();
        let worker = tokio::task::spawn_blocking(move || {
            if mode == LockAccessMode::Shared {
                inspect_shared_lock_dir(&root)?;
                inspect_shared_protocol_files(&root)?;
                verify_exclusive_semantics_with_mode(&root, mode)?;
            }
            let owner = LockOwner {
                run_id: format!("allure-cleanup-{}", std::process::id()),
                host: "local".into(),
            };
            acquire_with_mode(
                &root,
                &key,
                &owner,
                Duration::ZERO,
                Some(&worker_cancel),
                mode,
            )
        });
        let result = tokio::select! {
            _ = cancel.cancelled() => None,
            _ = tokio::time::sleep_until(deadline) => None,
            result = worker => result.ok()?.ok(),
        };
        drop(cancel_on_return);
        result
    }

    async fn cleanup_message(&self, line: impl AsRef<str>) {
        let line = line.as_ref();
        if let Some(log) = &self.cleanup_log {
            let _ = log.message("Allure", line).await;
        } else {
            eprintln!("{line}");
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::{
        Arc, Mutex,
        atomic::{AtomicUsize, Ordering},
    };
    use tokio::{
        io::{AsyncReadExt, AsyncWriteExt},
        net::TcpListener,
    };

    #[test]
    fn requires_server_time_and_strictly_more_than_one_day() {
        let last = "Sat, 19 Dec 2026 14:16:03 GMT";
        assert!(!old_enough("Sun, 20 Dec 2026 14:16:03 GMT", last));
        assert!(old_enough("Sun, 20 Dec 2026 14:16:04 GMT", last));
        assert!(!old_enough("Sat, 19 Dec 2026 14:16:02 GMT", last));
        assert!(!old_enough("unavailable", last));
        assert!(!old_enough("Sun, 20 Dec 2026 14:16:04 GMT", ""));
    }

    #[derive(Clone, Copy)]
    enum Change {
        None,
        Branch,
        GitUnavailable,
        Number,
        Date,
        MissingDate,
        DeleteFailed,
        DeleteAccepted,
        DeleteWrongProject,
        DeleteMalformed,
        GuardedDelete,
        Busy,
        Unavailable,
    }

    async fn fixture(
        change: Change,
    ) -> (
        url::Url,
        Arc<Mutex<Vec<String>>>,
        tokio::task::JoinHandle<()>,
    ) {
        let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let addr = listener.local_addr().unwrap();
        let requests = Arc::new(Mutex::new(Vec::new()));
        let captured = requests.clone();
        let handle = tokio::spawn(async move {
            let git_calls = AtomicUsize::new(0);
            let index_calls = AtomicUsize::new(0);
            let detail_calls = AtomicUsize::new(0);
            let evidence = Provenance {
                repository: format!("http://{addr}/team/repo.git"),
                branch: "old".into(),
            };
            loop {
                let (mut stream, _) = listener.accept().await.unwrap();
                let mut raw = vec![];
                while !raw.ends_with(b"\r\n\r\n") && raw.len() < 32 * 1024 {
                    if let Ok(byte) = stream.read_u8().await {
                        raw.push(byte);
                    } else {
                        break;
                    }
                }
                let text = String::from_utf8_lossy(&raw);
                let mut request = text.split_whitespace();
                let Some(method) = request.next() else {
                    continue;
                };
                let Some(path) = request.next() else {
                    continue;
                };
                captured.lock().unwrap().push(format!("{method} {path}"));
                let mut status = "200 OK";
                let mut date = "";
                let mut content_type = "application/json";
                let body = if path.starts_with("/team/repo.git/info/refs") {
                    content_type = "text/plain";
                    let mut refs = format!("{}\trefs/heads/current\n", "a".repeat(40));
                    if git_calls.fetch_add(1, Ordering::Relaxed) == 1 {
                        if matches!(change, Change::Branch) {
                            refs.push_str(&format!("{}\trefs/heads/old\n", "b".repeat(40)));
                        }
                        if matches!(change, Change::GitUnavailable) {
                            refs.clear();
                        }
                    }
                    refs
                } else if path == "/allure-docker-service/projects" {
                    r#"{"data":{"projects":{"old":{},"current":{},"default":{},"local":{}}}}"#
                        .into()
                } else if method == "DELETE" {
                    match change {
                        Change::DeleteFailed => {
                            status = "503 Service Unavailable";
                            "{}".into()
                        }
                        Change::DeleteMalformed => "<html>success</html>".into(),
                        Change::DeleteWrongProject => r#"{"meta_data":{"message":"project_id: 'current' successfully removed"}}"#.into(),
                        _ => {
                            if matches!(change, Change::DeleteAccepted) {
                                status = "202 Accepted";
                            }
                            r#"{"meta_data":{"message":"project_id: 'old' successfully removed"}}"#.into()
                        }
                    }
                } else if method == "HEAD" {
                    let index = index_calls.fetch_add(1, Ordering::Relaxed);
                    date = if matches!(change, Change::MissingDate) {
                        ""
                    } else if index == 1 && matches!(change, Change::Date) {
                        "Last-Modified: Sat, 19 Dec 2026 14:16:02 GMT\r\n"
                    } else {
                        "Last-Modified: Sat, 19 Dec 2026 14:16:03 GMT\r\n"
                    };
                    String::new()
                } else if path.ends_with("environment.json") {
                    serde_json::json!([{"name":"v8ci.provenance.v1","values":[evidence.marker()]}])
                        .to_string()
                } else if path == "/allure-docker-service/projects/old" {
                    let index = detail_calls.fetch_add(1, Ordering::Relaxed);
                    let id = if index == 1 && matches!(change, Change::Number) {
                        "2"
                    } else {
                        "1"
                    };
                    serde_json::json!({"data":{"project":{"id":"old","reports_id":["latest",id]}}})
                        .to_string()
                } else {
                    status = "404 Not Found";
                    String::new()
                };
                let response = format!(
                    "HTTP/1.1 {status}\r\nContent-Type: {content_type}\r\nContent-Length: {}\r\nConnection: close\r\nDate: Sun, 20 Dec 2026 14:16:04 GMT\r\n{date}\r\n{body}",
                    body.len()
                );
                let _ = stream.write_all(response.as_bytes()).await;
            }
        });
        (format!("http://{addr}/").parse().unwrap(), requests, handle)
    }

    #[tokio::test]
    async fn guarded_delete_releases_only_a_confirmed_removal() {
        for change in [
            Change::DeleteAccepted,
            Change::DeleteWrongProject,
            Change::DeleteMalformed,
            Change::GuardedDelete,
        ] {
            let (endpoint, requests, worker) = fixture(change).await;
            let dir = tempfile::tempdir().unwrap();
            let lock_root = dir.path().to_path_buf();
            #[cfg(unix)]
            {
                use std::os::unix::fs::PermissionsExt;
                std::fs::set_permissions(&lock_root, std::fs::Permissions::from_mode(0o700))
                    .unwrap();
            }
            let mut policy = crate::config::HostPolicy::deny_all();
            policy.allure_recovery = Some(crate::config::AllureRecoverySource {
                service_url: endpoint.clone(),
                projects_root: lock_root.clone(),
                lock_root: lock_root.clone(),
            });
            let source = super::super::git::BranchSource::new(
                dir.path(),
                Some(endpoint.join("team/repo.git").unwrap().into()),
            );
            let publisher = AllurePublisher::for_local_test(
                endpoint,
                "current".into(),
                lock_root,
                Duration::from_secs(3),
                Duration::from_secs(3),
            )
            .unwrap()
            .with_provenance(source, Some("current".into()))
            .with_lock_mode(crate::config::LockMode::Shared)
            .with_recovery_source(&policy);
            let cancel = CancellationToken::new();
            let deadline = Instant::now() + Duration::from_secs(10);
            let mut summary = Summary::default();
            publisher
                .cleanup_projects(&cancel, deadline, &mut summary)
                .await;
            let confirmed = matches!(change, Change::GuardedDelete);
            assert_eq!(summary.deleted, usize::from(confirmed));
            assert_eq!(summary.errors, usize::from(!confirmed));
            assert!(
                requests
                    .lock()
                    .unwrap()
                    .iter()
                    .any(|request| request == "DELETE /allure-docker-service/projects/old")
            );
            let lease = publisher
                .try_cleanup_lock("old", &cancel, deadline)
                .await
                .unwrap();
            let journal = publisher
                .open_project_journal(&lease, "old")
                .unwrap()
                .unwrap();
            assert_eq!(journal.require_idle().is_ok(), confirmed);
            assert_eq!(journal.revision().is_some(), confirmed);
            if !confirmed {
                assert_eq!(journal.pending_requests()[0]["phase"], "delete-project");
            }
            worker.abort();
        }
    }

    #[tokio::test]
    async fn rechecks_identity_age_and_git_under_the_publication_lock() {
        for change in [
            Change::None,
            Change::Branch,
            Change::GitUnavailable,
            Change::Number,
            Change::Date,
            Change::MissingDate,
            Change::DeleteFailed,
            Change::Busy,
            Change::Unavailable,
        ] {
            let (endpoint, requests, worker) = fixture(change).await;
            let dir = tempfile::tempdir().unwrap();
            let lock_root = dir.path().join("locks");
            if matches!(change, Change::Unavailable) {
                std::fs::write(&lock_root, b"not a directory").unwrap();
            }
            let source = super::super::git::BranchSource::new(
                dir.path(),
                Some(endpoint.join("team/repo.git").unwrap().into()),
            );
            let publisher = AllurePublisher::for_local_test(
                endpoint,
                "current".into(),
                lock_root,
                Duration::from_secs(3),
                Duration::from_secs(3),
            )
            .unwrap()
            .with_provenance(source, Some("current".into()));
            let cancel = CancellationToken::new();
            let deadline = Instant::now() + Duration::from_secs(10);
            let held = if matches!(change, Change::Busy) {
                Some(
                    publisher
                        .try_cleanup_lock("old", &cancel, deadline)
                        .await
                        .unwrap(),
                )
            } else {
                None
            };
            let mut summary = Summary::default();
            publisher
                .cleanup_projects(&cancel, deadline, &mut summary)
                .await;
            drop(held);
            let list = requests.lock().unwrap().clone();
            let deletes = list
                .iter()
                .filter(|request| request.starts_with("DELETE "))
                .map(String::as_str)
                .collect::<Vec<_>>();
            if matches!(change, Change::None | Change::DeleteFailed) {
                assert_eq!(deletes, ["DELETE /allure-docker-service/projects/old"]);
                assert_eq!(summary.deleted, usize::from(matches!(change, Change::None)));
                assert_eq!(
                    summary.errors,
                    usize::from(matches!(change, Change::DeleteFailed))
                );
            } else {
                assert!(deletes.is_empty(), "{list:?}");
                assert_eq!(summary.skipped, 4, "{list:?}");
                assert_eq!(
                    summary.errors,
                    usize::from(matches!(change, Change::GitUnavailable))
                );
            }
            assert!(
                !list
                    .iter()
                    .any(|request| request.contains("projects/local/")
                        || request.contains("projects/current/")
                        || request.contains("projects/default/"))
            );
            if !matches!(change, Change::Unavailable) {
                assert!(
                    publisher
                        .try_cleanup_lock("old", &cancel, deadline)
                        .await
                        .is_some()
                );
            }
            worker.abort();
        }
    }

    #[tokio::test]
    #[ignore = "requires an isolated disposable Allure Docker Service 2.44.0 container"]
    async fn live_cleanup_removes_old_branch_project_after_successful_publication() {
        use crate::config::{AllureAuth, LockMode, PublishMode, SecretString};
        use crate::integrations::{ReportPublication, ReportPublisher, ReportRequest};
        let endpoint: url::Url = std::env::var("V8CI_TEST_ALLURE_URL")
            .unwrap()
            .parse()
            .unwrap();
        let container = std::env::var("V8CI_TEST_ALLURE_CONTAINER").unwrap();
        assert!(container.starts_with("v8ci-35-"));
        let auth = std::env::var("V8CI_TEST_ALLURE_USER")
            .ok()
            .map(|user| AllureAuth {
                username: SecretString::new(user),
                password: SecretString::new(std::env::var("V8CI_TEST_ALLURE_PASSWORD").unwrap()),
            });
        let (git_endpoint, _, worker) = fixture(Change::None).await;
        let old = format!("v8ci35-old-{}", std::process::id());
        let current = format!("v8ci35-current-{}", std::process::id());
        let dir = tempfile::tempdir().unwrap();
        let source = super::super::git::BranchSource::new(
            dir.path(),
            Some(git_endpoint.join("team/repo.git").unwrap().into()),
        );
        let data = dir.path().join("results");
        std::fs::create_dir(&data).unwrap();
        let mut files = vec![];
        for index in 0..101 {
            let path = data.join(format!("{index}-result.json"));
            let json = serde_json::json!({"uuid":format!("case-{index}"),"name":format!("Case {index}"),"status":"passed"});
            std::fs::write(&path, json.to_string()).unwrap();
            files.push(path);
        }
        let create = |id: &str| {
            AllurePublisher::new(
                endpoint.clone(),
                id.into(),
                dir.path().join("locks"),
                Duration::from_secs(8),
                Duration::from_secs(3),
            )
            .unwrap()
            .with_lock_mode(LockMode::Local)
            .with_auth(auth.clone())
            .with_provenance(source.clone(), Some(id.into()))
        };
        let mut inspect = create(&current);
        let old_publisher = create(&old);
        let current_publisher = create(&current).with_cleanup(None);
        let cancel = CancellationToken::new();
        let deadline = || Instant::now() + Duration::from_secs(90);
        if let Some(auth) = &auth {
            super::super::auth::login(&mut inspect.client, auth, &cancel, deadline())
                .await
                .unwrap();
        }
        let request = || ReportRequest {
            results_root: data.clone(),
            results: files.clone(),
        };
        let old_publication = old_publisher
            .publish(request(), PublishMode::Live, cancel.clone(), deadline())
            .await
            .unwrap();
        assert!(matches!(
            old_publication,
            ReportPublication::Published { .. }
        ));
        let aged = std::process::Command::new("docker")
            .args([
                "exec",
                &container,
                "touch",
                "-d",
                "2 days ago",
                &format!("/app/allure-docker-api/static/projects/{old}/reports/latest/index.html"),
            ])
            .status()
            .unwrap();
        assert!(aged.success());
        let current_publication = current_publisher
            .publish(request(), PublishMode::Live, cancel.clone(), deadline())
            .await
            .unwrap();
        let ReportPublication::Published { emailable, .. } = current_publication else {
            panic!("report was not published");
        };
        let projects = inspect
            .expect_success(
                Method::GET,
                "allure-docker-service/projects",
                None,
                &cancel,
                deadline(),
            )
            .await
            .unwrap();
        let projects = serde_json::from_slice::<ProjectList>(&projects)
            .unwrap()
            .data
            .projects;
        for id in [&old, &current] {
            if projects.contains_key(id) {
                inspect
                    .expect_success(
                        Method::DELETE,
                        &format!("allure-docker-service/projects/{id}"),
                        None,
                        &cancel,
                        deadline(),
                    )
                    .await
                    .unwrap();
            }
        }
        worker.abort();
        assert!(matches!(
            emailable,
            crate::integrations::EmailableReport::Available { .. }
        ));
        assert!(!projects.contains_key(&old));
        assert!(projects.contains_key(&current));
    }
}
