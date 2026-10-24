use v8_ci::runner::{SyntaxIssue, SyntaxSeverity};
use v8_ci::steps::syntax::{SyntaxExceptionSet, SyntaxVerdict, render_junit};

fn issue(object: &str, text: &str, severity: SyntaxSeverity) -> SyntaxIssue {
    SyntaxIssue {
        object: object.into(),
        message: text.into(),
        full_text: text.into(),
        severity,
    }
}

#[test]
fn syntax_exceptions_match_multiline_literal() {
    let issues = [issue(
        "Модуль",
        "{Модуль(2,5)}: Ошибка\r\n    <<?>>НеизвестныйМетод(); (Проверка: Сервер)",
        SyntaxSeverity::Error,
    )];
    let set =
        SyntaxExceptionSet::parse("\u{feff}\r\n<<?>>НеизвестныйМетод();   (Проверка: Сервер)\r\n");
    let result = set.filter(&issues);
    assert_eq!(
        (result.original, result.excluded, result.kept.len()),
        (1, 1, 0)
    );
}

#[test]
fn syntax_exceptions_preserve_case_and_punctuation() {
    let issues = [issue(
        "ОбщаяКартинка.Информация",
        "ОбщаяКартинка.Информация: Имя не уникально!",
        SyntaxSeverity::Error,
    )];
    for text in [".*", "имя не уникально!", "Имя не уникально?", ""] {
        assert_eq!(
            SyntaxExceptionSet::parse(text).filter(&issues).kept.len(),
            1
        );
    }
    assert_eq!(
        SyntaxExceptionSet::parse("Имя не уникально!")
            .filter(&issues)
            .excluded,
        1
    );
}

#[test]
fn syntax_junit_escapes_xml_and_reports_infra() {
    let filtered = SyntaxExceptionSet::parse("").filter(&[
        issue("Модуль<&\"", "Ошибка<&\"\u{1}\r\n", SyntaxSeverity::Error),
        issue("Модуль<&\"", "Ошибка<&\"\u{1}\r\n", SyntaxSeverity::Error),
    ]);
    let bytes = render_junit(Some(&filtered), SyntaxVerdict::IssuesFound, None);
    assert_eq!(
        bytes,
        render_junit(Some(&filtered), SyntaxVerdict::IssuesFound, None)
    );
    let xml = String::from_utf8(bytes).unwrap();
    assert!(xml.contains("tests=\"2\" failures=\"2\" errors=\"0\""));
    assert!(xml.contains("&lt;&amp;&quot;"));
    assert!(!xml.contains('\u{1}'));
    assert!(xml.contains('\u{fffd}'));
    assert!(
        xml.contains("-2\""),
        "duplicate testcase names need stable ordinal suffix"
    );
    let xml = String::from_utf8(render_junit(
        None,
        SyntaxVerdict::ToolFailed,
        Some("timeout <&>"),
    ))
    .unwrap();
    assert!(xml.contains("errors=\"1\""));
    assert!(xml.contains("<error"));
    assert!(!xml.contains("<failure"));
}

#[test]
fn syntax_all_excluded_is_visible_success() {
    let filtered = SyntaxExceptionSet::parse("known").filter(&[issue(
        "Object",
        "known",
        SyntaxSeverity::Error,
    )]);
    let xml = String::from_utf8(render_junit(Some(&filtered), SyntaxVerdict::Clean, None)).unwrap();
    assert!(xml.contains("tests=\"1\" failures=\"0\" errors=\"0\""));
    assert!(xml.contains("original=1; excluded=1; errors=0"));
    let infra = String::from_utf8(render_junit(
        Some(&filtered),
        SyntaxVerdict::ToolFailed,
        Some("known"),
    ))
    .unwrap();
    assert!(infra.contains("<error"));
    let warnings = SyntaxExceptionSet::parse("").filter(&[issue(
        "Object",
        "warning",
        SyntaxSeverity::Warning,
    )]);
    let xml = String::from_utf8(render_junit(Some(&warnings), SyntaxVerdict::Clean, None)).unwrap();
    assert!(!xml.contains("<failure"));
    assert!(xml.contains("warning"));
}

#[test]
fn syntax_platform_log_restores_continuations_and_rejects_incomplete_evidence() {
    let bytes = include_bytes!("fixtures/runner/syntax-issues.json");
    let mut report = v8_ci::runner::parse_syntax_report(bytes).unwrap();
    let header = "{МодульУправляемогоПриложения(2,5)}: Процедура или функция с указанным именем не определена (UnknownProcedure)";
    assert!(v8_ci::runner::enrich_syntax_report(&mut report, header).is_err());
    let log =
        format!("\u{feff}{header}\r\n    <<?>>UnknownProcedure(); (Проверка: Тонкий клиент)\r\n");
    v8_ci::runner::enrich_syntax_report(&mut report, &log).unwrap();
    let filtered = SyntaxExceptionSet::parse("<<?>>UnknownProcedure();").filter(&report.issues);
    assert_eq!(filtered.excluded, 1);
    let mut incomplete = v8_ci::runner::parse_syntax_report(include_bytes!(
        "fixtures/runner/syntax-tool-failed.json"
    ))
    .unwrap();
    assert!(v8_ci::runner::enrich_syntax_report(&mut incomplete, &log).is_err());
}
