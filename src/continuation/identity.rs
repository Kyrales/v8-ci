use crate::ci_context::{CiContext, ProjectIdentity};
use crate::config::ContinuationPolicy;
use semver::Version;
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use std::fs::{self, File, OpenOptions};
use std::io;
use std::path::{Path, PathBuf};
use thiserror::Error;

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
pub struct TrustedBinaryIdentity {
    pub product: String,
    pub version: Version,
    pub sha256: String,
    pub canonical_path: PathBuf,
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct ProvisionalInvocationIdentity {
    pub project: ProjectIdentity,
    pub pipeline_id: String,
    pub commit_sha: String,
    pub runner_instance_id: String,
    pub run_id: String,
    pub ci_context_sha256: String,
    pub binary: TrustedBinaryIdentity,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub config_fingerprint: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub plan_sha256: Option<String>,
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct RunIdentity {
    pub project: ProjectIdentity,
    pub pipeline_id: String,
    pub commit_sha: String,
    pub runner_instance_id: String,
    pub run_id: String,
    pub ci_context_sha256: String,
    pub config_fingerprint: String,
    pub plan_sha256: String,
    pub binary: TrustedBinaryIdentity,
}

impl TryFrom<ProvisionalInvocationIdentity> for RunIdentity {
    type Error = IdentityError;

    fn try_from(identity: ProvisionalInvocationIdentity) -> Result<Self, Self::Error> {
        Ok(Self {
            project: identity.project,
            pipeline_id: identity.pipeline_id,
            commit_sha: identity.commit_sha,
            runner_instance_id: identity.runner_instance_id,
            run_id: identity.run_id,
            ci_context_sha256: identity.ci_context_sha256,
            config_fingerprint: identity.config_fingerprint.ok_or(IdentityError::NotBound)?,
            plan_sha256: identity.plan_sha256.ok_or(IdentityError::NotBound)?,
            binary: identity.binary,
        })
    }
}

#[derive(Clone, Debug, Eq, PartialEq, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub struct ManagedRunLocator {
    pub managed_root_id: String,
    pub project_key: String,
    pub pipeline_id: String,
    pub run_id: String,
}

impl ManagedRunLocator {
    pub fn new(
        managed_root_id: String,
        context: &CiContext,
        run_id: String,
    ) -> Result<Self, IdentityError> {
        if !safe_component(&managed_root_id)
            || !safe_component(&context.pipeline_id)
            || !safe_component(&run_id)
        {
            return Err(IdentityError::InvalidLocator);
        }
        Ok(Self {
            managed_root_id,
            project_key: format!("{:x}", Sha256::digest(context.project.as_str().as_bytes())),
            pipeline_id: context.pipeline_id.clone(),
            run_id,
        })
    }

