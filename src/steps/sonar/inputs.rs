use super::SonarError;
use crate::{
    config::HostPolicy,
    executor::docker_prepare::{FileFingerprint, snapshot_inventory_filtered},
};
use sha2::{Digest, Sha256};
use std::{
    collections::BTreeMap,
    fs,
    path::{Component, Path, PathBuf},
};

pub struct SonarInputs {
    root: PathBuf,
    properties_file: PathBuf,
    files: BTreeMap<String, FileFingerprint>,
    preserved: Vec<PathBuf>,
    warnings: Vec<String>,
}

impl SonarInputs {
    pub fn collect(
        project_root: &Path,
        properties_file: &Path,
        policy: &HostPolicy,
    ) -> Result<Self, SonarError> {
        reject_link(project_root)?;
        let root = project_root.canonicalize()?;
        if !policy.mount_roots.iter().any(|allowed| {
            allowed
                .canonicalize()
                .is_ok_and(|allowed| root.starts_with(allowed))
        }) {
            return Err(SonarError(
                "project root is outside allowed policy roots".into(),
            ));
        }
        let properties_file = properties_file.canonicalize()?;
        if !properties_file.starts_with(&root) {
            return Err(SonarError("properties_file escapes project root".into()));
        }
        if fs::metadata(&properties_file)?.len() > 1024 * 1024 {
            return Err(SonarError("properties file exceeds 1 MiB".into()));
        }
        let bytes = fs::read(&properties_file)?;
        std::str::from_utf8(&bytes)
            .map_err(|_| SonarError("properties file must be UTF-8".into()))?;
        let mut properties = BTreeMap::new();
        let mut has_credentials = false;
        java_properties::PropertiesIter::new_with_encoding(bytes.as_slice(), encoding_rs::UTF_8)
            .read_into(|key, value| {
                if matches!(
                    key.as_str(),
                    "sonar.token" | "sonar.login" | "sonar.password"
                ) {
                    has_credentials = true;
                }
                properties.insert(key, value);
            })
            .map_err(|_| SonarError("invalid Java properties file".into()))?;
        if has_credentials {
            return Err(SonarError(
                "credentials in properties are forbidden; use SONAR_TOKEN".into(),
            ));
        }
        if properties
            .keys()
            .any(|key| key.starts_with("sonar.branch.") || key.starts_with("sonar.pullrequest."))
        {
            return Err(SonarError(
                "branch and pull request properties are controlled by the runtime CI context"
                    .into(),
            ));
        }
        if properties.contains_key("sonar.projectBaseDir")
            || properties.contains_key("sonar.modules")
        {
            return Err(SonarError("projectBaseDir and legacy modules are not supported with project.settings; use project-relative sources".into()));
        }
        let mut preserved = vec![properties_file.clone()];
        for key in [
            "sonar.sources",
            "sonar.tests",
            "sonar.coverageReportPaths",
            "sonar.externalIssuesReportPaths",
            "sonar.bsl.languageserver.reportPaths",
        ] {
            if let Some(paths) = properties.get(key) {
                for path in paths
                    .split(',')
                    .map(str::trim)
                    .filter(|path| !path.is_empty())
                {
                    let relative = safe_relative(path)?;
                    let input = root.join(relative);
                    if !input.canonicalize()?.starts_with(&root) {
                        return Err(SonarError(format!("{key} escapes project root")));
                    }
                    if secret_path(&input, &root) {
                        return Err(SonarError(format!("{key} references a credential file")));
                    }
                    if input != root && relative != Path::new(".") {
                        preserved.push(input);
                    }
                }
            }
        }
        let git = root.join(".git");
        if git.exists() {
            reject_link(&git)?;
        }
        if git.join("objects/info/alternates").exists() {
            return Err(SonarError(
                "external Git object alternates are not supported; use a self-contained checkout"
                    .into(),
            ));
        }
        let mut warnings = Vec::new();
        if git.is_file() {
            return Err(SonarError(
                "linked worktree/external gitdir is not supported; use a regular checkout".into(),
            ));
        }
        if git.join("shallow").is_file() {
            warnings.push("shallow checkout: SCM blame/new-code may be incomplete; fetch full history (GitLab GIT_DEPTH=0)".into());
        } else if !git.is_dir() {
            warnings.push("SCM metadata is unavailable; automatic blame is unavailable".into());
        }
        let mut result = Self {
            root,
            properties_file,
            files: BTreeMap::new(),
            preserved,
            warnings,
        };
        result.files = result.inventory()?;
        Ok(result)
    }

