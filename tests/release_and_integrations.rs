use chrono::TimeZone;
use std::ffi::OsString;
use std::fs;
use std::io::{Read, Write};
use std::net::TcpListener;
use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::{Arc, Mutex};
use std::time::Duration;
use tempfile::tempdir;
use tokio::time::Instant;
use tokio_util::sync::CancellationToken;
use url::Url;
use v8_ci::ci_context::{CiContext, CiProvider, ProjectIdentity, RefKind};
use v8_ci::config::PublishMode;
use v8_ci::config::{RedactionSet, SecretString};
use v8_ci::domain::StepState;
use v8_ci::integrations::allure::{AllurePublisher, collect_result_files};
use v8_ci::integrations::gitflic::{GitFlicPublisher, validate_release_artifact};
use v8_ci::integrations::telegram::TelegramNotifier;
use v8_ci::integrations::telegram::{bounded_diagnostics_archive, build_diagnostics_archive};
use v8_ci::integrations::telegram::{
    format_duration_ru, format_mib_ru, format_time, render_notification, truncate_caption,
};
use v8_ci::integrations::{
    EmailableReport, EmailableUnavailableReason, NotificationOutcome, NotificationRequest,
    NotificationState, NotificationStep, Notifier, ReleasePublication, ReleasePublisher,
    ReleaseRequest, ReportPublication, ReportPublisher, ReportRequest,
};
use v8_ci::metrics::{MetricsDocument, PersistedStepMetric};
use v8_ci::run_store::{ArtifactMetadata, TestStatistics};
use v8_ci::runner::AssignedCredentials;
use v8_ci::steps::exec::ExecStep;
use v8_ci::steps::make_cf::{
    CfBuilder, CfStrategy, MakeCfStep, ProjectMatrix, deterministic_release_archive,
    release_archive_name,
};

fn archive_context(kind: RefKind, name: &str) -> CiContext {
    CiContext {
        provider: CiProvider::Gitflic,
        project: ProjectIdentity::new("https://gitflic.ru", "company", "sppr").unwrap(),
        pipeline_id: "42".into(),
        pipeline_number: None,
        logical_job_name: None,
        commit_sha: "0123456789abcdef".into(),
        ref_name: name.into(),
        ref_kind: kind,
        source: None,
        actor: None,
        pipeline_url: None,
    }
}

fn notification_fixture(state: StepState) -> NotificationState {
    let mut context = archive_context(RefKind::Branch, "develop");
    context.pipeline_number = Some("412".into());
    context.actor = Some("karataev-oa".into());
    context.source = Some("push".into());
    NotificationState {
        title: "СППР CI".into(),
        locale: "ru-RU".into(),
        timezone: "Europe/Moscow".into(),
        context: Some(context),
        started_unix_ms: chrono::Utc
            .with_ymd_and_hms(2026, 8, 29, 11, 37, 0)
            .unwrap()
            .timestamp_millis() as u128,
        duration_ms: 24 * 60 * 1000 + 11 * 1000,
        steps: vec![
            NotificationStep {
                id: "v8.prepare".into(),
                state: StepState::Succeeded,
                duration_ms: 12 * 60 * 1000 + 41 * 1000,
                statistics: None,
            },
            NotificationStep {
                id: "v8.test.yaxunit".into(),
                statistics: match state {
                    StepState::Succeeded => Some(TestStatistics {
                        total: 144,
                        passed: 140,
                        failed: 0,
                        skipped: 4,
                        errors: 0,
                    }),
                    StepState::TestFailed => Some(TestStatistics {
                        total: 144,
                        passed: 138,
                        failed: 0,
                        skipped: 4,
                        errors: 2,
                    }),
                    _ => None,
                },
                state,
                duration_ms: 2 * 60 * 1000 + 18 * 1000,
            },
            NotificationStep {
                id: "report.publish".into(),
                state: StepState::Succeeded,
                duration_ms: 0,
                statistics: None,
            },
            NotificationStep {
                id: "v8.make.cf".into(),
                state: StepState::Succeeded,
                duration_ms: 5 * 60 * 1000 + 28 * 1000,
                statistics: None,
            },
        ],
        archive: Some(v8_ci::steps::make_cf::ReleaseArchive {
            metadata: ArtifactMetadata {
                relative_path: "results/sppr-snapshot.cf.zip".into(),
                size: 83_466_240,
                sha256: "a".repeat(64),
            },
            display_name: "sppr-snapshot.cf.zip".into(),
        }),
    }
}

#[test]
fn russian_notification_matches_success_template_and_archive_name() {
    assert_eq!(
        render_notification(&notification_fixture(StepState::Succeeded)),
        include_str!("fixtures/telegram/success-ru.txt")
    );
}

#[test]
fn test_failure_is_warning_but_infrastructure_is_error() {
    assert_eq!(
        render_notification(&notification_fixture(StepState::TestFailed)),
        include_str!("fixtures/telegram/test-failure-ru.txt")
    );
    assert_eq!(
        render_notification(&notification_fixture(StepState::InfraFailed)),
        include_str!("fixtures/telegram/infra-failure-ru.txt")
    );
}

#[test]
fn locale_timezone_duration_and_size_boundaries_are_stable() {
    assert_eq!(
        format_duration_ru(Duration::from_secs(3661)),
        "1 ч 1 мин 1 сек"
    );
    assert_eq!(format_mib_ru(83_466_240), "79,6 МБ");
    assert_eq!(
        format_time(
            chrono::Utc
                .with_ymd_and_hms(2026, 8, 29, 11, 37, 0)
                .unwrap(),
            "Europe/Moscow",
            "ru-RU"
        ),
        "29.08.26 в 14:37"
    );
}

#[test]
fn telegram_caption_truncation_preserves_mandatory_result_tail() {
    let caption = truncate_caption(
        &format!("{}\nРезультат: инфраструктурная ошибка", "я".repeat(2_000)),
        1024,
    );
    assert_eq!(caption.chars().count(), 1024);
    assert!(caption.ends_with("Результат: инфраструктурная ошибка"));
}

#[test]
fn archive_name_matches_branch_and_tag_contract() {
    assert_eq!(
        release_archive_name("sppr", &archive_context(RefKind::Branch, "develop")).unwrap(),
        "sppr-snapshot.cf.zip"
    );
    assert_eq!(
        release_archive_name("sppr", &archive_context(RefKind::Tag, "v1.1.1.2")).unwrap(),
        "sppr-v1_1_1_2.cf.zip"
    );
}

#[test]
fn deterministic_zip_is_byte_identical_and_contains_one_cf() {
    let first = deterministic_release_archive(b"same cf").unwrap();
    let second = deterministic_release_archive(b"same cf").unwrap();
    assert_eq!(first, second);
    let mut archive = zip::ZipArchive::new(std::io::Cursor::new(first)).unwrap();
    assert_eq!(archive.len(), 1);
    assert_eq!(archive.by_index(0).unwrap().name(), "release.cf");
}

#[test]
fn exec_accepts_only_a_canonical_regular_executable_inside_project() {
    let project = tempdir().expect("project");
    let executable = project.path().join("tools/check.exe");
    fs::create_dir_all(executable.parent().expect("parent")).expect("tools");
    fs::write(&executable, []).expect("executable");
    assert_eq!(
        ExecStep::confined_executable(project.path(), &executable).expect("confined"),
        executable.canonicalize().expect("canonical")
    );
    let outside = tempdir().expect("outside");
    let escaped = outside.path().join("escape.exe");
    fs::write(&escaped, []).expect("outside executable");
    assert!(ExecStep::confined_executable(project.path(), &escaped).is_err());
}