    pub fn relative_path(&self) -> PathBuf {
        PathBuf::from(&self.project_key)
            .join(&self.pipeline_id)
            .join(&self.run_id)
    }
}

pub(crate) fn context_sha256(context: &CiContext) -> Result<String, IdentityError> {
    context
        .validate()
        .map_err(|_| IdentityError::InvalidContext)?;
    let bytes = serde_json::to_vec(context).map_err(|_| IdentityError::InvalidContext)?;
    Ok(format!("{:x}", Sha256::digest(bytes)))
}

fn safe_component(value: &str) -> bool {
    !value.is_empty()
        && value.len() <= 256
        && value
            .bytes()
            .all(|byte| byte.is_ascii_alphanumeric() || matches!(byte, b'.' | b'_' | b'-'))
}

#[derive(Clone, Debug, Error, Eq, PartialEq)]
pub enum IdentityError {
    #[error("invalid immutable CI context")]
    InvalidContext,
    #[error("invalid managed run locator")]
    InvalidLocator,
    #[error("managed run identity has not been bound to config and plan")]
    NotBound,
}

pub fn verify_trusted_binary(
    executable: &Path,
    policy: &ContinuationPolicy,
) -> Result<TrustedBinaryIdentity, TrustedBinaryError> {
    policy
        .validate()
        .map_err(|_| TrustedBinaryError::InvalidPolicy)?;
    if !policy.is_enabled() {
        return Err(TrustedBinaryError::InvalidPolicy);
    }

    reject_reparse_chain(executable)?;
    let canonical_executable = fs::canonicalize(executable).map_err(TrustedBinaryError::Io)?;
    let under_trusted_root = policy.trusted_tool_roots.iter().any(|root| {
        reject_reparse_chain(root).is_ok()
            && fs::canonicalize(root)
                .is_ok_and(|canonical_root| canonical_executable.starts_with(canonical_root))
    });
    if !under_trusted_root {
        return Err(TrustedBinaryError::OutsideTrustedRoot);
    }

    #[cfg(unix)]
    let mut executable_file = open_nofollow(&canonical_executable)?;
    #[cfg(not(unix))]
    let mut executable_file = open_nofollow(executable)?;
    let executable_metadata = executable_file.metadata().map_err(TrustedBinaryError::Io)?;
    if !executable_metadata.is_file() {
        return Err(TrustedBinaryError::NotRegularFile);
    }
    #[cfg(unix)]
    verify_platform_security(&canonical_executable, &executable_metadata)?;
    #[cfg(not(unix))]
    verify_platform_security(executable, &executable_metadata)?;

    let mut digest = Sha256::new();
    io::copy(&mut executable_file, &mut digest).map_err(TrustedBinaryError::Io)?;
    let actual = format!("{:x}", digest.finalize());

    Ok(TrustedBinaryIdentity {
        product: env!("CARGO_PKG_NAME").to_owned(),
        version: Version::parse(env!("CARGO_PKG_VERSION"))
            .expect("package version is valid semver"),
        sha256: actual,
        canonical_path: canonical_executable,
    })
}

fn reject_reparse_chain(path: &Path) -> Result<(), TrustedBinaryError> {
    if !path.is_absolute() {
        return Err(TrustedBinaryError::InvalidPath);
    }
    let mut current = PathBuf::new();
    for component in path.components() {
        current.push(component);
        if current.parent().is_none() {
            continue;
        }
        let metadata = fs::symlink_metadata(&current).map_err(TrustedBinaryError::Io)?;
        if metadata.file_type().is_symlink() || windows_reparse(&metadata) {
            return Err(TrustedBinaryError::ReparsePoint(current));
        }
    }
    Ok(())
}

fn open_nofollow(path: &Path) -> Result<File, TrustedBinaryError> {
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
    options.open(path).map_err(TrustedBinaryError::Io)
}

#[cfg(any(unix, test))]
pub(crate) fn validate_unix_security_chain(
    file_uid: u32,
    file_mode: u32,
    effective_uid: u32,
    ancestors: &[(u32, u32)],
) -> Result<(), TrustedBinaryError> {
    if !((file_uid == 0 || file_uid == effective_uid) && (file_mode & 0o022 == 0))
        || ancestors.is_empty()
    {
        return Err(TrustedBinaryError::InsecureOwnershipOrMode);
    }
    let ancestors_ok = if file_uid == 0 {
        ancestors
            .iter()
            .all(|&(uid, mode)| uid == 0 && mode & 0o022 == 0)
    } else {
        ancestors.iter().all(|&(uid, mode)| {
            (uid == 0 || uid == effective_uid)
                && (mode & 0o022 == 0 || (uid == 0 && mode & 0o1000 != 0))
        })
    };
    if !ancestors_ok {
        return Err(TrustedBinaryError::InsecureOwnershipOrMode);
    }
    Ok(())
}

#[cfg(unix)]
fn verify_platform_security(
    path: &Path,
    metadata: &fs::Metadata,
) -> Result<(), TrustedBinaryError> {
    use std::os::unix::fs::MetadataExt;
    let mut ancestors = Vec::new();
    for ancestor in path.ancestors().skip(1) {
        let dir_meta = fs::symlink_metadata(ancestor).map_err(TrustedBinaryError::Io)?;
        if dir_meta.file_type().is_symlink() {
            return Err(TrustedBinaryError::ReparsePoint(ancestor.to_path_buf()));
        }
        if !dir_meta.is_dir() {
            return Err(TrustedBinaryError::InsecureOwnershipOrMode);
        }
        ancestors.push((dir_meta.uid(), dir_meta.mode()));
    }
    validate_unix_security_chain(
        metadata.uid(),
        metadata.mode(),
        unsafe { libc::geteuid() },
        &ancestors,
    )
}

#[cfg(windows)]
fn verify_platform_security(
    path: &Path,
    _metadata: &fs::Metadata,
) -> Result<(), TrustedBinaryError> {
    use std::os::windows::ffi::OsStrExt;
    use windows_sys::Win32::Foundation::{
        CloseHandle, ERROR_INSUFFICIENT_BUFFER, ERROR_SUCCESS, HANDLE, LocalFree,
    };
    use windows_sys::Win32::Security::Authorization::{GetNamedSecurityInfoW, SE_FILE_OBJECT};
    use windows_sys::Win32::Security::{
        ACCESS_ALLOWED_ACE, ACL, CreateWellKnownSid, DACL_SECURITY_INFORMATION, EqualSid, GetAce,
        GetTokenInformation, OWNER_SECURITY_INFORMATION, PSECURITY_DESCRIPTOR, PSID,
        SECURITY_MAX_SID_SIZE, TOKEN_QUERY, TOKEN_USER, TokenUser, WinAuthenticatedUserSid,
        WinBuiltinAdministratorsSid, WinBuiltinUsersSid, WinLocalSystemSid, WinWorldSid,
    };
    use windows_sys::Win32::System::Threading::{GetCurrentProcess, OpenProcessToken};

    let mut token: HANDLE = std::ptr::null_mut();
    if unsafe { OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &mut token) } == 0 {
        return Err(TrustedBinaryError::Io(io::Error::last_os_error()));
    }
    let result = (|| {
        let mut needed = 0;
        unsafe { GetTokenInformation(token, TokenUser, std::ptr::null_mut(), 0, &mut needed) };
        if io::Error::last_os_error().raw_os_error() != Some(ERROR_INSUFFICIENT_BUFFER as i32) {
            return Err(TrustedBinaryError::Io(io::Error::last_os_error()));
        }
        let mut token_data = vec![0_u8; needed as usize];
        if unsafe {
            GetTokenInformation(
                token,
                TokenUser,
                token_data.as_mut_ptr().cast(),
                needed,
                &mut needed,
            )
        } == 0
        {
            return Err(TrustedBinaryError::Io(io::Error::last_os_error()));
        }
        let current_sid = unsafe { (*(token_data.as_ptr().cast::<TOKEN_USER>())).User.Sid };
        let mut wide = path.as_os_str().encode_wide().collect::<Vec<_>>();
        wide.push(0);
        let mut owner: PSID = std::ptr::null_mut();
        let mut dacl: *mut ACL = std::ptr::null_mut();
        let mut descriptor: PSECURITY_DESCRIPTOR = std::ptr::null_mut();
        let status = unsafe {
            GetNamedSecurityInfoW(
                wide.as_mut_ptr(),
                SE_FILE_OBJECT,
                OWNER_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION,
                &mut owner,
                std::ptr::null_mut(),
                &mut dacl,
                std::ptr::null_mut(),
                &mut descriptor,
            )
        };
        if status != ERROR_SUCCESS {
            return Err(TrustedBinaryError::Io(io::Error::from_raw_os_error(
                status as i32,
            )));
        }
        let make_sid = |kind| -> Result<Vec<u8>, TrustedBinaryError> {
            let mut sid = vec![0_u8; SECURITY_MAX_SID_SIZE as usize];
            let mut size = sid.len() as u32;
            if unsafe {
                CreateWellKnownSid(
                    kind,
                    std::ptr::null_mut(),
                    sid.as_mut_ptr().cast(),
                    &mut size,
                )
            } == 0
            {
                return Err(TrustedBinaryError::Io(io::Error::last_os_error()));
            }
            Ok(sid)
        };
        let administrators = make_sid(WinBuiltinAdministratorsSid)?;
        let system = make_sid(WinLocalSystemSid)?;
        let owner_matches = !owner.is_null()
            && (unsafe { EqualSid(owner, current_sid) } != 0
                || unsafe { EqualSid(owner, administrators.as_ptr().cast_mut().cast()) } != 0
                || unsafe { EqualSid(owner, system.as_ptr().cast_mut().cast()) } != 0);
        let dangerous_sids = [
            make_sid(WinWorldSid)?,
            make_sid(WinAuthenticatedUserSid)?,
            make_sid(WinBuiltinUsersSid)?,
        ];
        let dangerous_write_mask = 0x4000_0000_u32
            | 0x1000_0000
            | 0x0001_0000
            | 0x0004_0000
            | 0x0008_0000
            | 0x0000_0002
            | 0x0000_0004
            | 0x0000_0010
            | 0x0000_0100;
        let mut unsafe_acl = dacl.is_null();
        if !dacl.is_null() {
            let ace_count = unsafe { (*dacl).AceCount };
            for index in 0..ace_count as u32 {
                let mut ace = std::ptr::null_mut();
                if unsafe { GetAce(dacl, index, &mut ace) } == 0 {
                    unsafe_acl = true;
                    break;
                }
                let allowed = ace.cast::<ACCESS_ALLOWED_ACE>();
                if unsafe { (*allowed).Header.AceType } != 0
                    || unsafe { (*allowed).Mask } & dangerous_write_mask == 0
                {
                    continue;
                }
                let sid = unsafe { std::ptr::addr_of_mut!((*allowed).SidStart).cast() };
                if dangerous_sids.iter().any(|dangerous| unsafe {
                    EqualSid(sid, dangerous.as_ptr().cast_mut().cast()) != 0
                }) {
                    unsafe_acl = true;
                    break;
                }
            }
        }
        unsafe { LocalFree(descriptor.cast()) };
        if !owner_matches || unsafe_acl {
            return Err(TrustedBinaryError::InsecureOwnershipOrMode);
        }
        Ok(())
    })();
    unsafe { CloseHandle(token) };
    result
}

