use fs2::FileExt;
use std::{
    fs::{File, OpenOptions},
    io,
    os::unix::fs::{MetadataExt, OpenOptionsExt},
    path::Path,
};

pub fn enter() -> io::Result<Option<File>> {
    shared(Path::new("/run/v8-ci-maintenance.lock"), Some(0))
}

fn shared(path: &Path, owner: Option<u32>) -> io::Result<Option<File>> {
    let file = match OpenOptions::new()
        .read(true)
        .custom_flags(libc::O_NOFOLLOW | libc::O_NONBLOCK)
        .open(path)
    {
        Ok(file) => file,
        Err(error) if error.kind() == io::ErrorKind::NotFound => return Ok(None),
        Err(error) => return Err(error),
    };
    let metadata = file.metadata()?;
    if !metadata.is_file()
        || owner.is_some_and(|uid| metadata.uid() != uid)
        || metadata.nlink() != 1
        || metadata.mode() & 0o777 != 0o644
    {
        return Err(io::Error::new(
            io::ErrorKind::PermissionDenied,
            "Недоверенный файл блокировки обслуживания",
        ));
    }
    FileExt::try_lock_shared(&file)?;
    Ok(Some(file))
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::os::unix::fs::PermissionsExt;

    #[test]
    fn exclusive_maintenance_prevents_new_run() {
        let directory = tempfile::tempdir().unwrap();
        let path = directory.path().join("maintenance.lock");
        let file = File::create(&path).unwrap();
        file.set_permissions(std::fs::Permissions::from_mode(0o644))
            .unwrap();
        FileExt::lock_exclusive(&file).unwrap();
        assert_eq!(
            shared(&path, None).unwrap_err().kind(),
            io::ErrorKind::WouldBlock
        );
        drop(file);
        assert!(shared(&path, None).unwrap().is_some());
    }

    #[test]
    fn symbolically_linked_gate_is_rejected() {
        let directory = tempfile::tempdir().unwrap();
        let target = directory.path().join("target");
        let path = directory.path().join("maintenance.lock");
        File::create(&target).unwrap();
        std::os::unix::fs::symlink(target, &path).unwrap();
        assert!(shared(&path, None).is_err());
    }
}