#[test]
fn cf_matrix_rejects_unsupported_pairs_before_building_commands() {
    assert_eq!(
        ProjectMatrix::designer(CfBuilder::Designer)
            .strategy()
            .expect("matrix"),
        CfStrategy::RunnerMake
    );
    for matrix in [
        ProjectMatrix::designer(CfBuilder::Ibcmd),
        ProjectMatrix::edt(CfBuilder::Ibcmd),
    ] {
        assert_eq!(
            matrix.strategy().expect("matrix"),
            CfStrategy::RunnerBuildThenIbcmd
        );
    }
    assert!(ProjectMatrix::edt(CfBuilder::Designer).strategy().is_err());
}

#[test]
fn ibcmd_save_argv_is_exact_and_uses_absolute_cf_path() {
    let root = tempdir().expect("run root");
    let artifact = root.path().join("staging/release.cf");
    fs::create_dir_all(artifact.parent().expect("parent")).expect("staging");
    fs::write(&artifact, []).expect("artifact");
    let artifact = artifact.canonicalize().expect("canonical");
    let data = root.path().join("ibcmd-data");
    let database = root.path().join("infobase");
    let credentials = AssignedCredentials {
        user: "Admin".to_owned(),
        password: Some("secret".to_owned()),
    };
    assert_eq!(
        MakeCfStep::ibcmd_save_argv(&artifact, &data, &database, Some(&credentials)).expect("argv"),
        [
            OsString::from("infobase"),
            OsString::from("config"),
            OsString::from("save"),
            OsString::from(format!("--data={}", data.display())),
            OsString::from(format!("--db-path={}", database.display())),
            OsString::from("--user"),
            OsString::from("Admin"),
            OsString::from("--password"),
            OsString::from("secret"),
            artifact.as_os_str().to_owned(),
        ]
    );
}

#[test]
fn ibcmd_save_accepts_an_absolute_posix_container_path_on_every_host() {
    let artifact = std::path::Path::new("/v8-ci-run/staging/cf/release.cf");
    let data = std::path::Path::new("/v8-ci-run/staging/cf/ibcmd-data");
    let database = std::path::Path::new("/v8-ci-run/steps/v8-make-cf/infobase");
    assert_eq!(
        MakeCfStep::ibcmd_save_argv(artifact, data, database, None)
            .expect("container artifact path"),
        [
            OsString::from("infobase"),
            OsString::from("config"),
            OsString::from("save"),
            OsString::from("--data=/v8-ci-run/staging/cf/ibcmd-data"),
            OsString::from("--db-path=/v8-ci-run/steps/v8-make-cf/infobase"),
            artifact.as_os_str().to_owned(),
        ]
    );
}

#[test]
fn report_merges_safe_partial_results_and_rejects_duplicates() {
    let root = tempdir().expect("results");
    let yax = root.path().join("yaxunit.json");
    let va = root.path().join("vanessa.xml");
    let attachment = root.path().join("screenshot.png");
    fs::write(&yax, b"{}").expect("yax");
    fs::write(&va, b"<testsuite/>").expect("va");
    fs::write(&attachment, b"png").expect("attachment");
    assert_eq!(
        collect_result_files(root.path(), &[yax.clone(), va.clone(), attachment.clone()])
            .expect("safe files"),
        vec![
            yax.canonicalize().expect("canonical yax"),
            va.canonicalize().expect("canonical va"),
            attachment.canonicalize().expect("canonical attachment"),
        ]
    );

    let duplicate = root.path().join("nested/yaxunit.json");
    fs::create_dir_all(duplicate.parent().expect("parent")).expect("nested");
    fs::write(&duplicate, b"{}").expect("duplicate");
    assert!(
        collect_result_files(root.path(), &[root.path().join("yaxunit.json"), duplicate]).is_err()
    );
}

#[test]
fn report_rejects_result_traversal_before_publication() {
    let root = tempdir().expect("results");
    let outside = tempdir().expect("outside");
    let escaped = outside.path().join("results.json");
    fs::write(&escaped, b"{}").expect("escaped");
    assert!(collect_result_files(root.path(), &[escaped]).is_err());
}

#[test]
fn emailable_report_serialization_never_contains_html_bytes() {
    let publication = ReportPublication::Published {
        project_id: "project".into(),
        report_url: "https://reports.invalid/1".into(),
        files: vec!["result.json".into()],
        emailable: EmailableReport::Available {
            bytes: b"<html>private</html>".to_vec(),
            artifact: Some("results/publications/report.publish/report.html".into()),
        },
    };
    let json = serde_json::to_string(&publication).expect("publication JSON");
    assert!(json.contains("results/publications/report.publish/report.html"));
    assert!(!json.contains("private"));

    let unavailable = ReportPublication::Published {
        project_id: "project".into(),
        report_url: "https://reports.invalid/1".into(),
        files: vec![],
        emailable: EmailableReport::Unavailable {
            reason: EmailableUnavailableReason::ContentType,
        },
    };
    assert!(
        serde_json::to_string(&unavailable)
            .expect("unavailable JSON")
            .contains("content-type")
    );
}

#[tokio::test]
async fn concurrent_allure_publishers_hold_one_lock_for_the_whole_sequence() {
    let (endpoint, trace, server) = recording_server(12);
    let workspace = tempdir().expect("workspace");
    let result = workspace.path().join("yaxunit.json");
    fs::write(&result, b"{}").expect("result");
    let publisher = Arc::new(
        AllurePublisher::for_local_test(
            endpoint,
            "same-project".into(),
            workspace.path().join("locks"),
            Duration::from_secs(1),
            Duration::from_secs(3),
        )
        .expect("publisher"),
    );
    let request = ReportRequest {
        results_root: workspace.path().to_path_buf(),
        results: vec![result],
    };
    let first = publisher.publish(
        request.clone(),
        PublishMode::Live,
        CancellationToken::new(),
        Instant::now() + Duration::from_secs(5),
    );
    let second = publisher.publish(
        request,
        PublishMode::Live,
        CancellationToken::new(),
        Instant::now() + Duration::from_secs(5),
    );
    let (first, second) = tokio::join!(first, second);
    assert!(first.is_ok() && second.is_ok());
    server.join().expect("server");
    let trace = trace.lock().expect("trace");
    let operations = trace
        .iter()
        .map(|request| {
            let mut parts = request
                .lines()
                .next()
                .expect("request line")
                .split_whitespace();
            let method = parts.next().expect("method");
            let path = parts.next().expect("path").split('?').next().unwrap();
            format!("{method} {path}")
        })
        .collect::<Vec<_>>();
    assert_eq!(
        operations,
        [
            "GET /allure-docker-service/projects",
            "POST /allure-docker-service/projects",
            "GET /allure-docker-service/clean-results",
            "POST /allure-docker-service/send-results",
            "GET /allure-docker-service/generate-report",
            "GET /allure-docker-service/emailable-report/export",
            "GET /allure-docker-service/projects",
            "POST /allure-docker-service/projects",
            "GET /allure-docker-service/clean-results",
            "POST /allure-docker-service/send-results",
            "GET /allure-docker-service/generate-report",
            "GET /allure-docker-service/emailable-report/export",
        ]
    );
    for request in trace
        .iter()
        .filter(|request| request.starts_with("POST /allure-docker-service/send-results"))
    {
        assert!(
            request
                .to_ascii_lowercase()
                .contains("content-type: multipart/form-data")
        );
        assert!(request.contains("name=\"files[]\""));
        assert!(request.contains("filename=\"yaxunit.json\""));
    }
}

