use std::fs;
use std::time::Duration;

use tempfile::tempdir;
use v8_ci::config::{RedactionSet, SecretString};
use v8_ci::stage_log::{ProcessStatus, StageLogWriter, StreamKind};

#[tokio::test]
async fn writer_appends_readable_moscow_process_lifecycle() {
    let temp = tempdir().unwrap();
    let path = temp.path().join("v8_test_va.log");
    fs::write(&path, "existing\n").unwrap();
    let writer = StageLogWriter::open(path.clone(), RedactionSet::default())
        .await
        .unwrap();
    let handle = writer.handle();
    handle
        .process_started("runner", "v8-runner test va", Duration::from_secs(1200))
        .await
        .unwrap();
    handle
        .output("runner", StreamKind::Stdout, b"line one\n")
        .await
        .unwrap();
    handle
        .process_finished(
            "runner",
            ProcessStatus::Exited(0),
            Duration::from_millis(25),
        )
        .await
        .unwrap();
    handle
        .output("empty", StreamKind::Stderr, b"")
        .await
        .unwrap();
    writer.finish("succeeded").await.unwrap();

    let text = fs::read_to_string(path).unwrap();
    assert!(text.starts_with("existing\n"));
    assert!(text.contains("+03:00 [ПРОЦЕСС] Начало: runner; таймаут=20 мин"));
    assert!(text.contains("+03:00 [КОМАНДА] v8-runner test va"));
    assert!(text.contains("--- STDOUT: runner ---\nline one\n"));
    assert!(text.contains("результат=успешно; код выхода=0; длительность=25 мс"));
    assert!(text.contains("[ЭТАП] Конец: результат=успешно"));
    assert!(!text.contains("empty"));
    assert!(!text.contains("[ВЫВОД] line one"));
}

#[tokio::test]
async fn imported_log_content_has_no_false_stdout_header() {
    let temp = tempdir().unwrap();
    let path = temp.path().join("step.log");
    let writer = StageLogWriter::open(path.clone(), RedactionSet::default())
        .await
        .unwrap();
    let handle = writer.handle();
    handle
        .message(
            "ЛОГ-ФАЙЛ",
            "Начало: logs/mcp/actions.log; операция=v8-prepare/build; размер=3,7 КиБ; время записей=UTC",
        )
        .await
        .unwrap();
    handle
        .log_file_content(b"17:28:28 INFO completed\n")
        .await
        .unwrap();
    handle
        .message("ЛОГ-ФАЙЛ", "Конец: logs/mcp/actions.log")
        .await
        .unwrap();
    writer.finish("succeeded").await.unwrap();

    let text = fs::read_to_string(path).unwrap();
    assert!(text.contains("[ЛОГ-ФАЙЛ] Начало: logs/mcp/actions.log"));
    assert!(text.contains("\n17:28:28 INFO completed\n"));
    assert!(text.contains("[ЛОГ-ФАЙЛ] Конец: logs/mcp/actions.log"));
    assert!(!text.contains("stdout: file:"));
    assert!(!text.contains("STDOUT: file:"));
}

#[tokio::test]
async fn writer_redacts_secrets_across_every_chunk_boundary() {
    let secret = "пароль-very-secret";
    for split in 1..secret.len() {
        if !secret.is_char_boundary(split) {
            continue;
        }
        let temp = tempdir().unwrap();
        let path = temp.path().join("step.log");
        let writer = StageLogWriter::open(
            path.clone(),
            RedactionSet::from_secrets([SecretString::new(secret)]),
        )
        .await
        .unwrap();
        let handle = writer.handle();
        handle
            .output("tool", StreamKind::Stdout, &secret.as_bytes()[..split])
            .await
            .unwrap();
        handle
            .output("tool", StreamKind::Stdout, &secret.as_bytes()[split..])
            .await
            .unwrap();
        writer.finish("succeeded").await.unwrap();
        let text = fs::read_to_string(path).unwrap();
        assert!(!text.contains(secret), "secret leaked at split {split}");
        assert!(
            text.contains("[REDACTED]"),
            "secret not masked at split {split}"
        );
    }
}

