# Ревью плана syntax и needs

Дата: 2026-10-24. Проверяется план `2026-10-24-syntax-and-pipeline-needs.md` по дизайну `../specs/2026-10-24-syntax-and-pipeline-needs-design.md`.

Заказ пользователя: два последовательных раунда агентами sol high; только планирование и ревью, без реализации. Каждый раунд выполняет отдельный агент с моделью `gpt-6.1-sol`, reasoning `high`, без наследования истории. Проверка кода — чтение; tests приложения в рамках ревью не запускаются.

## Раунд 1

Агент: `plan_review_round1`. Вердикт: NEEDS_FIXES. Выявлены 3 P1 и 1 P2; все приняты.

| Приоритет | Замечание | Исправление плана |
| --- | --- | --- |
| P1 | start с произвольным lifetime store не позволяет вернуть worker с borrowed ExecutorContext | Task 7: immutable async GraphStepExecutor::execute; scoped futures заимствуют adapter, stage-local mutable worker создаётся внутри execute. Добавлен production test borrowed context |
| P1 | В run_graph отсутствовал serial adapter, а SharedRunStore не освобождал &mut RunStore для prepare/report/cleanup | Task 7: отдельный serial argument, конкурентные эпохи; drain и drop futures/access/shared перед async serial dispatch |
| P1 | Plan::with_execution устанавливал Graph mode после строгой legacy validation | Task 3: mode-aware fallible try_new_with_execution; planner и V2 decoder используют его до validation. Тест constructor→encode→decode→forward prefix |
| P2 | В задаче snapshots не перечислены production bind/load точки lib.rs | Task 3: versioned bind/load в lib.rs и RunStore; Task 7: явный dispatch обоих entrypoints по persisted mode |

Самопроверкой дополнительно уточнены: конкретные GUI test paths, frozen input и handoff allowlist для syntax, владение materialized leases, отдельные retry predicates syntax/YAxUnit/VA.

## Раунд 2

Агент: `plan_review_round2`. Модель `gpt-6.1-sol`, reasoning `high`. Вердикт полученного review: NEEDS_FIXES, 1 P1 и 1 P2. Подтверждено исправление всех замечаний первого раунда.

| Приоритет | Замечание | Исправление итогового плана |
| --- | --- | --- |
| P1 | Повторный server hydrate для каждого worker конфликтует с удерживаемым prepare lock; текущий hydrate возвращает snapshot=None и materialize падает MissingSnapshot | Tasks 5/7: run-owned PreparedInfobase передаётся clone с существующим lease, hydrate только один раз при continuation; locator восстанавливается из зарегистрированного проверенного PreparedDump; добавлены server production/continuation tests |
| P2 | Каталога GUI полей недостаточно: PipelineEditor/StepRow не дают добавить syntax и needs через controls | Task 9: перечислены PipelineEditor и ConfigurationFormView, выбор syntax, editor needs с отсутствием/[], modes/exception path/database/limit; проверка создания настроек через controls из legacy YAML |

Оба замечания приняты и исправлены в документе после получения review. Третий раунд не проводился; финальная версия не имеет отдельного агентского вердикта APPROVED. Проверка соответствия внесённых исправлений замечаниям выполнена автором плана.

## Уточнение GUI во время второго раунда

Пользователь отдельно потребовал учесть изменение GUI, затем приложил screenshot GitHub Actions и предложил показывать этапы аналогично. Дизайн и Task 9 дополнены DAG-просмотром: слои по реальным needs, карточки статуса/длительности, edges, сворачиваемые VA-группы, выбор журнала, live update без потери scroll/selection, List как альтернативное представление, WPF layout/view tests и renders 1024/1366.

Это уточнение добавлено в итоговые документы после основного чтения вторым агентом. Отдельного независимого ревью нового DAG layout API не было; его проверки включены в план реализации. Реализация не начата.

## Граница проверки

Ревью плана не подтверждает поддержку конкретным установленным runner или работоспособность приложения. Contract probe, RED/GREEN, реальные 1С/Allure проверки и стандартная сборка релиза перечислены как будущие задачи реализации.

## Утверждение макета после ревью — 2026-10-24

Пользователь утвердил уточнённый HTML-макет: без вкладки «Список», подсказки про лимит и поясняющей строки после отчёта; уведомление и очистка представлены узлами графа. Макет сохранён в specs/assets, spec и Task 9 синхронизированы. Ранее упомянутый List как альтернативное представление отменён этим уточнением. Новый агентский раунд не проводился; статус двух раундов выше не изменён.
