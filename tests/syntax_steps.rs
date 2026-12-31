use v8_ci::runner::{SyntaxIssue, SyntaxSeverity};
use v8_ci::steps::syntax::{SyntaxExceptionSet, SyntaxVerdict, render_junit};

#[test]
fn legacy_syntax_matches_indented_header_after_summary() {
    let response = serde_json::json!({
        "command": "check", "ok": false, "duration_ms": 1, "warnings": [], "steps": [],
        "data": {"status":"issues_found", "exit_code":101, "check_name":"designer-config",
            "duration_ms":1, "summary":{"errors":1,"warnings":0,"info":0},
            "issues":[{"kind":"module","path":"ОбщийМодуль.Тест.Модуль","line":11,"column":9,"message":"Ошибка","severity":"ERROR"}]}
    });
    let journal = "Синтаксических ошибок не обнаружено\n  {ОбщийМодуль.Тест.Модуль(11,9)}: Ошибка\n  <<?>>Вызов();";
    let mut report = v8_ci::runner::parse_syntax_report(response.to_string().as_bytes()).unwrap();
    v8_ci::runner::enrich_syntax_report(&mut report, journal).unwrap();
    assert_eq!(report.issues.len(), 1);
    assert!(report.issues[0].full_text.ends_with("  <<?>>Вызов();"));
}

#[test]
fn grouped_syntax_reconciles_nonadjacent_occurrences() {
    let response = serde_json::json!({
        "command": "check", "ok": false, "duration_ms": 1, "warnings": [], "steps": [],
        "data": {"status":"issues_found", "exit_code":101, "check_name":"designer-config",
            "duration_ms":1, "summary":{"errors":5,"warnings":0,"info":0,"raw_messages":5,"unique_issues":3},
            "issues":[
                {"kind":"module","path":"ОбщийМодуль.Тест.Модуль","line":11,"message":"Ошибка","severity":"ERROR","occurrences":[{"context":"Сервер","count":2},{"context":"Тонкий клиент","count":1}]},
                {"kind":"module","path":"ОбщийМодуль.Тест.Модуль","line":12,"column":9,"message":"Ошибка","severity":"ERROR","occurrences":[{"context":"Сервер","count":1}]},
                {"kind":"module","path":"ОбщийМодуль.Тест.Модуль","line":13,"column":9,"message":"Ошибка","severity":"ERROR","occurrences":[{"context":null,"count":1}]}
            ]}
    });
    let journal = "{ОбщийМодуль.Тест.Модуль(11)}: Ошибка\nA = <<?>> A (Проверка: Сервер)\n\
                   {ОбщийМодуль.Тест.Модуль(12,9)}: Ошибка\n  <<?>> B (Проверка: Сервер)\n\
                   {ОбщийМодуль.Тест.Модуль(11)}: Ошибка\n{1} : A (Проверка: Тонкий клиент)\n\
                   {ОбщийМодуль.Тест.Модуль(11)}: Ошибка\nA = <<?>> A (Проверка: Сервер)\n\
                   {ОбщийМодуль.Тест.Модуль(13,9)}: Ошибка";
    let mut report = v8_ci::runner::parse_syntax_report(response.to_string().as_bytes()).unwrap();
    v8_ci::runner::enrich_syntax_report(&mut report, journal).unwrap();
    assert_eq!(report.issues.len(), 5);
    let first_group = report.issues[0].display_group.as_deref().unwrap();
    assert!(first_group.contains("(11)"));
    assert_eq!(
        report
            .issues
            .iter()
            .filter(|issue| issue.display_group.as_deref() == Some(first_group))
            .count(),
        3
    );
    let filtered = SyntaxExceptionSet::parse("<<?>> A (Проверка: Сервер)").filter(&report.issues);
    assert_eq!((filtered.original, filtered.excluded, filtered.errors()), (5, 2, 3));
    assert!(filtered.remarks_text().contains("Тонкий клиент"));
}

