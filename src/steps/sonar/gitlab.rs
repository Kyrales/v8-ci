use super::{SonarError, SonarSubmission};
use cap_fs_ext::DirExt;
use cap_std::fs::{Dir, OpenOptions};
use std::{
    io::{ErrorKind, Write},
    path::{Component, Path},
};

pub struct GitLabSonarReports {
    pub annotations: Vec<u8>,
    pub dotenv: Vec<u8>,
}

pub fn render_gitlab_reports(
    submission: &SonarSubmission,
) -> Result<GitLabSonarReports, SonarError> {
    let url = &submission.dashboard_url;
    if !matches!(url.scheme(), "http" | "https")
        || !url.username().is_empty()
        || url.password().is_some()
        || url.as_str().chars().any(char::is_control)
    {
        return Err(SonarError("unsafe GitLab Sonar URL".into()));
    }
    Ok(GitLabSonarReports {
        annotations:serde_json::to_vec_pretty(&serde_json::json!({"sonarqube":[{"external_link":{"label":"SonarQube","url":url.as_str()}}]})).map_err(|_|SonarError("cannot encode GitLab annotations".into()))?,
        dotenv:format!("V8_CI_SONAR_URL={}\n",url.as_str()).into_bytes(),
    })
}

/// Explicitly opted-in by the GitLab checkout invocation. Every operation stays
/// relative to directory handles; a checkout symlink cannot redirect the export.
pub struct GitLabSonarExport {
    directory: Dir,
}
impl GitLabSonarExport {
    pub fn new(ci_project_dir: &Path, export_root: &Path) -> Result<Self, SonarError> {
        if !ci_project_dir.is_absolute() {
            return Err(SonarError("CI_PROJECT_DIR must be absolute".into()));
        }
        let relative = export_root
            .strip_prefix(ci_project_dir)
            .map_err(|_| SonarError("Sonar export is outside CI_PROJECT_DIR".into()))?;
        if relative.as_os_str().is_empty()
            || relative
                .components()
                .any(|c| !matches!(c, Component::Normal(_)))
        {
            return Err(SonarError("invalid Sonar export path".into()));
        }
        let mut directory = Dir::open_ambient_dir(ci_project_dir, cap_std::ambient_authority())?;
        for component in relative.components() {
            let name = component.as_os_str();
            match directory.create_dir(name) {
                Ok(()) => {}
                Err(e) if e.kind() == ErrorKind::AlreadyExists => {}
                Err(e) => return Err(e.into()),
            }
            directory = directory.open_dir_nofollow(name)?;
        }
        Ok(Self { directory })
    }
    pub fn clear(&self) -> Result<(), SonarError> {
        for name in ["annotations.json", "sonar.env"] {
            match self.directory.remove_file(name) {
                Ok(()) => {}
                Err(e) if e.kind() == ErrorKind::NotFound => {}
                Err(e) => return Err(e.into()),
            }
        }
        Ok(())
    }
    pub fn publish(&self, submission: &SonarSubmission) -> Result<(), SonarError> {
        self.clear()?;
        let reports = render_gitlab_reports(submission)?;
        let result = (|| {
            self.write("annotations.json", &reports.annotations)?;
            self.write("sonar.env", &reports.dotenv)
        })();
        if result.is_err() {
            self.clear()?;
        }
        result
    }
    fn write(&self, name: &str, bytes: &[u8]) -> Result<(), SonarError> {
        let temporary = format!(".sonar-{}.tmp", uuid::Uuid::new_v4());
        let result = (|| {
            let mut options = OpenOptions::new();
            options.write(true).create_new(true);
            let mut file = self.directory.open_with(&temporary, &options)?;
            file.write_all(bytes)?;
            file.sync_all()?;
            self.directory.rename(&temporary, &self.directory, name)?;
            Ok::<_, SonarError>(())
        })();
        let _ = self.directory.remove_file(&temporary);
        result
    }
}