#[tokio::test]
async fn allure_captures_emailable_html_before_publication_returns() {
    let (endpoint, _, server) = recording_server_with_emailable(
        6,
        "200 OK",
        "text/html; charset=utf-8",
        b"<html>exact report</html>".to_vec(),
        None,
    );
    let workspace = tempdir().expect("workspace");
    let result = workspace.path().join("result.json");
    fs::write(&result, b"{}").expect("result");
    let publisher = AllurePublisher::for_local_test(
        endpoint,
        "project".into(),
        workspace.path().join("locks"),
        Duration::from_secs(1),
        Duration::from_secs(1),
    )
    .expect("publisher");
    let publication = publisher
        .publish(
            ReportRequest {
                results_root: workspace.path().to_path_buf(),
                results: vec![result],
            },
            PublishMode::Live,
            CancellationToken::new(),
            Instant::now() + Duration::from_secs(3),
        )
        .await
        .expect("publication");
    server.join().expect("server");
    let ReportPublication::Published { emailable, .. } = publication else {
        panic!("published outcome")
    };
    assert_eq!(
        emailable,
        EmailableReport::Available {
            bytes: b"<html>exact report</html>".to_vec(),
            artifact: None,
        }
    );
}

#[tokio::test]
async fn allure_keeps_publication_when_emailable_html_is_invalid() {
    for (status, content_type, body, length, reason) in [
        (
            "503 Service Unavailable",
            "text/html",
            b"busy".to_vec(),
            None,
            EmailableUnavailableReason::HttpStatus,
        ),
        (
            "200 OK",
            "application/json",
            b"{}".to_vec(),
            None,
            EmailableUnavailableReason::ContentType,
        ),
        (
            "200 OK",
            "text/html",
            Vec::new(),
            None,
            EmailableUnavailableReason::Empty,
        ),
        (
            "200 OK",
            "text/html",
            Vec::new(),
            Some(10 * 1024 * 1024 + 1),
            EmailableUnavailableReason::Oversized,
        ),
    ] {
        let (endpoint, _, server) =
            recording_server_with_emailable(6, status, content_type, body, length);
        let workspace = tempdir().expect("workspace");
        let result = workspace.path().join("result.json");
        fs::write(&result, b"{}").expect("result");
        let publisher = AllurePublisher::for_local_test(
            endpoint,
            "project".into(),
            workspace.path().join("locks"),
            Duration::from_secs(1),
            Duration::from_secs(1),
        )
        .expect("publisher");
        let publication = publisher
            .publish(
                ReportRequest {
                    results_root: workspace.path().to_path_buf(),
                    results: vec![result],
                },
                PublishMode::Live,
                CancellationToken::new(),
                Instant::now() + Duration::from_secs(3),
            )
            .await
            .expect("report remains published");
        server.join().expect("server");
        let ReportPublication::Published { emailable, .. } = publication else {
            panic!("published outcome")
        };
        assert_eq!(emailable, EmailableReport::Unavailable { reason });
    }
}

#[tokio::test]
async fn report_disabled_and_dry_run_do_not_need_a_server_and_dry_run_persists_evidence() {
    let workspace = tempdir().expect("workspace");
    let result = workspace.path().join("vanessa.xml");
    fs::write(&result, b"<testsuite/>").expect("result");
    let publisher = AllurePublisher::for_local_test(
        Url::parse("http://127.0.0.1:9/").unwrap(),
        "project".into(),
        workspace.path().join("locks"),
        Duration::from_millis(10),
        Duration::from_secs(1),
    )
    .expect("publisher");
    let request = ReportRequest {
        results_root: workspace.path().to_path_buf(),
        results: vec![result],
    };
    assert_eq!(
        publisher
            .publish(
                request.clone(),
                PublishMode::Disabled,
                CancellationToken::new(),
                Instant::now() + Duration::from_secs(1)
            )
            .await
            .expect("disabled"),
        ReportPublication::Disabled
    );
    let outcome = publisher
        .publish(
            request,
            PublishMode::DryRun,
            CancellationToken::new(),
            Instant::now() + Duration::from_secs(1),
        )
        .await
        .expect("dry run");
    let ReportPublication::DryRun { evidence } = outcome else {
        panic!("dry-run outcome")
    };
    assert!(
        !workspace.path().join("evidence").exists(),
        "adapter must return evidence bytes without touching a final path"
    );
    let evidence = String::from_utf8(evidence.bytes).expect("evidence");
    assert!(evidence.contains("allure-report") && !evidence.contains("token"));
}

fn recording_server(
    requests: usize,
) -> (Url, Arc<Mutex<Vec<String>>>, std::thread::JoinHandle<()>) {
    recording_server_with_emailable(
        requests,
        "200 OK",
        "text/html",
        b"<html>report</html>".to_vec(),
        None,
    )
}

fn recording_server_with_emailable(
    requests: usize,
    emailable_status: &'static str,
    emailable_content_type: &'static str,
    emailable_body: Vec<u8>,
    emailable_content_length: Option<usize>,
) -> (Url, Arc<Mutex<Vec<String>>>, std::thread::JoinHandle<()>) {
    let listener = TcpListener::bind("127.0.0.1:0").expect("listener");
    let endpoint = Url::parse(&format!("http://{}/", listener.local_addr().unwrap())).unwrap();
    let trace = Arc::new(Mutex::new(Vec::new()));
    let server_trace = Arc::clone(&trace);
    let server = std::thread::spawn(move || {
        for _ in 0..requests {
            let (mut stream, _) = listener.accept().expect("accept");
            let bytes = read_http_request(&mut stream);
            let request = String::from_utf8_lossy(&bytes);
            let (status, content_type, body): (&str, &str, &[u8]) = if request
                .starts_with("GET /allure-docker-service/projects")
            {
                (
                    "200 OK",
                    "application/json",
                    b"{\"data\":{\"projects\":{}}}",
                )
            } else if request.starts_with("GET /allure-docker-service/generate-report") {
                (
                    "200 OK",
                    "application/json",
                    b"{\"data\":{\"report_url\":\"https://reports.invalid/1\"}}",
                )
            } else if request.starts_with("GET /allure-docker-service/emailable-report/export") {
                (emailable_status, emailable_content_type, &emailable_body)
            } else {
                ("200 OK", "application/json", b"{}")
            };
            let content_length =
                if request.starts_with("GET /allure-docker-service/emailable-report/export") {
                    emailable_content_length.unwrap_or(body.len())
                } else {
                    body.len()
                };
            server_trace.lock().unwrap().push(request.into_owned());
            write!(
                stream,
                "HTTP/1.1 {status}\r\nContent-Type: {content_type}\r\nContent-Length: {content_length}\r\nConnection: close\r\n\r\n"
            )
            .unwrap();
            stream.write_all(body).unwrap();
        }
    });
    (endpoint, trace, server)
}

fn read_http_request(stream: &mut std::net::TcpStream) -> Vec<u8> {
    let mut bytes = Vec::new();
    let mut buffer = [0_u8; 4096];
    let mut expected = None;
    loop {
        let read = stream.read(&mut buffer).expect("read");
        if read == 0 {
            break;
        }
        bytes.extend_from_slice(&buffer[..read]);
        if expected.is_none()
            && let Some(header_end) = bytes.windows(4).position(|window| window == b"\r\n\r\n")
        {
            let headers = String::from_utf8_lossy(&bytes[..header_end]);
            let content_length = headers
                .lines()
                .find_map(|line| {
                    line.to_ascii_lowercase()
                        .strip_prefix("content-length:")
                        .map(str::trim)
                        .and_then(|value| value.parse::<usize>().ok())
                })
                .unwrap_or(0);
            expected = Some(header_end + 4 + content_length);
        }
        if expected.is_some_and(|length| bytes.len() >= length) {
            break;
        }
    }
    bytes
}