    pub fn root(&self) -> &Path {
        &self.root
    }
    pub fn properties_relative(&self) -> Result<String, SonarError> {
        Ok(self
            .properties_file
            .strip_prefix(&self.root)
            .map_err(|_| SonarError("invalid properties path".into()))?
            .to_str()
            .ok_or_else(|| SonarError("non UTF-8 properties path".into()))?
            .replace('\\', "/"))
    }
    pub fn manifest(&self) -> &BTreeMap<String, FileFingerprint> {
        &self.files
    }

    /// A bind exposes the whole checkout. Refuse it if any non-SCM file would
    /// escape the snapshot allowlist. SCM is always overlaid with sanitized data.
    pub fn mount_eligible(&self) -> Result<bool, SonarError> {
        let masked = self.masks_run_store()?;
        let exposed = snapshot_inventory_filtered(&self.root, &|path| {
            !masked || !path.starts_with(self.root.join("build/v8-ci"))
        })
        .map_err(|error| SonarError(error.to_string()))?;
        Ok(exposed
            .iter()
            .all(|(path, hash)| self.files.get(path) == Some(hash)))
    }

    /// The ordinary run store exists before analysis. A separate empty read-only
    /// volume hides this one internal tree; other generated outputs still deny mount.
    pub fn masks_run_store(&self) -> Result<bool, SonarError> {
        let path = self.root.join("build/v8-ci");
        if !path.exists() {
            return Ok(false);
        }
        reject_link(&self.root.join("build"))?;
        reject_link(&path)?;
        if !path.is_dir() {
            return Err(SonarError(
                "run store mount mask requires a directory".into(),
            ));
        }
        Ok(true)
    }

    pub fn stage_scm(&self, destination: &Path) -> Result<(), SonarError> {
        for (relative, expected) in self.files.iter().filter(|(p, _)| p.starts_with(".git/")) {
            let target = destination.join(relative.trim_start_matches(".git/"));
            fs::create_dir_all(
                target
                    .parent()
                    .ok_or_else(|| SonarError("missing SCM parent".into()))?,
            )?;
            fs::copy(self.root.join(relative), &target)?;
            if &hash_file(&target)? != expected {
                return Err(SonarError("SCM input changed during staging".into()));
            }
        }
        self.verify_unchanged()
    }
    pub fn warnings(&self) -> &[String] {
        &self.warnings
    }
    pub fn manifest_sha256(&self) -> Result<String, SonarError> {
        let bytes = serde_json::to_vec(&self.files)
            .map_err(|_| SonarError("cannot serialize manifest".into()))?;
        Ok(format!("{:x}", Sha256::digest(bytes)))
    }
    pub fn verify_unchanged(&self) -> Result<(), SonarError> {
        if self.files != self.inventory()? {
            return Err(SonarError(
                "input files changed during Sonar analysis; result discarded".into(),
            ));
        }
        Ok(())
    }
    pub fn stage_copy(&self, destination: &Path) -> Result<(), SonarError> {
        reject_link(destination)?;
        for (relative, expected) in &self.files {
            let source = self.root.join(safe_relative(relative)?);
            reject_link(&source)?;
            let target = destination.join(relative);
            let parent = target
                .parent()
                .ok_or_else(|| SonarError("missing input parent".into()))?;
            fs::create_dir_all(parent)?;
            fs::copy(&source, &target)?;
            let actual = hash_file(&target)?;
            if &actual != expected {
                return Err(SonarError(format!("input changed during copy: {relative}")));
            }
        }
        self.verify_unchanged()
    }

