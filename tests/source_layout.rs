use std::path::Path;
use v8_ci::infobase::bsp::{BspMode, SourceFormat, SourceSet, detect_bsp};
use v8_ci::runner::ProjectSourceLayout;

#[test]
fn relative_configuration_preserves_unresolved_parent_directories() {
    for (primary, source, expected) in [
        ("v8project.yaml", "../src/cf", "../src/cf"),
        ("v8project.yaml", "../../src/cf", "../../src/cf"),
        ("config/project.yaml", "../../shared/cf", "../shared/cf"),
        ("config/project.yaml", "../src/../cf", "cf"),
    ] {
        let yaml = format!("source-set: [{{type: CONFIGURATION, path: '{source}'}}]");
        let layout =
            ProjectSourceLayout::from_layers(Path::new(primary), yaml.as_bytes(), None).unwrap();
        assert_eq!(
            layout.configuration_path,
            Path::new(expected),
            "{primary}: {source}"
        );
    }
}

#[test]
fn nested_xml_source_and_local_replacement_use_effective_configuration() {
    let root = tempfile::tempdir().unwrap();
    let primary = root.path().join("config/project.yaml");
    let main = b"format: EDT\nsource-set: [{name: main, type: CONFIGURATION, path: old}]\n";
    let local =
        b"format: DESIGNER\nsource-set: [{name: main, type: CONFIGURATION, path: ../src/cf}]\n";
    let layout = ProjectSourceLayout::from_layers(&primary, main, Some(local)).unwrap();
    assert_eq!(layout.format, SourceFormat::Designer);
    assert_eq!(layout.configuration_path, root.path().join("src/cf"));
    assert!(!root.path().join("Configuration.xml").exists());
    let module = layout
        .configuration_path
        .join("CommonModules/ОбновлениеИнформационнойБазыБСП/Ext/Module.bsl");
    std::fs::create_dir_all(module.parent().unwrap()).unwrap();
    std::fs::write(module, "fixture").unwrap();
    assert_eq!(
        detect_bsp(&SourceSet::configuration(
            &layout.configuration_path,
            layout.format
        ))
        .unwrap(),
        BspMode::Bsp
    );
}

#[test]
fn edt_tool_source_does_not_change_main_xml_layout() {
    let layout = ProjectSourceLayout::from_layers(Path::new("project.yaml"), b"source-set: [{name: main, type: CONFIGURATION, path: .}]\ntools: {client_mcp: {extension: {name: bridge, source: {path: bridge, format: EDT}}}}\n", None).unwrap();
    assert_eq!(layout.format, SourceFormat::Designer);
}

#[test]
fn rejects_ambiguous_or_unknown_configuration() {
    for yaml in [
        "format: BAD\nsource-set: [{name: main, type: CONFIGURATION, path: .}]",
        "source-set: []",
        "source-set: [{name: a, type: CONFIGURATION, path: a}, {name: b, type: CONFIGURATION, path: b}]",
    ] {
        assert!(
            ProjectSourceLayout::from_layers(Path::new("v8project.yaml"), yaml.as_bytes(), None)
                .is_err()
        );
    }
}

#[test]
fn frozen_layout_does_not_follow_later_disk_changes() {
    let root = tempfile::tempdir().unwrap();
    let primary = root.path().join("v8project.yaml");
    let bytes =
        b"format: DESIGNER\nsource-set: [{name: main, type: CONFIGURATION, path: src/cf}]\n";
    std::fs::write(
        &primary,
        b"format: EDT\nsource-set: [{name: main, type: CONFIGURATION, path: edt}]\n",
    )
    .unwrap();
    let frozen = ProjectSourceLayout::from_layers(&primary, bytes, None).unwrap();
    assert_eq!(frozen.format, SourceFormat::Designer);
    assert_eq!(frozen.configuration_path, root.path().join("src/cf"));
    let live = ProjectSourceLayout::read(&primary).unwrap();
    assert_eq!(live.format, SourceFormat::Edt);
}