#[test]
fn release_artifact_requires_confined_path_name_size_and_hash() {
    let root = tempdir().expect("run");
    let artifact = root.path().join("results/release.cf");
    fs::create_dir_all(artifact.parent().unwrap()).unwrap();
    fs::write(&artifact, b"release").unwrap();
    let metadata = ArtifactMetadata {
        relative_path: "results/release.cf".into(),
        size: 7,
        sha256: "a4d451ec23463726f72c43d64c710968f6b602cd653b4de8adee1b556240a829".into(),
    };
    assert!(validate_release_artifact(root.path(), &artifact, &metadata).is_ok());
    let mut wrong = metadata.clone();
    wrong.size = 8;
    assert!(validate_release_artifact(root.path(), &artifact, &wrong).is_err());
    let outside = tempdir().unwrap().path().join("release.cf");
    assert!(validate_release_artifact(root.path(), &outside, &metadata).is_err());
}

#[tokio::test]
async fn gitflic_branch_release_uses_official_api_and_reconciles_exact_attachment() {
    let workspace = tempdir().expect("run");
    let artifact_path = workspace.path().join("results/sppr-snapshot.cf.zip");
    fs::create_dir_all(artifact_path.parent().unwrap()).unwrap();
    fs::write(&artifact_path, b"release").unwrap();
    let artifact = ArtifactMetadata {
        relative_path: "results/sppr-snapshot.cf.zip".into(),
        size: 7,
        sha256: "a4d451ec23463726f72c43d64c710968f6b602cd653b4de8adee1b556240a829".into(),
    };
    let (endpoint, trace, server) = scripted_status_server(vec![
        (
            "400 Bad Request",
            br#"{"status":400,"detail":"java.lang.IllegalArgumentException.detail"}"#.to_vec(),
        ),
        (
            "200 OK",
            b"{\"_embedded\":{\"tagList\":[]},\"page\":{\"size\":100,\"totalElements\":0,\"totalPages\":0,\"number\":0}}".to_vec(),
        ),
        (
            "200 OK",
            b"{\"name\":\"snapshot-0123456789ab\",\"commitId\":\"0123456789abcdef\"}".to_vec(),
        ),
        (
            "200 OK",
            b"{\"_embedded\":{\"releaseTagModelList\":[]},\"page\":{\"size\":100,\"totalElements\":0,\"totalPages\":0,\"number\":0}}".to_vec(),
        ),
        (
            "200 OK",
            b"{\"id\":\"r1\",\"tagName\":\"snapshot-0123456789ab\",\"commitId\":\"0123456789abcdef\",\"preRelease\":true,\"attachmentFiles\":null}".to_vec(),
        ),
        (
            "200 OK",
            format!(
                "{{\"id\":\"r1\",\"tagName\":\"snapshot-0123456789ab\",\"commitId\":\"0123456789abcdef\",\"preRelease\":true,\"attachmentFiles\":[{{\"name\":\"sppr-snapshot.cf.zip\",\"uuid\":\"a1\",\"size\":7,\"hashSha256\":\"{}\"}}]}}",
                artifact.sha256
            ).into_bytes(),
        ),
    ]);
    let publisher = GitFlicPublisher::for_local_test(
        endpoint,
        "group/project".into(),
        "secret-token".into(),
        Duration::from_secs(1),
    )
    .unwrap();
    let request = ReleaseRequest {
        archive: v8_ci::steps::make_cf::ReleaseArchive {
            metadata: artifact,
            display_name: "sppr-snapshot.cf.zip".into(),
        },
        context: archive_context(RefKind::Branch, "develop"),
        title: "SPPR snapshot".into(),
        bytes: fs::read(&artifact_path).unwrap(),
    };
    let publication = publisher
        .publish(
            request.clone(),
            PublishMode::Live,
            CancellationToken::new(),
            Instant::now() + Duration::from_secs(3),
        )
        .await
        .unwrap();
    assert_eq!(
        publication,
        ReleasePublication::Published {
            release_id: "r1".into(),
            uploaded: true,
            retention: Default::default(),
        }
    );
    server.join().unwrap();
    let trace = trace.lock().unwrap();
    assert_eq!(trace.len(), 6);
    assert!(trace[0].starts_with("GET /project/group/project/tag/snapshot-0123456789ab "));
    assert!(trace[1].starts_with("GET /project/group/project/tag?size=100&page=0 "));
    assert!(trace[2].starts_with("POST /project/group/project/tag/create "));
    assert!(trace[3].starts_with("GET /project/group/project/release?size=100&page=0 "));
    assert!(trace[4].starts_with("POST /project/group/project/release "));
    assert!(trace[5].starts_with("POST /project/group/project/release/r1/file "));
    assert!(trace[5].contains("name=\"files\""));
    assert!(trace[5].contains("filename=\"sppr-snapshot.cf.zip\""));
    assert!(trace.iter().all(|request| {
        request
            .to_ascii_lowercase()
            .contains("authorization: token secret-token")
    }));
    assert!(
        trace[2]
            .to_ascii_lowercase()
            .contains("content-type: application/json")
    );
    assert!(
        trace[4]
            .to_ascii_lowercase()
            .contains("content-type: application/json")
    );
}

#[tokio::test]
async fn gitflic_upload_disconnect_reconciles_tag_release_and_attachment_identity() {
    let workspace = tempdir().expect("run");
    let artifact_path = workspace.path().join("results/sppr-v1_1_1_2.cf.zip");
    fs::create_dir_all(artifact_path.parent().unwrap()).unwrap();
    fs::write(&artifact_path, b"release").unwrap();
    let artifact = ArtifactMetadata {
        relative_path: "results/sppr-v1_1_1_2.cf.zip".into(),
        size: 7,
        sha256: "a4d451ec23463726f72c43d64c710968f6b602cd653b4de8adee1b556240a829".into(),
    };
    let release_without_file = b"{\"id\":\"r1\",\"tagName\":\"v1.1.1.2\",\"commitId\":\"0123456789abcdef\",\"preRelease\":false,\"attachmentFiles\":[]}".to_vec();
    let release_with_file = format!(
        "[{{\"id\":\"r1\",\"tagName\":\"v1.1.1.2\",\"commitId\":\"0123456789abcdef\",\"preRelease\":false,\"attachmentFiles\":[{{\"name\":\"sppr-v1_1_1_2.cf.zip\",\"size\":7,\"hashSha256\":\"{}\"}}]}}]",
        artifact.sha256
    ).into_bytes();
    let (endpoint, trace, server) = scripted_unreliable_status_server(vec![
        Some((
            "200 OK",
            b"{\"name\":\"v1.1.1.2\",\"commitId\":\"0123456789abcdef\"}".to_vec(),
        )),
        Some((
            "200 OK",
            format!("[{}]", String::from_utf8_lossy(&release_without_file)).into_bytes(),
        )),
        None,
        Some(("200 OK", release_with_file)),
    ]);
    let publisher = GitFlicPublisher::for_local_test(
        endpoint,
        "group/project".into(),
        "secret-token".into(),
        Duration::from_secs(1),
    )
    .unwrap();
    let publication = publisher
        .publish(
            ReleaseRequest {
                archive: v8_ci::steps::make_cf::ReleaseArchive {
                    metadata: artifact,
                    display_name: "sppr-v1_1_1_2.cf.zip".into(),
                },
                context: archive_context(RefKind::Tag, "v1.1.1.2"),
                title: "v1.1.1.2".into(),
                bytes: fs::read(&artifact_path).unwrap(),
            },
            PublishMode::Live,
            CancellationToken::new(),
            Instant::now() + Duration::from_secs(3),
        )
        .await
        .unwrap();
    assert_eq!(
        publication,
        ReleasePublication::Published {
            release_id: "r1".into(),
            uploaded: false,
            retention: Default::default()
        }
    );
    server.join().unwrap();
    let trace = trace.lock().unwrap();
    assert_eq!(trace.len(), 4, "the ambiguous upload must not be retried");
    assert!(trace[2].starts_with("POST /project/group/project/release/r1/file "));
    assert!(trace[3].starts_with("GET /project/group/project/release?size=100&page=0 "));
}

