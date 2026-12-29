use std::fs;
use std::io::{Read, Write};
use std::path::{Path, PathBuf};

mod vanessa;
pub(crate) use vanessa::build_va_archives;

#[derive(Debug, thiserror::Error)]
pub enum DiagnosticsError {
    #[error("unsafe diagnostics source: {0}")]
    UnsafeSource(PathBuf),
    #[error("diagnostics archive limit is too small")]
    LimitTooSmall,
    #[error(transparent)]
    Io(#[from] std::io::Error),
    #[error(transparent)]
    Zip(#[from] zip::result::ZipError),
}

pub fn build_diagnostics_archives(
    destination: &Path,
    sources: &[PathBuf],
    maximum: u64,
) -> Result<Vec<PathBuf>, DiagnosticsError> {
    if maximum < 128 {
        return Err(DiagnosticsError::LimitTooSmall);
    }
    fs::create_dir_all(destination)?;
    let mut transport_parts = Vec::new();
    let mut expanded_sources = Vec::new();
    for source in sources {
        validate_source(source)?;
        if archive_fits(destination, std::slice::from_ref(source), maximum)? {
            expanded_sources.push(source.clone());
        } else {
            let parts = split_transport_copy(destination, source, maximum)?;
            expanded_sources.extend(parts.iter().cloned());
            transport_parts.extend(parts);
        }
    }
    let mut groups: Vec<Vec<PathBuf>> = Vec::new();
    let mut current = Vec::new();
    for source in &expanded_sources {
        let mut candidate = current.clone();
        candidate.push(source.clone());
        let fits = archive_fits(destination, &candidate, maximum)?;
        if fits {
            current = candidate;
        } else if current.is_empty() {
            return Err(DiagnosticsError::LimitTooSmall);
        } else {
            groups.push(std::mem::take(&mut current));
            current.push(source.clone());
            let fits = archive_fits(destination, &current, maximum)?;
            if !fits {
                return Err(DiagnosticsError::LimitTooSmall);
            }
        }
    }
    if !current.is_empty() {
        groups.push(current);
    }
    let multiple = groups.len() > 1;
    let mut result = Vec::new();
    for (index, group) in groups.iter().enumerate() {
        let name = if multiple {
            format!("diagnostics.part-{:02}.zip", index + 1)
        } else {
            "diagnostics.zip".to_owned()
        };
        let temporary = destination.join(format!(".{name}.tmp"));
        let published = destination.join(name);
        write_zip(&temporary, group)?;
        if fs::metadata(&temporary)?.len() > maximum {
            return Err(DiagnosticsError::LimitTooSmall);
        }
        fs::rename(&temporary, &published)?;
        result.push(published);
    }
    for part in transport_parts {
        let _ = fs::remove_file(part);
    }
    Ok(result)
}

fn archive_fits(
    destination: &Path,
    sources: &[PathBuf],
    maximum: u64,
) -> Result<bool, DiagnosticsError> {
    let probe = destination.join(format!(".diagnostics.{}.probe.zip", uuid::Uuid::new_v4()));
    write_zip(&probe, sources)?;
    let fits = fs::metadata(&probe)?.len() <= maximum;
    fs::remove_file(probe)?;
    Ok(fits)
}

fn split_transport_copy(
    destination: &Path,
    source: &Path,
    maximum: u64,
) -> Result<Vec<PathBuf>, DiagnosticsError> {
    let budget = usize::try_from(maximum / 2).unwrap_or(usize::MAX).max(1);
    let stem = source
        .file_stem()
        .and_then(|value| value.to_str())
        .ok_or_else(|| DiagnosticsError::UnsafeSource(source.to_path_buf()))?;
    let mut parts = Vec::new();
    let mut current: Option<(PathBuf, fs::File, usize)> = None;
    let mut input = open_nofollow_read(source)?;
    let mut buffer = [0_u8; 64 * 1024];
    let mut pending = Vec::with_capacity(buffer.len() + 4);
    loop {
        let count = input.read(&mut buffer)?;
        if count == 0 {
            break;
        }
        pending.extend_from_slice(&buffer[..count]);
        let valid = match std::str::from_utf8(&pending) {
            Ok(_) => pending.len(),
            Err(error) if error.error_len().is_none() => error.valid_up_to(),
            Err(_) => return Err(DiagnosticsError::UnsafeSource(source.to_path_buf())),
        };
        write_transport_utf8(
            destination,
            stem,
            &pending[..valid],
            budget,
            &mut current,
            &mut parts,
        )?;
        pending.drain(..valid);
    }
    if !pending.is_empty() {
        return Err(DiagnosticsError::UnsafeSource(source.to_path_buf()));
    }
    if let Some((part, mut file, _)) = current.take() {
        file.flush()?;
        file.sync_all()?;
        parts.push(part);
    }
    for part in &parts {
        if !archive_fits(destination, std::slice::from_ref(part), maximum)? {
            return Err(DiagnosticsError::LimitTooSmall);
        }
    }
    Ok(parts)
}

fn write_transport_utf8(
    destination: &Path,
    stem: &str,
    mut bytes: &[u8],
    budget: usize,
    current: &mut Option<(PathBuf, fs::File, usize)>,
    parts: &mut Vec<PathBuf>,
) -> Result<(), DiagnosticsError> {
    while !bytes.is_empty() {
        if current.is_none() {
            let path = destination.join(format!("{stem}.part-{:03}.log", parts.len() + 1));
            *current = Some((path.clone(), fs::File::create(path)?, 0));
        }
        let (_, file, written) = current.as_mut().expect("transport part");
        let capacity = budget.saturating_sub(*written);
        let mut take = capacity.min(bytes.len());
        while take > 0 && std::str::from_utf8(&bytes[..take]).is_err() {
            take -= 1;
        }
        if take == 0 {
            let (path, mut file, _) = current.take().expect("full transport part");
            file.flush()?;
            file.sync_all()?;
            parts.push(path);
            continue;
        }
        file.write_all(&bytes[..take])?;
        *written += take;
        bytes = &bytes[take..];
        if *written == budget {
            let (path, mut file, _) = current.take().expect("full transport part");
            file.flush()?;
            file.sync_all()?;
            parts.push(path);
        }
    }
    Ok(())
}

fn validate_source(source: &Path) -> Result<(), DiagnosticsError> {
    let metadata = fs::symlink_metadata(source)
        .map_err(|_| DiagnosticsError::UnsafeSource(source.to_path_buf()))?;
    if !metadata.is_file() || metadata.file_type().is_symlink() || source.file_name().is_none() {
        return Err(DiagnosticsError::UnsafeSource(source.to_path_buf()));
    }
    Ok(())
}

fn write_zip(path: &Path, sources: &[PathBuf]) -> Result<(), DiagnosticsError> {
    let file = fs::File::create(path)?;
    let mut archive = zip::ZipWriter::new(file);
    for source in sources {
        validate_source(source)?;
        let name = source
            .file_name()
            .and_then(|value| value.to_str())
            .ok_or_else(|| DiagnosticsError::UnsafeSource(source.clone()))?;
        archive.start_file(name, zip::write::SimpleFileOptions::default())?;
        let mut input = open_nofollow_read(source)?;
        let mut buffer = [0_u8; 64 * 1024];
        loop {
            let count = input.read(&mut buffer)?;
            if count == 0 {
                break;
            }
            archive.write_all(&buffer[..count])?;
        }
    }
    archive.finish()?.sync_all()?;
    Ok(())
}

fn open_nofollow_read(path: &Path) -> std::io::Result<fs::File> {
    let mut options = fs::OpenOptions::new();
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
    let file = options.open(path)?;
    if !file.metadata()?.is_file() || file_has_multiple_links(&file)? {
        return Err(std::io::Error::other(
            "diagnostics source is not a regular file",
        ));
    }
    Ok(file)
}

#[cfg(unix)]
fn file_has_multiple_links(file: &fs::File) -> std::io::Result<bool> {
    use std::os::unix::fs::MetadataExt;
    Ok(file.metadata()?.nlink() > 1)
}

#[cfg(windows)]
fn file_has_multiple_links(file: &fs::File) -> std::io::Result<bool> {
    use std::mem::zeroed;
    use std::os::windows::io::AsRawHandle;
    use windows_sys::Win32::Foundation::HANDLE;
    use windows_sys::Win32::Storage::FileSystem::{
        BY_HANDLE_FILE_INFORMATION, GetFileInformationByHandle,
    };
    let mut information: BY_HANDLE_FILE_INFORMATION = unsafe { zeroed() };
    let success =
        unsafe { GetFileInformationByHandle(file.as_raw_handle() as HANDLE, &mut information) };
    if success == 0 {
        return Err(std::io::Error::last_os_error());
    }
    Ok(information.nNumberOfLinks > 1)
}
