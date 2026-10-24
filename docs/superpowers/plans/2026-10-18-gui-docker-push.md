# План GUI Docker push
Spec: ../specs/2026-10-18-gui-docker-push.md

- [x] Зафиксировать дизайн и область изменения.
- [x] RED: тесты успешной отправки, ошибки, отмены, смены ID/context и недопустимого имени.
- [x] GREEN: общий Docker transport, OperationKind, история и GUI-кнопка.
- [x] Обновить руководство GUI и changelog; выполнить GUI suite.
- [x] Независимое sol high ревью и исправления.
- [x] Стандартный build-release.ps1, проверка комплекта и commit.

Проверено: 17 push-тестов (включая WPF click, отмену, отсутствие local image,
смену ID до/после запуска и recovery) + 4 Packaging прошли. RED: отсутствовали
PushAsync/DockerPush; отдельный RED before-launch воспроизвёл отправку сменённого
тега. Повторная проверка ID под lock исправила гонку; sol high review без
Critical/Important. Стандартный релиз собран, четыре SHA256 и архив проверены.
Полный suite: 597 passed, 4 Packaging без обязательной env (повторно 4/4 passed),
1 прежний пропуск release.publish.gitlab в GUI FieldCatalog. Исправляется отдельно.
Ruling: покрыть пропуск GitLab GUI по тому же контракту, что GitFlic: backend
использует RawGitLabConfig = RawGitFlicConfig. Пропуск обнаружен общим suite.

Финал: полный GUI suite `Category!=Workstation` с V8CI_GUI_PUBLISH_DIR=
F:/1C/Projects/v8-ci/build/release/windows: 607 passed, 0 failed (4m24s).
Дополнение GitLab GUI: RED 3 failed / 45 passed, GREEN 65 passed.
Финальный build-release.ps1: exit 0; GNU, musl, Windows CLI/GUI, четыре .sha256,
архив v8_ci_v0_1_16.zip. Проверены SHA256 всех бинарников и совпадение бинарников
и CHANGELOG внутри архива с текущими файлами. GUI SHA256:
b907410ae7f26c97b4c1d12f93def2cb01a555e1cf9b97cc532913c733a8bc53.
Повторное sol high ревью дополнения: Critical/Important нет. Minor: прежняя
GUI-проверка snapshot_retention допускает 0; CLI проверяет диапазон 1..100.
Это существующее ограничение GitFlic, применимое и к GitLab; оставлено вне кнопки.
Реальный push на registry2 в этой задаче не запускался: операция и нажатие WPF
кнопки проверены транспортной fixture, без изменения registry и CI images.
Логи: build/gui-push-final-suite.log, build/gui-push-final-release.log,
build/gui-gitlab-fields-red.log, build/gui-gitlab-fields-green.log.
