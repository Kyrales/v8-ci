use async_trait::async_trait;
use chrono::TimeZone;
use reqwest::StatusCode;
use sha2::{Digest, Sha256};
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
use v8_ci::domain::{StepState, VaGroup};
use v8_ci::integrations::allure::{AllurePublisher, collect_result_files};
use v8_ci::integrations::gitflic::{
    GitFlicPublisher, automatic_snapshot_tag, validate_release_artifact,
};
use v8_ci::integrations::gitlab::GitLabPublisher;
use v8_ci::integrations::telegram::TelegramNotifier;
use v8_ci::integrations::telegram::{bounded_diagnostics_archive, build_diagnostics_archive};
use v8_ci::integrations::telegram::{
    format_duration_ru, format_mib_ru, format_time, render_notification, truncate_caption,
};
use v8_ci::integrations::{
    EmailableReport, EmailableUnavailableReason, IntegrationError, NotificationOutcome,
    NotificationRequest, NotificationState, NotificationStep, Notifier, ReleaseFile,
    ReleasePublication, ReleasePublisher, ReleaseRequest, ReportPublication, ReportPublisher,
    ReportRequest,
};
use v8_ci::metrics::{MetricsDocument, PersistedStepMetric};
use v8_ci::process::{ProcessError, ProcessOutput, ProcessPort, ProcessRequest};
use v8_ci::process::{ProcessSensitivity, SystemProcessPort, resolve_executable};
use v8_ci::run_store::{ArtifactDestination, ArtifactMetadata, RunStore, TestStatistics};
use v8_ci::runner::AssignedCredentials;
use v8_ci::steps::exec::ExecStep;
use v8_ci::steps::make_cf::{
    CfBuilder, CfNamingContext, CfStrategy, MakeCfStep, ProjectMatrix, cf_checksum_contents,
    publish_cf_artifacts, release_cf_name, resolve_cf_naming_context, restore_cf_artifact,
    validated_cf_artifact,
};

#[test]
fn gui_contract_manifest_matches_help_and_fixtures() {
    let fixtures = std::path::Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/fixtures/gui");
    let manifest: serde_json::Value = serde_json::from_slice(
        &fs::read(fixtures.join("contract-manifest.json")).expect("GUI contract manifest"),
    )
    .unwrap();
    assert_eq!(manifest["protocol"], 1);
    assert_eq!(manifest["minimum_cli_version"], "0.1.14");
    assert_eq!(manifest["minimum_runner_version"], "0.11.2");
    for (command, flags) in manifest["commands"].as_object().unwrap() {
        let mut invocation = assert_cmd::Command::cargo_bin("v8-ci").unwrap();
        if command != "root" {
            invocation.arg(command);
        }
        let output = invocation.arg("--help").output().unwrap();
        assert!(output.status.success());
        let help = String::from_utf8(output.stdout).unwrap();
        for flag in flags.as_array().unwrap() {
            assert!(
                help.contains(flag.as_str().unwrap()),
                "{command} lacks {flag}"
            );
        }
    }
    for (event, file) in manifest["event_fixtures"].as_object().unwrap() {
        let value: serde_json::Value =
            serde_json::from_slice(&fs::read(fixtures.join(file.as_str().unwrap())).unwrap())
                .unwrap();
        assert_eq!(value["protocol"], 1);
        assert_eq!(value["event"], event.as_str());
        let dto: v8_ci::gui_protocol::GuiEvent = serde_json::from_value(value.clone()).unwrap();
        assert_eq!(serde_json::to_value(dto).unwrap(), value);
    }
    let clean: v8_ci::clean_report::CleanJsonReport = serde_json::from_slice(
        &fs::read(fixtures.join(manifest["clean_fixture"].as_str().unwrap())).unwrap(),
    )
    .unwrap();
    assert_eq!(clean.protocol, 1);
    assert!(clean.complete && clean.dry_run);
    let output = assert_cmd::Command::cargo_bin("v8-ci")
        .unwrap()
        .arg("--version")
        .output()
        .unwrap();
    assert!(output.status.success());
    assert_eq!(
        String::from_utf8(output.stdout).unwrap().trim(),
        format!("v8-ci {}", env!("CARGO_PKG_VERSION"))
    );
}

