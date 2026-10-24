#![cfg(feature = "acceptance-fault-injection")]

use std::fs;
use tempfile::tempdir;
use tokio_util::sync::CancellationToken;
use v8_ci::infobase::server::{acceptance_control_paths, acceptance_pause_for_test};

#[test]
fn control_paths_are_run_scoped_and_phase_specific() {
    let root = tempdir().unwrap();
    let run = "11111111-1111-1111-1111-111111111111";
    fs::create_dir(root.path().join(run)).unwrap();
    let (paused, release) = acceptance_control_paths(root.path(), run, "quiesced").unwrap();
    assert_eq!(paused, root.path().join(format!("{run}/quiesced.paused")));
    assert_eq!(release, root.path().join(format!("{run}/quiesced.release")));
}

#[test]
fn control_paths_reject_escape_and_symlink_root() {
    let root = tempdir().unwrap();
    assert!(acceptance_control_paths(root.path(), "../escape", "intent").is_err());
    assert!(acceptance_control_paths(root.path(), "not-a-uuid", "intent").is_err());
    assert!(
        acceptance_control_paths(root.path(), "11111111-1111-1111-1111-111111111111", "bad")
            .is_err()
    );
    let link = root.path().join("link");
    let target = root.path().join("target");
    fs::create_dir(&target).unwrap();
    #[cfg(unix)]
    std::os::unix::fs::symlink(&target, &link).unwrap();
    #[cfg(windows)]
    {
        // Junctions exercise the same reparse-root rejection without requiring
        // Windows' symbolic-link privilege on developer workstations.
        let status = std::process::Command::new("cmd")
            .args(["/c", "mklink", "/J"])
            .arg(&link)
            .arg(&target)
            .status()
            .unwrap();
        assert!(status.success());
    }
    assert!(
        acceptance_control_paths(&link, "11111111-1111-1111-1111-111111111111", "intent").is_err()
    );
}

#[tokio::test]
async fn pause_acknowledges_only_after_run_scoped_release() {
    let root = tempdir().unwrap();
    let run = "22222222-2222-2222-2222-222222222222";
    fs::create_dir(root.path().join(run)).unwrap();
    let (paused, release) = acceptance_control_paths(root.path(), run, "exported").unwrap();
    fs::create_dir_all(paused.parent().unwrap()).unwrap();
    fs::write(&release, b"release\n").unwrap();
    acceptance_pause_for_test(root.path(), run, "exported", &CancellationToken::new())
        .await
        .unwrap();
    assert!(paused.is_file());
}

#[tokio::test]
async fn pause_waits_for_release_after_writing_ack() {
    let root = tempdir().unwrap();
    let run = "55555555-5555-5555-5555-555555555555";
    fs::create_dir(root.path().join(run)).unwrap();
    let (paused, release) = acceptance_control_paths(root.path(), run, "denied").unwrap();
    let token = CancellationToken::new();
    let root_path = root.path().to_path_buf();
    let task =
        tokio::spawn(
            async move { acceptance_pause_for_test(&root_path, run, "denied", &token).await },
        );
    tokio::time::timeout(std::time::Duration::from_secs(2), async {
        while !paused.is_file() {
            tokio::time::sleep(std::time::Duration::from_millis(10)).await;
        }
    })
    .await
    .unwrap();
    assert!(!task.is_finished());
    fs::write(&release, b"release\n").unwrap();
    task.await.unwrap().unwrap();
}

#[tokio::test]
async fn cancellation_is_observed_while_waiting() {
    let root = tempdir().unwrap();
    fs::create_dir(root.path().join("33333333-3333-3333-3333-333333333333")).unwrap();
    let token = CancellationToken::new();
    token.cancel();
    let error = acceptance_pause_for_test(
        root.path(),
        "33333333-3333-3333-3333-333333333333",
        "exported",
        &token,
    )
    .await
    .unwrap_err();
    assert!(error.to_string().contains("cancel"));
}

#[tokio::test]
async fn non_regular_release_is_rejected() {
    let root = tempdir().unwrap();
    fs::create_dir(root.path().join("44444444-4444-4444-4444-444444444444")).unwrap();
    let (paused, release) = acceptance_control_paths(
        root.path(),
        "44444444-4444-4444-4444-444444444444",
        "exported",
    )
    .unwrap();
    fs::create_dir_all(paused.parent().unwrap()).unwrap();
    fs::create_dir(&release).unwrap();
    let error = acceptance_pause_for_test(
        root.path(),
        "44444444-4444-4444-4444-444444444444",
        "exported",
        &CancellationToken::new(),
    )
    .await
    .unwrap_err();
    assert!(error.to_string().contains("regular file"));
}