#[tokio::test]
async fn gitflic_upload_deadline_uses_a_separate_reconciliation_budget() {
    let hash = "a4d451ec23463726f72c43d64c710968f6b602cd653b4de8adee1b556240a829";
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    let endpoint = Url::parse(&format!("http://{}/", listener.local_addr().unwrap())).unwrap();
    let server = std::thread::spawn(move || {
        let responses = [
            b"{\"name\":\"v1.1.1.2\",\"commitId\":\"0123456789abcdef\"}".to_vec(),
            b"[{\"id\":\"r1\",\"tagName\":\"v1.1.1.2\",\"commitId\":\"0123456789abcdef\",\"preRelease\":false,\"attachmentFiles\":[]}]".to_vec(),
        ];
        for body in responses {
            let (mut stream, _) = listener.accept().unwrap();
            read_http_request(&mut stream);
            write!(stream, "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n", body.len()).unwrap();
            stream.write_all(&body).unwrap();
        }
        let (mut upload, _) = listener.accept().unwrap();
        read_http_request(&mut upload);
        std::thread::sleep(Duration::from_millis(100));
        drop(upload);
        let body = format!(
            "[{{\"id\":\"r1\",\"tagName\":\"v1.1.1.2\",\"commitId\":\"0123456789abcdef\",\"preRelease\":false,\"attachmentFiles\":[{{\"name\":\"sppr-v1_1_1_2.cf.zip\",\"size\":7,\"hashSha256\":\"{hash}\"}}]}}]"
        );
        let (mut reconcile, _) = listener.accept().unwrap();
        read_http_request(&mut reconcile);
        write!(reconcile, "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n", body.len()).unwrap();
        reconcile.write_all(body.as_bytes()).unwrap();
    });
    let publisher = GitFlicPublisher::for_local_test(
        endpoint,
        "group/project".into(),
        "token".into(),
        Duration::from_secs(1),
    )
    .unwrap();

    let publication = publisher
        .publish(
            ReleaseRequest {
                archive: v8_ci::steps::make_cf::ReleaseArchive {
                    metadata: ArtifactMetadata {
                        relative_path: "results/sppr-v1_1_1_2.cf.zip".into(),
                        size: 7,
                        sha256: hash.into(),
                    },
                    display_name: "sppr-v1_1_1_2.cf.zip".into(),
                },
                context: archive_context(RefKind::Tag, "v1.1.1.2"),
                title: "v1.1.1.2".into(),
                bytes: b"release".to_vec(),
            },
            PublishMode::Live,
            CancellationToken::new(),
            Instant::now() + Duration::from_millis(50),
        )
        .await
        .unwrap();

    assert!(matches!(
        publication,
        ReleasePublication::Published {
            uploaded: false,
            ..
        }
    ));
    server.join().unwrap();
}

#[tokio::test]
async fn gitflic_tag_creation_deadline_reconciles_and_stops_as_ambiguous() {
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    let endpoint = Url::parse(&format!("http://{}/", listener.local_addr().unwrap())).unwrap();
    let server = std::thread::spawn(move || {
        let (mut initial, _) = listener.accept().unwrap();
        read_http_request(&mut initial);
        write!(
            initial,
            "HTTP/1.1 404 Not Found\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{{}}"
        )
        .unwrap();
        let (mut create, _) = listener.accept().unwrap();
        read_http_request(&mut create);
        std::thread::sleep(Duration::from_millis(100));
        drop(create);
        let body = b"{\"name\":\"v1.1.1.2\",\"commitId\":\"0123456789abcdef\"}";
        let (mut reconcile, _) = listener.accept().unwrap();
        read_http_request(&mut reconcile);
        write!(reconcile, "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n", body.len()).unwrap();
        reconcile.write_all(body).unwrap();
    });
    let publisher = GitFlicPublisher::for_local_test(
        endpoint,
        "group/project".into(),
        "token".into(),
        Duration::from_secs(1),
    )
    .unwrap();
    let hash = "a4d451ec23463726f72c43d64c710968f6b602cd653b4de8adee1b556240a829";

    let publication = publisher
        .publish(
            ReleaseRequest {
                archive: v8_ci::steps::make_cf::ReleaseArchive {
                    metadata: ArtifactMetadata {
                        relative_path: "results/sppr-v1_1_1_2.cf.zip".into(),
                        size: 7,
                        sha256: hash.into(),
                    },
                    display_name: "sppr-v1_1_1_2.cf.zip".into(),
                },
                context: archive_context(RefKind::Tag, "v1.1.1.2"),
                title: "v1.1.1.2".into(),
                bytes: b"release".to_vec(),
            },
            PublishMode::Live,
            CancellationToken::new(),
            Instant::now() + Duration::from_millis(50),
        )
        .await
        .unwrap();

    assert_eq!(
        publication,
        ReleasePublication::Ambiguous {
            operation: "create-tag".into()
        }
    );
    server.join().unwrap();
}

#[tokio::test]
async fn gitflic_release_creation_deadline_reconciles_and_stops_as_ambiguous() {
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    let endpoint = Url::parse(&format!("http://{}/", listener.local_addr().unwrap())).unwrap();
    let server = std::thread::spawn(move || {
        for body in [
            b"{\"name\":\"v1.1.1.2\",\"commitId\":\"0123456789abcdef\"}".as_slice(),
            b"[]".as_slice(),
        ] {
            let (mut stream, _) = listener.accept().unwrap();
            read_http_request(&mut stream);
            write!(stream, "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n", body.len()).unwrap();
            stream.write_all(body).unwrap();
        }
        let (mut create, _) = listener.accept().unwrap();
        read_http_request(&mut create);
        std::thread::sleep(Duration::from_millis(100));
        drop(create);
        let body = b"[{\"id\":\"r1\",\"tagName\":\"v1.1.1.2\",\"commitId\":\"0123456789abcdef\",\"preRelease\":false,\"attachmentFiles\":[]}]";
        let (mut reconcile, _) = listener.accept().unwrap();
        read_http_request(&mut reconcile);
        write!(reconcile, "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n", body.len()).unwrap();
        reconcile.write_all(body).unwrap();
    });
    let publisher = GitFlicPublisher::for_local_test(
        endpoint,
        "group/project".into(),
        "token".into(),
        Duration::from_secs(1),
    )
    .unwrap();
    let publication = publisher
        .publish(
            ReleaseRequest {
                archive: v8_ci::steps::make_cf::ReleaseArchive {
                    metadata: ArtifactMetadata {
                        relative_path: "results/sppr-v1_1_1_2.cf.zip".into(),
                        size: 7,
                        sha256: "a4d451ec23463726f72c43d64c710968f6b602cd653b4de8adee1b556240a829"
                            .into(),
                    },
                    display_name: "sppr-v1_1_1_2.cf.zip".into(),
                },
                context: archive_context(RefKind::Tag, "v1.1.1.2"),
                title: "v1.1.1.2".into(),
                bytes: b"release".to_vec(),
            },
            PublishMode::Live,
            CancellationToken::new(),
            Instant::now() + Duration::from_millis(50),
        )
        .await
        .unwrap();
    assert_eq!(
        publication,
        ReleasePublication::Ambiguous {
            operation: "create-release".into()
        }
    );
    server.join().unwrap();
}