#[tokio::test]
async fn writer_masks_structured_credentials() {
    let temp = tempdir().unwrap();
    let path = temp.path().join("step.log");
    let writer = StageLogWriter::open(path.clone(), RedactionSet::default())
        .await
        .unwrap();
    writer
        .handle()
        .output(
            "tool",
            StreamKind::Stderr,
            b"url=https://alice:hunter2@example.test/api token=abc123\n",
        )
        .await
        .unwrap();
    writer.finish("failed").await.unwrap();
    let text = fs::read_to_string(path).unwrap();
    assert!(!text.contains("alice:hunter2"));
    assert!(!text.contains("abc123"));
    assert!(text.matches("[REDACTED]").count() >= 2);
}

#[tokio::test]
async fn writer_masks_structured_credentials_split_across_chunks() {
    for chunks in [
        vec![b"token=".as_slice(), b"abc123\n".as_slice()],
        vec![
            b"url=https://alice:".as_slice(),
            b"hunter2@example.test/api\n".as_slice(),
        ],
        vec![b"{\"token\":\"abc".as_slice(), b"123\"}\n".as_slice()],
    ] {
        let temp = tempdir().unwrap();
        let path = temp.path().join("step.log");
        let writer = StageLogWriter::open(path.clone(), RedactionSet::default())
            .await
            .unwrap();
        let handle = writer.handle();
        for chunk in chunks {
            handle
                .output("tool", StreamKind::Stdout, chunk)
                .await
                .unwrap();
        }
        writer.finish("succeeded").await.unwrap();
        let text = fs::read_to_string(path).unwrap();
        assert!(!text.contains("abc123"));
        assert!(!text.contains("hunter2"));
        assert!(text.contains("[REDACTED]"));
    }
}

#[tokio::test]
async fn writer_masks_long_structured_value_across_multiple_emissions() {
    let temp = tempdir().unwrap();
    let path = temp.path().join("step.log");
    let writer = StageLogWriter::open(path.clone(), RedactionSet::default())
        .await
        .unwrap();
    let handle = writer.handle();
    handle
        .output(
            "tool",
            StreamKind::Stdout,
            format!("token={}", "x".repeat(9000)).as_bytes(),
        )
        .await
        .unwrap();
    handle
        .output("tool", StreamKind::Stdout, b"&safe=value\n")
        .await
        .unwrap();
    writer.finish("succeeded").await.unwrap();
    let text = fs::read_to_string(path).unwrap();
    assert!(!text.contains(&"x".repeat(100)));
    assert!(text.contains("token=[REDACTED]&safe=value"));
}

#[tokio::test]
async fn writer_keeps_split_sensitive_field_name_for_next_emission() {
    for prefix_len in 4088..=4102 {
        let temp = tempdir().unwrap();
        let path = temp.path().join("step.log");
        let writer = StageLogWriter::open(path.clone(), RedactionSet::default())
            .await
            .unwrap();
        let handle = writer.handle();
        let mut payload = "-".repeat(prefix_len);
        payload.push_str("token=abc123 ");
        payload.push_str(&"z".repeat(5000));
        handle
            .output("tool", StreamKind::Stdout, payload.as_bytes())
            .await
            .unwrap();
        writer.finish("succeeded").await.unwrap();
        let text = fs::read_to_string(path).unwrap();
        assert!(!text.contains("abc123"), "prefix_len={prefix_len}");
        assert!(text.contains("token=[REDACTED]"), "prefix_len={prefix_len}");
    }
}

#[tokio::test]
async fn writer_does_not_carry_sensitive_value_state_between_sources() {
    let temp = tempdir().unwrap();
    let path = temp.path().join("step.log");
    let writer = StageLogWriter::open(path.clone(), RedactionSet::default())
        .await
        .unwrap();
    let handle = writer.handle();
    handle
        .output("first", StreamKind::Stdout, b"token=hidden")
        .await
        .unwrap();
    handle.flush().await.unwrap();
    handle
        .output("second", StreamKind::Stdout, b"visible output\n")
        .await
        .unwrap();
    writer.finish("succeeded").await.unwrap();
    let text = fs::read_to_string(path).unwrap();
    assert!(!text.contains("hidden"));
    assert!(text.contains("visible output"));
}

#[tokio::test]
async fn writer_keeps_url_userinfo_together_at_emission_boundary() {
    for prefix_len in 4088..=4102 {
        let temp = tempdir().unwrap();
        let path = temp.path().join("step.log");
        let writer = StageLogWriter::open(path.clone(), RedactionSet::default())
            .await
            .unwrap();
        let handle = writer.handle();
        let payload = format!(
            "{}url=https://alice:hunter2@example.test/path {}",
            "-".repeat(prefix_len),
            "z".repeat(5000)
        );
        handle
            .output("tool", StreamKind::Stdout, payload.as_bytes())
            .await
            .unwrap();
        writer.finish("succeeded").await.unwrap();
        let text = fs::read_to_string(path).unwrap();
        assert!(!text.contains("alice:hunter2"), "prefix_len={prefix_len}");
        assert!(
            text.contains("https://[REDACTED]@example.test/path"),
            "prefix_len={prefix_len}"
        );
    }
}

