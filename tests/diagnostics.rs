use std::fs;
use tempfile::tempdir;
use v8_ci::diagnostics::build_diagnostics_archives;

#[test]
fn archives_are_flat_ordered_bounded_and_contain_only_given_logs() {
    let temp = tempdir().unwrap();
    let a = temp.path().join("v8_prepare.log");
    let b = temp.path().join("v8_test_va.log");
    fs::write(&a, vec![b'a'; 700]).unwrap();
    fs::write(&b, vec![b'b'; 700]).unwrap();
    fs::write(temp.path().join("run.json"), b"machine state").unwrap();
    let archives = build_diagnostics_archives(temp.path(), &[a, b], 1000).unwrap();
    assert_eq!(archives.len(), 2);
    for path in archives {
        assert!(fs::metadata(&path).unwrap().len() <= 1000);
        let file = fs::File::open(path).unwrap();
        let archive = zip::ZipArchive::new(file).unwrap();
        assert_eq!(archive.len(), 1);
        assert_ne!(archive.name_for_index(0).unwrap(), "run.json");
    }
}

#[test]
fn oversized_single_log_is_split_only_for_transport() {
    let temp = tempdir().unwrap();
    let source = temp.path().join("v8_prepare.log");
    let original = (0..400)
        .map(|index| format!("line-{index:04}-{:032x}\n", index * 7919))
        .collect::<String>();
    fs::write(&source, &original).unwrap();
    let archives =
        build_diagnostics_archives(temp.path(), std::slice::from_ref(&source), 1000).unwrap();
    assert!(archives.len() > 1);
    assert_eq!(fs::read_to_string(source).unwrap(), original);
    assert!(
        archives
            .iter()
            .all(|path| fs::metadata(path).unwrap().len() <= 1000)
    );
}

#[test]
fn oversized_utf8_line_is_stream_split_without_corrupting_source() {
    let temp = tempdir().unwrap();
    let source = temp.path().join("v8_prepare.log");
    let original = "трассировка".repeat(2000);
    fs::write(&source, &original).unwrap();
    let archives =
        build_diagnostics_archives(temp.path(), std::slice::from_ref(&source), 1200).unwrap();
    assert!(archives.len() > 1);
    assert_eq!(fs::read_to_string(source).unwrap(), original);
}