#[cfg(not(any(unix, windows)))]
fn verify_platform_security(
    _path: &Path,
    _metadata: &fs::Metadata,
) -> Result<(), TrustedBinaryError> {
    Err(TrustedBinaryError::UnsupportedPlatform)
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
pub enum TrustedBinaryError {
    #[error("continuation host policy is disabled or invalid")]
    InvalidPolicy,
    #[error("trusted path must be absolute")]
    InvalidPath,
    #[error("trusted binary is outside configured tool roots")]
    OutsideTrustedRoot,
    #[error("trusted file is not a regular file")]
    NotRegularFile,
    #[error("trusted path contains a symlink, junction or reparse point: {0}")]
    ReparsePoint(PathBuf),
    #[error("trusted file owner, mode or ACL is unsafe")]
    InsecureOwnershipOrMode,
    #[error("trusted bootstrap is unsupported on this platform")]
    UnsupportedPlatform,
    #[error(transparent)]
    Io(#[from] io::Error),
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn unix_security_chain_accepts_root_binary_with_root_protected_ancestors() {
        assert!(
            validate_unix_security_chain(0, 0o100755, 1000, &[(0, 0o40755), (0, 0o40755)])
                .is_ok()
        );
    }

    #[test]
    fn unix_security_chain_rejects_root_binary_with_writable_or_sticky_or_nonroot_ancestors() {
        assert!(matches!(
            validate_unix_security_chain(0, 0o100755, 1000, &[(0, 0o40775)]),
            Err(TrustedBinaryError::InsecureOwnershipOrMode)
        ));
        assert!(matches!(
            validate_unix_security_chain(0, 0o100755, 1000, &[(0, 0o41777)]),
            Err(TrustedBinaryError::InsecureOwnershipOrMode)
        ));
        assert!(matches!(
            validate_unix_security_chain(0, 0o100755, 1000, &[(1000, 0o40755)]),
            Err(TrustedBinaryError::InsecureOwnershipOrMode)
        ));
        assert!(matches!(
            validate_unix_security_chain(0, 0o100755, 1000, &[]),
            Err(TrustedBinaryError::InsecureOwnershipOrMode)
        ));
        assert!(matches!(
            validate_unix_security_chain(0, 0o100775, 1000, &[(0, 0o40755)]),
            Err(TrustedBinaryError::InsecureOwnershipOrMode)
        ));
    }

    #[test]
    fn unix_security_chain_accepts_euid_binary_under_root_sticky_tmp_and_rejects_non_sticky_or_foreign_owner() {
        assert!(
            validate_unix_security_chain(
                1000,
                0o100700,
                1000,
                &[(1000, 0o40755), (0, 0o41777), (0, 0o40755)],
            )
            .is_ok()
        );
        assert!(matches!(
            validate_unix_security_chain(1000, 0o100700, 1000, &[(0, 0o40777)]),
            Err(TrustedBinaryError::InsecureOwnershipOrMode)
        ));
        assert!(matches!(
            validate_unix_security_chain(1000, 0o100700, 1000, &[(1001, 0o40755)]),
            Err(TrustedBinaryError::InsecureOwnershipOrMode)
        ));
        assert!(matches!(
            validate_unix_security_chain(1001, 0o100755, 1000, &[(0, 0o40755)]),
            Err(TrustedBinaryError::InsecureOwnershipOrMode)
        ));
    }
}