    fn inventory(&self) -> Result<BTreeMap<String, FileFingerprint>, SonarError> {
        let include = |path: &Path| {
            !secret_path(path, &self.root)
                && (!output_path(path, &self.root)
                    || self
                        .preserved
                        .iter()
                        .any(|input| path.starts_with(input) || input.starts_with(path)))
        };
        let mut files = snapshot_inventory_filtered(&self.root, &include)
            .map_err(|error| SonarError(error.to_string()))?;
        let git = self.root.join(".git");
        if git.exists() {
            reject_link(&git)?;
        }
        if git.is_file() {
            return Err(SonarError("external gitdir rejected".into()));
        }
        for name in ["HEAD", "index", "packed-refs", "shallow", "objects", "refs"] {
            let part = git.join(name);
            if !part.exists() {
                continue;
            }
            let is_dir = part.is_dir();
            for (relative, fingerprint) in snapshot_inventory_filtered(&part, &|_| true)
                .map_err(|error| SonarError(error.to_string()))?
            {
                let relative = if is_dir {
                    format!(".git/{name}/{relative}")
                } else {
                    format!(".git/{relative}")
                };
                files.insert(relative, fingerprint);
            }
        }
        Ok(files)
    }
}

fn secret_path(path: &Path, root: &Path) -> bool {
    let relative = path.strip_prefix(root).unwrap_or(path);
    if relative.starts_with("build/v8-ci") {
        return true;
    }
    relative.components().any(|part| {
        let part = part.as_os_str().to_string_lossy().to_ascii_lowercase();
        part == ".env"
            || part.starts_with(".env.")
            || matches!(
                part.as_str(),
                ".ssh"
                    | ".aws"
                    | ".azure"
                    | ".docker"
                    | "gcloud"
                    | ".npmrc"
                    | ".netrc"
                    | "_netrc"
                    | ".git-credentials"
                    | ".pypirc"
                    | "credentials.json"
                    | "service-account.json"
                    | "application_default_credentials.json"
            )
            || part.ends_with(".pem")
            || part.ends_with(".pfx")
            || part.ends_with(".ppk")
            || part.ends_with(".key")
            || part.ends_with(".1cd")
            || part.ends_with(".dt")
    })
}

fn output_path(path: &Path, root: &Path) -> bool {
    path.strip_prefix(root)
        .unwrap_or(path)
        .components()
        .any(|part| {
            matches!(
                part.as_os_str().to_str(),
                Some(
                    "build"
                        | "target"
                        | "artifacts"
                        | ".superpowers"
                        | ".scannerwork"
                        | "node_modules"
                        | "bin"
                        | "obj"
                )
            )
        })
}

fn safe_relative(path: &str) -> Result<&Path, SonarError> {
    let value = Path::new(path);
    if value.is_absolute()
        || path.contains(['\\', '\0', '\n', '\r', ':'])
        || value
            .components()
            .any(|part| !matches!(part, Component::Normal(_) | Component::CurDir))
    {
        return Err(SonarError(
            "input path must be project-relative without parent traversal".into(),
        ));
    }
    Ok(value)
}

fn reject_link(path: &Path) -> Result<(), SonarError> {
    let metadata = fs::symlink_metadata(path)?;
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        if metadata.file_attributes() & 0x400 != 0 {
            return Err(SonarError("reparse input rejected".into()));
        }
    }
    if metadata.file_type().is_symlink() {
        return Err(SonarError("symlink input rejected".into()));
    }
    Ok(())
}

fn hash_file(path: &Path) -> Result<FileFingerprint, SonarError> {
    use std::io::Read;
    let mut file = fs::File::open(path)?;
    let mut digest = Sha256::new();
    let mut size = 0;
    let mut buffer = [0u8; 65536];
    loop {
        let count = file.read(&mut buffer)?;
        if count == 0 {
            break;
        }
        size += count as u64;
        digest.update(&buffer[..count]);
    }
    Ok(FileFingerprint {
        size,
        sha256: format!("{:x}", digest.finalize()),
    })
}
