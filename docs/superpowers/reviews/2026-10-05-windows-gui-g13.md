# G13 — независимое ревью реализации Docker adapter

Дата: 2026-10-05. Reviewer: /root/g13_stage_review, sol high, один раунд.

Проверены controlled onec-images wrapper, literal argv, Docker context, --iidfile,
immutable inspect, legacy/custom trust, protected environment и освобождение
временного env перед удалением при Unknown. Reviewer не запускал тесты или Docker.

Найдено Important: импорт script.executable не сопоставлял файловый путь.
Исправлено: DockerSettingsFields различает executable aliases и пути;
ProjectImport сохраняет aliases, а файловые пути сопоставляет с новым проектом.
RED воспроизведён; 60 ProjectImportTests PASS (g13-import-executable-green.trx).
Других подтверждённых блокеров reviewer не обнаружил.

Ограничение: controlled onec-images использует подготовленные base images;
пересборка base через внешний onec-images требует session trust и не auto-apply.
Generated GUI recipe устанавливает выбранные локальные дистрибутивы самостоятельно.