#[test]
fn grouped_syntax_keeps_indented_object_headers_and_repeats() {
    let response = serde_json::json!({
        "command": "check", "ok": false, "duration_ms": 1, "warnings": [], "steps": [],
        "data": {"status":"issues_found", "exit_code":101, "check_name":"designer-config",
            "duration_ms":1, "summary":{"errors":3,"warnings":0,"info":0,"raw_messages":3,"unique_issues":2},
            "issues":[
                {"kind":"object","object":"Справочник.Тест","message":"Ошибка","severity":"ERROR","occurrences":[{"context":null,"count":2}]},
                {"kind":"module","path":"ОбщийМодуль.Тест.Модуль","line":11,"message":"Ошибка","severity":"ERROR","occurrences":[{"context":null,"count":1}]}
            ]}
    });
    let journal = concat!(
        "Синтаксических ошибок не обнаружено\n",
        "  Справочник.Тест Ошибка\n",
        "{ОбщийМодуль.Тест.Модуль(11)}: Ошибка\n",
        "  Справочник.Тест Ошибка"
    );
    let mut report = v8_ci::runner::parse_syntax_report(response.to_string().as_bytes()).unwrap();
    v8_ci::runner::enrich_syntax_report(&mut report, journal).unwrap();
    assert_eq!(report.issues.len(), 3);
    for issue in [&report.issues[0], &report.issues[2]] {
        assert_eq!(issue.display_group.as_deref(), Some("Справочник.Тест Ошибка"));
        assert_eq!(issue.full_text.trim(), "Справочник.Тест Ошибка");
    }
}

#[test]
fn grouped_syntax_preserves_synthetic_tool_failure() {
    let response = serde_json::json!({
        "command": "check", "ok": false, "duration_ms": 1, "warnings": [], "steps": [],
        "data": {"status":"tool_failed", "exit_code":17, "check_name":"designer-config",
            "duration_ms":1, "summary":{"errors":1,"warnings":0,"info":0,"raw_messages":0,"unique_issues":0},
            "issues":[{"kind":"object","object":"Designer","message":"Tool failed","severity":"ERROR","occurrences":[]}]}
    });
    let report = v8_ci::runner::parse_syntax_report(response.to_string().as_bytes()).unwrap();
    assert!(!report.completed);
    assert_eq!(report.issues.len(), 1);
}

fn issue(object: &str, text: &str, severity: SyntaxSeverity) -> SyntaxIssue {
    SyntaxIssue {
        object: object.into(),
        message: text.into(),
        full_text: text.into(),
        severity,
        context: None,
        display_group: None,
    }
}

