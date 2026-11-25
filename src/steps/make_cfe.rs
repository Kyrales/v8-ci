#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn cfe_names_are_safe_and_case_insensitively_distinct() {
        let name = release_cfe_name("Колонтитулы");
        assert!(name.starts_with("cfe-extension-"));
        assert!(name.ends_with(".cfe"));
        assert!(name.is_ascii());
        assert_ne!(release_cfe_name("Addon"), release_cfe_name("ADDON"));
        assert_ne!(name, release_cfe_name("Другое"));
    }

    #[test]
    fn cfe_manifest_is_absent_after_second_export_fails() {
        let temp = tempfile::tempdir().unwrap();
        let mut store = RunStore::create(temp.path(), Default::default()).unwrap();
        let staging = store.root().join("staging/cfe/test");
        std::fs::create_dir_all(&staging).unwrap();
        let names = ["YAXUNIT".to_owned(), "Колонтитулы".to_owned()];
        std::fs::write(staging.join(release_cfe_name(&names[0])), b"first").unwrap();
        assert!(commit_cfe_manifest(&mut store, &staging, &names).is_err());
        assert!(store.artifact_metadata(MANIFEST_PATH).is_none());
        assert!(
            store
                .artifact_metadata_with_prefix("results/cfe/")
                .is_empty()
        );
        std::fs::write(staging.join(release_cfe_name(&names[1])), b"second").unwrap();
        let manifest = commit_cfe_manifest(&mut store, &staging, &names).unwrap();
        assert_eq!(manifest.artifacts.len(), 2);
        assert_eq!(manifest.artifacts[1].extension, "Колонтитулы");
        assert!(
            store
                .registered_artifact_path(MANIFEST_PATH)
                .unwrap()
                .is_some()
        );
    }

    #[test]
    fn cfe_export_uses_assigned_infobase() {
        use crate::runner::AssignedCredentials;
        use crate::steps::make_cf::MakeCfStep;
        let output = Path::new("/run/result.cfe");
        let data = Path::new("/run/data");
        let database = Path::new("/run/infobase");
        let credentials = AssignedCredentials {
            user: "Administrator".into(),
            password: Some("test".into()),
        };
        let prepared = MakeCfStep::ibcmd_export_argv(
            output,
            data,
            database,
            Some(&credentials),
            Some("Колонтитулы"),
        )
        .unwrap();
        assert_eq!(
            prepared,
            [
                "infobase",
                "config",
                "save",
                "--data=/run/data",
                "--db-path=/run/infobase",
                "--user",
                "Administrator",
                "--password",
                "test",
                "--extension",
                "Колонтитулы",
                "/run/result.cfe"
            ]
        );
        let standalone =
            MakeCfStep::ibcmd_export_argv(output, data, database, None, Some("Колонтитулы"))
                .unwrap();
        assert!(
            !standalone
                .iter()
                .any(|arg| arg == "--user" || arg == "--password")
        );
    }
}
use std::path::{Path, PathBuf};

use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};

use crate::run_store::{ArtifactDestination, ArtifactMetadata, RunStore, RunStoreError};

pub(crate) const MANIFEST_PATH: &str = "results/cfe/manifest.json";

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct CfeArtifact {
    pub extension: String,
    pub metadata: ArtifactMetadata,
    pub checksum: ArtifactMetadata,
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub(crate) struct CfeManifest {
    pub version: u8,
    pub artifacts: Vec<CfeArtifact>,
}

pub(crate) fn release_cfe_name(extension: &str) -> String {
    let stem: String = extension
        .chars()
        .filter(char::is_ascii)
        .map(|ch| {
            if ch.is_ascii_alphanumeric() {
                ch.to_ascii_lowercase()
            } else {
                '-'
            }
        })
        .take(32)
        .collect();
    let stem = match stem.trim_matches('-') {
        "" => "extension",
        value => value,
    };
    let hash = format!("{:x}", Sha256::digest(extension.as_bytes()));
    format!("cfe-{stem}-{}.cfe", &hash[..16])
}

pub(crate) fn checksum_bytes(sha256: &str, basename: &str) -> Vec<u8> {
    format!("{sha256}  {basename}\n").into_bytes()
}

pub(crate) fn commit_cfe_manifest(
    store: &mut RunStore,
    staging: &Path,
    extensions: &[String],
) -> Result<CfeManifest, MakeCfeError> {
    let names: Vec<_> = extensions
        .iter()
        .map(|name| release_cfe_name(name))
        .collect();
    for name in &names {
        let file = std::fs::symlink_metadata(staging.join(name))?;
        if !file.is_file() || file.file_type().is_symlink() || file.len() == 0 {
            return Err(MakeCfeError::InvalidOutput(staging.join(name)));
        }
    }
    let mut artifacts = Vec::with_capacity(extensions.len());
    for (extension, name) in extensions.iter().zip(names) {
        let metadata = store.publish_artifact(
            &staging.join(&name),
            &ArtifactDestination::new(format!("results/cfe/{name}"))?,
        )?;
        let checksum_name = format!("{name}.sha256");
        let checksum_path = staging.join(&checksum_name);
        std::fs::write(&checksum_path, checksum_bytes(&metadata.sha256, &name))?;
        let checksum = store.publish_artifact(
            &checksum_path,
            &ArtifactDestination::new(format!("results/cfe/{checksum_name}"))?,
        )?;
        artifacts.push(CfeArtifact {
            extension: extension.clone(),
            metadata,
            checksum,
        });
    }
    let manifest = CfeManifest {
        version: 1,
        artifacts,
    };
    let staged_manifest = staging.join("manifest.json");
    std::fs::write(&staged_manifest, serde_json::to_vec(&manifest)?)?;
    store.publish_artifact(&staged_manifest, &ArtifactDestination::new(MANIFEST_PATH)?)?;
    Ok(manifest)
}

#[derive(Debug, thiserror::Error)]
pub(crate) enum MakeCfeError {
    #[error("invalid CFE output: {0}")]
    InvalidOutput(PathBuf),
    #[error(transparent)]
    Io(#[from] std::io::Error),
    #[error(transparent)]
    Json(#[from] serde_json::Error),
    #[error(transparent)]
    Store(#[from] RunStoreError),
}
