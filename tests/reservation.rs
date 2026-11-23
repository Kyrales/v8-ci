use semver::Version;
use std::fs;
use v8_ci::ci_context::ProjectIdentity;
use v8_ci::continuation::{
    ReservationError, ReservationIdentity, ReservationLifecycle, ReservationResource,
    ReservationStore, RunIdentity, TrustedBinaryIdentity,
};

fn identity(run_id: &str) -> ReservationIdentity {
    ReservationIdentity::Managed {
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
fn server_reservation_survives_database_owner_metadata_in_shared_lock_root() {
    use std::time::Duration;
    use v8_ci::infobase::lock::{self, DatabaseLockKey, LockOwner};

    let temp = tempfile::tempdir().unwrap();
    let key = DatabaseLockKey::new("host:1545", "ci_prepare").unwrap();
    let lease = lock::acquire(
        temp.path(),
        &key,
        &LockOwner {
            run_id: "previous".into(),
            host: "runner".into(),
        },
        Duration::from_secs(1),
    )
    .unwrap();
    drop(lease);
    let metadata_path = temp.path().join(format!("{}.owner.json", key.file_name()));
    let metadata = fs::read(&metadata_path).unwrap();
    let resource = ReservationResource::Server {
        cluster_id: "cluster".into(),
        reference: "ci_prepare".into(),
    };
    let owner = identity("next");
    let store = ReservationStore::open(temp.path()).unwrap();
    store
        .claim(owner.clone(), "server".into(), resource.clone())
        .unwrap();
    store.continue_owner(&resource, &owner, "server").unwrap();
    store.begin_mutation(&resource, &owner, "prepare").unwrap();
    assert!(store.continue_owner(&resource, &owner, "server").is_err());
    store.complete_mutation(&resource, &owner).unwrap();
    assert!(
        store
            .claim(identity("foreign"), "server".into(), resource.clone())
            .is_err()
    );
    store.release(&resource, &owner).unwrap();
    let store = ReservationStore::open(temp.path()).unwrap();
    store
        .claim(identity("after-release"), "server".into(), resource)
        .unwrap();
    assert_eq!(fs::read(metadata_path).unwrap(), metadata);
}

#[test]
fn malformed_reservation_in_shared_lock_root_still_blocks_server_claim() {
    let temp = tempfile::tempdir().unwrap();
    fs::write(
        temp.path().join(format!("{}.json", "a".repeat(64))),
        b"{broken",
    )
    .unwrap();
    let store = ReservationStore::open(temp.path()).unwrap();
    assert!(
        store
            .claim(
                identity("next"),
                "server".into(),
                ReservationResource::Server {
                    cluster_id: "cluster".into(),
                    reference: "ci_prepare".into(),
                }
            )
            .is_err()
    );
}

#[test]
fn legacy_uppercase_record_remains_addressable_after_partial_release() {
    use sha2::{Digest, Sha256};
    let temp = tempfile::tempdir().unwrap();
    let resource = ReservationResource::Server {
        cluster_id: "cluster".into(),
        reference: "CI_PREPARE".into(),
    };
    let owner = identity("legacy");
    let legacy_key = format!(
        "{:x}",
        Sha256::digest(serde_json::to_vec(&resource).unwrap())
    );
    let record = v8_ci::continuation::DurableReservation {
        version: 1,
        generation: 1,
        identity: owner.clone(),
        profile: "Сервер local".into(),
        resource: resource.clone(),
        lifecycle: ReservationLifecycle::Active,
    };
    fs::write(
        temp.path().join(format!("{legacy_key}.json")),
        serde_json::to_vec(&record).unwrap(),
    )
    .unwrap();
    let store = ReservationStore::open(temp.path()).unwrap();
    let alias = ReservationResource::Server {
        cluster_id: "cluster".into(),
        reference: "ci_prepare".into(),
    };
    let error = store
        .claim(identity("next"), "server".into(), alias.clone())
        .unwrap_err();
    assert!(matches!(
        error,
        ReservationError::ForeignOwner { path, owner: actual_owner }
            if path == temp.path().canonicalize().unwrap().join(format!("{legacy_key}.json"))
                && *actual_owner == owner
    ));
    fs::write(
        temp.path().join(format!("{}.json", "a".repeat(64))),
        serde_json::to_vec(&record).unwrap(),
    )
    .unwrap();
    assert!(matches!(
        store.claim(identity("next"), "server".into(), alias.clone()),
        Err(ReservationError::AmbiguousOwners)
    ));
    fs::remove_file(temp.path().join(format!("{}.json", "a".repeat(64)))).unwrap();
    store.finish_release(&resource, &owner).unwrap();
    store.finish_release(&resource, &owner).unwrap();
    let next = identity("next");
    store
        .claim(next.clone(), "Сервер local".into(), alias.clone())
        .unwrap();
    store.finish_release(&resource, &owner).unwrap();
    store.continue_owner(&alias, &next, "Сервер local").unwrap();
}

#[test]
fn server_reference_case_cannot_bypass_existing_owner() {
    let temp = tempfile::tempdir().unwrap();
    let store = ReservationStore::open(temp.path()).unwrap();
    let resource = ReservationResource::Server {
        cluster_id: "cluster".into(),
        reference: "ci_prepare".into(),
    };
    store
        .claim(identity("first"), "server".into(), resource)
        .unwrap();
    let alias = ReservationResource::Server {
        cluster_id: "cluster".into(),
        reference: "CI_PREPARE".into(),
    };
    assert!(
        store
            .claim(identity("second"), "server".into(), alias)
            .is_err()
    );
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
fn ordinary_and_managed_owners_conflict_in_the_same_registry() {
    use v8_ci::continuation::OrdinaryRunIdentity;
    let temp = tempfile::tempdir().unwrap();
    let root = temp.path().canonicalize().unwrap();
    let resource = ReservationResource::Server {
        cluster_id: "cluster-a".into(),
        reference: "va_shared".into(),
    };
    let ordinary = ReservationIdentity::Ordinary {
        local_run: OrdinaryRunIdentity {
            run_id: uuid::Uuid::new_v4().to_string(),
            run_root: root.clone(),
            registry_root: root.clone(),
        },
    };
    let registry = ReservationStore::open(&root).unwrap();
    registry
        .claim(ordinary.clone(), "server".into(), resource.clone())
        .unwrap();
    assert!(
        registry
            .claim(
                identity("managed-run"),
                "other-profile".into(),
                resource.clone()
            )
            .is_err()
    );
    registry.release(&resource, &ordinary).unwrap();
    let managed = identity("managed-run");
    registry
        .claim(managed.clone(), "server".into(), resource.clone())
        .unwrap();
    assert!(registry.claim(ordinary, "server".into(), resource).is_err());
    let old = serde_json::to_value(&managed).unwrap();
    assert!(old.get("run").is_some());
    assert_eq!(
        serde_json::from_value::<ReservationIdentity>(old).unwrap(),
        managed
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
    assert!(matches!(
        store.begin_mutation(&resource, &owner, "server-restore"),
        Err(ReservationError::Missing)
    ));
    store
        .claim(owner.clone(), "server".to_owned(), resource.clone())
        .unwrap();
    let reacquired = store
        .claim(owner.clone(), "server".to_owned(), resource.clone())
        .unwrap();
    assert_eq!(reacquired.generation, 1);

    let mut foreign = owner.clone();
    if let ReservationIdentity::Managed { run } = &mut foreign {
        run.commit_sha = "f".repeat(40);
    }
    assert!(matches!(
        store.continue_owner(&resource, &foreign, "server"),
        Err(ReservationError::IdentityMismatch)
    ));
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