#[test]
fn syntax_remarks_text_is_unique_remaining_lines_and_roundtrips_as_exceptions() {
    let issues = [
        issue(
            "Модуль",
            "{Модуль(2,5)}: Ошибка\r\n    <<?>>Вызов();",
            SyntaxSeverity::Error,
        ),
        issue(
            "Модуль",
            "{Модуль(2,5)}: Ошибка  <<?>>Вызов();",
            SyntaxSeverity::Error,
        ),
        issue(
            "Объект",
            "Объект Известное замечание",
            SyntaxSeverity::Error,
        ),
        issue("Объект", "Объект Предупреждение", SyntaxSeverity::Warning),
    ];
    let report = SyntaxExceptionSet::parse("Известное замечание").filter(&issues);
    let text = report.remarks_text();
    assert_eq!(
        text,
        "{Модуль(2,5)}: Ошибка <<?>>Вызов();\nОбъект Предупреждение\n"
    );
    assert!(
        SyntaxExceptionSet::parse(&text)
            .filter(&report.kept)
            .kept
            .is_empty()
    );
    assert_eq!(SyntaxExceptionSet::parse("").filter(&[]).remarks_text(), "");
    assert_eq!(
        SyntaxExceptionSet::parse("Известное замечание")
            .filter(&issues[2..3])
            .remarks_text(),
        ""
    );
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
fn syntax_junit_names_are_readable_and_distinguish_matching_headings() {
    let mut first = issue(
        "ОбщийМодуль.Тест.Модуль",
        "Неизвестный метод",
        SyntaxSeverity::Error,
    );
    first.full_text = "{ОбщийМодуль.Тест.Модуль(2,5)}: Неизвестный метод".into();
    let mut second = first.clone();
    second.full_text = "{ОбщийМодуль.Тест.Модуль(8,5)}: Неизвестный метод".into();
    let excluded = issue(
        "Документ.Тест.Модуль",
        "Известное замечание",
        SyntaxSeverity::Error,
    );
    let filtered =
        SyntaxExceptionSet::parse("Известное замечание").filter(&[first, second, excluded]);
    let xml = String::from_utf8(render_junit(
        Some(&filtered),
        SyntaxVerdict::IssuesFound,
        None,
    ))
    .unwrap();
    assert!(xml.contains("name=\"{ОбщийМодуль.Тест.Модуль(2,5)}: Неизвестный метод\""));
    assert!(xml.contains("name=\"{ОбщийМодуль.Тест.Модуль(8,5)}: Неизвестный метод\""));
    assert!(xml.contains("name=\"Документ.Тест.Модуль: Известное замечание\""));
    assert!(xml.contains("(2,5)"));
    assert!(xml.contains("(8,5)"));
    assert!(xml.contains(
        "<skipped message=\"Исключено файлом исключений\">Известное замечание</skipped>"
    ));
    assert!(xml.contains("tests=\"3\" failures=\"2\" errors=\"0\" skipped=\"1\""));
}

#[test]
fn syntax_junit_location_survives_disappearance_of_another_matching_message() {
    let mut first = issue("Модуль", "Ошибка", SyntaxSeverity::Error);
    first.full_text = "{Модуль(2,5)}: Ошибка".into();
    let mut second = first.clone();
    second.full_text = "{Модуль(8,5)}: Ошибка".into();
    for issues in [vec![first, second.clone()], vec![second]] {
        let filtered = SyntaxExceptionSet::parse("").filter(&issues);
        let xml = String::from_utf8(render_junit(
            Some(&filtered),
            SyntaxVerdict::IssuesFound,
            None,
        ))
        .unwrap();
        assert!(xml.contains("name=\"{Модуль(8,5)}: Ошибка\""));
    }
}

#[test]
fn syntax_junit_duplicate_suffix_cannot_collide_with_an_original_heading() {
    let issues = [
        issue("Объект", "Ошибка", SyntaxSeverity::Error),
        issue("Объект", "Ошибка", SyntaxSeverity::Error),
        issue("Объект", "Ошибка-2", SyntaxSeverity::Error),
    ];
    let filtered = SyntaxExceptionSet::parse("").filter(&issues);
    let xml = String::from_utf8(render_junit(
        Some(&filtered),
        SyntaxVerdict::IssuesFound,
        None,
    ))
    .unwrap();
    assert_eq!(xml.matches("name=\"Объект: Ошибка-2\"").count(), 1);
    assert!(xml.contains("name=\"Объект: Ошибка-3\""));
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
    assert!(xml.contains("<skipped message=\"Исключено файлом исключений\""));
    assert!(xml.contains("known"));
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
    let mut legacy = v8_ci::runner::parse_syntax_report(bytes).unwrap();
    let numbered = format!("{header}\r\n    {{1}} : <<?>>UnknownProcedure(); (Проверка: Сервер)\r\n");
    v8_ci::runner::enrich_syntax_report(&mut legacy, &numbered).unwrap();
    assert!(legacy.issues[0].full_text.contains("{1} :"));
    let mut incomplete = v8_ci::runner::parse_syntax_report(include_bytes!(
        "fixtures/runner/syntax-tool-failed.json"
    ))
    .unwrap();
    assert!(v8_ci::runner::enrich_syntax_report(&mut incomplete, &log).is_err());
}

#[test]
fn syntax_designer_object_log_matches_real_runner_and_project_exception() {
    let mut report = v8_ci::runner::parse_syntax_report(include_bytes!(
        "fixtures/runner/syntax-object-issues.json"
    ))
    .unwrap();
    v8_ci::runner::enrich_syntax_report(
        &mut report,
        include_str!("fixtures/runner/syntax-object-platform.txt"),
    )
    .unwrap();
    let filtered = SyntaxExceptionSet::parse(
        "Справочник.Пользователи.Форма.ФормаЭлемента.Форма Возможно ошибочный метод: \"ВидеоконференцииДоступны\""
    ).filter(&report.issues);
    assert_eq!(
        (filtered.original, filtered.excluded, filtered.errors()),
        (15, 1, 14)
    );
    let junit = String::from_utf8(render_junit(
        Some(&filtered),
        SyntaxVerdict::IssuesFound,
        None,
    ))
    .unwrap();
    assert!(junit.contains("tests=\"15\" failures=\"14\" errors=\"0\""));
    assert_eq!(junit.matches("<testcase ").count(), 15);
    assert_eq!(junit.matches("<skipped ").count(), 1);
    assert!(junit.contains("ВидеоконференцииДоступны"));
    assert!(junit.contains("ПолучитьДанныеКартинкиНаСервере"));
}

#[test]
fn syntax_clean_json_cannot_hide_platform_diagnostics() {
    let mut report =
        v8_ci::runner::parse_syntax_report(include_bytes!("fixtures/runner/syntax-clean.json"))
            .unwrap();
    v8_ci::runner::enrich_syntax_report(
        &mut report,
        "Справочник.Товары.Форма.ФормаЭлемента.Форма Пустой обработчик: \"ПриОткрытии\"\n",
    )
    .unwrap();
    let filtered = SyntaxExceptionSet::parse("").filter(&report.issues);
    assert_eq!((filtered.original, filtered.errors()), (1, 1));
}

#[test]
fn syntax_unrecognized_platform_output_cannot_become_success() {
    let mut report =
        v8_ci::runner::parse_syntax_report(include_bytes!("fixtures/runner/syntax-clean.json"))
            .unwrap();
    for text in [
        "unexpected platform output\n",
        "2026.10.25 12:00 process terminated\n",
        "Fake.Object process terminated\n",
    ] {
        assert!(v8_ci::runner::enrich_syntax_report(&mut report, text).is_err());
    }
}

#[test]
fn syntax_real_designer_success_message_is_clean() {
    let mut report =
        v8_ci::runner::parse_syntax_report(include_bytes!("fixtures/runner/syntax-clean.json"))
            .unwrap();
    v8_ci::runner::enrich_syntax_report(
        &mut report,
        "\u{feff}Синтаксических ошибок не обнаружено!\r\n",
    )
    .unwrap();
    assert!(report.issues.is_empty());
}

#[test]
fn syntax_designer_license_notice_does_not_hide_diagnostics_or_fail_contract() {
    let mut report = v8_ci::runner::parse_syntax_report(include_bytes!(
        "fixtures/runner/syntax-object-issues.json"
    ))
    .unwrap();
    v8_ci::runner::enrich_syntax_report(
        &mut report,
        include_str!("fixtures/runner/syntax-object-license-platform.txt"),
    )
    .unwrap();
    assert_eq!(report.issues.len(), 15);
    assert_eq!(
        SyntaxExceptionSet::parse("ВидеоконференцииДоступны")
            .filter(&report.issues)
            .errors(),
        14
    );
    let notice = include_str!("fixtures/runner/syntax-object-license-platform.txt")
        .lines()
        .take(3)
        .collect::<Vec<_>>()
        .join("\n");
    let mut clean =
        v8_ci::runner::parse_syntax_report(include_bytes!("fixtures/runner/syntax-clean.json"))
            .unwrap();
    v8_ci::runner::enrich_syntax_report(&mut clean, &notice).unwrap();
    assert!(clean.issues.is_empty());
    for text in [
        notice.lines().take(2).collect::<Vec<_>>().join("\n"),
        notice.replace("3 секунд", "unexpected"),
    ] {
        assert!(v8_ci::runner::enrich_syntax_report(&mut clean, &text).is_err());
    }
}
