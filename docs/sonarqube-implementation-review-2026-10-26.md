# Ревью реализации SonarQube — 2026-10-26

Свежий GPT-6 Sol/high reviewer проверил весь diff от
`babde87f7033772054746c7a61a38fe24aa56418` до `3b09780`, lint diff,
план/spec/ledger и внешний GitLab commit `c67d978`.
Ревью read-only; повторное ревью не подменяет проверку исправлений.

Critical не обнаружены. Четыре Important подтверждены и исправлены одним
проходом с воспроизведением до исправления:

1. Обычный RunStore создаёт исключённый `build/v8-ci` до анализа и тем самым
   запрещал mount. Теперь этот внутренний каталог закрывается отдельным
   пустым owned volume, read-only и volume-nocopy, как при проверке manifest,
   так и при анализе. Другие generated outputs не скрываются: они по-прежнему
   требуют copy. Тест создаёт настоящий RunStore и проверяет Mount без
   передачи исходников. Во внешние scanner inputs run store не включается.
2. `auto` падал при отсутствующем/отличающемся checkout на Docker host.
   После отказа probe до запуска scanner выполняется подтверждённая очистка
   owned ресурсов и повтор через Copy. Forced Mount остаётся ошибкой.
   Timeout/cancel/lost create reply не снимают неопределённость cleanup.
   Завершённый ненулевым кодом create отделён от потерянного ответа.
3. Properties могли задавать branch/MR и менять смысл tag-анализа.
   Runtime-controlled `sonar.branch.*`/`sonar.pullrequest.*` отклоняются,
   включая Java-properties Unicode escapes.
4. Известные credential files могли передаваться на remote daemon.
   Дополнены исключения `.npmrc`, `.netrc`, `_netrc`, `.git-credentials`,
   `.pypirc`, `.docker`, gcloud и типовые JSON credentials.
   Copy-тест проверяет отсутствие файлов, mount при их наличии отклоняется.
   Полное дерево проекта сохраняется для supporting metadata EDT.

Адресные тесты после исправления: 17 Docker + 10 inputs passed.
До исправления тесты падали на реальном Copy вместо Mount, отсутствии
fallback, разрешённом branch property и скопированном `.npmrc`.
Полная регрессия и реальные Docker-пробы учитываются отдельно.

Minor отложено: README внешнего GitLab примера называет dotenv variable
`SONAR_DASHBOARD_URL`; фактическое имя — `V8_CI_SONAR_URL`.

Declined to judge:

- Реальный BSL/SCM-анализ, доступность daemon paths, процессные argv/token,
  cancel/timeout и GitLab annotations требуют runtime acceptance; здоровье
  сервера и fixtures этого не доказывают.
- Quality Gate намеренно не ожидается этапом отправки.

Первоначальный вердикт reviewer — No до исправлений. Исправления подтверждены
RED→GREEN, но это не заявление о завершении всей приёмки.
