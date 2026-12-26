use super::{GenerationLease, GenerationStore, RunIdentity};
use crate::config::{ContinuationPolicy, RedactionSet};
use crate::domain::{Plan, StepId, StepState};
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use std::collections::{BTreeMap, BTreeSet};
use std::fs::{self, File, OpenOptions};
use std::io::{self, Read, Write};
use std::path::{Component, Path, PathBuf};
use thiserror::Error;
use uuid::Uuid;

const MANIFEST_FILE: &str = "handoff.json";
const FIXED_FILES: [&str; 3] = ["run.json", "plan.json", "ci-context.json"];

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct HandoffManifestV1 {
    pub version: u8,
    pub run_id: Uuid,
    pub identity_sha256: String,
    pub generation: u64,
    pub nonce: String,
    pub frontier: StepId,
    pub outcomes: BTreeMap<StepId, StepState>,
    pub artifacts: Vec<HandoffArtifact>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub docker_image_id: Option<String>,
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct HandoffArtifact {
    pub path: PathBuf,
    pub size: u64,
    pub sha256: String,
}

pub struct HandoffExporter;

impl HandoffExporter {
    pub(crate) fn source_artifacts(
        policy: &ContinuationPolicy,
        source_root: &Path,
        transferable: &[PathBuf],
    ) -> Result<Vec<HandoffArtifact>, HandoffError> {
        Self::source_artifacts_with_diagnostic(policy, source_root, transferable, None)
    }

    pub(crate) fn source_artifacts_with_diagnostic(
        policy: &ContinuationPolicy,
        source_root: &Path,
        transferable: &[PathBuf],
        projected_run: Option<&[u8]>,
    ) -> Result<Vec<HandoffArtifact>, HandoffError> {
        let paths = FIXED_FILES
            .into_iter()
            .map(PathBuf::from)
            .chain(transferable.iter().cloned())
            .collect::<std::collections::BTreeSet<_>>();
        reject_reparse_chain(source_root)?;
        let root = source_root.canonicalize()?;
        paths
            .into_iter()
            .map(|path| {
                validate_whitelisted_path(&path)?;
                let bytes = if path == Path::new("run.json") {
                    let bytes = if let Some(projected_run) = projected_run {
                        projected_run.to_vec()
                    } else {
                        read_source_file(&root, &path, policy.max_handoff_file_bytes)?
                    };
                    sanitized_run_diagnostic(bytes)?
                } else {
                    read_source_file(&root, &path, policy.max_handoff_file_bytes)?
                };
                Ok(HandoffArtifact {
                    path,
                    size: bytes.len() as u64,
                    sha256: format!("{:x}", Sha256::digest(&bytes)),
                })
            })
            .collect()
    }

    #[allow(clippy::too_many_arguments)]
    pub fn export(
        policy: &ContinuationPolicy,
        source_root: &Path,
        output: &Path,
        identity: &RunIdentity,
        generation: u64,
        nonce: String,
        frontier: StepId,
        outcomes: BTreeMap<StepId, StepState>,
        transferable: &[PathBuf],
        redactions: &RedactionSet,
    ) -> Result<HandoffManifestV1, HandoffError> {
        Self::export_before_publish(
            policy,
            source_root,
            output,
            identity,
            generation,
            nonce,
            frontier,
            outcomes,
            transferable,
            redactions,
            None,
            |_| Ok(()),
        )
    }

    #[allow(clippy::too_many_arguments)]
    pub(crate) fn export_before_publish(
        policy: &ContinuationPolicy,
        source_root: &Path,
        output: &Path,
        identity: &RunIdentity,
        generation: u64,
        nonce: String,
        frontier: StepId,
        outcomes: BTreeMap<StepId, StepState>,
        transferable: &[PathBuf],
        redactions: &RedactionSet,
        recorded_artifacts: Option<&[HandoffArtifact]>,
        before_publish: impl FnOnce(&HandoffManifestV1) -> Result<(), HandoffError>,
    ) -> Result<HandoffManifestV1, HandoffError> {
        policy.validate().map_err(|_| HandoffError::InvalidPolicy)?;
        validate_output(policy, output)?;
        reject_reparse_chain(source_root)?;
        let source_root = source_root.canonicalize()?;
        let parent = output.parent().ok_or(HandoffError::InvalidPath)?;
        let temporary = parent.join(format!(".handoff-{}.tmp", Uuid::new_v4()));
        fs::create_dir(&temporary)?;
        let result = (|| {
            let mut paths = FIXED_FILES
                .into_iter()
                .map(PathBuf::from)
                .collect::<Vec<_>>();
            paths.extend(transferable.iter().cloned());
            paths.sort();
            paths.dedup();
            if recorded_artifacts.is_some_and(|expected| expected.len() != paths.len()) {
                return Err(HandoffError::IntegrityMismatch);
            }
            if paths.len() as u32 + 1 > policy.max_handoff_files {
                return Err(HandoffError::LimitExceeded);
            }
            let mut artifacts = Vec::with_capacity(paths.len());
            let mut total = 0_u64;
            for (index, relative) in paths.into_iter().enumerate() {
                validate_whitelisted_path(&relative)?;
                let bytes = if relative == Path::new("run.json") {
                    sanitized_run_diagnostic(read_source_file(
                        &source_root,
                        &relative,
                        policy.max_handoff_file_bytes,
                    )?)?
                } else {
                    read_source_file(&source_root, &relative, policy.max_handoff_file_bytes)?
                };
                if handoff_contains_secret(&relative, &bytes, redactions)? {
                    return Err(HandoffError::SecretDetected);
                }
                total = total
                    .checked_add(bytes.len() as u64)
                    .ok_or(HandoffError::LimitExceeded)?;
                if total > policy.max_handoff_bytes {
                    return Err(HandoffError::LimitExceeded);
                }
                let artifact = HandoffArtifact {
                    path: relative.clone(),
                    size: bytes.len() as u64,
                    sha256: format!("{:x}", Sha256::digest(&bytes)),
                };
                if recorded_artifacts.is_some_and(|expected| expected.get(index) != Some(&artifact)) {
                    return Err(HandoffError::IntegrityMismatch);
                }
                let destination = temporary.join(&relative);
                if let Some(parent) = destination.parent() {
                    fs::create_dir_all(parent)?;
                }
                write_new_file(&destination, &bytes)?;
                artifacts.push(artifact);
            }
            if Uuid::parse_str(&nonce).is_err() {
                return Err(HandoffError::InvalidManifest);
            }
            let manifest = HandoffManifestV1 {
                version: 1,
                run_id: Uuid::parse_str(&identity.run_id)
                    .map_err(|_| HandoffError::ForeignIdentity)?,
                identity_sha256: identity_sha256(identity)?,
                generation,
                nonce,
                frontier,
                outcomes,
                artifacts,
                docker_image_id: serde_json::from_slice::<serde_json::Value>(&read_source_file(
                    &source_root,
                    Path::new("run.json"),
                    policy.max_handoff_file_bytes,
                )?)?
                .get("docker_identity")
                .and_then(|value| value.get("image_id"))
                .and_then(serde_json::Value::as_str)
                .map(str::to_owned),
            };
            let manifest_bytes = serde_json::to_vec_pretty(&manifest)?;
            if manifest_bytes.len() as u64 > policy.max_handoff_file_bytes
                || total.saturating_add(manifest_bytes.len() as u64) > policy.max_handoff_bytes
            {
                return Err(HandoffError::LimitExceeded);
            }
            write_new_file(&temporary.join(MANIFEST_FILE), &manifest_bytes)?;
            sync_directory(&temporary)?;
            before_publish(&manifest)?;
            fs::rename(&temporary, output)?;
            sync_directory(parent)?;
            Ok(manifest)
        })();
        if result.is_err() {
            let _ = fs::remove_dir_all(&temporary);
        }
        result
    }
}

fn handoff_contains_secret(
    relative: &Path,
    bytes: &[u8],
    redactions: &RedactionSet,
) -> Result<bool, HandoffError> {
    use crate::integrations::{EmailableReport, ReportPublication};
    use crate::run_store::{RECOVERY_HTML_PATH, RECOVERY_RESULT_PATH};
    use serde_json::{Value, json};

    if relative == Path::new(RECOVERY_RESULT_PATH)
        && let Ok(result) = serde_json::from_slice::<Value>(bytes)
        // Accept structural exceptions only for the canonical bytes written by RunStore.
        && serde_json::to_vec_pretty(&result)? == bytes
    {
        if result == json!({"partial": true, "status": "no-results"}) {
            return Ok(false);
        }
        if let Some(fields) = result.get("publication")
            && let Ok(publication) = serde_json::from_value::<ReportPublication>(fields.clone())
            && (result == json!({"partial": true, "publication": &publication})
                || (matches!(&publication, ReportPublication::Published { report_url, .. } if report_url.is_empty())
                    && result == json!({"partial": true, "publication": &publication, "report_url_omitted": true})))
        {
            let contains = |value: &str| redactions.contains_secret_bytes(value.as_bytes());
            return Ok(match publication {
                ReportPublication::Published { project_id, report_url, files, emailable } => {
                    contains(&project_id)
                        || contains(&report_url)
                        || files.iter().any(|file| contains(file))
                        || matches!(emailable, EmailableReport::Available { artifact: Some(path), .. }
                            if path != RECOVERY_HTML_PATH && contains(&path))
                }
                ReportPublication::DryRun { evidence } => {
                    evidence.file_name != "allure-dry-run.json" && contains(&evidence.file_name)
                }
                ReportPublication::Disabled => false,
            });
        }
    }

    if relative == Path::new("run.json") && redactions.contains_secret_bytes(bytes) {
        let mut diagnostic: Value = serde_json::from_slice(bytes)?;
        if let Some(artifacts) = diagnostic.get_mut("artifacts").and_then(Value::as_object_mut) {
            for path in [RECOVERY_RESULT_PATH, RECOVERY_HTML_PATH] {
                if let Some(mut artifact) = artifacts.remove(path) {
                    if artifact.get("relative_path").and_then(Value::as_str) == Some(path) {
                        artifact.as_object_mut().expect("artifact metadata").remove("relative_path");
                        if redactions.contains_secret_bytes(&serde_json::to_vec(&artifact)?) {
                            return Ok(true);
                        }
                    } else {
                        artifacts.insert(path.into(), artifact);
                    }
                }
            }
        }
        return Ok(redactions.contains_secret_bytes(&serde_json::to_vec(&diagnostic)?));
    }
    Ok(redactions.contains_secret_bytes(bytes))
}

#[cfg(test)]
#[test]
fn handoff_secret_check_distinguishes_report_structure_from_external_values() {
    use crate::config::SecretString;
    use crate::run_store::{RECOVERY_HTML_PATH, RECOVERY_RESULT_PATH};
    use serde_json::json;

    let redactions = RedactionSet::from_secrets(["publication", "published"].map(SecretString::new));
    let mut result = json!({"partial": true, "publication": {
        "outcome": "published", "project_id": "ci", "report_url": "https://reports.invalid/42",
        "files": ["test.json"], "emailable": {"state": "available", "artifact": RECOVERY_HTML_PATH}
    }});
    let path = Path::new(RECOVERY_RESULT_PATH);
    let clean = serde_json::to_vec_pretty(&result).unwrap();
    assert!(!handoff_contains_secret(path, &clean, &redactions).unwrap());
    assert!(handoff_contains_secret(Path::new("plan.json"), &clean, &redactions).unwrap());
    result["publication"]["files"][0] = json!("published.json");
    assert!(handoff_contains_secret(path, &serde_json::to_vec_pretty(&result).unwrap(), &redactions).unwrap());
    let diagnostic = json!({"artifacts": {(RECOVERY_RESULT_PATH): {
        "relative_path": RECOVERY_RESULT_PATH, "size": 20, "sha256": "abc"
    }}});
    let diagnostic_path = Path::new("run.json");
    assert!(!handoff_contains_secret(
        diagnostic_path, &serde_json::to_vec_pretty(&diagnostic).unwrap(), &redactions
    ).unwrap());
    let mut diagnostic = diagnostic;
    diagnostic["other"] = json!("publication");
    assert!(handoff_contains_secret(
        diagnostic_path, &serde_json::to_vec_pretty(&diagnostic).unwrap(), &redactions
    ).unwrap());
}

fn sanitized_run_diagnostic(bytes: Vec<u8>) -> Result<Vec<u8>, HandoffError> {
    let mut value: serde_json::Value = serde_json::from_slice(&bytes)?;
    let object = value.as_object_mut().ok_or(HandoffError::InvalidManifest)?;
    // Saving the export receipt advances this revision without changing the exported run data.
    for private in [
        "version",
        "database_payloads",
        "publication",
        "publication_failure",
        "prepared_release_project",
        "runner_identity",
        "graph_recovery",
        "cleanup_blockers",
        "container_observations",
        "handoff_manifests",
        "handoff_targets",
        "final_segment_without_export",
    ] {
        object.remove(private);
    }
    if let Some(artifacts) = object
        .get_mut("artifacts")
        .and_then(serde_json::Value::as_object_mut)
    {
        artifacts.retain(|path, _| validate_whitelisted_path(Path::new(path)).is_ok());
    }
    Ok(serde_json::to_vec_pretty(&value)?)
}

#[cfg(test)]
#[test]
fn rejected_receipt_does_not_publish_handoff() {
    let temp = tempfile::tempdir().unwrap();
    let source = temp.path().join("source");
    let exports = temp.path().join("exports");
    fs::create_dir(&source).unwrap();
    fs::create_dir(&exports).unwrap();
    for path in FIXED_FILES {
        fs::write(source.join(path), b"{}").unwrap();
    }
    let policy = ContinuationPolicy {
        managed_state_roots: BTreeMap::from([("default".into(), source.clone())]),
        ci_export_roots: vec![exports.clone()],
        durable_lock_root: temp.path().to_path_buf(),
        runner_instance_id: "tests".into(),
        process_lease: std::time::Duration::from_secs(30),
        max_handoff_bytes: 4096,
        max_handoff_files: 8,
        max_handoff_file_bytes: 2048,
        trusted_tool_roots: vec![temp.path().to_path_buf()],
    };
    let identity = RunIdentity {
        project: crate::ci_context::ProjectIdentity::new("https://example.org", "ci", "tests")
            .unwrap(),
        pipeline_id: "test".into(),
        commit_sha: "a".repeat(40),
        runner_instance_id: "tests".into(),
        run_id: Uuid::new_v4().to_string(),
        ci_context_sha256: "b".repeat(64),
        config_fingerprint: "c".repeat(64),
        plan_sha256: "d".repeat(64),
        binary: crate::continuation::TrustedBinaryIdentity {
            product: "v8-ci".into(),
            version: semver::Version::new(0, 2, 2),
            sha256: "e".repeat(64),
            canonical_path: std::env::current_exe().unwrap(),
        },
    };
    let output = exports.join("handoff");
    let result = HandoffExporter::export_before_publish(
        &policy,
        &source,
        &output,
        &identity,
        1,
        Uuid::new_v4().to_string(),
        StepId::new("v8.test.yaxunit"),
        BTreeMap::new(),
        &[],
        &RedactionSet::default(),
        None,
        |manifest| {
            assert!(!output.exists());
            assert_eq!(manifest.artifacts.len(), FIXED_FILES.len());
            Err(HandoffError::GenerationClaim)
        },
    );
    assert!(matches!(result, Err(HandoffError::GenerationClaim)));
    assert!(fs::read_dir(exports).unwrap().next().is_none());
}

#[cfg(test)]
#[test]
fn recovery_export_receipt_does_not_change_diagnostic_bytes() {
    let before = br#"{"version":13,"graph_recovery":{"exit":"infra"},"states":{}}"#;
    let after = br#"{"version":14,"graph_recovery":{"exit":"infra"},"states":{},"handoff_manifests":{"1":"receipt"}}"#;
    let initial = sanitized_run_diagnostic(before.to_vec()).unwrap();
    assert_eq!(initial, sanitized_run_diagnostic(after.to_vec()).unwrap());
    assert_ne!(initial, sanitized_run_diagnostic(
        br#"{"version":15,"graph_recovery":{"exit":"infra"},"states":{"test":{"state":"cancelled"}}}"#.to_vec()
    ).unwrap());
}

pub struct HandoffImporter;

impl HandoffImporter {
    pub fn inspect_manifest(
        policy: &ContinuationPolicy,
        root: &Path,
    ) -> Result<HandoffManifestV1, HandoffError> {
        policy.validate().map_err(|_| HandoffError::InvalidPolicy)?;
        validate_import_root(policy, root)?;
        reject_reparse_chain(root)?;
        let root = root.canonicalize()?;
        let bytes = read_pinned_file(&root.join(MANIFEST_FILE), policy.max_handoff_file_bytes)?;
        let manifest: HandoffManifestV1 = serde_json::from_slice(&bytes)?;
        if manifest.version != 1
            || Uuid::parse_str(&manifest.nonce).is_err()
            || manifest.artifacts.len() as u32 + 1 > policy.max_handoff_files
        {
            return Err(HandoffError::InvalidManifest);
        }
        Ok(manifest)
    }

    pub fn import(
        policy: &ContinuationPolicy,
        root: &Path,
        expected: &RunIdentity,
        plan: &Plan,
    ) -> Result<ImportedHandoff, HandoffError> {
        policy.validate().map_err(|_| HandoffError::InvalidPolicy)?;
        validate_import_root(policy, root)?;
        reject_reparse_chain(root)?;
        let root = root.canonicalize()?;
        let manifest_bytes =
            read_pinned_file(&root.join(MANIFEST_FILE), policy.max_handoff_file_bytes)?;
        let manifest: HandoffManifestV1 = serde_json::from_slice(&manifest_bytes)?;
        if manifest.version != 1
            || manifest.run_id.to_string() != expected.run_id
            || manifest.identity_sha256 != identity_sha256(expected)?
            || Uuid::parse_str(&manifest.nonce).is_err()
            || plan.node(&manifest.frontier).is_none()
            || manifest
                .outcomes
                .keys()
                .any(|step| plan.node(step).is_none())
        {
            return Err(HandoffError::ForeignIdentity);
        }
        if manifest.artifacts.len() as u32 + 1 > policy.max_handoff_files {
            return Err(HandoffError::LimitExceeded);
        }
        let mut declared = BTreeSet::from([PathBuf::from(MANIFEST_FILE)]);
        let mut files = BTreeMap::new();
        let mut total = manifest_bytes.len() as u64;
        for artifact in &manifest.artifacts {
            validate_whitelisted_path(&artifact.path)?;
            if artifact.size > policy.max_handoff_file_bytes
                || artifact.sha256.len() != 64
                || !declared.insert(artifact.path.clone())
            {
                return Err(HandoffError::InvalidManifest);
            }
            let path = root.join(&artifact.path);
            reject_reparse_chain(&path)?;
            let bytes = read_pinned_file(&path, policy.max_handoff_file_bytes)?;
            if bytes.len() as u64 != artifact.size
                || format!("{:x}", Sha256::digest(&bytes)) != artifact.sha256.to_ascii_lowercase()
            {
                return Err(HandoffError::IntegrityMismatch);
            }
            total = total
                .checked_add(artifact.size)
                .ok_or(HandoffError::LimitExceeded)?;
            if total > policy.max_handoff_bytes {
                return Err(HandoffError::LimitExceeded);
            }
            files.insert(artifact.path.clone(), bytes);
        }
        let actual = list_regular_files(&root, policy.max_handoff_files)?;
        if actual != declared {
            return Err(HandoffError::UnexpectedPath);
        }
        Ok(ImportedHandoff { manifest, files })
    }

    pub fn import_and_claim(
        policy: &ContinuationPolicy,
        root: &Path,
        expected: &RunIdentity,
        plan: &Plan,
        generations: &GenerationStore,
        process_lease: std::time::Duration,
    ) -> Result<(ImportedHandoff, GenerationLease), HandoffError> {
        let imported = Self::import(policy, root, expected, plan)?;
        let lease = generations
            .claim(
                imported.manifest.generation,
                &imported.manifest.nonce,
                process_lease,
            )
            .map_err(|_| HandoffError::GenerationClaim)?;
        Ok((imported, lease))
    }
}

pub struct ImportedHandoff {
    manifest: HandoffManifestV1,
    files: BTreeMap<PathBuf, Vec<u8>>,
}

impl ImportedHandoff {
    pub fn manifest(&self) -> &HandoffManifestV1 {
        &self.manifest
    }

    pub fn bytes(&self, path: impl AsRef<Path>) -> Option<&[u8]> {
        self.files.get(path.as_ref()).map(Vec::as_slice)
    }

    pub fn paths(&self) -> impl Iterator<Item = &Path> {
        self.files.keys().map(PathBuf::as_path)
    }
}

fn identity_sha256(identity: &RunIdentity) -> Result<String, HandoffError> {
    Ok(format!(
        "{:x}",
        Sha256::digest(serde_json::to_vec(identity)?)
    ))
}

pub(crate) fn validate_output(
    policy: &ContinuationPolicy,
    output: &Path,
) -> Result<(), HandoffError> {
    if output.exists() || !output.is_absolute() {
        return Err(HandoffError::InvalidPath);
    }
    let parent = output.parent().ok_or(HandoffError::InvalidPath)?;
    reject_reparse_chain(parent)?;
    let parent = parent.canonicalize()?;
    let approved = policy.ci_export_roots.iter().any(|root| {
        reject_reparse_chain(root).is_ok()
            && root
                .canonicalize()
                .is_ok_and(|root| parent.starts_with(root))
    });
    if !approved {
        return Err(HandoffError::InvalidPath);
    }
    Ok(())
}

fn validate_import_root(policy: &ContinuationPolicy, root: &Path) -> Result<(), HandoffError> {
    if !root.is_absolute() {
        return Err(HandoffError::InvalidPath);
    }
    let parent = root.parent().ok_or(HandoffError::InvalidPath)?;
    reject_reparse_chain(parent)?;
    let parent = parent.canonicalize()?;
    if !policy.ci_export_roots.iter().any(|approved| {
        reject_reparse_chain(approved).is_ok()
            && approved
                .canonicalize()
                .is_ok_and(|approved| parent.starts_with(approved))
    }) {
        return Err(HandoffError::InvalidPath);
    }
    Ok(())
}

fn validate_whitelisted_path(path: &Path) -> Result<(), HandoffError> {
    let path = safe_relative(path)?;
    let text = path.to_string_lossy().replace('\\', "/");
    let fixed = FIXED_FILES.contains(&text.as_str());
    let portable = text.starts_with("results/tests/yaxunit/")
        || crate::steps::sonar::portable_result_path(&text)
        || text.starts_with("results/tests/syntax/")
        || text == "inputs/syntax-exceptions.txt"
        || text.starts_with("results/tests/va/")
        || text.starts_with("results/publications/report.publish/")
        || (text.starts_with("results/publications/release.publish/") && text.ends_with(".json"));
    if !fixed && !portable
        || text.ends_with(".zip")
        || text.ends_with(".cf")
        || text.ends_with(".cfe")
        || text.ends_with(".dt")
        || text.ends_with(".1CD")
        || text.contains("/.git/")
    {
        return Err(HandoffError::ForbiddenPath);
    }
    Ok(())
}

fn safe_relative(path: &Path) -> Result<&Path, HandoffError> {
    if path.as_os_str().is_empty()
        || path.is_absolute()
        || path
            .components()
            .any(|component| !matches!(component, Component::Normal(_)))
    {
        Err(HandoffError::InvalidPath)
    } else {
        Ok(path)
    }
}

fn read_source_file(
    source_root: &Path,
    relative: &Path,
    limit: u64,
) -> Result<Vec<u8>, HandoffError> {
    safe_relative(relative)?;
    let path = source_root.join(relative);
    reject_reparse_chain(&path)?;
    let canonical = path.canonicalize()?;
    if !canonical.starts_with(source_root) {
        return Err(HandoffError::InvalidPath);
    }
    read_pinned_file(&path, limit)
}

fn read_pinned_file(path: &Path, limit: u64) -> Result<Vec<u8>, HandoffError> {
    let mut file = open_nofollow(path)?;
    let metadata = file.metadata()?;
    if !metadata.is_file() || metadata.len() > limit {
        return Err(HandoffError::LimitExceeded);
    }
    let mut bytes = Vec::with_capacity(metadata.len() as usize);
    Read::by_ref(&mut file)
        .take(limit + 1)
        .read_to_end(&mut bytes)?;
    if bytes.len() as u64 > limit {
        return Err(HandoffError::LimitExceeded);
    }
    Ok(bytes)
}

fn open_nofollow(path: &Path) -> Result<File, HandoffError> {
    let mut options = OpenOptions::new();
    options.read(true);
    #[cfg(unix)]
    {
        use std::os::unix::fs::OpenOptionsExt;
        options.custom_flags(libc::O_NOFOLLOW);
    }
    #[cfg(windows)]
    {
        use std::os::windows::fs::OpenOptionsExt;
        use windows_sys::Win32::Storage::FileSystem::FILE_FLAG_OPEN_REPARSE_POINT;
        options.custom_flags(FILE_FLAG_OPEN_REPARSE_POINT);
    }
    Ok(options.open(path)?)
}

fn write_new_file(path: &Path, bytes: &[u8]) -> Result<(), HandoffError> {
    let mut file = OpenOptions::new().write(true).create_new(true).open(path)?;
    file.write_all(bytes)?;
    file.sync_all()?;
    Ok(())
}

fn list_regular_files(root: &Path, limit: u32) -> Result<BTreeSet<PathBuf>, HandoffError> {
    let mut pending = vec![PathBuf::new()];
    let mut files = BTreeSet::new();
    while let Some(relative) = pending.pop() {
        for entry in fs::read_dir(root.join(&relative))? {
            let entry = entry?;
            let child = relative.join(entry.file_name());
            let metadata = fs::symlink_metadata(entry.path())?;
            if metadata.file_type().is_symlink() || windows_reparse(&metadata) {
                return Err(HandoffError::ReparsePoint);
            }
            if metadata.is_dir() {
                pending.push(child);
            } else if metadata.is_file() {
                files.insert(child);
                if files.len() as u32 > limit {
                    return Err(HandoffError::LimitExceeded);
                }
            } else {
                return Err(HandoffError::UnexpectedPath);
            }
        }
    }
    Ok(files)
}

fn reject_reparse_chain(path: &Path) -> Result<(), HandoffError> {
    if !path.is_absolute() {
        return Err(HandoffError::InvalidPath);
    }
    let mut current = PathBuf::new();
    for component in path.components() {
        current.push(component);
        if current.parent().is_none() {
            continue;
        }
        let metadata = fs::symlink_metadata(&current)?;
        if metadata.file_type().is_symlink() || windows_reparse(&metadata) {
            return Err(HandoffError::ReparsePoint);
        }
    }
    Ok(())
}

fn sync_directory(path: &Path) -> Result<(), HandoffError> {
    #[cfg(not(windows))]
    File::open(path)?.sync_all()?;
    #[cfg(windows)]
    let _ = path;
    Ok(())
}

#[cfg(windows)]
fn windows_reparse(metadata: &fs::Metadata) -> bool {
    use std::os::windows::fs::MetadataExt;
    use windows_sys::Win32::Storage::FileSystem::FILE_ATTRIBUTE_REPARSE_POINT;
    metadata.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0
}

#[cfg(not(windows))]
fn windows_reparse(_: &fs::Metadata) -> bool {
    false
}

#[derive(Debug, Error)]
pub enum HandoffError {
    #[error("invalid handoff host policy")]
    InvalidPolicy,
    #[error("invalid handoff path")]
    InvalidPath,
    #[error("handoff path is not in the exact whitelist")]
    ForbiddenPath,
    #[error("handoff contains an unexpected path")]
    UnexpectedPath,
    #[error("handoff contains a symlink, junction or reparse point")]
    ReparsePoint,
    #[error("handoff exceeds a protocol or policy limit")]
    LimitExceeded,
    #[error("handoff identity, run or frontier is foreign")]
    ForeignIdentity,
    #[error("handoff manifest is invalid")]
    InvalidManifest,
    #[error("handoff file integrity mismatch")]
    IntegrityMismatch,
    #[error("handoff contains a configured secret value")]
    SecretDetected,
    #[error("handoff generation is stale, replayed or concurrently claimed")]
    GenerationClaim,
    #[error(transparent)]
    Io(#[from] io::Error),
    #[error(transparent)]
    Json(#[from] serde_json::Error),
}