fn archive_context(kind: RefKind, name: &str) -> CiContext {
    CiContext {
        provider: CiProvider::Gitflic,
        project: ProjectIdentity::new("https://gitflic.ru", "company", "example-project")
            .unwrap(),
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

fn direct_release_request(kind: RefKind, ref_name: &str, title: &str) -> ReleaseRequest {
    let context = archive_context(kind, ref_name);
    let cf_name = release_cf_name(&CfNamingContext {
        project: "example-project".into(),
        ref_kind: kind,
        ref_name: ref_name.into(),
    })
    .unwrap();
    let cf_bytes = b"release".to_vec();
    let cf_hash = format!("{:x}", Sha256::digest(&cf_bytes));
    let checksum_bytes = cf_checksum_contents(&cf_hash, &cf_name).unwrap();
    let checksum_hash = format!("{:x}", Sha256::digest(&checksum_bytes));
    ReleaseRequest {
        files: vec![
            ReleaseFile {
                metadata: ArtifactMetadata {
                    relative_path: format!("results/{cf_name}"),
                    size: cf_bytes.len() as u64,
                    sha256: cf_hash,
                },
                bytes: cf_bytes,
                display_name: None,
            },
            ReleaseFile {
                metadata: ArtifactMetadata {
                    relative_path: format!("results/{cf_name}.sha256"),
                    size: checksum_bytes.len() as u64,
                    sha256: checksum_hash,
                },
                bytes: checksum_bytes,
                display_name: None,
            },
        ],
        context,
        title: title.into(),
    }
}

#[tokio::test]
async fn gitlab_release_dry_run_contains_immutable_pair_evidence() {
    let mut request = direct_release_request(RefKind::Branch, "develop", "develop");
    request.context.provider = CiProvider::Gitlab;
    request.context.project =
        ProjectIdentity::new("https://gitlab.kpkrs.ru", "otus", "v8_ci_gitlab").unwrap();
    let publisher = GitLabPublisher::for_local_test(
        Url::parse("http://127.0.0.1:9/api/v4/").unwrap(),
        "otus/v8_ci_gitlab".into(),
        "api-token".into(),
        "registry-token".into(),
        Duration::from_secs(1),
    )
    .unwrap();
    let result = publisher
        .publish(
            request,
            PublishMode::DryRun,
            CancellationToken::new(),
            Instant::now() + Duration::from_secs(1),
        )
        .await
        .unwrap();
    let ReleasePublication::DryRun { evidence } = result else {
        panic!("expected dry-run evidence");
    };
    let text = String::from_utf8(evidence.bytes).unwrap();
    assert!(text.contains("gitlab"));
    assert!(text.contains("sha256"));
    assert!(text.contains("snapshot-0123456789ab-pipeline-42"));
}

#[tokio::test]
async fn gitlab_branch_snapshots_are_distinct_per_pipeline_and_stable_for_retries() {
    let publisher = GitLabPublisher::for_local_test(
        Url::parse("http://127.0.0.1:9/api/v4/").unwrap(),
        "otus/v8_ci_gitlab".into(),
        "api-token".into(),
        "registry-token".into(),
        Duration::from_secs(1),
    )
    .unwrap();
    let mut tags = Vec::new();
    for (kind, pipeline_id) in [
        (RefKind::Branch, "53"),
        (RefKind::Branch, "54"),
        (RefKind::Branch, "53"),
        (RefKind::Tag, "53"),
    ] {
        let mut request = direct_release_request(kind, "v1.2.3.4", "release");
        request.context.provider = CiProvider::Gitlab;
        request.context.pipeline_id = pipeline_id.into();
        let publication = publisher
            .publish(
                request,
                PublishMode::DryRun,
                CancellationToken::new(),
                Instant::now() + Duration::from_secs(1),
            )
            .await
            .unwrap();
        let ReleasePublication::DryRun { evidence } = publication else {
            panic!("expected evidence")
        };
        let value: serde_json::Value = serde_json::from_slice(&evidence.bytes).unwrap();
        tags.push(value["tag"].as_str().unwrap().to_owned());
    }
    assert_eq!(
        tags,
        [
            "snapshot-0123456789ab-pipeline-53",
            "snapshot-0123456789ab-pipeline-54",
            "snapshot-0123456789ab-pipeline-53",
            "v1.2.3.4"
        ]
    );
}

fn cfe_only_release_request() -> ReleaseRequest {
    let mut request = direct_release_request(RefKind::Tag, "v1.2.3.4", "release");
    let basename = "cfe-extension-abcd0123456789ef.cfe";
    let bytes = b"extension".to_vec();
    let sha256 = format!("{:x}", Sha256::digest(&bytes));
    let checksum = format!("{sha256}  {basename}\n").into_bytes();
    request.files = vec![
        ReleaseFile {
            metadata: ArtifactMetadata {
                relative_path: format!("results/cfe/{basename}"),
                size: bytes.len() as u64,
                sha256,
            },
            bytes,
            display_name: Some("Колонтитулы.cfe".into()),
        },
        ReleaseFile {
            metadata: ArtifactMetadata {
                relative_path: format!("results/cfe/{basename}.sha256"),
                size: checksum.len() as u64,
                sha256: format!("{:x}", Sha256::digest(&checksum)),
            },
            bytes: checksum,
            display_name: Some("Колонтитулы.cfe.sha256".into()),
        },
    ];
    request
}

#[tokio::test]
async fn gitflic_cfe_dry_run_includes_the_extension_and_checksum() {
    let publisher = GitFlicPublisher::for_local_test(
        "http://127.0.0.1:9/".parse().unwrap(),
        "group/project".into(),
        "api-token".into(),
        Duration::from_secs(1),
    )
    .unwrap();
    let outcome = publisher
        .publish(
            cfe_only_release_request(),
            PublishMode::DryRun,
            CancellationToken::new(),
            Instant::now() + Duration::from_secs(1),
        )
        .await
        .unwrap();
    let ReleasePublication::DryRun { evidence } = outcome else {
        panic!("expected dry-run evidence");
    };
    let json: serde_json::Value = serde_json::from_slice(&evidence.bytes).unwrap();
    assert_eq!(json["files"][0]["display_name"], "Колонтитулы.cfe");
    assert_eq!(json["files"][1]["display_name"], "Колонтитулы.cfe.sha256");

    let mut mixed = direct_release_request(RefKind::Tag, "v1.2.3.4", "release");
    mixed.files.extend(cfe_only_release_request().files);
    let ReleasePublication::DryRun { evidence } = publisher
        .publish(
            mixed,
            PublishMode::DryRun,
            CancellationToken::new(),
            Instant::now() + Duration::from_secs(1),
        )
        .await
        .unwrap()
    else {
        panic!("expected dry-run evidence");
    };
    let json: serde_json::Value = serde_json::from_slice(&evidence.bytes).unwrap();
    assert_eq!(json["files"].as_array().unwrap().len(), 4);
    assert_eq!(json["files"][0]["name"], "1_2_3_4.cf");
    assert_eq!(json["files"][2]["display_name"], "Колонтитулы.cfe");
}

#[tokio::test]
async fn gitflic_republication_reconciles_files_and_verifies_the_result() {
    use serde_json::json;

    const FILE_ID: &str = "11111111-2222-4333-8444-555555555555";
    for scenario in [
        "missing",
        "changed",
        "checksum",
        "identical",
        "conflict",
        "concurrent_match",
        "read_failure",
        "verify_failure",
        "existing_cfe",
    ] {
        let snapshot = scenario == "changed";
        let (request, tag, version) = if snapshot {
            (
                direct_release_request(RefKind::Branch, "develop", "snapshot"),
                "snapshot-0123456789ab",
                "0.74565.6785451",
            )
        } else {
            (cfe_only_release_request(), "v1.2.3.4", "1.2.3.4")
        };
        let filename = request.files[0]
            .metadata
            .relative_path
            .rsplit('/')
            .next()
            .unwrap()
            .to_owned();
        let basename = filename.as_str();
        let checksum = format!("{basename}.sha256");
        let complete = [basename, checksum.as_str()];
        let list = json!({
            "_embedded":{"simplePackageInfoModelList":[{"id":"package","name":"project","type":"generic"}]},
            "page":{"totalPages":1,"number":0,"totalElements":1},
        });
        let file_list = |names: &[&str]| {
            json!({
                "version":version,
                "packageFiles": names.iter().map(|name| json!({"name":name, "id":FILE_ID})).collect::<Vec<_>>(),
            }).to_string().into_bytes()
        };
        let matching_file = request.files[0].bytes.clone();
        let matching_checksum = request.files[1].bytes.clone();
        let different_file = vec![b'x'; matching_file.len()];
        let different_checksum = vec![b'x'; matching_checksum.len()];
        let registry_list = list.to_string().into_bytes();
        let release_id = "aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee";
        let existing_description = format!(
            "Ручной текст\n\n<!-- v8-ci release artifacts v1: {} -->\n- [Колонтитулы.cfe](https://registry.gitflic.test/project/group/project/package/-/generic/project/1.2.3.4/{basename})\n- [Колонтитулы.cfe.sha256](https://registry.gitflic.test/project/group/project/package/-/generic/project/1.2.3.4/{checksum})\n<!-- end v8-ci release artifacts -->\nПримечание",
            "a".repeat(64)
        );
        let existing_release = json!({
            "id":release_id,"tagName":"v1.2.3.4","commitId":request.context.commit_sha,
            "title":"Ручной заголовок","preRelease":false,"attachmentFiles":null,
            "description":existing_description,
        });
        let mut replies = vec![
            (
                "200 OK",
                json!({"name":tag,"commitId":request.context.commit_sha})
                    .to_string()
                    .into_bytes(),
            ),
            (
                "200 OK",
                if scenario == "existing_cfe" {
                    json!([existing_release]).to_string().into_bytes()
                } else {
                    b"[]".to_vec()
                },
            ),
            ("200 OK", registry_list.clone()),
        ];
        let expect_checksum_present =
            matches!(scenario, "checksum" | "identical" | "concurrent_match");
        let initial_names = if expect_checksum_present {
            &complete[..]
        } else {
            &complete[..1]
        };
        replies.push(("200 OK", file_list(initial_names)));
        replies.push(match scenario {
            "read_failure" => ("503 Service Unavailable", Vec::new()),
            "changed" | "conflict" | "verify_failure" | "existing_cfe" | "concurrent_match" => {
                ("200 OK", different_file.clone())
            }
            _ => ("200 OK", matching_file.clone()),
        });
        if expect_checksum_present {
            replies.push((
                "200 OK",
                if matches!(scenario, "identical" | "concurrent_match") {
                    matching_checksum.clone()
                } else {
                    different_checksum
                },
            ));
        }
        if scenario == "conflict" {
            replies.extend([
                ("409 Conflict", Vec::new()),
                ("200 OK", registry_list.clone()),
                ("200 OK", file_list(&complete[..1])),
                ("200 OK", different_file.clone()),
                ("200 OK", registry_list.clone()),
                ("200 OK", file_list(&complete[..1])),
                ("200 OK", different_file.clone()),
                ("200 OK", Vec::new()),
            ]);
        }
        if scenario == "concurrent_match" {
            replies.extend([
                ("409 Conflict", Vec::new()),
                ("200 OK", registry_list.clone()),
                ("200 OK", file_list(&complete)),
                ("200 OK", different_file.clone()),
                ("200 OK", matching_checksum.clone()),
                ("200 OK", registry_list.clone()),
                ("200 OK", file_list(&complete)),
                ("200 OK", matching_file.clone()),
            ]);
        }
        if !matches!(scenario, "identical" | "read_failure") {
            replies.extend([
                ("200 OK", registry_list),
                ("200 OK", file_list(&complete)),
                (
                    "200 OK",
                    if scenario == "verify_failure" {
                        different_file
                    } else {
                        matching_file
                    },
                ),
                ("200 OK", matching_checksum),
            ]);
        }
        let failed = matches!(scenario, "read_failure" | "verify_failure");
        if !failed {
            replies.push((
                "200 OK",
                json!({"id":if scenario == "existing_cfe" { release_id } else { "release" },"tagName":tag,"commitId":request.context.commit_sha,
                    "preRelease":snapshot,"attachmentFiles":null})
                .to_string()
                .into_bytes(),
            ));
        }
        let (endpoint, trace, server) = scripted_gitflic_server(replies, false);
        let publisher = GitFlicPublisher::for_local_test(
            endpoint,
            "group/project".into(),
            "api-token".into(),
            Duration::from_secs(1),
        )
        .unwrap();
        let result = publisher
            .publish(
                request,
                PublishMode::Live,
                CancellationToken::new(),
                Instant::now() + Duration::from_secs(3),
            )
            .await;
        match scenario {
            "read_failure" => assert!(
                matches!(result, Err(IntegrationError::Remote(status)) if status.as_u16() == 503)
            ),
            "verify_failure" => assert!(
                matches!(&result, Err(IntegrationError::GitFlicPackageFileMismatch(name)) if name.ends_with(".cfe"))
            ),
            _ => assert!(
                matches!(result, Ok(ReleasePublication::Published { uploaded, .. }) if uploaded != matches!(scenario, "identical" | "concurrent_match")),
                "{scenario}: {result:?}"
            ),
        }
        server.join().unwrap();
        let trace = trace.lock().unwrap();
        let uploads: Vec<_> = trace
            .iter()
            .filter(|item| {
                item.starts_with("PUT ")
                    && item.lines().next().unwrap().contains("/package/-/generic/")
            })
            .map(|item| {
                item.lines()
                    .next()
                    .unwrap()
                    .split_whitespace()
                    .nth(1)
                    .unwrap()
                    .rsplit('/')
                    .next()
                    .unwrap()
            })
            .collect();
        let expected = match scenario {
            "changed" | "verify_failure" | "existing_cfe" => vec![basename, checksum.as_str()],
            "conflict" => vec![basename, basename, checksum.as_str()],
            "concurrent_match" => vec![basename],
            "identical" | "read_failure" => vec![],
            _ => vec![checksum.as_str()],
        };
        assert_eq!(uploads, expected, "{scenario}");
        assert_eq!(
            trace
                .iter()
                .filter(|item| item.starts_with("POST /registry/"))
                .count(),
            usize::from(scenario == "conflict")
        );
        if scenario == "conflict" {
            assert!(trace.iter().any(|item| item.starts_with(&format!(
                "POST /registry/project/group/project/package/package/1.2.3.4/{FILE_ID}/delete "
            ))));
        }
        assert_eq!(
            trace
                .iter()
                .any(|item| item.starts_with("POST /project/group/project/release ")),
            !failed && scenario != "existing_cfe"
        );
        if scenario == "existing_cfe" {
            let update = trace
                .iter()
                .find(|line| line.starts_with("PUT /project/group/project/release/"))
                .unwrap();
            let body: serde_json::Value =
                serde_json::from_str(update.split_once("\r\n\r\n").unwrap().1).unwrap();
            assert_eq!(body["title"], "Ручной заголовок");
            let description = body["description"].as_str().unwrap();
            assert!(description.starts_with("Ручной текст") && description.ends_with("Примечание"));
            assert!(!description.contains(&"a".repeat(64)));
        }
    }
}

#[tokio::test]
async fn gitlab_cfe_dry_run_shows_display_name_and_validates_checksum() {
    let mut request = cfe_only_release_request();
    request.context.provider = CiProvider::Gitlab;
    let publisher = GitLabPublisher::for_local_test(
        "http://127.0.0.1:9/api/v4/".parse().unwrap(),
        "otus/v8_ci_gitlab".into(),
        "api-token".into(),
        "registry-token".into(),
        Duration::from_secs(1),
    )
    .unwrap();
    let publish = |request| {
        publisher.publish(
            request,
            PublishMode::DryRun,
            CancellationToken::new(),
            Instant::now() + Duration::from_secs(1),
        )
    };
    let ReleasePublication::DryRun { evidence } = publish(request.clone()).await.unwrap() else {
        panic!("expected dry-run evidence");
    };
    let json: serde_json::Value = serde_json::from_slice(&evidence.bytes).unwrap();
    assert_eq!(json["files"][0]["display_name"], "Колонтитулы.cfe");
    let mut mixed = request.clone();
    mixed
        .files
        .extend(direct_release_request(RefKind::Tag, "v1.2.3.4", "release").files);
    let ReleasePublication::DryRun { evidence } = publish(mixed).await.unwrap() else {
        panic!("expected dry-run evidence");
    };
    let json: serde_json::Value = serde_json::from_slice(&evidence.bytes).unwrap();
    assert_eq!(json["files"].as_array().unwrap().len(), 4);
    assert_eq!(json["files"][0]["name"], "1_2_3_4.cf");
    assert_eq!(json["files"][2]["display_name"], "Колонтитулы.cfe");
    request.files[1].bytes[0] ^= 1;
    request.files[1].metadata.sha256 = format!("{:x}", Sha256::digest(&request.files[1].bytes));
    assert!(publish(request).await.is_err());
}

#[tokio::test]
async fn gitlab_release_live_uses_job_token_and_cleans_snapshot_resources() {
    gitlab_release_live_contract(false).await;
    gitlab_release_live_contract(true).await;
}

#[tokio::test]
async fn gitlab_cfe_release_reconciles_partial_upload_and_checks_conflicts_before_writes() {
    use serde_json::json;
    for conflict in [false, true] {
        let mut request = cfe_only_release_request();
        request.context.provider = CiProvider::Gitlab;
        request.context.project =
            ProjectIdentity::new("https://gitlab.kpkrs.ru", "otus", "v8_ci_gitlab").unwrap();
        let mut files = gitlab_package_files(&request);
        let commit = request.context.commit_sha.clone();
        let outcome = run_gitlab_sequence(request, move |_| {
            let project = "/api/v4/projects/otus%2Fv8_ci_gitlab";
            let tag = "v1.2.3.4";
            let package = json!([{"id":10,"name":"v8_ci_gitlab","version":tag,"package_type":"generic"}]);
            let packages = format!("GET {project}/packages?package_type=generic&package_name=v8_ci_gitlab&package_version={tag}&");
            let file_list = format!("GET {project}/packages/10/package_files?");
            let mut existing = files[0].clone();
            if conflict {
                existing["file_sha256"] = json!("e".repeat(64));
            }
            let mut responses = vec![
                (format!("GET {project}/repository/tags/{tag} "), "200 OK", json!({"commit":{"id":commit}})),
                (format!("GET {project}/releases/{tag} "), "404 Not Found", json!({})),
                (packages.clone(), "200 OK", package.clone()),
                (file_list.clone(), "200 OK", json!([existing])),
            ];
            if !conflict {
                responses.extend([
                    (format!("PUT {project}/packages/generic/v8_ci_gitlab/{tag}/cfe-extension-abcd0123456789ef.cfe.sha256 "), "201 Created", json!({})),
                    (packages, "200 OK", package),
                    (file_list, "200 OK", json!(std::mem::take(&mut files))),
                    (format!("POST {project}/releases "), "201 Created", json!({})),
                    (format!("POST {project}/releases/{tag}/assets/links "), "201 Created", json!({})),
                    (format!("POST {project}/releases/{tag}/assets/links "), "201 Created", json!({})),
                ]);
            }
            responses
        }).await;
        if conflict {
            assert!(matches!(
                outcome,
                Err(IntegrationError::InvalidResponse(
                    "GitLab package file SHA-256 conflict"
                ))
            ));
        } else {
            assert!(matches!(
                outcome,
                Ok(ReleasePublication::Published { uploaded: true, .. })
            ));
        }
    }
}

async fn gitlab_release_live_contract(reconcile: bool) {
    let old_tag = if reconcile {
        "snapshot-old"
    } else {
        "snapshot-0123456789ab-pipeline-41"
    };
    let mut request = direct_release_request(RefKind::Branch, "develop", "develop");
    request.files[0].bytes = vec![0x42; 9 * 1024 * 1024];
    let metadata = &mut request.files[0].metadata;
    metadata.size = 9 * 1024 * 1024;
    let basename = metadata.relative_path.rsplit('/').next().unwrap();
    metadata.sha256 = format!("{:x}", Sha256::digest(vec![0x42; 9 * 1024 * 1024]));
    let checksum = cf_checksum_contents(&metadata.sha256, basename).unwrap();
    request.files[1].metadata.size = checksum.len() as u64;
    request.files[1].metadata.sha256 = format!("{:x}", Sha256::digest(&checksum));
    request.files[1].bytes = checksum;
    request.context.provider = CiProvider::Gitlab;
    request.context.project =
        ProjectIdentity::new("https://gitlab.kpkrs.ru", "otus", "v8_ci_gitlab").unwrap();
    let files = gitlab_package_files(&request);
    let outcome = run_gitlab_sequence(request, move |origin| {
        let project = "/api/v4/projects/otus%2Fv8_ci_gitlab";
        let tag = "snapshot-0123456789ab-pipeline-42";
        let tag_path = format!("GET {project}/repository/tags/{tag} ");
        let release_path = format!("GET {project}/releases/{tag} ");
        let links_path = format!("GET {project}/releases/{tag}/assets/links?");
        let packages_path = format!("GET {project}/packages?package_type=generic&package_name=v8_ci_gitlab&package_version={tag}&");
        let files_path = format!("GET {project}/packages/10/package_files?");
        let package = serde_json::json!([{"id":10,"name":"v8_ci_gitlab","version":tag,"package_type":"generic"}]);
        let mut replies = vec![
            (tag_path, "200 OK", serde_json::json!({"commit":{"id":"0123456789abcdef"}})),
        ];
        if reconcile {
            let links = files.iter().map(|file| {
                let name = file["file_name"].as_str().unwrap();
                serde_json::json!({"name":name,"url":format!("{origin}{project}/packages/generic/v8_ci_gitlab/{tag}/{name}")})
            }).collect::<Vec<_>>();
            replies.extend([
                (release_path, "200 OK", serde_json::json!({
                    "tag_name": tag,
                    "description": "v8-ci release for https://gitlab.kpkrs.ru/otus/v8_ci_gitlab",
                })),
                (links_path, "200 OK", serde_json::json!(links)),
                (packages_path, "200 OK", package),
                (files_path, "200 OK", serde_json::json!(files)),
            ]);
        } else {
            replies.extend([
                (release_path, "404 Not Found", serde_json::json!({})),
                (packages_path.clone(), "200 OK", serde_json::json!([])),
                ("PUT ".to_owned(), "201 Created", serde_json::json!({})),
                ("PUT ".to_owned(), "201 Created", serde_json::json!({})),
                (packages_path, "200 OK", package),
                (files_path, "200 OK", serde_json::json!(files)),
                (format!("POST {project}/releases "), "201 Created", serde_json::json!({})),
                (format!("POST {project}/releases/{tag}/assets/links "), "201 Created", serde_json::json!({})),
                (format!("POST {project}/releases/{tag}/assets/links "), "201 Created", serde_json::json!({})),
            ]);
        }
        replies.extend([
            (format!("GET {project}/releases?"), "200 OK", serde_json::json!([{"tag_name":old_tag,"created_at":"2026-01-01"},{"tag_name":tag,"created_at":"2026-11-26"},{"tag_name":"v1.2.3.4","created_at":"2026-01-01"}])),
            (format!("DELETE {project}/releases/{old_tag} "), if reconcile { "404 Not Found" } else { "204 No Content" }, serde_json::json!({})),
            (format!("DELETE {project}/repository/tags/{old_tag} "), "204 No Content", serde_json::json!({})),
            (format!("GET {project}/packages?"), "200 OK", serde_json::json!([{"id":42,"name":"v8_ci_gitlab","version":old_tag},{"id":43,"name":"other","version":old_tag}])),
            (format!("DELETE {project}/packages/42 "), "204 No Content", serde_json::json!({})),
        ]);
        replies
    }).await.unwrap();
    let ReleasePublication::Published {
        retention,
        uploaded,
        ..
    } = outcome
    else {
        panic!("expected publication");
    };
    assert_eq!(uploaded, !reconcile);
    assert_eq!(
        retention.deleted_release_objects,
        if reconcile { 0 } else { 1 }
    );
    assert_eq!(retention.deleted_git_tags, vec![old_tag]);
}

fn gitlab_package_files(request: &ReleaseRequest) -> Vec<serde_json::Value> {
    request
        .files
        .iter()
        .map(|file| {
            serde_json::json!({
                "file_name": file.metadata.relative_path.rsplit('/').next().unwrap(),
                "file_sha256": file.metadata.sha256,
                "size": file.metadata.size,
            })
        })
        .collect()
}

async fn run_gitlab_sequence(
    request: ReleaseRequest,
    replies: impl FnOnce(&str) -> Vec<(String, &'static str, serde_json::Value)>,
) -> Result<ReleasePublication, IntegrationError> {
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    let origin = format!("http://{}", listener.local_addr().unwrap());
    let endpoint = Url::parse(&format!("{origin}/api/v4")).unwrap();
    let replies = replies(&origin);
    let server = std::thread::spawn(move || {
        for (prefix, status, body) in replies {
            let (mut stream, _) = listener.accept().unwrap();
            stream
                .set_read_timeout(Some(Duration::from_secs(5)))
                .unwrap();
            let bytes = read_http_request(&mut stream);
            let request = String::from_utf8_lossy(&bytes);
            assert!(
                request.starts_with(&prefix),
                "expected {prefix}, got {:?}",
                request.lines().next()
            );
            let headers = request
                .split("\r\n\r\n")
                .next()
                .unwrap()
                .to_ascii_lowercase();
            if prefix.starts_with("PUT ") {
                assert!(headers.contains("job-token: job-secret"));
                assert!(!headers.contains("private-token:"));
            } else {
                assert!(headers.contains("private-token: api-secret"));
            }
            let body = if status.starts_with("204") {
                String::new()
            } else {
                body.to_string()
            };
            write!(stream, "HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{body}", body.len()).unwrap();
        }
    });
    let publisher = GitLabPublisher::for_local_test(
        endpoint,
        "otus/v8_ci_gitlab".into(),
        "api-secret".into(),
        "job-secret".into(),
        Duration::from_secs(1),
    )
    .unwrap()
    .with_snapshot_retention(1);
    let result = publisher
        .publish(
            request,
            PublishMode::Live,
            CancellationToken::new(),
            Instant::now() + Duration::from_secs(10),
        )
        .await;
    if server.is_finished() || result.is_ok() {
        server.join().unwrap();
    }
    result
}

fn generic_description(title: &str, version: &str, cf_name: &str) -> String {
    let base = format!(
        "https://registry.gitflic.test/project/group/project/package/-/generic/project/{version}"
    );
    format!(
        "{title}\n\nCF artifacts:\n- [{cf_name}]({base}/{cf_name})\n- [{cf_name}.sha256]({base}/{cf_name}.sha256)"
    )
}

#[derive(Default)]
struct RecordingProcess {
    requests: Mutex<Vec<ProcessRequest>>,
    askpass_outputs: Mutex<Vec<(String, String)>>,
    askpass_bytes: Mutex<Vec<Vec<u8>>>,
}

#[derive(Default)]
struct FailingProcess {
    calls: AtomicUsize,
}

#[async_trait]
impl ProcessPort for FailingProcess {
    async fn run(
        &self,
        _request: ProcessRequest,
        _cancellation: CancellationToken,
    ) -> Result<ProcessOutput, ProcessError> {
        self.calls.fetch_add(1, Ordering::SeqCst);
        Ok(ProcessOutput::exited(1))
    }
}

#[async_trait]
impl ProcessPort for RecordingProcess {
    async fn run(
        &self,
        request: ProcessRequest,
        _cancellation: CancellationToken,
    ) -> Result<ProcessOutput, ProcessError> {
        let helper = request
            .env
            .get(&OsString::from("GIT_ASKPASS"))
            .map(std::path::PathBuf::from)
            .unwrap();
        self.askpass_bytes
            .lock()
            .unwrap()
            .push(fs::read(&helper).unwrap());
        let username = invoke_askpass(&helper, &request, "Username for HTTPS").await;
        let password = invoke_askpass(&helper, &request, "Password for HTTPS").await;
        self.askpass_outputs
            .lock()
            .unwrap()
            .push((username, password));
        self.requests.lock().unwrap().push(request);
        Ok(ProcessOutput::exited(0))
    }
}

async fn invoke_askpass(
    helper: &std::path::Path,
    request: &ProcessRequest,
    prompt: &str,
) -> String {
    #[cfg(windows)]
    let (executable, args) = (
        resolve_executable(std::path::Path::new("cmd")).unwrap(),
        vec![
            OsString::from("/d"),
            OsString::from("/c"),
            helper.as_os_str().to_owned(),
            OsString::from(prompt),
        ],
    );
    #[cfg(unix)]
    let (executable, args) = (helper.to_owned(), vec![OsString::from(prompt)]);
    let output = SystemProcessPort::new()
        .run(
            ProcessRequest {
                executable,
                args,
                cwd: request.cwd.clone(),
                env: request.env.clone(),
                timeout: Duration::from_secs(2),
                sensitivity: ProcessSensitivity::normal(RedactionSet::default()),
                log: None,
            },
            CancellationToken::new(),
        )
        .await
        .unwrap();
    assert_eq!(
        output.status,
        v8_ci::process::ProcessStatus::Exited(0),
        "{}",
        output.stderr.text
    );
    output.stdout.text
}

fn notification_fixture(state: StepState) -> NotificationState {
    let mut context = archive_context(RefKind::Branch, "develop");
    context.pipeline_number = Some("412".into());
    context.actor = Some("karataev-oa".into());
    context.source = Some("push".into());
    NotificationState {
        title: "example-project CI".into(),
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
                va_group: None,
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
                va_group: None,
            },
            NotificationStep {
                id: "report.publish".into(),
                state: StepState::Succeeded,
                duration_ms: 0,
                statistics: None,
                va_group: None,
            },
            NotificationStep {
                id: "v8.make.cf".into(),
                state: StepState::Succeeded,
                duration_ms: 5 * 60 * 1000 + 28 * 1000,
                statistics: None,
                va_group: None,
            },
        ],
        cf: Some(v8_ci::steps::make_cf::CfArtifact {
            metadata: ArtifactMetadata {
                relative_path: "results/example-project_snap.cf".into(),
                size: 83_466_240,
                sha256: "a".repeat(64),
            },
            checksum: ArtifactMetadata {
                relative_path: "results/example-project_snap.cf.sha256".into(),
                size: 86,
                sha256: "b".repeat(64),
            },
        }),
    }
}

#[test]
fn syntax_notification_omits_test_fraction_and_keeps_skips_errors_and_duration() {
    let mut state = notification_fixture(StepState::Succeeded);
    state.steps = vec![NotificationStep {
        id: "v8.syntax".into(),
        state: StepState::Succeeded,
        duration_ms: 235_000,
        statistics: Some(TestStatistics {
            total: 472,
            passed: 0,
            failed: 0,
            skipped: 472,
            errors: 0,
        }),
        va_group: None,
    }];
    let rendered = render_notification(&state);
    assert!(
        rendered.contains("Синтаксическая проверка — успешно, пропущено 472, 3 мин 55 сек\n"),
        "{rendered}"
    );
    assert!(!rendered.contains("0 из 472"));
    state.steps[0].state = StepState::TestFailed;
    state.steps[0].statistics.as_mut().unwrap().errors = 2;
    let rendered = render_notification(&state);
    assert!(
        rendered
            .contains("Синтаксическая проверка — ошибки, ошибок 2, пропущено 472, 3 мин 55 сек\n"),
        "{rendered}"
    );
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
fn grouped_va_notification_has_aggregate_and_group_details() {
    let mut state = notification_fixture(StepState::Succeeded);
    state.steps = vec![
        NotificationStep {
            id: "v8.test.va.1".into(),
            state: StepState::Succeeded,
            duration_ms: 11 * 60 * 1000,
            statistics: Some(TestStatistics {
                total: 100,
                passed: 100,
                failed: 0,
                skipped: 0,
                errors: 0,
            }),
            va_group: Some(VaGroup {
                index: 0,
                selection: Some(v8_ci::config::VaStepSelection {
                    tag: vec!["SmokeTest".into()],
                    untag: vec![],
                }),
                database: None,
            }),
        },
        NotificationStep {
            id: "v8.test.va.2".into(),
            state: StepState::TestFailed,
            duration_ms: 12 * 60 * 1000 + 15 * 1000,
            statistics: Some(TestStatistics {
                total: 108,
                passed: 107,
                failed: 1,
                skipped: 0,
                errors: 0,
            }),
            va_group: Some(VaGroup {
                index: 1,
                selection: Some(v8_ci::config::VaStepSelection {
                    tag: vec![],
                    untag: vec!["SmokeTest".into(), "Тег1".into()],
                }),
                database: None,
            }),
        },
        NotificationStep {
            id: "v8.test.va.barrier".into(),
            state: StepState::Succeeded,
            duration_ms: 20 * 60 * 1000,
            statistics: None,
            va_group: None,
        },
    ];
    let rendered = render_notification(&state);
    assert!(rendered.contains("Vanessa Automation — ошибки: 207 из 208, ошибок 1, 12 мин 15 сек"));
    assert!(
        rendered.contains(
            "\t- Группа 1 теги: SmokeTest — успешно: 100 из 100, ошибок 0, 11 мин 0 сек\n"
        )
    );
    assert!(rendered.contains(
        "\t- Группа 2 исключая теги: SmokeTest, Тег1 — ошибки: 107 из 108, ошибок 1, 12 мин 15 сек"
    ));
    assert!(rendered.contains("\t- Сборка результатов VA — успешно, 20 мин"));
    state.steps[1].state = StepState::InfraFailed;
    let rendered = render_notification(&state);
    assert!(rendered.contains("Vanessa Automation — инфраструктурная ошибка, 12 мин 15 сек"));
    assert!(rendered.contains(
        "Группа 2 исключая теги: SmokeTest, Тег1 — инфраструктурная ошибка, 12 мин 15 сек"
    ));
    state.steps[0].duration_ms = 13 * 60 * 1000;
    assert!(
        render_notification(&state)
            .contains("Vanessa Automation — инфраструктурная ошибка, 13 мин 0 сек")
    );
    state.steps.remove(0);
    assert!(
        render_notification(&state)
            .contains("Vanessa Automation — инфраструктурная ошибка, 12 мин 15 сек")
    );
}

#[test]
fn single_va_notification_keeps_aggregate_and_result_build_line() {
    let mut state = notification_fixture(StepState::Succeeded);
    state.steps = vec![NotificationStep {
        id: "v8.test.va".into(),
        state: StepState::Succeeded,
        duration_ms: 11 * 60 * 1000,
        statistics: Some(TestStatistics {
            total: 208,
            passed: 208,
            failed: 0,
            skipped: 0,
            errors: 0,
        }),
        va_group: None,
    }];
    let rendered = render_notification(&state);
    assert!(
        rendered.contains("Vanessa Automation — успешно: 208 из 208, ошибок 0, 11 мин 0 сек\n")
    );
    assert!(rendered.contains("\t- Сборка результатов VA — успешно, 0 сек"));
    state.steps[0].id = "v8.test.va.1".into();
    state.steps[0].va_group = Some(VaGroup {
        index: 0,
        selection: None,
        database: None,
    });
    let rendered = render_notification(&state);
    assert!(!rendered.contains("Группа 1"));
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
fn cf_names_and_checksums_follow_ci_context() {
    let naming = |ref_kind, ref_name: &str| CfNamingContext {
        project: "example-project".into(),
        ref_kind,
        ref_name: ref_name.into(),
    };
    let hash = "a4d451ec23463726f72c43d64c710968f6b602cd653b4de8adee1b556240a829";
    assert_eq!(
        release_cf_name(&naming(RefKind::Branch, "develop")).unwrap(),
        "example-project_snap.cf"
    );
    for tag in ["1.1.5.1", "1_1_5_1", "v1.1.5.1", "v1_1_5_1"] {
        assert_eq!(
            release_cf_name(&naming(RefKind::Tag, tag)).unwrap(),
            "1_1_5_1.cf"
        );
    }
    assert!(release_cf_name(&naming(RefKind::Tag, "release-candidate")).is_err());
    assert_eq!(
        cf_checksum_contents(hash, "example-project_snap.cf").unwrap(),
        format!("{hash}  example-project_snap.cf\n").into_bytes()
    );
    assert!(cf_checksum_contents("not-a-sha256", "example-project_snap.cf").is_err());
}

#[test]
fn local_make_cf_uses_resolved_naming_context() {
    struct RestoreTag(Option<OsString>);
    impl Drop for RestoreTag {
        fn drop(&mut self) {
            match self.0.take() {
                Some(value) => unsafe { std::env::set_var("CI_COMMIT_TAG", value) },
                None => unsafe { std::env::remove_var("CI_COMMIT_TAG") },
            }
        }
    }
    static ENVIRONMENT: std::sync::OnceLock<Mutex<()>> = std::sync::OnceLock::new();
    let _guard = ENVIRONMENT.get_or_init(|| Mutex::new(())).lock().unwrap();
    let _restore = RestoreTag(std::env::var_os("CI_COMMIT_TAG"));
    unsafe { std::env::remove_var("CI_COMMIT_TAG") };
    let temp = tempdir().unwrap();
    let store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
    let project = temp.path().join("example-project/config.yaml");
    assert_eq!(
        release_cf_name(&resolve_cf_naming_context(&store, &project, None).unwrap()).unwrap(),
        "example-project_snap.cf"
    );
    assert_eq!(
        release_cf_name(
            &resolve_cf_naming_context(&store, &project, Some("Owner/example-project"))
                .unwrap()
        )
        .unwrap(),
        "example-project_snap.cf"
    );

    unsafe { std::env::set_var("CI_COMMIT_TAG", "v1_1_5_1") };
    assert_eq!(
        release_cf_name(&resolve_cf_naming_context(&store, &project, None).unwrap()).unwrap(),
        "1_1_5_1.cf"
    );
}

#[test]
fn invalid_version_tag_fails_before_cf_build_or_filesystem_mutation() {
    let temp = tempdir().unwrap();
    let store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
    let before = fs::read_dir(store.root()).unwrap().count();
    let result = release_cf_name(&CfNamingContext {
        project: "example-project".into(),
        ref_kind: RefKind::Tag,
        ref_name: "release-candidate".into(),
    });
    assert!(result.is_err());
    assert_eq!(fs::read_dir(store.root()).unwrap().count(), before);
    assert!(!store.root().join("staging/cf").exists());
    assert!(store.artifact_metadata_with_prefix("results/").is_empty());
}

#[test]
fn notification_uses_contextual_cf_name() {
    let branch = render_notification(&notification_fixture(StepState::Succeeded));
    assert!(branch.contains("CF: example-project_snap.cf"));
    assert!(!branch.contains(".sha256\nРазмер"));

    let mut tag = notification_fixture(StepState::Succeeded);
    tag.context = Some(archive_context(RefKind::Tag, "v1_1_5_1"));
    tag.cf.as_mut().unwrap().metadata.relative_path = "results/1_1_5_1.cf".into();
    let tag = render_notification(&tag);
    assert!(tag.contains("CF: 1_1_5_1.cf"));
    assert!(tag.contains("SHA-256: "));
}

#[test]
fn publish_cf_registers_adjacent_checksum() {
    let temp = tempdir().unwrap();
    let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
    let staged = store.root().join("staging/release.cf");
    fs::create_dir_all(staged.parent().unwrap()).unwrap();
    fs::write(&staged, b"release").unwrap();

    let artifact =
        publish_cf_artifacts(&mut store, &staged, "example-project_snap.cf").unwrap();

    assert_eq!(
        artifact.metadata.relative_path,
        "results/example-project_snap.cf"
    );
    assert_eq!(
        artifact.checksum.relative_path,
        "results/example-project_snap.cf.sha256"
    );
    assert_eq!(
        fs::read_to_string(
            store
                .root()
                .join("results/example-project_snap.cf.sha256")
        )
        .unwrap(),
        format!(
            "{}  example-project_snap.cf\n",
            artifact.metadata.sha256
        )
    );
    assert_eq!(
        store.artifact_metadata("results/example-project_snap.cf"),
        Some(artifact.metadata.clone())
    );
    assert_eq!(
        store.artifact_metadata("results/example-project_snap.cf.sha256"),
        Some(artifact.checksum.clone())
    );
}

#[test]
fn legacy_release_cf_is_adapted_to_the_current_contextual_pair() {
    let temp = tempdir().unwrap();
    let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
    let staged = store.root().join("staging/legacy/release.cf");
    fs::create_dir_all(staged.parent().unwrap()).unwrap();
    fs::write(&staged, b"legacy release").unwrap();
    store
        .publish_artifact(
            &staged,
            &ArtifactDestination::new("results/release.cf").unwrap(),
        )
        .unwrap();

    let artifact = restore_cf_artifact(&mut store, "example-project_snap.cf")
        .unwrap()
        .unwrap();

    assert_eq!(
        artifact.metadata.relative_path,
        "results/example-project_snap.cf"
    );
    assert_eq!(
        artifact.checksum.relative_path,
        "results/example-project_snap.cf.sha256"
    );
    assert_eq!(
        fs::read(store.root().join("results/example-project_snap.cf")).unwrap(),
        b"legacy release"
    );
    assert_eq!(
        fs::read_to_string(
            store
                .root()
                .join("results/example-project_snap.cf.sha256")
        )
        .unwrap(),
        format!(
            "{}  example-project_snap.cf\n",
            artifact.metadata.sha256
        )
    );
}

#[test]
fn stale_checksum_cannot_be_hydrated_or_published() {
    fn store_with_pair() -> (tempfile::TempDir, RunStore) {
        let temp = tempdir().unwrap();
        let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
        let staged = store.root().join("staging/release.cf");
        fs::create_dir_all(staged.parent().unwrap()).unwrap();
        fs::write(&staged, b"release").unwrap();
        publish_cf_artifacts(&mut store, &staged, "example-project_snap.cf").unwrap();
        (temp, store)
    }

    let (_temp, mut store) = store_with_pair();
    let replacement = store.root().join("staging/replacement.cf");
    fs::write(&replacement, b"replacement").unwrap();
    store
        .publish_artifact(
            &replacement,
            &ArtifactDestination::new("results/example-project_snap.cf").unwrap(),
        )
        .unwrap();
    assert!(validated_cf_artifact(&store, "example-project_snap.cf").is_err());

    let temp = tempdir().unwrap();
    let mut missing = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
    let staged = missing.root().join("staging/release.cf");
    fs::create_dir_all(staged.parent().unwrap()).unwrap();
    fs::write(&staged, b"release").unwrap();
    missing
        .publish_artifact(
            &staged,
            &ArtifactDestination::new("results/example-project_snap.cf").unwrap(),
        )
        .unwrap();
    assert!(validated_cf_artifact(&missing, "example-project_snap.cf").is_err());

    let (_temp, mut foreign) = store_with_pair();
    let staged = foreign.root().join("staging/foreign.sha256");
    fs::write(
        &staged,
        format!("{}  example-project_snap.cf\n", "b".repeat(64)),
    )
    .unwrap();
    foreign
        .publish_artifact(
            &staged,
            &ArtifactDestination::new("results/example-project_snap.cf.sha256").unwrap(),
        )
        .unwrap();
    assert!(validated_cf_artifact(&foreign, "example-project_snap.cf").is_err());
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
    let junit = root.path().join("junit.xml");
    fs::write(&junit, b"<testsuite/>").unwrap();
    assert!(collect_result_files(root.path(), &[junit.clone(), junit]).is_err());
}

#[test]
fn report_rejects_result_traversal_before_publication() {
    let root = tempdir().expect("results");
    let outside = tempdir().expect("outside");
    let escaped = outside.path().join("results.json");
    fs::write(&escaped, b"{}").expect("escaped");
    assert!(collect_result_files(root.path(), &[escaped]).is_err());
}

#[tokio::test]
async fn allure_combines_syntax_yaxunit_va_once() {
    let workspace = tempdir().unwrap();
    let paths = [
        "results/tests/syntax/attempt-2/junit.xml",
        "results/tests/yaxunit/attempt-1/junit.xml",
        "results/tests/va/v8.test.va.1/attempt-1/va-result.json",
        "results/tests/va/v8.test.va.2/attempt-1/other-result.json",
    ];
    let mut files = Vec::new();
    for (i, path) in paths.iter().enumerate() {
        let file = workspace.path().join(path);
        fs::create_dir_all(file.parent().unwrap()).unwrap();
        fs::write(
            &file,
            if i < 2 {
                format!("<testsuite name=\"suite-{i}\"/>")
            } else {
                format!("{{\"name\":\"group-{i}\"}}")
            },
        )
        .unwrap();
        files.push(file);
    }
    let (endpoint, trace, server) = recording_server(6);
    let publisher = AllurePublisher::for_local_test(
        endpoint,
        "syntax-project".into(),
        workspace.path().join("locks"),
        Duration::from_secs(1),
        Duration::from_secs(1),
    )
    .unwrap();
    let publication = publisher
        .publish(
            ReportRequest {
                results_root: workspace.path().into(),
                results: files,
            },
            PublishMode::Live,
            CancellationToken::new(),
            Instant::now() + Duration::from_secs(5),
        )
        .await
        .unwrap();
    server.join().unwrap();
    let ReportPublication::Published { files, .. } = publication else {
        panic!("published");
    };
    assert_eq!(files.len(), 4);
    let requests = trace.lock().unwrap();
    let uploads = requests
        .iter()
        .filter(|r| r.starts_with("POST /allure-docker-service/send-results"))
        .collect::<Vec<_>>();
    assert_eq!(uploads.len(), 1);
    for name in files {
        assert!(uploads[0].contains(&format!("filename=\"{name}\"")));
    }
    assert!(
        uploads[0].contains("suite-0")
            && uploads[0].contains("suite-1")
            && uploads[0].contains("group-2")
            && uploads[0].contains("group-3")
    );
    assert_eq!(
        requests
            .iter()
            .filter(|r| r.starts_with("GET /allure-docker-service/generate-report"))
            .count(),
        1
    );
}

#[tokio::test]
async fn allure_publishes_junit_retries_with_distinct_names_and_unchanged_contents() {
    let workspace = tempdir().expect("workspace");
    let first = workspace.path().join("tests/yaxunit/attempt-1/junit.xml");
    let second = workspace.path().join("tests/yaxunit/attempt-2/junit.xml");
    let attachment = workspace.path().join("screenshot.png");
    for path in [&first, &second] {
        fs::create_dir_all(path.parent().unwrap()).unwrap();
    }
    fs::write(&first, b"<testsuite name=\"first\"/>").unwrap();
    fs::write(&second, b"<testsuite name=\"second\"/>").unwrap();
    fs::write(&attachment, b"screenshot").unwrap();
    let request = ReportRequest {
        results_root: workspace.path().to_path_buf(),
        results: vec![first.clone(), second.clone(), attachment],
    };
    let (endpoint, trace, server) = recording_server(6);
    let publisher = AllurePublisher::for_local_test(
        endpoint,
        "project".into(),
        workspace.path().join("locks"),
        Duration::from_secs(1),
        Duration::from_secs(1),
    )
    .unwrap();
    let dry_run = publisher
        .publish(
            request.clone(),
            PublishMode::DryRun,
            CancellationToken::new(),
            Instant::now() + Duration::from_secs(5),
        )
        .await
        .expect("retry files must not collide");
    let ReportPublication::DryRun { evidence } = dry_run else {
        panic!("dry run")
    };
    let dry_files =
        serde_json::from_slice::<serde_json::Value>(&evidence.bytes).unwrap()["files"].clone();
    let publication = publisher
        .publish(
            request,
            PublishMode::Live,
            CancellationToken::new(),
            Instant::now() + Duration::from_secs(5),
        )
        .await
        .unwrap();
    server.join().unwrap();
    let ReportPublication::Published { files, .. } = publication else {
        panic!("published")
    };
    assert_eq!(serde_json::json!(files), dry_files);
    assert_ne!(files[0], files[1]);
    assert!(files[0].ends_with(".xml") && files[1].ends_with(".xml"));
    assert_eq!(files[2], "screenshot.png");
    let trace = trace.lock().unwrap();
    let upload = trace
        .iter()
        .find(|request| request.starts_with("POST /allure-docker-service/send-results"))
        .unwrap();
    for name in &files {
        assert!(upload.contains(&format!("filename=\"{name}\"")));
    }
    assert!(upload.contains("<testsuite name=\"first\"/>"));
    assert!(upload.contains("<testsuite name=\"second\"/>"));
    assert_eq!(fs::read(first).unwrap(), b"<testsuite name=\"first\"/>");
    assert_eq!(fs::read(second).unwrap(), b"<testsuite name=\"second\"/>");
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

fn run_allure_probe(endpoint: &Url, auth: bool) -> (bool, String) {
    use std::process::{Command, Stdio};
    let mut child = Command::new(env!("CARGO_BIN_EXE_v8-ci"))
        .arg("allure-check")
        .stdin(Stdio::piped())
        .stdout(Stdio::piped())
        .stderr(Stdio::piped())
        .spawn()
        .unwrap();
    let mut input = serde_json::json!({"service_url": endpoint.as_str()});
    if auth {
        input["username"] = "test-admin".into();
        input["password"] = "do-not-print".into();
    }
    child
        .stdin
        .take()
        .unwrap()
        .write_all(input.to_string().as_bytes())
        .unwrap();
    let output = child.wait_with_output().unwrap();
    let message = format!(
        "{}{}",
        String::from_utf8_lossy(&output.stdout),
        String::from_utf8_lossy(&output.stderr)
    );
    assert!(!message.contains("do-not-print") && !message.contains("private-cookie"));
    (output.status.success(), message)
}

#[test]
fn allure_check_reports_server_protection_and_refuses_viewer_without_writes() {
    for (enabled, status, body, expected) in [
        (true, "401 Unauthorized", "do-not-print", "Неверный логин"),
        (true, "200 OK", r#"{"data":{"roles":["viewer"]}}"#, "Viewer"),
        (true, "404 Not Found", "{}", "отключена"),
        (false, "401 Unauthorized", "{}", "включена"),
        (
            false,
            "200 OK",
            r#"{"data":{"security_enabled":1}}"#,
            "включена",
        ),
        (
            false,
            "200 OK",
            r#"{"data":{"security_enabled":0}}"#,
            "отключена",
        ),
    ] {
        let (endpoint, trace, server) = scripted_status_server(vec![
            ("200 OK", br#"{"data":{"version":"2.44.0"}}"#.to_vec()),
            (status, body.as_bytes().to_vec()),
        ]);
        let (ok, msg) = run_allure_probe(&endpoint, enabled);
        assert!(msg.contains(expected), "{msg}");
        assert_eq!(ok, !enabled && body.contains(":0"));
        server.join().unwrap();
        assert_eq!(trace.lock().unwrap().len(), 2);
    }
}

fn protected_allure_server(
    count: usize,
) -> (Url, Arc<Mutex<Vec<String>>>, std::thread::JoinHandle<()>) {
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    let endpoint = Url::parse(&format!("http://{}/proxy", listener.local_addr().unwrap())).unwrap();
    let trace = Arc::new(Mutex::new(Vec::new()));
    let record = trace.clone();
    let server = std::thread::spawn(move || {
        for _ in 0..count {
            let (mut stream, _) = listener.accept().unwrap();
            let request = String::from_utf8(read_http_request(&mut stream)).unwrap();
            let line = request.lines().next().unwrap();
            assert!(line.contains(" /proxy/allure-docker-service/"));
            let (extra, body) = if line.contains("/login ") {
                (
                    "Set-Cookie: access_token_cookie=private-cookie; Path=/; HttpOnly\r\nSet-Cookie: csrf_access_token=csrf-value; Path=/\r\nSet-Cookie: refresh_token_cookie=unused; Path=/\r\n",
                    r#"{"data":{"roles":["admin"]}}"#,
                )
            } else if line.contains("/version ") {
                ("", r#"{"data":{"version":"2.44.0"}}"#)
            } else if line.contains("/generate-report?") {
                (
                    "",
                    r#"{"data":{"report_url":"https://reports.invalid/report"}}"#,
                )
            } else if line.contains("/emailable-report/") {
                ("Content-Type: text/html\r\n", "<html>ok</html>")
            } else {
                ("", r#"{"data":{"projects":{},"security_enabled":1}}"#)
            };
            record.lock().unwrap().push(request);
            write!(
                stream,
                "HTTP/1.1 200 OK\r\n{extra}Content-Length: {}\r\nConnection: close\r\n\r\n{body}",
                body.len()
            )
            .unwrap();
        }
    });
    (endpoint, trace, server)
}

#[test]
fn allure_check_uses_protected_read_and_preserves_url_prefix() {
    let (endpoint, trace, server) = protected_allure_server(3);
    let (ok, msg) = run_allure_probe(&endpoint, true);
    assert!(
        ok && msg.contains("2.44.0") && msg.contains("Admin"),
        "{msg}"
    );
    server.join().unwrap();
    let trace = trace.lock().unwrap();
    assert!(
        trace[2].starts_with("GET ") && trace[2].contains("access_token_cookie=private-cookie")
    );
}

#[test]
fn allure_check_refuses_login_redirect_and_expired_session() {
    for (status, expected) in [
        ("302 Found", "перенаправляет"),
        ("401 Unauthorized", "истекла"),
    ] {
        let (endpoint, trace, server) = scripted_status_server(vec![
            ("200 OK", br#"{"data":{"version":"2.44.0"}}"#.to_vec()),
            (
                "200 OK\r\nSet-Cookie: access_token_cookie=private-cookie; Path=/\r\nSet-Cookie: csrf_access_token=csrf; Path=/",
                br#"{"data":{"roles":["admin"]}}"#.to_vec(),
            ),
            (status, b"private-cookie".to_vec()),
        ]);
        let (ok, msg) = run_allure_probe(&endpoint, true);
        assert!(!ok && msg.contains(expected), "{msg}");
        server.join().unwrap();
        assert_eq!(trace.lock().unwrap().len(), 3);
    }
}

#[tokio::test]
async fn allure_auth_does_not_publish_login_material_in_report_url() {
    let (endpoint, _, _server) = scripted_status_server(vec![
        (
            "200 OK\r\nSet-Cookie: access_token_cookie=private-cookie; Path=/\r\nSet-Cookie: csrf_access_token=csrf; Path=/",
            br#"{"data":{"roles":["admin"]}}"#.to_vec(),
        ),
        ("200 OK", br#"{"data":{"projects":{"p":{}}}}"#.to_vec()),
        ("200 OK", vec![]),
        ("200 OK", vec![]),
        (
            "200 OK",
            br#"{"data":{"report_url":"https://reports.invalid/private-cookie"}}"#.to_vec(),
        ),
    ]);
    let work = tempdir().unwrap();
    let result = work.path().join("result.json");
    fs::write(&result, b"{}").unwrap();
    let publisher = AllurePublisher::for_local_test(
        endpoint,
        "p".into(),
        work.path().join("locks"),
        Duration::from_secs(3),
        Duration::from_secs(1),
    )
    .unwrap()
    .with_auth(Some(v8_ci::config::AllureAuth {
        username: SecretString::new("tester"),
        password: SecretString::new("do-not-print"),
    }));
    let publication = publisher
        .publish(
            ReportRequest {
                results_root: work.path().to_owned(),
                results: vec![result],
            },
            PublishMode::Live,
            CancellationToken::new(),
            Instant::now() + Duration::from_secs(5),
        )
        .await;
    assert!(!format!("{publication:?}").contains("private-cookie"));
}

#[tokio::test]
async fn allure_auth_covers_every_publication_request_and_never_reuses_login() {
    let (endpoint, trace, server) = protected_allure_server(14);
    let work = tempdir().unwrap();
    let result = work.path().join("result.json");
    fs::write(&result, b"{}").unwrap();
    let publisher = AllurePublisher::for_local_test(
        endpoint,
        "p".into(),
        work.path().join("locks"),
        Duration::from_secs(3),
        Duration::from_secs(1),
    )
    .unwrap()
    .with_auth(Some(v8_ci::config::AllureAuth {
        username: SecretString::new("tester"),
        password: SecretString::new("do-not-print"),
    }));
    for _ in 0..2 {
        let publication = publisher
            .publish(
                ReportRequest {
                    results_root: work.path().to_owned(),
                    results: vec![result.clone()],
                },
                PublishMode::Live,
                CancellationToken::new(),
                Instant::now() + Duration::from_secs(5),
            )
            .await
            .unwrap();
        assert!(matches!(
            publication,
            ReportPublication::Published {
                emailable: EmailableReport::Available { .. },
                ..
            }
        ));
        assert!(!format!("{publication:?}").contains("private-cookie"));
    }
    server.join().unwrap();
    for requests in trace.lock().unwrap().chunks(7) {
        assert!(requests[0].starts_with("POST /proxy/allure-docker-service/login "));
        assert!(!requests[0].contains("private-cookie"));
        assert!(requests[0].contains("do-not-print"));
        for request in &requests[1..] {
            assert!(request.contains("access_token_cookie=private-cookie"));
            assert!(!request.contains("do-not-print") && !request.contains("unused"));
            if request.starts_with("POST ") {
                assert!(request.to_lowercase().contains("x-csrf-token: csrf-value"));
            }
        }
    }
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
async fn gitflic_uploads_cf_and_checksum_to_generic_registry_and_links_release() {
    let request = direct_release_request(
        RefKind::Branch,
        "develop",
        "example-project snapshot",
    );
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
            b"{\"page\":{\"size\":10,\"totalElements\":0,\"totalPages\":0,\"number\":0}}".to_vec(),
        ),
        (
            "200 OK",
            b"{\"name\":\"snapshot-0123456789ab\",\"commitId\":\"0123456789abcdef\"}".to_vec(),
        ),
        (
            "200 OK",
            b"{\"id\":\"r1\",\"tagName\":\"snapshot-0123456789ab\",\"commitId\":\"0123456789abcdef\",\"preRelease\":true,\"attachmentFiles\":null}".to_vec(),
        ),
    ]);
    let publisher = GitFlicPublisher::for_local_test(
        endpoint,
        "group/project".into(),
        "secret-token".into(),
        Duration::from_secs(1),
    )
    .unwrap()
    .with_registry_token("registry-secret".into());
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
    assert_eq!(trace.len(), 7);
    assert!(trace[0].starts_with("GET /project/group/project/tag/snapshot-0123456789ab "));
    assert!(trace[1].starts_with("GET /project/group/project/tag?size=100&page=0 "));
    assert!(trace[3].starts_with("POST /project/group/project/tag/create "));
    assert!(trace[4].starts_with(
        "PUT /project/group/project/package/-/generic/project/0.74565.6785451/example-project_snap.cf "
    ));
    assert!(trace[5].starts_with(
        "PUT /project/group/project/package/-/generic/project/0.74565.6785451/example-project_snap.cf.sha256 "
    ));
    assert!(trace[4].ends_with("\r\n\r\nrelease"));
    assert!(trace[5].ends_with(String::from_utf8_lossy(&request.files[1].bytes).as_ref()));
    assert!(trace[2].starts_with("GET /project/group/project/release?size=100&page=0 "));
    assert!(trace[6].starts_with("POST /project/group/project/release "));
    assert!(trace[6].contains("[example-project_snap.cf](https://registry.gitflic.test/"));
    assert!(
        trace[6]
            .contains("[example-project_snap.cf.sha256](https://registry.gitflic.test/")
    );
    assert!(
        trace
            .iter()
            .all(|request| !request.contains("multipart/form-data"))
    );
    assert!(trace.iter().all(|request| !request.contains(".zip")));
    for (index, request) in trace.iter().enumerate() {
        let expected = if matches!(index, 4 | 5) {
            "authorization: token registry-secret"
        } else {
            "authorization: token secret-token"
        };
        assert!(request.to_ascii_lowercase().contains(expected));
    }
    assert!(
        trace[3]
            .to_ascii_lowercase()
            .contains("content-type: application/json")
    );
    assert!(
        trace[6]
            .to_ascii_lowercase()
            .contains("content-type: application/json")
    );
}

#[tokio::test]
async fn gitflic_rejects_release_without_attachment_evidence_before_package_put() {
    let request = direct_release_request(RefKind::Tag, "v1.1.1.2", "v1.1.1.2");
    let release = serde_json::json!({
        "id": "r1",
        "tagName": "v1.1.1.2",
        "commitId": "0123456789abcdef",
        "preRelease": false,
        "description": generic_description("v1.1.1.2", "1.1.1.2", "1_1_1_2.cf")
    });
    let (endpoint, trace, server) = scripted_status_server(vec![
        (
            "200 OK",
            b"{\"name\":\"v1.1.1.2\",\"commitId\":\"0123456789abcdef\"}".to_vec(),
        ),
        ("200 OK", serde_json::to_vec(&[release]).unwrap()),
    ]);
    let publisher = GitFlicPublisher::for_local_test(
        endpoint,
        "group/project".into(),
        "token".into(),
        Duration::from_secs(1),
    )
    .unwrap();

    let result = publisher
        .publish(
            request,
            PublishMode::Live,
            CancellationToken::new(),
            Instant::now() + Duration::from_secs(3),
        )
        .await;

    assert!(result.is_err());
    server.join().unwrap();
    let trace = trace.lock().unwrap();
    assert_eq!(trace.len(), 2);
    assert!(!trace.iter().any(|request| request.starts_with("PUT ")));
}

#[tokio::test]
async fn gitflic_reconciles_lowercase_api_commit_for_uppercase_ci_sha() {
    let mut request = direct_release_request(RefKind::Branch, "develop", "snapshot");
    request.context.commit_sha = "ABCDEF1234567890".into();
    let version = "0.11259375.1193046";
    let release = serde_json::json!({
        "id": "current",
        "tagName": "snapshot-abcdef123456",
        "commitId": "abcdef1234567890",
        "preRelease": true,
        "description": generic_description("snapshot", version, "example-project_snap.cf"),
        "attachmentFiles": []
    });
    let (endpoint, _, server) = scripted_status_server(vec![
        (
            "200 OK",
            b"{\"name\":\"snapshot-abcdef123456\",\"commitId\":\"abcdef1234567890\"}".to_vec(),
        ),
        ("200 OK", serde_json::to_vec(&[release]).unwrap()),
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
            request,
            PublishMode::Live,
            CancellationToken::new(),
            Instant::now() + Duration::from_secs(3),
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
async fn gitflic_rejects_a_self_confirming_foreign_branch_pair() {
    let mut request = direct_release_request(
        RefKind::Branch,
        "develop",
        "example-project snapshot",
    );
    let cf_hash = request.files[0].metadata.sha256.clone();
    let checksum = cf_checksum_contents(&cf_hash, "other_snap.cf").unwrap();
    request.files[0].metadata.relative_path = "results/other_snap.cf".into();
    request.files[1].metadata.relative_path = "results/other_snap.cf.sha256".into();
    request.files[1].metadata.size = checksum.len() as u64;
    request.files[1].metadata.sha256 = format!("{:x}", Sha256::digest(&checksum));
    request.files[1].bytes = checksum;
    let publisher = GitFlicPublisher::for_local_test(
        Url::parse("http://127.0.0.1:9/").unwrap(),
        "group/project".into(),
        "token".into(),
        Duration::from_millis(10),
    )
    .unwrap();

    let result = publisher
        .publish(
            request,
            PublishMode::DryRun,
            CancellationToken::new(),
            Instant::now() + Duration::from_secs(1),
        )
        .await;

    assert!(result.is_err(), "foreign project pair must be rejected");
}

#[tokio::test]
async fn gitflic_uploads_the_exact_pair_for_every_supported_tag_form() {
    for tag in ["1.1.5.1", "1_1_5_1", "v1.1.5.1", "v1_1_5_1"] {
        let request = direct_release_request(RefKind::Tag, tag, tag);
        let release = format!(
            "{{\"id\":\"r1\",\"tagName\":\"{tag}\",\"commitId\":\"0123456789abcdef\",\"preRelease\":false,\"attachmentFiles\":[]}}"
        );
        let (endpoint, trace, server) = scripted_status_server(vec![
            (
                "200 OK",
                format!("{{\"name\":\"{tag}\",\"commitId\":\"0123456789abcdef\"}}").into_bytes(),
            ),
            ("200 OK", b"[]".to_vec()),
            ("200 OK", release.into_bytes()),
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
                request,
                PublishMode::Live,
                CancellationToken::new(),
                Instant::now() + Duration::from_secs(3),
            )
            .await
            .unwrap();

        assert!(matches!(
            publication,
            ReleasePublication::Published { uploaded: true, .. }
        ));
        server.join().unwrap();
        let trace = trace.lock().unwrap();
        assert_eq!(trace.len(), 5);
        assert!(trace[2].starts_with(
            "PUT /project/group/project/package/-/generic/project/1.1.5.1/1_1_5_1.cf "
        ));
        assert!(trace[3].starts_with(
            "PUT /project/group/project/package/-/generic/project/1.1.5.1/1_1_5_1.cf.sha256 "
        ));
        assert!(!trace.iter().any(|request| request.contains(".zip")));
    }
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
        let (mut release_list, _) = listener.accept().unwrap();
        read_http_request(&mut release_list);
        send_fixture_response(&mut release_list, "200 OK", b"[]");
        let (mut package_list, _) = listener.accept().unwrap();
        read_http_request(&mut package_list);
        send_fixture_response(
            &mut package_list,
            "200 OK",
            br#"{"page":{"number":0,"totalPages":0,"totalElements":0}}"#,
        );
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
    let publication = publisher
        .publish(
            direct_release_request(RefKind::Tag, "v1.1.1.2", "v1.1.1.2"),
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
        let tag = b"{\"name\":\"v1.1.1.2\",\"commitId\":\"0123456789abcdef\"}";
        let (mut stream, _) = listener.accept().unwrap();
        read_http_request(&mut stream);
        write!(stream, "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n", tag.len()).unwrap();
        stream.write_all(tag).unwrap();
        let (mut stream, _) = listener.accept().unwrap();
        read_http_request(&mut stream);
        write!(stream, "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 2\r\nConnection: close\r\n\r\n[]").unwrap();
        let mut package = LegacyGitFlicPackageFixture::default();
        let (mut stream, _) = listener.accept().unwrap();
        let request = read_http_request(&mut stream);
        send_fixture_response(
            &mut stream,
            "200 OK",
            &package.read(&String::from_utf8_lossy(&request)).unwrap(),
        );
        for _ in 0..2 {
            let (mut stream, _) = listener.accept().unwrap();
            let request = read_http_request(&mut stream);
            package.upload(&String::from_utf8_lossy(&request));
            write!(
                stream,
                "HTTP/1.1 201 Created\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
            )
            .unwrap();
        }
        for _ in 0..4 {
            let (mut stream, _) = listener.accept().unwrap();
            let request = read_http_request(&mut stream);
            send_fixture_response(
                &mut stream,
                "200 OK",
                &package.read(&String::from_utf8_lossy(&request)).unwrap(),
            );
        }
        let (mut create, _) = listener.accept().unwrap();
        let create_request = read_http_request(&mut create);
        let create_request = String::from_utf8_lossy(&create_request);
        let create_body = create_request.split_once("\r\n\r\n").unwrap().1;
        let description =
            serde_json::from_str::<serde_json::Value>(create_body).unwrap()["description"].clone();
        std::thread::sleep(Duration::from_millis(100));
        drop(create);
        let body = serde_json::to_vec(&[serde_json::json!({
            "id": "r1",
            "tagName": "v1.1.1.2",
            "commitId": "0123456789abcdef",
            "preRelease": false,
            "description": description,
            "attachmentFiles": []
        })])
        .unwrap();
        let (mut reconcile, _) = listener.accept().unwrap();
        read_http_request(&mut reconcile);
        write!(reconcile, "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n", body.len()).unwrap();
        reconcile.write_all(&body).unwrap();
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
            direct_release_request(RefKind::Tag, "v1.1.1.2", "v1.1.1.2"),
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
    let release = serde_json::json!({
        "id": "r-old",
        "tagName": "v1.1.1.2",
        "commitId": "0123456789abcdef",
        "preRelease": false,
        "description": generic_description("v1.1.1.2", "1.1.1.2", "1_1_1_2.cf"),
        "attachmentFiles": []
    });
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
            direct_release_request(RefKind::Tag, "v1.1.1.2", "v1.1.1.2"),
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
async fn gitflic_snapshot_retention_deletes_releases_and_stale_tags() {
    let version = "0.11259375.1193046";
    let current = serde_json::json!({
        "id": "current",
        "tagName": "snapshot-abcdef123456",
        "commitId": "abcdef1234567890",
        "preRelease": true,
        "description": generic_description("snapshot", version, "example-project_snap.cf"),
        "attachmentFiles": []
    });
    let old = |id: &str, created_at: &str| {
        format!(
            "{{\"id\":\"{id}\",\"tagName\":\"snapshot-{id}\",\"commitId\":\"{id}\",\"createdAt\":\"{created_at}\",\"preRelease\":true,\"attachmentFiles\":[{{\"name\":\"old.bin\",\"size\":1,\"hashSha256\":\"{}\",\"uuid\":\"{id}-file\"}}]}}",
            "b".repeat(64)
        )
    };
    let tags = serde_json::json!({
        "_embedded": {"tagList": [
            {"name": "snapshot-abcdef123456", "commitId": "ABCDEF1234567890"},
            {"name": "snapshot-111111111111", "commitId": "111111111111"},
            {"name": "snapshot-222222222222", "commitId": "222222222222"},
            {"name": "snapshot-333333333333", "commitId": "333333333333"},
            {"name": "snapshot-candidate", "commitId": "candidate"},
            {"name": "1.2.3", "commitId": "version"}
        ]},
        "page": {"totalPages": 1}
    });
    let (endpoint, trace, server) = scripted_status_server(vec![
        (
            "200 OK",
            b"{\"name\":\"snapshot-abcdef123456\",\"commitId\":\"abcdef1234567890\"}".to_vec(),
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
        ("200 OK", serde_json::to_vec(&tags).unwrap()),
        ("200 OK", b"{\"username\":\"ci-user\"}".to_vec()),
        (
            "200 OK",
            b"{\"httpTransportUrl\":\"https://gitflic.ru/project/group/project.git\"}".to_vec(),
        ),
    ]);
    let process = Arc::new(RecordingProcess::default());
    let publisher = GitFlicPublisher::for_local_test(
        endpoint,
        "group/project".into(),
        "tok&en%PATH%!".into(),
        Duration::from_secs(1),
    )
    .unwrap()
    .with_process_for_test(process.clone())
    .with_snapshot_retention(2);
    let mut request = direct_release_request(RefKind::Branch, "develop", "snapshot");
    request.context.commit_sha = "ABCDEF1234567890".into();
    let publication = publisher
        .publish(
            request,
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
    assert!(retention.retained_git_tags.is_empty());
    assert_eq!(
        retention.deleted_git_tags,
        ["snapshot-222222222222", "snapshot-333333333333"]
    );
    server.join().unwrap();
    let trace = trace.lock().unwrap();
    assert!(trace[3].starts_with("DELETE /project/group/project/release/222222222222/file "));
    assert!(trace[4].starts_with("DELETE /project/group/project/release/222222222222 "));
    assert!(trace[5].starts_with("GET /project/group/project/tag?size=100&page=0 "));
    assert!(trace[6].starts_with("GET /user/me "));
    assert!(trace[7].starts_with("GET /project/group/project "));
    let requests = process.requests.lock().unwrap();
    assert_eq!(requests.len(), 2);
    let deleted = requests
        .iter()
        .map(|request| {
            let debug = format!("{request:?}");
            assert!(!debug.contains("token"));
            assert!(!debug.contains("ci-user"));
            assert!(request.executable.is_absolute());
            assert_eq!(request.args[0], "push");
            assert_eq!(
                request.args[1],
                "https://gitflic.ru/project/group/project.git"
            );
            assert_eq!(
                request.env.get(&OsString::from("GIT_TERMINAL_PROMPT")),
                Some(&OsString::from("0"))
            );
            assert!(request.env.contains_key(&OsString::from("GIT_ASKPASS")));
            assert!(format!("{:?}", request.sensitivity).starts_with("Sensitive("));
            request.args[2].to_string_lossy().into_owned()
        })
        .collect::<Vec<_>>();
    assert_eq!(
        deleted,
        [
            ":refs/tags/snapshot-222222222222",
            ":refs/tags/snapshot-333333333333"
        ]
    );
    assert!(
        requests
            .iter()
            .all(|request| request.args.iter().all(|arg| {
                let arg = arg.to_string_lossy();
                !arg.contains("token") && !arg.contains('*') && !arg.contains("--force")
            }))
    );
    let askpass_outputs = process.askpass_outputs.lock().unwrap();
    assert!(
        askpass_outputs
            .iter()
            .all(|(username, password)| username.trim() == "ci-user"
                && password.trim() == "tok&en%PATH%!"),
        "{askpass_outputs:?}"
    );
    assert!(process.askpass_bytes.lock().unwrap().iter().all(|bytes| {
        let text = String::from_utf8_lossy(bytes);
        !text.contains("ci-user") && !text.contains("tok&en%PATH%!")
    }));
    assert!(requests.iter().all(|request| !request.cwd.exists()));
}

#[tokio::test]
async fn gitflic_tag_publication_never_runs_snapshot_retention() {
    let request = direct_release_request(RefKind::Tag, "1.1.1.2", "release");
    let complete = serde_json::to_vec(&[serde_json::json!({
        "id": "r1",
        "tagName": "1.1.1.2",
        "commitId": "0123456789abcdef",
        "preRelease": false,
        "description": generic_description("release", "1.1.1.2", "1_1_1_2.cf"),
        "attachmentFiles": []
    })])
    .unwrap();
    let (endpoint, trace, server) = scripted_status_server(vec![
        (
            "200 OK",
            b"{\"name\":\"1.1.1.2\",\"commitId\":\"0123456789abcdef\"}".to_vec(),
        ),
        ("200 OK", complete),
    ]);
    let process = Arc::new(RecordingProcess::default());
    let publisher = GitFlicPublisher::for_local_test(
        endpoint,
        "group/project".into(),
        "token".into(),
        Duration::from_secs(1),
    )
    .unwrap()
    .with_process_for_test(process.clone())
    .with_snapshot_retention(2);

    let publication = publisher
        .publish(
            request,
            PublishMode::Live,
            CancellationToken::new(),
            Instant::now() + Duration::from_secs(3),
        )
        .await
        .unwrap();

    assert!(
        matches!(publication, ReleasePublication::Published { retention, .. } if retention == Default::default())
    );
    server.join().unwrap();
    assert_eq!(trace.lock().unwrap().len(), 2);
    assert!(process.requests.lock().unwrap().is_empty());
    assert!(automatic_snapshot_tag("snapshot-0123456789ab"));
    assert!(!automatic_snapshot_tag("snapshot-ABCDEF123456"));
    assert!(!automatic_snapshot_tag("snapshot-0123456789a"));
    assert!(!automatic_snapshot_tag("snapshot-0123456789abc"));
    assert!(!automatic_snapshot_tag("snapshot-candidate"));
    assert!(!automatic_snapshot_tag("1.2.3"));

    let mut automatic = direct_release_request(RefKind::Branch, "develop", "snapshot");
    automatic.context.ref_kind = RefKind::Tag;
    automatic.context.ref_name = "snapshot-0123456789ab".into();
    let rejected = GitFlicPublisher::for_local_test(
        Url::parse("http://127.0.0.1:9/").unwrap(),
        "group/project".into(),
        "token".into(),
        Duration::from_millis(10),
    )
    .unwrap()
    .publish(
        automatic,
        PublishMode::Live,
        CancellationToken::new(),
        Instant::now() + Duration::from_secs(1),
    )
    .await;
    assert!(rejected.is_err());
}

#[tokio::test]
async fn failed_snapshot_tag_push_is_not_reported_as_deleted() {
    let request = direct_release_request(RefKind::Branch, "develop", "snapshot");
    let current_release = serde_json::json!({
        "id": "current",
        "tagName": "snapshot-0123456789ab",
        "commitId": "0123456789abcdef",
        "preRelease": true,
        "description": generic_description("snapshot", "0.74565.6785451", "example-project_snap.cf"),
        "attachmentFiles": []
    });
    let tags = serde_json::json!({
        "_embedded": {"tagList": [
            {"name": "snapshot-0123456789ab", "commitId": "0123456789abcdef"},
            {"name": "snapshot-222222222222", "commitId": "222222222222"}
        ]},
        "page": {"totalPages": 1}
    });
    let (endpoint, _, server) = scripted_status_server(vec![
        (
            "200 OK",
            b"{\"name\":\"snapshot-0123456789ab\",\"commitId\":\"0123456789abcdef\"}".to_vec(),
        ),
        ("200 OK", format!("[{current_release}]").into_bytes()),
        ("200 OK", format!("[{current_release}]").into_bytes()),
        ("200 OK", serde_json::to_vec(&tags).unwrap()),
        ("200 OK", b"{\"username\":\"ci-user\"}".to_vec()),
        (
            "200 OK",
            b"{\"httpTransportUrl\":\"https://gitflic.ru/project/group/project.git\"}".to_vec(),
        ),
    ]);
    let process = Arc::new(FailingProcess::default());
    let publisher = GitFlicPublisher::for_local_test(
        endpoint,
        "group/project".into(),
        "secret-token".into(),
        Duration::from_secs(1),
    )
    .unwrap()
    .with_process_for_test(process.clone())
    .with_snapshot_retention(1);

    let error = publisher
        .publish(
            request,
            PublishMode::Live,
            CancellationToken::new(),
            Instant::now() + Duration::from_secs(3),
        )
        .await
        .unwrap_err();

    server.join().unwrap();
    assert_eq!(process.calls.load(Ordering::SeqCst), 1);
    assert_eq!(
        error.to_string(),
        "remote service returned an invalid response: GitFlic snapshot tag deletion failed"
    );
    assert!(!error.to_string().contains("secret-token"));
}

#[tokio::test]
async fn gitflic_snapshot_retention_deletes_only_the_exact_tag_in_a_bare_repo() {
    let workspace = tempdir().unwrap();
    let bare = workspace.path().join("remote.git");
    let source = workspace.path().join("source");
    fs::create_dir(&source).unwrap();
    let git = |args: &[&str], cwd: &std::path::Path| {
        let status = std::process::Command::new("git")
            .args(args)
            .current_dir(cwd)
            .status()
            .unwrap();
        assert!(status.success());
    };
    git(
        &["init", "--bare", bare.to_str().unwrap()],
        workspace.path(),
    );
    git(&["init"], &source);
    git(&["config", "user.email", "ci@example.invalid"], &source);
    git(&["config", "user.name", "CI"], &source);
    fs::write(source.join("file"), b"content").unwrap();
    git(&["add", "file"], &source);
    git(&["commit", "-m", "initial"], &source);
    git(&["tag", "snapshot-111111111111"], &source);
    git(&["tag", "snapshot-222222222222"], &source);
    git(&["tag", "1.2.3"], &source);
    git(&["push", bare.to_str().unwrap(), "--tags"], &source);

    let request = direct_release_request(RefKind::Branch, "develop", "snapshot");
    let current_release = serde_json::json!({
        "id": "current",
        "tagName": "snapshot-0123456789ab",
        "commitId": "0123456789abcdef",
        "preRelease": true,
        "description": generic_description("snapshot", "0.74565.6785451", "example-project_snap.cf"),
        "attachmentFiles": []
    });
    let tags = serde_json::json!({
        "_embedded": {"tagList": [
            {"name": "snapshot-0123456789ab", "commitId": "0123456789abcdef"},
            {"name": "snapshot-111111111111", "commitId": "111111111111"},
            {"name": "snapshot-222222222222", "commitId": "222222222222"},
            {"name": "1.2.3", "commitId": "version"}
        ]},
        "page": {"totalPages": 1}
    });
    let file_url = Url::from_file_path(&bare).unwrap().to_string();
    let (endpoint, _, server) = scripted_status_server(vec![
        (
            "200 OK",
            b"{\"name\":\"snapshot-0123456789ab\",\"commitId\":\"0123456789abcdef\"}".to_vec(),
        ),
        ("200 OK", format!("[{current_release}]").into_bytes()),
        ("200 OK", format!("[{current_release}]").into_bytes()),
        ("200 OK", serde_json::to_vec(&tags).unwrap()),
        ("200 OK", b"{\"username\":\"ci-user\"}".to_vec()),
        (
            "200 OK",
            serde_json::to_vec(&serde_json::json!({"httpTransportUrl": file_url})).unwrap(),
        ),
    ]);
    let publisher = GitFlicPublisher::for_local_test(
        endpoint,
        "group/project".into(),
        "test-token".into(),
        Duration::from_secs(1),
    )
    .unwrap()
    .with_snapshot_retention(1);

    let publication = publisher
        .publish(
            request,
            PublishMode::Live,
            CancellationToken::new(),
            Instant::now() + Duration::from_secs(10),
        )
        .await
        .unwrap();

    server.join().unwrap();
    let ReleasePublication::Published { retention, .. } = publication else {
        panic!("published")
    };
    assert_eq!(
        retention.deleted_git_tags,
        ["snapshot-111111111111", "snapshot-222222222222"]
    );
    let refs = std::process::Command::new("git")
        .args(["--git-dir", bare.to_str().unwrap(), "tag", "--list"])
        .output()
        .unwrap();
    assert!(refs.status.success());
    assert_eq!(String::from_utf8(refs.stdout).unwrap(), "1.2.3\n");
}

#[test]
fn legacy_release_retention_without_deleted_git_tags_deserializes() {
    let retention: v8_ci::integrations::ReleaseRetention = serde_json::from_str(
        r#"{"deleted_release_objects":1,"deleted_attachments":2,"retained_git_tags":["legacy"]}"#,
    )
    .unwrap();
    assert_eq!(retention.deleted_release_objects, 1);
    assert!(retention.deleted_git_tags.is_empty());
    assert_eq!(retention.deleted_package_versions, 0);
}

#[tokio::test]
async fn gitflic_rejects_an_existing_tag_at_a_foreign_commit() {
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
            direct_release_request(RefKind::Tag, "v1.1.1.2", "v1.1.1.2"),
            PublishMode::Live,
            CancellationToken::new(),
            Instant::now() + Duration::from_secs(3),
        )
        .await;
    assert!(result.is_err());
    server.join().unwrap();
    assert_eq!(trace.lock().unwrap().len(), 1);
}

fn send_fixture_response(stream: &mut std::net::TcpStream, status: &str, body: &[u8]) {
    write!(
        stream,
        "HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n",
        body.len()
    ).unwrap();
    stream.write_all(body).unwrap();
}

#[derive(Default)]
struct LegacyGitFlicPackageFixture {
    version: Option<String>,
    files: std::collections::BTreeMap<String, Vec<u8>>,
}

impl LegacyGitFlicPackageFixture {
    fn observe_release(&mut self, body: &[u8]) {
        let text = String::from_utf8_lossy(body);
        let Some((_, after)) = text.split_once("/project/group/project/package/-/generic/project/")
        else {
            return;
        };
        let Some((version, rest)) = after.split_once('/') else {
            return;
        };
        let Some((name, _)) = rest.split_once(')') else {
            return;
        };
        if !name.ends_with(".cf") {
            return;
        }
        let binary = b"release".to_vec();
        let sha = format!("{:x}", Sha256::digest(&binary));
        self.version = Some(version.to_owned());
        self.files.insert(name.to_owned(), binary);
        self.files.insert(
            format!("{name}.sha256"),
            cf_checksum_contents(&sha, name).unwrap(),
        );
    }

    fn read(&self, request: &str) -> Option<Vec<u8>> {
        use serde_json::json;
        let path = request
            .lines()
            .next()?
            .strip_prefix("GET ")?
            .split_whitespace()
            .next()?;
        if path.starts_with("/registry/project/group/project/package/legacy-fixture/") {
            let version = self.version.as_deref()?;
            assert!(path.ends_with(version));
            return Some(json!({
                "version":version,
                "packageFiles": self.files.keys().map(|name| json!({"name":name})).collect::<Vec<_>>(),
            }).to_string().into_bytes());
        }
        if path.starts_with("/registry/project/group/project/package?") {
            return Some(if self.version.is_some() {
                json!({"_embedded":{"simplePackageInfoModelList":[{"id":"legacy-fixture","name":"project","type":"generic"}]},"page":{"number":0,"totalPages":1}})
            } else {
                json!({"page":{"number":0,"totalPages":0,"totalElements":0}})
            }.to_string().into_bytes());
        }
        let (version, filename) = path
            .strip_prefix("/project/group/project/package/-/generic/project/")?
            .split_once('/')?;
        if Some(version) != self.version.as_deref() {
            return None;
        }
        self.files.get(filename).cloned()
    }

    fn upload(&mut self, request: &str) {
        let relevant = request
            .lines()
            .next()
            .unwrap()
            .split_whitespace()
            .nth(1)
            .unwrap();
        let (version, filename) = relevant.rsplit_once('/').unwrap();
        let version = version.rsplit('/').next().unwrap();
        self.version = Some(version.to_owned());
        self.files.insert(
            filename.to_owned(),
            request
                .split_once("\r\n\r\n")
                .unwrap()
                .1
                .as_bytes()
                .to_vec(),
        );
    }
}

fn scripted_status_server(
    responses: Vec<(&'static str, Vec<u8>)>,
) -> (Url, Arc<Mutex<Vec<String>>>, std::thread::JoinHandle<()>) {
    scripted_gitflic_server(responses, true)
}

fn scripted_gitflic_server(
    responses: Vec<(&'static str, Vec<u8>)>,
    legacy_cf_fixture: bool,
) -> (Url, Arc<Mutex<Vec<String>>>, std::thread::JoinHandle<()>) {
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    let endpoint = Url::parse(&format!("http://{}/", listener.local_addr().unwrap())).unwrap();
    let trace = Arc::new(Mutex::new(Vec::new()));
    let server_trace = Arc::clone(&trace);
    let server = std::thread::spawn(move || {
        let mut responses = std::collections::VecDeque::from(responses);
        let mut package = LegacyGitFlicPackageFixture::default();
        let mut releases_seen = 0;
        let mut package_checked = false;
        while responses.front().is_some()
            || (legacy_cf_fixture && releases_seen > 0 && !package_checked)
        {
            let (mut stream, _) = listener.accept().unwrap();
            let bytes = read_http_request(&mut stream);
            let request = String::from_utf8_lossy(&bytes).into_owned();
            if legacy_cf_fixture
                && releases_seen == 1
                && let Some(body) = package.read(&request)
            {
                if request.contains("/package/-/generic/")
                    && request.lines().next().unwrap().contains(".sha256 ")
                {
                    package_checked = true;
                }
                send_fixture_response(&mut stream, "200 OK", &body);
                continue;
            }
            server_trace.lock().unwrap().push(request.clone());
            if request.starts_with("PUT ")
                && request
                    .lines()
                    .next()
                    .unwrap()
                    .contains("/package/-/generic/")
            {
                if responses
                    .front()
                    .is_some_and(|(status, _)| *status == "409 Conflict")
                {
                    let (status, body) = responses.pop_front().unwrap();
                    send_fixture_response(&mut stream, status, &body);
                    continue;
                }
                if legacy_cf_fixture {
                    package.upload(&request);
                }
                write!(
                    stream,
                    "HTTP/1.1 201 Created\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
                )
                .unwrap();
                continue;
            }
            let (status, mut body) = responses.pop_front().unwrap();
            if request.starts_with("GET /project/group/project/release?") {
                if request.starts_with("GET /project/group/project/release?size=100&page=0 ") {
                    releases_seen += 1;
                }
                if legacy_cf_fixture && releases_seen == 1 {
                    let valid = serde_json::from_slice::<serde_json::Value>(&body)
                        .ok()
                        .is_some_and(|value| {
                            let entries = value.as_array().or_else(|| {
                                value
                                    .pointer("/_embedded/releaseTagModelList")
                                    .and_then(serde_json::Value::as_array)
                            });
                            entries.is_none_or(|entries| {
                                entries
                                    .iter()
                                    .all(|entry| entry.get("attachmentFiles").is_some())
                            })
                        });
                    if valid {
                        package.observe_release(&body);
                    } else {
                        package_checked = true;
                    }
                }
            }
            if (request.starts_with("POST /project/group/project/release ")
                || request.starts_with("PUT /project/group/project/release/"))
                && let (Some(request_body), Ok(mut response)) = (
                    request.split_once("\r\n\r\n").map(|(_, body)| body),
                    serde_json::from_slice::<serde_json::Value>(&body),
                )
                && let (Ok(sent), Some(response)) = (
                    serde_json::from_str::<serde_json::Value>(request_body),
                    response.as_object_mut(),
                )
                && !response.contains_key("description")
                && let Some(description) = sent.get("description")
            {
                response.insert("description".into(), description.clone());
                body = serde_json::to_vec(&response).unwrap();
            }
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
                diagnostics_archives: Vec::new(),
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
async fn telegram_splits_more_than_ten_documents_into_batches() {
    let workspace = tempdir().unwrap();
    let mut archives = Vec::new();
    for index in 0..11 {
        let path = workspace
            .path()
            .join(format!("diagnostics.part-{index:02}.zip"));
        fs::write(&path, format!("zip-{index}")).unwrap();
        archives.push(path);
    }
    let (endpoint, trace, server) = scripted_server(vec![
        Some(b"{\"ok\":true}".to_vec()),
        Some(b"{\"ok\":true}".to_vec()),
    ]);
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
                diagnostics_archives: archives,
            },
            PublishMode::Live,
            CancellationToken::new(),
            Instant::now() + Duration::from_secs(2),
        )
        .await
        .unwrap();
    assert_eq!(outcome, NotificationOutcome::Sent);
    server.join().unwrap();
    let requests = trace.lock().unwrap();
    assert_eq!(requests.len(), 2);
    assert!(
        requests
            .iter()
            .any(|request| request.starts_with("POST /bottoken/sendDocument"))
    );
    assert!(
        requests
            .iter()
            .any(|request| request.starts_with("POST /bottoken/sendMediaGroup"))
    );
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
                diagnostics_archives: Vec::new(),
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
                diagnostics_archives: Vec::new(),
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
                diagnostics_archives: Vec::new(),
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
        diagnostics_archives: Vec::new(),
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
async fn telegram_server_error_remains_an_ambiguous_delivery_error() {
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    let endpoint = Url::parse(&format!("http://{}/", listener.local_addr().unwrap())).unwrap();
    let server = std::thread::spawn(move || {
        let (mut stream, _) = listener.accept().unwrap();
        let _ = read_http_request(&mut stream);
        write!(
            stream,
            "HTTP/1.1 500 Internal Server Error\r\nContent-Length: 2\r\nConnection: close\r\n\r\n{{}}"
        )
        .unwrap();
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
    let error = notifier
        .notify(
            NotificationRequest {
                summary: "summary".into(),
                state: None,
                report_html: None,
                diagnostics_archive: None,
                diagnostics_archives: Vec::new(),
            },
            PublishMode::Live,
            CancellationToken::new(),
            Instant::now() + Duration::from_secs(2),
        )
        .await
        .unwrap_err();
    assert!(matches!(
        error,
        IntegrationError::Remote(StatusCode::INTERNAL_SERVER_ERROR)
    ));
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
                diagnostics_archives: Vec::new(),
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
        diagnostics_archives: Vec::new(),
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
        diagnostics_archives: Vec::new(),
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

fn snapshot_retention_fixture() -> (
    serde_json::Value,
    serde_json::Value,
    Vec<(&'static str, Vec<u8>)>,
) {
    let current = serde_json::json!({
        "id":"current", "tagName":"snapshot-abcdef123456", "commitId":"abcdef1234567890",
        "preRelease":true, "attachmentFiles":[],
        "description":generic_description("snapshot", "0.11259375.1193046", "example-project_snap.cf")
    });
    let old = serde_json::json!({
        "id":"old", "tagName":"snapshot-111111111111", "commitId":"111111111111aaaa",
        "preRelease":true, "createdAt":"2025-01-01T00:00:00Z", "attachmentFiles":[],
        "description":generic_description("old", "0.1118481.1118481", "example-project_snap.cf")
    });
    let prefix = vec![
        (
            "200 OK",
            br#"{"name":"snapshot-abcdef123456","commitId":"abcdef1234567890"}"#.to_vec(),
        ),
        (
            "200 OK",
            serde_json::to_vec(
                &serde_json::json!({"_embedded":{"releaseTagModelList":[current.clone()]}}),
            )
            .unwrap(),
        ),
    ];
    (current, old, prefix)
}

fn snapshot_package_list() -> Vec<u8> {
    serde_json::to_vec(
        &serde_json::json!({"_embedded":{"simplePackageInfoModelList":[
        {"id":"package-id","name":"project","type":"generic"}
    ]},"page":{"number":0,"totalPages":1}}),
    )
    .unwrap()
}

fn snapshot_package_version() -> Vec<u8> {
    serde_json::to_vec(
        &serde_json::json!({"version":"0.1118481.1118481", "packageFiles":[
            {"name":"example-project_snap.cf"},
            {"name":"example-project_snap.cf.sha256"}
        ]}),
    )
    .unwrap()
}

async fn publish_snapshot_fixture(
    endpoint: Url,
) -> Result<ReleasePublication, v8_ci::integrations::IntegrationError> {
    publish_snapshot_fixture_retaining(endpoint, 1).await
}

async fn publish_snapshot_fixture_retaining(
    endpoint: Url,
    retain: usize,
) -> Result<ReleasePublication, v8_ci::integrations::IntegrationError> {
    let publisher = GitFlicPublisher::for_local_test(
        endpoint,
        "group/project".into(),
        "api-secret".into(),
        Duration::from_secs(1),
    )
    .unwrap()
    .with_registry_token("registry-secret".into())
    .with_snapshot_retention(retain);
    let mut request = direct_release_request(RefKind::Branch, "develop", "snapshot");
    request.context.commit_sha = "abcdef1234567890".into();
    publisher
        .publish(
            request,
            PublishMode::Live,
            CancellationToken::new(),
            Instant::now() + Duration::from_secs(5),
        )
        .await
}

#[tokio::test]
async fn gitflic_snapshot_retention_deletes_only_old_package_version() {
    let (current, old, mut replies) = snapshot_retention_fixture();
    let mut newer = old.clone();
    newer["id"] = "newer".into();
    newer["tagName"] = "snapshot-222222222222".into();
    newer["commitId"] = "222222222222aaaa".into();
    newer["createdAt"] = "2026-01-01T00:00:00Z".into();
    newer["description"] = generic_description(
        "newer",
        "0.2236962.2236962",
        "example-project_snap.cf",
    )
    .into();
    replies.push((
        "200 OK",
        serde_json::to_vec(
            &serde_json::json!({"_embedded":{"releaseTagModelList":[current,newer,old]}}),
        )
        .unwrap(),
    ));
    replies.extend([
        ("200 OK", snapshot_package_list()),
        ("200 OK", snapshot_package_version()),
        ("200 OK", b"{}".to_vec()),
        ("404 Not Found", b"{}".to_vec()),
        ("200 OK", b"{}".to_vec()),
        (
            "200 OK",
            br#"{"_embedded":{"tagList":[]},"page":{"totalPages":1}}"#.to_vec(),
        ),
    ]);
    let (endpoint, trace, server) = scripted_status_server(replies);
    let result = publish_snapshot_fixture_retaining(endpoint, 2).await;
    let requests = trace.lock().unwrap().clone();
    assert!(
        requests.iter().any(|r| r.starts_with(
            "POST /registry/project/group/project/package/package-id/0.1118481.1118481/delete "
        )),
        "old snapshot package was never deleted: {requests:?}"
    );
    let result = result.unwrap();
    server.join().unwrap();
    assert!(
        requests[6].starts_with(
            "GET /registry/project/group/project/package/package-id/0.1118481.1118481 "
        )
    );
    assert!(requests[7].starts_with("DELETE /project/group/project/release/old "));
    assert!(requests.iter().all(|r| !r.contains("registry-secret")));
    let ReleasePublication::Published { retention, .. } = result else {
        panic!("published")
    };
    assert_eq!(retention.deleted_release_objects, 1);
    assert_eq!(retention.deleted_package_versions, 1);
}

async fn run_snapshot_retention_case(
    old: serde_json::Value,
    kept: Vec<serde_json::Value>,
    registry: Vec<(&'static str, Vec<u8>)>,
) -> (
    Result<ReleasePublication, v8_ci::integrations::IntegrationError>,
    Vec<String>,
) {
    let (current, _, mut replies) = snapshot_retention_fixture();
    let mut releases = vec![current, old];
    releases.extend(kept);
    replies.push((
        "200 OK",
        serde_json::to_vec(&serde_json::json!({"_embedded":{"releaseTagModelList":releases}}))
            .unwrap(),
    ));
    replies.extend(registry);
    let count = replies.len();
    let (endpoint, trace, server) = scripted_status_server(replies);
    let result = publish_snapshot_fixture(endpoint).await;
    let requests = trace.lock().unwrap().clone();
    assert_eq!(
        requests.len(),
        count,
        "unexpected request sequence: {requests:?}"
    );
    server.join().unwrap();
    (result, requests)
}

fn retention_end() -> Vec<(&'static str, Vec<u8>)> {
    vec![
        ("200 OK", b"{}".to_vec()),
        (
            "200 OK",
            br#"{"_embedded":{"tagList":[]},"page":{"totalPages":1}}"#.to_vec(),
        ),
    ]
}

#[tokio::test]
async fn gitflic_cfe_retention_validates_exact_package_version() {
    use serde_json::json;
    for unexpected_file in [false, true] {
        let (_, mut old, _) = snapshot_retention_fixture();
        let version = "0.1118481.1118481";
        let basename = "cfe-extension-917f70ab6fa62cd3.cfe";
        let base = format!(
            "https://registry.gitflic.test/project/group/project/package/-/generic/project/{version}"
        );
        old["description"] = json!(format!(
            "snapshot\n\n<!-- v8-ci release artifacts v1: {} -->\n- [Колонтитулы.cfe]({base}/{basename})\n- [Колонтитулы.cfe.sha256]({base}/{basename}.sha256)\n<!-- end v8-ci release artifacts -->",
            "a".repeat(64)
        ));
        let mut package_files = vec![
            json!({"name":basename}),
            json!({"name":format!("{basename}.sha256")}),
        ];
        if unexpected_file {
            package_files.push(json!({"name":"unrelated.txt"}));
        }
        let mut registry = vec![
            ("200 OK", snapshot_package_list()),
            (
                "200 OK",
                json!({"version":version,"packageFiles":package_files})
                    .to_string()
                    .into_bytes(),
            ),
        ];
        if !unexpected_file {
            registry.extend([
                ("200 OK", b"{}".to_vec()),
                ("404 Not Found", b"{}".to_vec()),
            ]);
            registry.extend(retention_end());
        }
        let (result, requests) = run_snapshot_retention_case(old, vec![], registry).await;
        if unexpected_file {
            assert!(result.is_err());
            assert!(requests.iter().all(|request| request.starts_with("GET ")));
        } else {
            let ReleasePublication::Published { retention, .. } = result.unwrap() else {
                panic!("expected publication");
            };
            assert_eq!(retention.deleted_package_versions, 1);
            assert_eq!(retention.deleted_release_objects, 1);
        }
    }
}

#[tokio::test]
async fn gitflic_snapshot_retention_rejects_shared_package_before_writes() {
    for pre_release in [false, true] {
        let (_, old, _) = snapshot_retention_fixture();
        let mut kept = old.clone();
        kept["id"] = "kept".into();
        kept["preRelease"] = pre_release.into();
        kept["tagName"] = if pre_release {
            "snapshot-abcdef123456"
        } else {
            "1.2.3.4"
        }
        .into();
        let (result, requests) = run_snapshot_retention_case(old, vec![kept], vec![]).await;
        assert!(result.is_err());
        assert!(requests.iter().all(|r| r.starts_with("GET ")));
    }
}

#[tokio::test]
async fn gitflic_snapshot_retention_rejects_foreign_or_malformed_contract() {
    let (_, old, _) = snapshot_retention_fixture();
    for (field, value) in [
        ("commitId", "222222222222aaaa".to_string()),
        (
            "description",
            old["description"]
                .as_str()
                .unwrap()
                .replace("registry.gitflic.test", "foreign.test"),
        ),
        (
            "description",
            old["description"]
                .as_str()
                .unwrap()
                .replace("group/project", "other/project"),
        ),
        (
            "description",
            old["description"]
                .as_str()
                .unwrap()
                .replace("0.1118481.1118481", "0.1.2"),
        ),
        ("description", "old\n\nCF artifacts:\nmalformed".to_string()),
    ] {
        let mut invalid = old.clone();
        invalid[field] = value.into();
        let (result, requests) = run_snapshot_retention_case(invalid, vec![], vec![]).await;
        assert!(result.is_err());
        assert!(requests.iter().all(|r| r.starts_with("GET ")));
    }
    for files in [
        serde_json::json!([{"name":"foreign.cf"}]),
        serde_json::json!([
            {"name":"example-project_snap.cf"},{"name":"example-project_snap.cf.sha256"},{"name":"extra.txt"}
        ]),
    ] {
        let mut version: serde_json::Value =
            serde_json::from_slice(&snapshot_package_version()).unwrap();
        version["packageFiles"] = files;
        let (result, requests) = run_snapshot_retention_case(
            old.clone(),
            vec![],
            vec![
                ("200 OK", snapshot_package_list()),
                ("200 OK", serde_json::to_vec(&version).unwrap()),
            ],
        )
        .await;
        assert!(result.is_err());
        assert!(requests.iter().all(|r| r.starts_with("GET ")));
    }
}

#[tokio::test]
async fn gitflic_snapshot_retention_resumes_after_package_was_deleted() {
    let (_, old, _) = snapshot_retention_fixture();
    for mut registry in [
        vec![("200 OK",snapshot_package_list()),("404 Not Found",b"{}".to_vec())],
        vec![("200 OK",br#"{"_embedded":{"simplePackageInfoModelList":[]},"page":{"number":0,"totalPages":1}}"#.to_vec())],
        vec![("200 OK",br#"{"page":{"number":0,"totalPages":0,"totalElements":0}}"#.to_vec())],
    ] {
        registry.extend(retention_end());
        let (result,requests)=run_snapshot_retention_case(old.clone(),vec![],registry).await;
        let ReleasePublication::Published{retention,..}=result.unwrap() else {panic!("published")};
        assert_eq!(serde_json::to_value(retention).unwrap()["deleted_package_versions"],0);
        assert!(requests.iter().any(|r|r.starts_with("DELETE /project/group/project/release/old ")));
        assert!(!requests.iter().any(|r|r.starts_with("POST ")));
    }
}

#[tokio::test]
async fn gitflic_snapshot_retention_keeps_release_on_registry_failure() {
    let (_, old, _) = snapshot_retention_fixture();
    for status in ["403 Forbidden", "500 Internal Server Error"] {
        let (result, requests) = run_snapshot_retention_case(
            old.clone(),
            vec![],
            vec![
                ("200 OK", snapshot_package_list()),
                ("200 OK", snapshot_package_version()),
                (status, b"{}".to_vec()),
            ],
        )
        .await;
        assert!(result.is_err());
        assert!(!requests.iter().any(|r| r.starts_with("DELETE ")));
    }
}

#[tokio::test]
async fn gitflic_snapshot_retention_verifies_deleted_package_version() {
    let (_, old, _) = snapshot_retention_fixture();
    for (status, body) in [
        ("200 OK", snapshot_package_version()),
        ("403 Forbidden", b"{}".to_vec()),
        ("500 Internal Server Error", b"{}".to_vec()),
    ] {
        let (result, requests) = run_snapshot_retention_case(
            old.clone(),
            vec![],
            vec![
                ("200 OK", snapshot_package_list()),
                ("200 OK", snapshot_package_version()),
                ("200 OK", b"{}".to_vec()),
                (status, body),
            ],
        )
        .await;
        assert!(result.is_err());
        assert!(!requests.iter().any(|r| r.starts_with("DELETE ")));
    }
}

#[tokio::test]
async fn gitflic_snapshot_retention_follows_package_pagination() {
    let (_, old, _) = snapshot_retention_fixture();
    let page = |number, items| {
        serde_json::to_vec(&serde_json::json!({"_embedded":{"simplePackageInfoModelList":items},"page":{"number":number,"totalPages":2}})).unwrap()
    };
    let mut registry = vec![
        (
            "200 OK",
            page(
                0,
                serde_json::json!([{"id":"foreign","name":"other","type":"generic"}]),
            ),
        ),
        (
            "200 OK",
            page(
                1,
                serde_json::json!([{"id":"package-id","name":"project","type":"generic"}]),
            ),
        ),
        ("200 OK", snapshot_package_version()),
        ("200 OK", b"{}".to_vec()),
        ("404 Not Found", b"{}".to_vec()),
    ];
    registry.extend(retention_end());
    let (result, requests) = run_snapshot_retention_case(old, vec![], registry).await;
    assert!(result.is_ok());
    assert!(requests[4].contains("page=1 "));
    assert!(requests[6].starts_with("POST /registry/project/group/project/package/package-id/"));
}

#[tokio::test]
async fn gitflic_snapshot_retention_retry_after_release_delete_failure() {
    let (_, old, _) = snapshot_retention_fixture();
    let (result, requests) = run_snapshot_retention_case(
        old,
        vec![],
        vec![
            ("200 OK", snapshot_package_list()),
            ("200 OK", snapshot_package_version()),
            ("200 OK", b"{}".to_vec()),
            ("404 Not Found", b"{}".to_vec()),
            ("500 Internal Server Error", b"{}".to_vec()),
        ],
    )
    .await;
    assert!(result.is_err());
    assert!(requests[7].starts_with("DELETE /project/group/project/release/old "));
    // The replay of this same retained release with an absent version is pinned separately.
    // No new publication, orphan scan or package-wide deletion is needed to recover.
}

#[tokio::test]
async fn gitflic_snapshot_retention_protects_plain_and_encoded_references() {
    for description in [
        "Download: https://registry.gitflic.test/project/group/project/package/-/generic/project/0.1118481.1118481/example-project_snap.cf",
        "[CF](https://registry.gitflic.test/project/group/project/package/-/generic/project/%30.1118481.1118481/example-project_snap.cf)",
    ] {
        let (_, old, _) = snapshot_retention_fixture();
        let kept = serde_json::json!({"id":"kept","tagName":"1.2.3.4","commitId":"ffffffffffffffff","preRelease":false,"attachmentFiles":[],"description":description});
        let (result, requests) = run_snapshot_retention_case(old, vec![kept], vec![]).await;
        assert!(matches!(
            result,
            Err(v8_ci::integrations::IntegrationError::InvalidResponse(
                "GitFlic snapshot package is referenced by a retained release"
            ))
        ));
        assert!(requests.iter().all(|r| r.starts_with("GET ")));
    }
}

#[tokio::test]
async fn gitflic_snapshot_retention_retries_legacy_release_after_attachment_deletion() {
    let (_, mut old, _) = snapshot_retention_fixture();
    old.as_object_mut().unwrap().remove("description");
    old["attachmentFiles"] = serde_json::json!([{"uuid":"old-file"}]);
    let (first, requests) = run_snapshot_retention_case(
        old.clone(),
        vec![],
        vec![
            ("200 OK", b"{}".to_vec()),
            ("500 Internal Server Error", b"{}".to_vec()),
        ],
    )
    .await;
    assert!(first.is_err());
    assert!(requests[3].starts_with("DELETE /project/group/project/release/old/file "));
    old["attachmentFiles"] = serde_json::json!([]);
    let (second, requests) = run_snapshot_retention_case(old, vec![], retention_end()).await;
    assert!(second.is_ok());
    assert!(requests[3].starts_with("DELETE /project/group/project/release/old "));
}

#[tokio::test]
async fn gitflic_snapshot_retention_protects_references_on_later_release_pages() {
    let (current, old, mut replies) = snapshot_retention_fixture();
    let mut kept = old.clone();
    kept["id"] = "kept".into();
    kept["preRelease"] = false.into();
    kept["tagName"] = "1.2.3.4".into();
    replies.push(("200 OK",serde_json::to_vec(&serde_json::json!({"_embedded":{"releaseTagModelList":[current,old]},"page":{"totalPages":2}})).unwrap()));
    replies.push(("200 OK",serde_json::to_vec(&serde_json::json!({"_embedded":{"releaseTagModelList":[kept]},"page":{"totalPages":2}})).unwrap()));
    let (endpoint, trace, server) = scripted_status_server(replies);
    let result = publish_snapshot_fixture(endpoint).await;
    assert!(matches!(
        result,
        Err(v8_ci::integrations::IntegrationError::InvalidResponse(
            "GitFlic snapshot package is referenced by a retained release"
        ))
    ));
    server.join().unwrap();
    let requests = trace.lock().unwrap();
    assert_eq!(requests.len(), 4);
    assert!(requests[3].contains("page=1 "));
    assert!(requests.iter().all(|r| r.starts_with("GET ")));
}