#[tokio::test]
async fn gitflic_reconciliation_follows_bounded_release_pagination() {
    let hash = "a4d451ec23463726f72c43d64c710968f6b602cd653b4de8adee1b556240a829";
    let release = format!(
        "{{\"id\":\"r-old\",\"tagName\":\"v1.1.1.2\",\"commitId\":\"0123456789abcdef\",\"preRelease\":false,\"attachmentFiles\":[{{\"name\":\"sppr-v1_1_1_2.cf.zip\",\"size\":7,\"hashSha256\":\"{hash}\"}}]}}"
    );
    let (endpoint, trace, server) = scripted_status_server(vec![
        (
            "200 OK",
            b"{\"name\":\"v1.1.1.2\",\"commitId\":\"0123456789abcdef\"}".to_vec(),
        ),
        (
            "200 OK",
            b"{\"_embedded\":{\"releaseTagModelList\":[]},\"page\":{\"totalPages\":2}}".to_vec(),
        ),
        (
            "200 OK",
            format!("{{\"_embedded\":{{\"releaseTagModelList\":[{release}]}},\"page\":{{\"totalPages\":2}}}}")
                .into_bytes(),
        ),
    ]);
    let publisher = GitFlicPublisher::for_local_test(
        endpoint,
        "group/project".into(),
        "token".into(),
        Duration::from_secs(1),
    )
    .unwrap();

    let publication = publisher
        .publish(
            ReleaseRequest {
                archive: v8_ci::steps::make_cf::ReleaseArchive {
                    metadata: ArtifactMetadata {
                        relative_path: "results/sppr-v1_1_1_2.cf.zip".into(),
                        size: 7,
                        sha256: hash.into(),
                    },
                    display_name: "sppr-v1_1_1_2.cf.zip".into(),
                },
                context: archive_context(RefKind::Tag, "v1.1.1.2"),
                title: "v1.1.1.2".into(),
                bytes: b"release".to_vec(),
            },
            PublishMode::Live,
            CancellationToken::new(),
            Instant::now() + Duration::from_secs(3),
        )
        .await
        .unwrap();

    assert!(matches!(
        publication,
        ReleasePublication::Published {
            release_id,
            uploaded: false,
            ..
        } if release_id == "r-old"
    ));
    server.join().unwrap();
    let trace = trace.lock().unwrap();
    assert!(trace[1].starts_with("GET /project/group/project/release?size=100&page=0 "));
    assert!(trace[2].starts_with("GET /project/group/project/release?size=100&page=1 "));
}

#[tokio::test]
async fn gitflic_snapshot_retention_deletes_release_objects_but_reports_retained_tags() {
    let workspace = tempdir().unwrap();
    let artifact_path = workspace.path().join("sppr-snapshot.cf.zip");
    fs::write(&artifact_path, b"release").unwrap();
    let hash = "a4d451ec23463726f72c43d64c710968f6b602cd653b4de8adee1b556240a829";
    let current = format!(
        "{{\"id\":\"current\",\"tagName\":\"snapshot-0123456789ab\",\"commitId\":\"0123456789abcdef\",\"preRelease\":true,\"attachmentFiles\":[{{\"name\":\"sppr-snapshot.cf.zip\",\"size\":7,\"hashSha256\":\"{hash}\",\"uuid\":\"current-file\"}}]}}"
    );
    let old = |id: &str, created_at: &str| {
        format!(
            "{{\"id\":\"{id}\",\"tagName\":\"snapshot-{id}\",\"commitId\":\"{id}\",\"createdAt\":\"{created_at}\",\"preRelease\":true,\"attachmentFiles\":[{{\"name\":\"old.cf.zip\",\"size\":1,\"hashSha256\":\"{}\",\"uuid\":\"{id}-file\"}}]}}",
            "b".repeat(64)
        )
    };
    let (endpoint, trace, server) = scripted_status_server(vec![
        (
            "200 OK",
            b"{\"name\":\"snapshot-0123456789ab\",\"commitId\":\"0123456789abcdef\"}".to_vec(),
        ),
        (
            "200 OK",
            format!("{{\"_embedded\":{{\"releaseTagModelList\":[{current}]}}}}").into_bytes(),
        ),
        (
            "200 OK",
            format!(
                "{{\"_embedded\":{{\"releaseTagModelList\":[{current},{},{}]}}}}",
                old("222222222222", "2025-08-29T11:00:00Z"),
                old("111111111111", "2026-08-29T11:00:00Z")
            )
            .into_bytes(),
        ),
        ("200 OK", b"{}".to_vec()),
        ("200 OK", b"{}".to_vec()),
    ]);
    let publisher = GitFlicPublisher::for_local_test(
        endpoint,
        "group/project".into(),
        "token".into(),
        Duration::from_secs(1),
    )
    .unwrap()
    .with_snapshot_retention(2);
    let publication = publisher
        .publish(
            ReleaseRequest {
                archive: v8_ci::steps::make_cf::ReleaseArchive {
                    metadata: ArtifactMetadata {
                        relative_path: "sppr-snapshot.cf.zip".into(),
                        size: 7,
                        sha256: hash.into(),
                    },
                    display_name: "sppr-snapshot.cf.zip".into(),
                },
                context: archive_context(RefKind::Branch, "develop"),
                title: "snapshot".into(),
                bytes: fs::read(artifact_path).unwrap(),
            },
            PublishMode::Live,
            CancellationToken::new(),
            Instant::now() + Duration::from_secs(3),
        )
        .await
        .unwrap();
    let ReleasePublication::Published { retention, .. } = publication else {
        panic!("published")
    };
    assert_eq!(retention.deleted_release_objects, 1);
    assert_eq!(retention.deleted_attachments, 1);
    assert_eq!(retention.retained_git_tags, ["snapshot-222222222222"]);
    server.join().unwrap();
    let trace = trace.lock().unwrap();
    assert!(trace[3].starts_with("DELETE /project/group/project/release/222222222222/file "));
    assert!(trace[4].starts_with("DELETE /project/group/project/release/222222222222 "));
    assert!(
        trace
            .iter()
            .all(|request| !request.contains("/tag/") || request.starts_with("GET "))
    );
}

#[tokio::test]
async fn gitflic_rejects_an_existing_tag_at_a_foreign_commit() {
    let hash = "a4d451ec23463726f72c43d64c710968f6b602cd653b4de8adee1b556240a829";
    let (endpoint, trace, server) = scripted_status_server(vec![(
        "200 OK",
        b"{\"name\":\"v1.1.1.2\",\"commitId\":\"ffffffffffffffff\"}".to_vec(),
    )]);
    let publisher = GitFlicPublisher::for_local_test(
        endpoint,
        "group/project".into(),
        "token".into(),
        Duration::from_secs(1),
    )
    .unwrap();
    let result = publisher
        .publish(
            ReleaseRequest {
                archive: v8_ci::steps::make_cf::ReleaseArchive {
                    metadata: ArtifactMetadata {
                        relative_path: "sppr-v1_1_1_2.cf.zip".into(),
                        size: 7,
                        sha256: hash.into(),
                    },
                    display_name: "sppr-v1_1_1_2.cf.zip".into(),
                },
                context: archive_context(RefKind::Tag, "v1.1.1.2"),
                title: "v1.1.1.2".into(),
                bytes: b"release".to_vec(),
            },
            PublishMode::Live,
            CancellationToken::new(),
            Instant::now() + Duration::from_secs(3),
        )
        .await;
    assert!(result.is_err());
    server.join().unwrap();
    assert_eq!(trace.lock().unwrap().len(), 1);
}

