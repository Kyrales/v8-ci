# Падение при выборе Otus

Windows Application event 1026 от 2026-10-05 16:19:49 подтвердил
NotSupportedException CollectionView: ImageSettings.LoadAsync →
DocumentSet.AddDocumentAsync → Notify → RunViewModel.RefreshChoices.
Событие документа после асинхронного чтения приходило из фонового потока.

DocumentSet захватывает SynchronizationContext при создании и отправляет
Changed в него, если вызывающий поток другой. Без UI context поведение
остаётся синхронным. Это исправляет общий источник уведомлений, а не
скрывает исключение в диалоге выбора проекта.

Регрессия до исправления: Expected UI thread 19, Actual 21,
project-loading-red.trx 0/1. После исправления: 2/2,
project-loading-bound.trx, включая открытое WPF-окно с привязанными
профилями и существующим docker.json.
Полный обычный Release-набор 442/442, project-loading-full.trx.

Поставка build/gui-project-load-fix-0.1.14 через publish-gui.ps1 успешна.
Packaging/native startup 5/5. Отдельно UI Automation выбирает Otus
в недавних проектах опубликованного EXE, проверяет путь после загрузки
и отсутствие падения через две секунды: 1/1,
project-loading-native-otus-final.trx и selected-project.json.
Это проверка загрузки проекта, не запуск CI.

Промежуточные native прогоны исправляли селектор UI Automation:
имя ListItem содержит ProjectIdentity, путь — имя дочернего Text.
Дополнительная проверка видимости профиля в скрытом окне не засчитывалась;
итоговый тест проверяет точный путь после завершения загрузки и живой процесс.
