use semver::Version;
use std::fs;
use v8_ci::ci_context::ProjectIdentity;
use v8_ci::continuation::{
    ReservationIdentity, ReservationLifecycle, ReservationResource, ReservationStore, RunIdentity,
    TrustedBinaryIdentity,
};

fn identity(run_id: &str) -> ReservationIdentity {
    ReservationIdentity {
        run: RunIdentity {
            project: ProjectIdentity::new(
                "https://gitflic.ru",
                "Kyrales",
                "otus_JenkinsExample_EDT",
            )
            .unwrap(),
            pipeline_id: "412".to_owned(),
            commit_sha: "a".repeat(40),
            runner_instance_id: "runner-1".to_owned(),
            run_id: run_id.to_owned(),
            ci_context_sha256: "b".repeat(64),
            config_fingerprint: "c".repeat(64),
            plan_sha256: "d".repeat(64),
            binary: TrustedBinaryIdentity {
                product: "v8-ci".to_owned(),
                version: Version::parse("0.1.5").unwrap(),
                sha256: "e".repeat(64),
                canonical_path: std::env::current_exe().unwrap(),
            },
        },
    }
}

#[test]
fn prepare_exit_keeps_reservation_until_exact_owner_cleanup() {
    let temp = tempfile::tempdir().unwrap();
    let root = temp.path().join("reservations");
    fs::create_dir(&root).unwrap();
    let resource = ReservationResource::File {
        resource_id: "prepared-infobase-1".to_owned(),
    };
    let owner = identity("run-1");
    ReservationStore::open(&root)
        .unwrap()
        .claim(owner.clone(), "file".to_owned(), resource.clone())
        .unwrap();

    let reopened = ReservationStore::open(&root).unwrap();
    assert!(
        reopened
            .claim(identity("run-2"), "file".to_owned(), resource.clone())
            .is_err()
    );
    assert!(reopened.continue_owner(&resource, &owner, "file").is_ok());
    reopened.release(&resource, &owner).unwrap();
    assert!(
        reopened
            .claim(identity("run-2"), "file".to_owned(), resource)
            .is_ok()
    );
}

#[test]
fn reservation_binds_full_identity_profile_and_fails_closed_during_mutation() {
    let temp = tempfile::tempdir().unwrap();
    let root = temp.path().join("reservations");
    fs::create_dir(&root).unwrap();
    let store = ReservationStore::open(&root).unwrap();
    let resource = ReservationResource::Server {
        cluster_id: "cluster-a".to_owned(),
        reference: "prepared_otus_JenkinsExample_EDT".to_owned(),
    };
    let owner = identity("run-1");
    store
        .claim(owner.clone(), "server".to_owned(), resource.clone())
        .unwrap();

    let mut foreign = owner.clone();
    foreign.run.commit_sha = "f".repeat(40);
    assert!(store.continue_owner(&resource, &foreign, "server").is_err());
    assert!(store.continue_owner(&resource, &owner, "file").is_err());

    let pending = store
        .begin_mutation(&resource, &owner, "server-restore")
        .unwrap();
    assert!(matches!(
        pending.lifecycle,
        ReservationLifecycle::MutationPending { .. }
    ));
    assert!(store.release(&resource, &owner).is_err());
    assert!(
        store
            .claim(identity("run-2"), "server".to_owned(), resource.clone())
            .is_err()
    );
    store.complete_mutation(&resource, &owner).unwrap();
    store.release(&resource, &owner).unwrap();
}