fn scripted_status_server(
    responses: Vec<(&'static str, Vec<u8>)>,
) -> (Url, Arc<Mutex<Vec<String>>>, std::thread::JoinHandle<()>) {
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    let endpoint = Url::parse(&format!("http://{}/", listener.local_addr().unwrap())).unwrap();
    let trace = Arc::new(Mutex::new(Vec::new()));
    let server_trace = Arc::clone(&trace);
    let server = std::thread::spawn(move || {
        for (status, body) in responses {
            let (mut stream, _) = listener.accept().unwrap();
            let bytes = read_http_request(&mut stream);
            server_trace
                .lock()
                .unwrap()
                .push(String::from_utf8_lossy(&bytes).into_owned());
            write!(
                stream,
                "HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n",
                body.len()
            )
            .unwrap();
            stream.write_all(&body).unwrap();
        }
    });
    (endpoint, trace, server)
}

fn scripted_unreliable_status_server(
    responses: Vec<Option<(&'static str, Vec<u8>)>>,
) -> (Url, Arc<Mutex<Vec<String>>>, std::thread::JoinHandle<()>) {
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    let endpoint = Url::parse(&format!("http://{}/", listener.local_addr().unwrap())).unwrap();
    let trace = Arc::new(Mutex::new(Vec::new()));
    let server_trace = Arc::clone(&trace);
    let server = std::thread::spawn(move || {
        for response in responses {
            let (mut stream, _) = listener.accept().unwrap();
            let bytes = read_http_request(&mut stream);
            server_trace
                .lock()
                .unwrap()
                .push(String::from_utf8_lossy(&bytes).into_owned());
            if let Some((status, body)) = response {
                write!(stream, "HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n", body.len()).unwrap();
                stream.write_all(&body).unwrap();
            }
        }
    });
    (endpoint, trace, server)
}

fn scripted_server(
    responses: Vec<Option<Vec<u8>>>,
) -> (Url, Arc<Mutex<Vec<String>>>, std::thread::JoinHandle<()>) {
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    let endpoint = Url::parse(&format!("http://{}/", listener.local_addr().unwrap())).unwrap();
    let trace = Arc::new(Mutex::new(Vec::new()));
    let server_trace = Arc::clone(&trace);
    let server = std::thread::spawn(move || {
        for response in responses {
            let (mut stream, _) = listener.accept().unwrap();
            let mut bytes = Vec::new();
            let mut buffer = [0_u8; 4096];
            let mut expected = None;
            loop {
                let read = stream.read(&mut buffer).unwrap();
                if read == 0 {
                    break;
                }
                bytes.extend_from_slice(&buffer[..read]);
                if expected.is_none()
                    && let Some(header_end) =
                        bytes.windows(4).position(|window| window == b"\r\n\r\n")
                {
                    let headers = String::from_utf8_lossy(&bytes[..header_end]);
                    let content_length = headers
                        .lines()
                        .find_map(|line| {
                            line.to_ascii_lowercase()
                                .strip_prefix("content-length:")
                                .and_then(|value| value.trim().parse::<usize>().ok())
                        })
                        .unwrap_or(0);
                    expected = Some(header_end + 4 + content_length);
                }
                if expected.is_some_and(|length| bytes.len() >= length) {
                    break;
                }
            }
            let request = String::from_utf8_lossy(&bytes);
            let trace_entry = if request.starts_with("POST /bottoken/") {
                request.into_owned()
            } else {
                request.lines().next().unwrap().to_owned()
            };
            server_trace.lock().unwrap().push(trace_entry);
            if let Some(body) = response {
                write!(
                    stream,
                    "HTTP/1.1 200 OK\r\nContent-Length: {}\r\nConnection: close\r\n\r\n",
                    body.len()
                )
                .unwrap();
                stream.write_all(&body).unwrap();
            }
        }
    });
    (endpoint, trace, server)
}

#[test]
fn metrics_are_deterministic_and_use_only_persisted_state_and_duration() {
    let metrics = MetricsDocument::from_persisted(vec![
        PersistedStepMetric {
            step_id: "z".into(),
            state: StepState::TestFailed,
            duration_ms: 7,
        },
        PersistedStepMetric {
            step_id: "a".into(),
            state: StepState::Succeeded,
            duration_ms: 3,
        },
    ]);
    assert_eq!(
        metrics.to_json().unwrap(),
        "{\"steps\":[{\"step_id\":\"a\",\"state\":\"succeeded\",\"duration_ms\":3},{\"step_id\":\"z\",\"state\":\"test-failed\",\"duration_ms\":7}],\"total_duration_ms\":10}"
    );
}

#[test]
fn telegram_diagnostics_archive_is_regular_and_bounded() {
    let root = tempdir().unwrap();
    let archive = root.path().join("diagnostics.zip");
    fs::write(&archive, b"1234").unwrap();
    assert_eq!(bounded_diagnostics_archive(&archive, 4).unwrap(), b"1234");
    assert!(bounded_diagnostics_archive(&archive, 3).is_err());

    let source = root.path().join("run.json");
    fs::write(&source, b"{\"terminal\":true}").unwrap();
    let generated = root.path().join("generated.zip");
    build_diagnostics_archive(&generated, &[source], 1024).unwrap();
    let bytes = fs::read(generated).unwrap();
    assert_eq!(&bytes[..4], b"PK\x03\x04");
}

#[tokio::test]
async fn telegram_live_sends_html_and_diagnostics_as_media_group() {
    let workspace = tempdir().unwrap();
    let html = workspace.path().join("report.html");
    let archive = workspace.path().join("diagnostics.zip");
    fs::write(&html, b"<html>ok</html>").unwrap();
    fs::write(&archive, b"zip").unwrap();
    let (endpoint, trace, server) = scripted_server(vec![Some(b"{\"ok\":true}".to_vec())]);
    let notifier = TelegramNotifier::for_local_test(
        endpoint,
        "chat".into(),
        "token".into(),
        RedactionSet::default(),
        Duration::from_secs(1),
        1024,
    )
    .unwrap();
    let outcome = notifier
        .notify(
            NotificationRequest {
                summary: "summary".into(),
                state: None,
                report_html: Some(html),
                diagnostics_archive: Some(archive),
            },
            PublishMode::Live,
            CancellationToken::new(),
            Instant::now() + Duration::from_secs(1),
        )
        .await
        .unwrap();
    assert_eq!(outcome, NotificationOutcome::Sent);
    server.join().unwrap();
    let request = trace.lock().unwrap().pop().unwrap();
    assert!(request.starts_with("POST /bottoken/sendMediaGroup HTTP/1.1"));
    for field in ["chat_id", "media", "html", "zip"] {
        assert!(request.contains(&format!("name=\"{field}\"")));
    }
}

#[tokio::test]
async fn telegram_media_caption_respects_the_api_limit() {
    let workspace = tempdir().unwrap();
    let html = workspace.path().join("report.html");
    fs::write(&html, b"<html>ok</html>").unwrap();
    let (endpoint, trace, server) = scripted_server(vec![Some(b"{\"ok\":true}".to_vec())]);
    let notifier = TelegramNotifier::for_local_test(
        endpoint,
        "chat".into(),
        "token".into(),
        RedactionSet::default(),
        Duration::from_secs(1),
        1024,
    )
    .unwrap();
    let summary = format!("{}must-not-be-sent", "a".repeat(1024));

    let outcome = notifier
        .notify(
            NotificationRequest {
                summary,
                state: None,
                report_html: Some(html),
                diagnostics_archive: None,
            },
            PublishMode::Live,
            CancellationToken::new(),
            Instant::now() + Duration::from_secs(1),
        )
        .await
        .unwrap();

    assert_eq!(outcome, NotificationOutcome::Sent);
    server.join().unwrap();
    let request = trace.lock().unwrap().pop().unwrap();
    assert!(!request.contains("must-not-be-sent"));
}

#[tokio::test]
async fn telegram_live_sends_single_html_as_document() {
    let workspace = tempdir().unwrap();
    let html = workspace.path().join("report.html");
    fs::write(&html, b"<html>ok</html>").unwrap();
    let (endpoint, trace, server) = scripted_server(vec![Some(b"{\"ok\":true}".to_vec())]);
    let notifier = TelegramNotifier::for_local_test(
        endpoint,
        "chat".into(),
        "token".into(),
        RedactionSet::default(),
        Duration::from_secs(1),
        1024,
    )
    .unwrap();
    let outcome = notifier
        .notify(
            NotificationRequest {
                summary: "summary".into(),
                state: None,
                report_html: Some(html),
                diagnostics_archive: None,
            },
            PublishMode::Live,
            CancellationToken::new(),
            Instant::now() + Duration::from_secs(1),
        )
        .await
        .unwrap();
    assert_eq!(outcome, NotificationOutcome::Sent);
    server.join().unwrap();
    assert!(trace.lock().unwrap()[0].starts_with("POST /bottoken/sendDocument HTTP/1.1"));
}

#[tokio::test]
async fn telegram_live_sends_diagnostics_only_as_zip_document() {
    let workspace = tempdir().unwrap();
    let archive = workspace.path().join("diagnostics.zip");
    fs::write(&archive, b"zip").unwrap();
    let (endpoint, trace, server) = scripted_server(vec![Some(b"{\"ok\":true}".to_vec())]);
    let notifier = TelegramNotifier::for_local_test(
        endpoint,
        "chat".into(),
        "token".into(),
        RedactionSet::default(),
        Duration::from_secs(1),
        1024,
    )
    .unwrap();
    let outcome = notifier
        .notify(
            NotificationRequest {
                summary: "summary".into(),
                state: None,
                report_html: None,
                diagnostics_archive: Some(archive),
            },
            PublishMode::Live,
            CancellationToken::new(),
            Instant::now() + Duration::from_secs(1),
        )
        .await
        .unwrap();
    assert_eq!(outcome, NotificationOutcome::Sent);
    server.join().unwrap();
    let trace = trace.lock().unwrap();
    let request = &trace[0];
    assert!(request.starts_with("POST /bottoken/sendDocument HTTP/1.1"));
    assert!(request.contains("filename=\"diagnostics.zip\""));
}

#[tokio::test]
async fn telegram_dry_run_redacts_and_ok_false_is_a_typed_best_effort_outcome() {
    let redactions = RedactionSet::from_secrets([SecretString::new("TOP-SECRET")]);
    let dry = TelegramNotifier::for_local_test(
        Url::parse("http://127.0.0.1:9/").unwrap(),
        "chat".into(),
        "token".into(),
        redactions.clone(),
        Duration::from_millis(10),
        1024,
    )
    .unwrap();
    let request = NotificationRequest {
        summary: "failed TOP-SECRET".into(),
        state: None,
        report_html: None,
        diagnostics_archive: None,
    };
    let outcome = dry
        .notify(
            request.clone(),
            PublishMode::DryRun,
            CancellationToken::new(),
            Instant::now() + Duration::from_secs(1),
        )
        .await
        .unwrap();
    let NotificationOutcome::DryRun { evidence } = outcome else {
        panic!("dry run")
    };
    let evidence = String::from_utf8(evidence.bytes).unwrap();
    assert!(
        evidence.contains("[REDACTED]")
            && !evidence.contains("TOP-SECRET")
            && !evidence.contains("token")
    );

    let (endpoint, _, server) = scripted_server(vec![Some(
        b"{\"ok\":false,\"description\":\"denied TOP-SECRET\"}".to_vec(),
    )]);
    let live = TelegramNotifier::for_local_test(
        endpoint,
        "chat".into(),
        "token".into(),
        redactions,
        Duration::from_secs(1),
        1024,
    )
    .unwrap();
    let outcome = live
        .notify(
            request,
            PublishMode::Live,
            CancellationToken::new(),
            Instant::now() + Duration::from_secs(2),
        )
        .await
        .unwrap();
    assert_eq!(
        outcome,
        NotificationOutcome::Rejected {
            description: "denied [REDACTED]".into()
        }
    );
    server.join().unwrap();
}

#[tokio::test]
async fn hanging_http_notification_honors_one_absolute_deadline() {
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    let endpoint = Url::parse(&format!("http://{}/", listener.local_addr().unwrap())).unwrap();
    let server = std::thread::spawn(move || {
        let (_stream, _) = listener.accept().unwrap();
        std::thread::sleep(Duration::from_millis(150));
    });
    let notifier = TelegramNotifier::for_local_test(
        endpoint,
        "chat".into(),
        "token".into(),
        RedactionSet::default(),
        Duration::from_secs(1),
        1024,
    )
    .unwrap();
    let outcome = notifier
        .notify(
            NotificationRequest {
                summary: "summary".into(),
                state: None,
                report_html: None,
                diagnostics_archive: None,
            },
            PublishMode::Live,
            CancellationToken::new(),
            Instant::now() + Duration::from_millis(25),
        )
        .await
        .unwrap();
    assert_eq!(outcome, NotificationOutcome::Deadline);
    server.join().unwrap();
}

#[tokio::test]
async fn cancelled_http_notification_sends_nothing_and_oversize_is_typed() {
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    listener.set_nonblocking(true).unwrap();
    let endpoint = Url::parse(&format!("http://{}/", listener.local_addr().unwrap())).unwrap();
    let accepts = Arc::new(AtomicUsize::new(0));
    let observed = Arc::clone(&accepts);
    let server = std::thread::spawn(move || {
        let started = std::time::Instant::now();
        while started.elapsed() < Duration::from_millis(100) {
            match listener.accept() {
                Ok(_) => {
                    observed.fetch_add(1, Ordering::SeqCst);
                }
                Err(error) if error.kind() == std::io::ErrorKind::WouldBlock => {
                    std::thread::yield_now()
                }
                Err(error) => panic!("accept: {error}"),
            }
        }
    });
    let notifier = TelegramNotifier::for_local_test(
        endpoint,
        "chat".into(),
        "credential".into(),
        RedactionSet::default(),
        Duration::from_secs(1),
        3,
    )
    .unwrap();
    let cancellation = CancellationToken::new();
    cancellation.cancel();
    let workspace = tempdir().unwrap();
    let request = NotificationRequest {
        summary: "summary".into(),
        state: None,
        report_html: None,
        diagnostics_archive: None,
    };
    assert_eq!(
        notifier
            .notify(
                request,
                PublishMode::Live,
                cancellation,
                Instant::now() + Duration::from_secs(1)
            )
            .await
            .unwrap(),
        NotificationOutcome::Cancelled
    );

    let archive = workspace.path().join("diagnostics.zip");
    fs::write(&archive, b"1234").unwrap();
    let request = NotificationRequest {
        summary: "summary".into(),
        state: None,
        report_html: None,
        diagnostics_archive: Some(archive),
    };
    assert_eq!(
        notifier
            .notify(
                request,
                PublishMode::Live,
                CancellationToken::new(),
                Instant::now() + Duration::from_secs(1)
            )
            .await
            .unwrap(),
        NotificationOutcome::Oversized
    );
    server.join().unwrap();
    assert_eq!(accepts.load(Ordering::SeqCst), 0);
}
