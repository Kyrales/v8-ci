# План GUI Docker push
Spec: ../specs/2026-10-18-gui-docker-push.md

- [x] Зафиксировать дизайн и область изменения.
- [x] RED: тесты успешной отправки, ошибки, отмены, смены ID/context и недопустимого имени.
- [x] GREEN: общий Docker transport, OperationKind, история и GUI-кнопка.
- [ ] Обновить руководство GUI и changelog; выполнить GUI suite.
- [x] Независимое sol high ревью и исправления.
- [ ] Стандартный build-release.ps1, проверка комплекта и commit.

Проверено: 17 push-тестов (включая WPF click, отмену, отсутствие local image,
смену ID до/после запуска и recovery) + 4 Packaging прошли. RED: отсутствовали
PushAsync/DockerPush; отдельный RED before-launch воспроизвёл отправку сменённого
тега. Повторная проверка ID под lock исправила гонку; sol high review без
Critical/Important. Стандартный релиз собран, четыре SHA256 и архив проверены.
Полный suite: 597 passed, 4 Packaging без обязательной env (повторно 4/4 passed),
1 прежний пропуск release.publish.gitlab в GUI FieldCatalog. Исправляется отдельно.
Ruling: покрыть пропуск GitLab GUI по тому же контракту, что GitFlic: backend
использует RawGitLabConfig = RawGitFlicConfig. Пропуск обнаружен общим suite.