#[tokio::test]
async fn writer_masks_url_when_emission_splits_the_scheme_separator() {
    let temp = tempdir().unwrap();
    let path = temp.path().join("step.log");
    let writer = StageLogWriter::open(path.clone(), RedactionSet::default())
        .await
        .unwrap();
    let handle = writer.handle();
    let mut payload = format!(
        "{}https://alice:hunter2@example.test/path ",
        "-".repeat(4089)
    );
    payload.push_str(&"z".repeat(8192 - payload.len()));
    assert_eq!(payload.len(), 8192);
    handle
        .output("tool", StreamKind::Stdout, payload.as_bytes())
        .await
        .unwrap();
    writer.finish("succeeded").await.unwrap();
    let text = fs::read_to_string(path).unwrap();
    assert!(!text.contains("alice:hunter2"));
    assert!(text.contains("https://[REDACTED]@example.test/path"));
}

#[tokio::test]
async fn writer_starts_structural_records_on_a_new_line() {
    let temp = tempdir().unwrap();
    let path = temp.path().join("step.log");
    let writer = StageLogWriter::open(path.clone(), RedactionSet::default())
        .await
        .unwrap();
    let handle = writer.handle();
    handle
        .output("file:no-newline.log", StreamKind::Stdout, b"hello")
        .await
        .unwrap();
    handle
        .message("ЛОГ-ФАЙЛ", "Конец: no-newline.log")
        .await
        .unwrap();
    writer.finish("succeeded").await.unwrap();
    let text = fs::read_to_string(path).unwrap();
    assert!(text.contains("hello\n20"));
    assert!(text.contains("[ЛОГ-ФАЙЛ] Конец: no-newline.log"));
}

#[tokio::test]
async fn writer_redacts_registered_multiline_secret_across_chunks() {
    let temp = tempdir().unwrap();
    let path = temp.path().join("step.log");
    let secret = "abc\nxyz";
    let writer = StageLogWriter::open(
        path.clone(),
        RedactionSet::from_secrets([SecretString::new(secret)]),
    )
    .await
    .unwrap();
    let handle = writer.handle();
    handle
        .output("tool", StreamKind::Stdout, b"abc\n")
        .await
        .unwrap();
    handle
        .output("tool", StreamKind::Stdout, b"xyz")
        .await
        .unwrap();
    writer.finish("succeeded").await.unwrap();
    let text = fs::read_to_string(path).unwrap();
    assert!(!text.contains(secret));
    assert!(text.contains("[REDACTED]"));
}

#[tokio::test]
async fn writer_flushes_safe_output_while_it_is_running() {
    let temp = tempdir().unwrap();
    let path = temp.path().join("step.log");
    let writer = StageLogWriter::open(path.clone(), RedactionSet::default())
        .await
        .unwrap();
    writer
        .handle()
        .output("tool", StreamKind::Stdout, b"output-before-flush\n")
        .await
        .unwrap();

    tokio::time::sleep(Duration::from_millis(1100)).await;
    let during_run = fs::read_to_string(&path).unwrap();
    assert!(during_run.contains("output-before-fl"));
    writer.finish("succeeded").await.unwrap();
}

#[tokio::test]
async fn writer_does_not_leak_a_secret_that_crosses_the_emission_boundary() {
    let temp = tempdir().unwrap();
    let path = temp.path().join("step.log");
    let secret = "0123456789abcdef";
    let writer = StageLogWriter::open(
        path.clone(),
        RedactionSet::from_secrets([SecretString::new(secret)]),
    )
    .await
    .unwrap();
    let handle = writer.handle();
    handle
        .output("tool", StreamKind::Stdout, b"long-prefix-before-012345")
        .await
        .unwrap();
    handle
        .output("tool", StreamKind::Stdout, b"6789abcdef-and-after\n")
        .await
        .unwrap();
    writer.finish("succeeded").await.unwrap();
    let text = fs::read_to_string(path).unwrap();
    assert!(!text.contains(secret));
    assert!(text.contains("long-prefix-before-[REDACTED]-and-after"));
}
