# Generic CF Package Files And Snapshot Tag Retention Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Публиковать контекстно именованные CF/checksum без ZIP в GitFlic Generic Package Registry, связывать их с GitFlic Release и удалять устаревшие автоматические snapshot-теги вместе с соответствующими Release.

**Architecture:** `v8.make.cf` выводит CF basename из нормализованного CI context и регистрирует согласованную пару `results/<cf-name>`/`results/<cf-name>.sha256`. Branch получает `<project>_snap.cf`; version tag нормализуется к четырём числовым компонентам через `_` без необязательного начального `v`. `release.publish` загружает оба файла как одну версию Generic package и создаёт Release без attachments с точными download-ссылками; только branch snapshot publication запускает retention.

**Tech Stack:** Rust 2024, Tokio, Reqwest raw HTTP, SHA-256 (`sha2`), системный Git, существующие `RunStore`, `BoundedHttpClient` и `ProcessPort`.

**Spec:** Утверждённый пользователем bounded design в диалоге от 2026-09-06; ZIP полностью исключается из нового release-контракта.

## Amendment 2026-09-06: GitFlic SaaS Generic Registry

Этот раздел заменяет ниже все требования о direct Release attachments. Живая проверка показала HTTP 415: GitFlic SaaS определяет `.cf` как неподдерживаемый `audio/mpeg`, даже когда multipart part объявлен `application/octet-stream`.

- Оба файла (`*.cf` и соседний `*.cf.sha256`) загружаются raw PUT в project-level Generic Package Registry через `Authorization: token ...`; ZIP запрещён. REST Release/tag операции используют API access token, а Registry — отдельный transport token с `WRITE_REGISTRY`/`READ_REGISTRY` (`registry_token`; fallback на `token` сохранён только для совместимости).
- Package name равен project alias. Package version содержит только разрешённые GitFlic символы: version tag приводится к `1.1.5.1`; branch snapshot получает детерминированную SemVer-версию `0.<decimal(first 6 commit hex)>.<decimal(next 6 commit hex)>`, сохраняющую 48 бит identity без переполнения компонента GitFlic semver4j.
- Release создаётся без attachments. Его description содержит title и ровно две Markdown download-ссылки на ожидаемую package version.
- Повторный PUT с HTTP 409 считается уже существующим неизменяемым package-файлом; остальные неуспешные статусы не маскируются.
- Reconciliation принимает Release только при совпадении tag/commit/pre-release, точном description и пустом списке attachments. Старые direct-attachment/ZIP Release считаются конфликтом и автоматически не изменяются.
- Snapshot retention удаляет старые Release и Git tags. Публичная transport-документация Generic Registry не предоставляет DELETE, поэтому package versions этим workflow не удаляются.
- Registry использует transport token со scopes `WRITE_REGISTRY` и `READ_REGISTRY`; API access token остаётся отдельным секретом для REST Release/tag операций.
- Контрактный тест проверяет два raw PUT, отсутствие multipart/ZIP, точные имена/bytes, допустимую package version и две ссылки в Release JSON.

## Global Constraints

- Branch snapshot проекта `sppr` создаёт `sppr_snap.cf` и `sppr_snap.cf.sha256`.
- Version tags `1.1.5.1`, `1_1_5_1`, `v1.1.5.1` и `v1_1_5_1` создают одинаковые `1_1_5_1.cf` и `1_1_5_1.cf.sha256`.
- Version tag должен соответствовать `[vV]?[0-9]+([._][0-9]+){3}`; смешанные separators допустимы и нормализуются к `_`. Начальный `v` снимается только после проверки всего version pattern. Невалидный/non-version tag отклоняется до filesystem/HTTP mutation.
- Для managed run источник naming context — сохранённый `CiContext`. Для local/non-managed run единый resolver берёт project basename из GitFlic `owner/project`, если интеграция настроена, иначе из пути EDT-проекта; непустой `CI_COMMIT_TAG` означает tag, иначе используется branch `local`. Один и тот же результат используется до `v8.make.cf` и при local dry-run publication.
- Новый GitFlic Release не содержит attachments; ровно эти два контекстных файла загружаются в Generic Package Registry, `*.cf.zip` не создаётся и не загружается.
- Checksum содержит одну строку `<64 lowercase hex>  <фактическое-имя>.cf\n`, совместимую с `sha256sum -c`.
- Пара допускается к публикации только после проверки registry metadata, фактического SHA-256 CF и точного содержимого checksum.
- Частичная локальная запись не считается согласованной: continuation и publication завершаются fail-closed.
- Release считается готовым только при пустом attachment set и точном description-манифесте из двух registry links. HTTP 409 при повторном PUT означает существующий неизменяемый package-файл; конфликтующий Release отклоняется без удаления пользовательских данных.
- Исторический Release с direct attachments или ZIP автоматически не мигрируется. Повторная публикация конфликтующего тега возвращает conflict; новые snapshot-теги уникальны и сразу используют новый контракт.
- `snapshot_retention: N` работает только для `RefKind::Branch`, сохраняя ровно N automatic snapshot Release/tag. `RefKind::Tag` retention не запускает.
- Automatic namespace: строго `snapshot-` + 12 lowercase hex. Такой `RefKind::Tag` запрещён; `snapshot-candidate` пользовательский и не удаляется.
- Generated snapshot tag всегда строится из `commit_sha[..12].to_ascii_lowercase()`, поэтому допустимый uppercase SHA не выходит из automatic namespace.
- Удаление идёт legacy attachment → Release → Git tag. Generic package transport не публикует DELETE, поэтому package version остаётся в registry. После частичного сбоя следующий branch run дочищает orphan tag.
- Разрешён только refspec `:refs/tags/<validated-automatic-tag>`; wildcard/force push запрещены.
- Ни API, ни transport token не попадает в URL, argv, logs, diagnostics или helper bytes; API token передаётся Git через environment + `GIT_ASKPASS`, оба секрета включены в `RedactionSet`.
- API access token требует REST write и `REPOSITORY_WRITE`; transport token требует `WRITE_REGISTRY` и `READ_REGISTRY`. Scope-introspection API нет; failure сообщается безопасно, требование документируется.
- Новых crate dependencies нет. Version/`CHANGELOG.md`, commit, push, tag и release — только по отдельному указанию.

---

### Task 1: Согласованная CF/checksum-пара и прямая публикация

**Files:**
- Modify: `src/steps/make_cf.rs:22-140, 213-338`
- Modify: `src/composition.rs:128-151, 351-509`
- Test: `tests/release_and_integrations.rs:172-191`
- Test: `tests/server_provider.rs:250-340, 430-480`
- Test: `tests/continuation.rs`

**Interfaces:**
- Produces: `CfArtifact { metadata: ArtifactMetadata, checksum: ArtifactMetadata }`.
- Produces: `CfNamingContext { project: String, ref_kind: RefKind, ref_name: String }` и единый `resolve_cf_naming_context(...)` для managed/local запуска.
- Produces: `release_cf_name(context: &CfNamingContext) -> Result<String, MakeCfError>`.
- Produces: `cf_checksum_contents(sha256: &str, cf_name: &str) -> Result<Vec<u8>, MakeCfError>`.
- Produces: `publish_cf_artifacts(store: &mut RunStore, staged_cf: &Path, cf_name: &str) -> Result<CfArtifact, MakeCfError>`.
- Produces: `validated_cf_artifact(store: &RunStore, cf_name: &str) -> Result<Option<CfArtifact>, MakeCfError>`.
- Removes: `ReleaseArchive`, `release_archive_name*`, `deterministic_release_archive`, `publish_release_archive`.

- [x] **Step 1: Написать RED checksum test**

```rust
#[test]
fn cf_names_and_checksums_follow_ci_context() {
    let hash = "a4d451ec23463726f72c43d64c710968f6b602cd653b4de8adee1b556240a829";
    assert_eq!(release_cf_name(&branch_naming_context("sppr")).unwrap(), "sppr_snap.cf");
    for tag in ["1.1.5.1", "1_1_5_1", "v1.1.5.1", "v1_1_5_1"] {
        assert_eq!(release_cf_name(&tag_naming_context("sppr", tag)).unwrap(), "1_1_5_1.cf");
    }
    assert_eq!(
        cf_checksum_contents(hash, "sppr_snap.cf").unwrap(),
        format!("{hash}  sppr_snap.cf\n").into_bytes()
    );
    assert!(cf_checksum_contents("not-a-sha256", "sppr_snap.cf").is_err());
}
```

Отдельный orchestration-тест передаёт invalid tag `release-candidate` через существующие recording `ProcessPort`/executor и fake server provider: resolver должен вернуть typed error до process/export calls, создания staging и публикации artifact. Новый `CfBuilder` trait/test boundary не вводить: текущий enum остаётся. Local/non-managed test без сохранённого `CiContext` проверяет `sppr_snap.cf`, а с `CI_COMMIT_TAG=v1_1_5_1` — `1_1_5_1.cf`; environment test serialise/guard обязателен, чтобы не было гонки между тестами.

- [x] **Step 2: Подтвердить RED**

Run: `cargo test --test release_and_integrations cf_names_and_checksums_follow_ci_context -- --exact`

Run: `cargo test --test release_and_integrations invalid_version_tag_fails_before_cf_build_or_filesystem_mutation -- --exact`

Run: `cargo test --test release_and_integrations local_make_cf_uses_resolved_naming_context -- --exact`

Expected: compile/test FAIL — resolver/functions отсутствуют или builder вызывается слишком рано.

- [x] **Step 3: Реализовать checksum generator**

`release_cf_name`: branch → `{project}_snap.cf`; tag сначала полностью проверяется как четыре числовых компонента с разделителями `.`/`_` и необязательным начальным `v`/`V`, затем начальный маркер снимается, а разделители становятся `_`. Не снимать первую букву строковой операцией до валидации. CF basename должен быть безопасным и не длиннее 248 bytes, чтобы соседний `<cf-name>.sha256` также укладывался в 255-byte component limit; проверить оба имени. Checksum принимает validated CF basename и ровно 64 lowercase hex; иначе `InvalidArchiveName`/`InvalidChecksum`.

`resolve_cf_naming_context` централизует существующие managed/local fallback rules. `v8.make.cf` вызывает resolver и `release_cf_name` до любого builder/export/staging side effect и сохраняет рассчитанное имя для завершения шага. `local_publication_context` использует тот же resolved `ref_kind/ref_name`, чтобы local make-CF и dry-run release не расходились.

- [x] **Step 4: Подтвердить GREEN**

Run: `cargo test --test release_and_integrations cf_names_and_checksums_follow_ci_context -- --exact`

Run: `cargo test --test release_and_integrations invalid_version_tag_fails_before_cf_build_or_filesystem_mutation -- --exact`

Run: `cargo test --test release_and_integrations local_make_cf_uses_resolved_naming_context -- --exact`

Expected: PASS.

- [x] **Step 5: Написать RED регистрации пары**

Для staged `b"release"` проверить:

```rust
assert_eq!(artifact.metadata.relative_path, "results/sppr_snap.cf");
assert_eq!(artifact.checksum.relative_path, "results/sppr_snap.cf.sha256");
assert_eq!(
    fs::read_to_string(store.root().join("results/sppr_snap.cf.sha256")).unwrap(),
    format!("{}  sppr_snap.cf\n", artifact.metadata.sha256)
);
assert_eq!(store.artifact_metadata("results/sppr_snap.cf"), Some(artifact.metadata.clone()));
assert_eq!(store.artifact_metadata("results/sppr_snap.cf.sha256"), Some(artifact.checksum.clone()));
```

- [x] **Step 6: Подтвердить RED регистрации**

Run: `cargo test --test release_and_integrations publish_cf_registers_adjacent_checksum -- --exact`

Expected: compile FAIL — helper/поле отсутствуют.

- [x] **Step 7: Централизовать publication**

`publish_cf_artifacts` получает уже validated `cf_name`, публикует staged CF в `results/{cf_name}`, строит checksum из metadata hash и `cf_name`, пишет private `staging/cf-checksum/<uuid>/{cf_name}.sha256` и публикует в `results/{cf_name}.sha256`. Все make-CF paths получают имя через единый `release_cf_name`.

- [x] **Step 8: Написать RED partial/stale pair test**

Зарегистрировать старую пару, заменить только CF и проверить `InvalidChecksum`. Повторить для отсутствующего checksum и синтаксически корректного чужого hash.

- [x] **Step 9: Реализовать единый validator**

`validated_cf_artifact`:

1. Получает validated expected `cf_name` из текущего CI context и берёт metadata только `results/{cf_name}`/`results/{cf_name}.sha256`.
2. Оба отсутствуют → `Ok(None)`; один отсутствует → `InvalidChecksum`.
3. Через `registered_artifact_path` перепроверяет registry size/hash и безопасность обоих файлов.
4. Читает checksum bounded размером `64 + 2 + cf_name.len() + 1`.
5. Сравнивает bytes с `cf_checksum_contents(&cf.metadata.sha256, cf_name)`.
6. Возвращает согласованный `CfArtifact`.

`Composition::new_continuation` использует helper; invalid pair делает continuation infra-invalid, а не превращается в `None`.

- [x] **Step 10: Подтвердить GREEN всех CF paths**

```powershell
cargo test --test release_and_integrations publish_cf_registers_adjacent_checksum -- --exact
cargo test --test release_and_integrations invalid_version_tag_fails_before_cf_build_or_filesystem_mutation -- --exact
cargo test --test release_and_integrations local_make_cf_uses_resolved_naming_context -- --exact
cargo test stale_checksum_cannot_be_hydrated_or_published -- --exact
cargo test --test server_provider
cargo test --test continuation
```

Expected: PASS.

#### Phase B: Два direct attachment в GitFlic Release

**Additional files:**
- Modify: `src/integrations/mod.rs:80-110, 123-141`
- Modify: `src/integrations/gitflic.rs:191-209, 282-535, 671-770`
- Modify: `src/composition.rs:564-685, 726-747`
- Modify: `src/integrations/telegram.rs:315-343`
- Modify: `src/domain/step.rs:59-65`
- Modify: `src/planner.rs:228-244`
- Modify: `src/domain/plan.rs:546-556`
- Modify: `src/run_store.rs:328-410` только для persisted-plan compatibility test/adapter, без изменения snapshot bytes
- Test: `tests/planner.rs:80-110`
- Test: `tests/run_store.rs` с checked-in legacy `executable-plan.json` fixture
- Test: `tests/release_and_integrations.rs:100-191, 681-1122`

**Additional interfaces:**
- Produces: `ReleaseFile { metadata: ArtifactMetadata, bytes: Vec<u8> }`.
- Changes: `ReleaseRequest { files: Vec<ReleaseFile>, context: CiContext, title: String }`, exact two-file invariant.
- Changes: `NotificationState { cf: Option<CfArtifact>, ... }`.
- Новые plans зависят от `ArtifactKind::CfArtifact`; legacy `ReleaseArchive` enum variant и его точное serde-представление сохраняются для чтения уже записанных schema-v1 snapshots.

- [x] **Step 1: Написать RED multipart test**

`ReleaseRequest.files` содержит CF и checksum. Для branch fixture captured request обязан иметь два part с field `files`, filename `sppr_snap.cf`/`sppr_snap.cf.sha256`; каждая из четырёх version-tag форм `1.1.5.1`, `1_1_5_1`, `v1.1.5.1`, `v1_1_5_1` — `1_1_5_1.cf`/`1_1_5_1.cf.sha256`. Проверить точные bytes и отсутствие `.zip`.

- [x] **Step 2: Подтвердить RED**

Run: `cargo test --test release_and_integrations gitflic_uploads_cf_and_checksum_without_zip -- --exact`

Expected: FAIL — один archive/part.

- [x] **Step 3: Реализовать exact request validation**

До HTTP mutation проверить: len=2; exact result paths без duplicates; payload size/hash равны metadata; checksum соответствует CF; multipart filenames получены только из validated basenames. Dry-run evidence перечисляет оба name/size/hash без bytes.

- [x] **Step 4: Реализовать multipart**

Добавить два `.part("files", ...)` в фиксированном порядке CF → checksum. Ответ требует exact attachment set.

- [x] **Step 5: Написать RED reconciliation tests**

Покрыть:

1. Оба context-specific exact → upload отсутствует, `uploaded:false`.
2. Только exact CF → POST только соответствующий `<cf_name>.sha256`; итог exact → `uploaded:true`.
3. Wrong hash/size, duplicate expected name, legacy `*.cf.zip` или third attachment → `InvalidResponse("GitFlic release attachment set conflicts with direct CF contract")`, без upload/delete.

- [x] **Step 6: Реализовать attachment classifier**

Чистый classifier возвращает `Complete | Missing(Vec<usize>) | Conflict`. При `Missing` загружать только отсутствующие. После success/409/transport reconcile требует `Complete`; иначе действующее правило typed error/ambiguous. Никакие existing attachments автоматически не удалять.

- [x] **Step 7: Подтвердить GREEN publication**

```powershell
cargo test --test release_and_integrations gitflic_uploads_cf_and_checksum_without_zip -- --exact
cargo test --test release_and_integrations gitflic_reconciles_complete_and_partial_direct_cf_files -- --exact
```

Expected: PASS.

- [x] **Step 8: Переключить composition/intent**

`Composition::release` валидирует пару, читает оба registered path и создаёт два `ReleaseFile`. External `request_sha256` включает обе metadata в фиксированном порядке. Все runtime ошибки говорят `release files`, не `archive`.

- [x] **Step 9: Написать RED planner/persistence/notification tests**

До изменений production-кода добавить:

1. Planner test: новый plan у `release.publish` имеет ровно dependency `CfArtifact`, а не `ReleaseArchive`.
2. Semantic verifier test: принимает ровно один из двух dependency для `release.publish` — legacy `ReleaseArchive` или новый `CfArtifact`; отклоняет отсутствие, оба одновременно и любой третий artifact kind.
3. Checked-in fixture старого `executable-plan.json` с `ReleaseArchive` плюс зафиксированный SHA-256: `decode_strict`, повторная serialization и `open_managed`/`into_plan` проходят, hash не меняется. Fixture строится из прежней canonical JSON формы, не из уже изменённого planner.
4. Continuation test: legacy persisted plan открывается, тогда как новый continuation гидратирует согласованный `CfArtifact`; явно проверить выбранный compatibility adapter, чтобы старый dependency не оставил `release.publish` навсегда неготовым.
5. Notification test: branch показывает `CF: sppr_snap.cf`, tag показывает `CF: 1_1_5_1.cf`, size и hash; checksum/ZIP как attachment не отображаются.

Run:

```powershell
cargo test --test planner release_publish_depends_on_cf_artifact -- --exact
cargo test --test planner release_publish_accepts_legacy_or_current_artifact_dependency -- --exact
cargo test --test run_store legacy_release_archive_plan_snapshot_opens_with_stable_hash -- --exact
cargo test --test continuation legacy_release_plan_continues_with_current_cf_artifact_contract -- --exact
cargo test --test release_and_integrations notification_uses_contextual_cf_name -- --exact
```

Expected: FAIL до переключения planner/verifier/continuation/notification.

- [x] **Step 10: Переключить planner с persisted compatibility**

Planner эмитит только `CfArtifact`. Не менять `schema_version: 1`, discriminant/name/serialization `ArtifactKind::ReleaseArchive` или canonical serialization существующих snapshot fields. Semantic verifier принимает для `release.publish` ровно один dependency от `v8.make.cf`: legacy `ReleaseArchive` либо новый `CfArtifact`. Compatibility adapter после проверки исходных persisted bytes/hash переводит legacy dependency в исполнимый текущий контракт либо эквивалентно удовлетворяет его опубликованной новой CF-парой; выбранное поведение фиксируется continuation test. Новые plans никогда не emit `ReleaseArchive`.

- [x] **Step 11: Обновить notification**

Передавать `CfArtifact`, выводить фактическое имя (`CF: sppr_snap.cf` либо tag-based), size и SHA-256 CF. Checksum в Telegram не прикладывать. Обновить русские fixtures; infra/cancel без согласованной пары не показывают CF.

- [x] **Step 12: Выполнить targeted suite**

```powershell
cargo test --test release_and_integrations
cargo test --test planner
cargo test --test continuation
cargo test --test run_store
```

Expected: PASS; новые request/plan не содержат ZIP.

- [x] **Step 13: Удалить новый ZIP runtime и проверить целостность Task 1**

После переключения всех consumers удалить генерацию/публикацию ZIP: runtime DTO/helper `steps::make_cf::ReleaseArchive`, `release_archive_name*`, `deterministic_release_archive`, `publish_release_archive`, ZIP imports и прежние tests. В `Composition` оставить только `cf_artifact: Option<CfArtifact>`. Не удалять legacy `ArtifactKind::ReleaseArchive`, его serde representation или compatibility test/adapter для persisted plan.

```powershell
rg -n "ReleaseArchive|release_archive|deterministic_release_archive|\.cf\.zip" src tests
cargo test --test release_and_integrations
cargo test --test planner
cargo test --test server_provider
cargo test --test continuation
cargo test --test run_store
```

Expected: поиск находит только явно отмеченные legacy plan compatibility enum/test/adapter; все tests PASS. Task 1 завершается одним компилируемым deliverable, а не промежуточным сломанным API.

---

### Task 2: Очистка automatic snapshot-тегов

**Files:**
- Modify: `src/integrations/gitflic.rs:19-280, 538-640`
- Modify: `src/integrations/mod.rs:105-110`
- Modify: `src/composition.rs:580-665`
- Modify: `src/process/system.rs:166-175` только если test докажет необходимость `ComSpec`
- Test: `tests/release_and_integrations.rs:1124-1260`
- Test: `tests/process.rs`

**Interfaces:**
- Produces: `automatic_snapshot_tag(name: &str) -> bool` only for `snapshot-[0-9a-f]{12}`.
- Produces: paginated `list_tags` и private `delete_snapshot_tags(process: &dyn ProcessPort, ...)`.
- Reuses: `ProcessPort`/`ProcessRequest`; второй deleter/process trait запрещён.
- Adds: `#[serde(default)] deleted_git_tags: Vec<String>`; legacy `retained_git_tags` сохраняется, новые outcomes оставляют empty.

- [x] **Step 1: Написать RED branch retention test**

Retention 2: current + retained + pruned automatic Releases; tags также содержат orphan `snapshot-333333333333`, `snapshot-candidate`, `1.2.3`. Recording process видит только pruned/orphan exact refs; outcome:

```rust
assert_eq!(
    retention.deleted_git_tags,
    ["snapshot-222222222222", "snapshot-333333333333"]
);
assert!(retention.retained_git_tags.is_empty());
```

В том же наборе передать uppercase `commit_sha=ABCDEF123456...`: generated/current identity обязан быть `snapshot-abcdef123456`, учитываться в keep-set и не удаляться.

- [x] **Step 2: Написать RED tag guard test**

`RefKind::Tag` `1.2.3` при N snapshots не вызывает list-tags/DELETE/process. Exact automatic tag name запрещён до mutation; `snapshot-candidate` допустим без retention.

- [x] **Step 3: Подтвердить RED**

```powershell
cargo test --test release_and_integrations gitflic_snapshot_retention_deletes_releases_and_stale_tags -- --exact
cargo test --test release_and_integrations gitflic_tag_publication_never_runs_snapshot_retention -- --exact
```

Expected: FAIL.

- [x] **Step 4: Реализовать candidate calculation**

Для tag ref сразу default. Для branch: сначала нормализовать generated current tag через `commit_sha[..12].to_ascii_lowercase()`, затем фильтр `pre_release && automatic_snapshot_tag`; keep current + N−1 newest; удалить старые Release files/Release; получить bounded paginated tags; удалить automatic вне keep-set, включая orphan.

- [x] **Step 5: Написать RED ProcessRequest/Git tests**

Recording port проверяет absolute Git executable, args `push`, clean HTTPS URL, exact refspec, no force/wildcard/token in URL/argv, `GIT_TERMINAL_PROMPT=0`, `GIT_ASKPASS`, sensitive redaction. System port + temporary bare repo реально удаляет exact tag и сохраняет соседний.

- [x] **Step 6: Получить Git metadata через API**

Authenticated bounded GET: `user/me` → username; project endpoint → `httpTransportUrl` + owner/project identity. Production URL только HTTPS без credentials/query/fragment, identity сверяется. `file://` только explicit test constructor.

- [x] **Step 7: Реализовать push через ProcessPort/askpass**

Private helper не содержит credentials: Unix mode 0700, Windows `.cmd`. Username/token только env. Deadline/cancellation через существующий process runner. Failure → безопасное `GitFlic snapshot tag deletion failed`; redacted stderr только bounded diagnostics.

- [x] **Step 8: Исполнить cross-platform helper test**

Production builder создаёт helper, SystemProcessPort вызывает его с username/password prompts. Проверить ответы, отсутствие secrets в helper bytes и удаление temp dir. `ComSpec` добавлять только при доказанной Windows необходимости.

- [x] **Step 9: Добавить compatibility/error/retry tests**

Legacy outcome без `deleted_git_tags` десериализуется; invalid/nonautomatic tags не достигают Git; current/retained остаются; failed push не отмечается success; следующий branch run дочищает orphan; secrets не видны; tag publication не уменьшает N до N−1.

- [x] **Step 10: Выполнить suites**

```powershell
cargo test --test release_and_integrations
cargo test --test process
cargo test --test config
```

Expected: PASS без live mutation.

---

### Task 3: Документация и полная проверка

**Files:**
- Modify: `docs/configuration.md:220-240`
- Modify: `docs/getting-started.md` или существующий release-artifact раздел
- Modify: `v8ci.example.yaml:60-72` только comment о `REPOSITORY_WRITE`
- Test: existing doc/config contract или minimal `include_str!` test

- [x] **Step 1: Зафиксировать doc contract**

Проверить смыслы: `sppr_snap.cf`, `1_1_5_1.cf`, соседний `.cf.sha256`, два direct attachments, no CF ZIP, `REPOSITORY_WRITE`, matching Release/tag retention.

Run: `cargo test documentation_describes_direct_cf_release_and_tag_retention -- --exact`

Expected: FAIL.

Фактически: по ruling pre-flight consistency scan не добавлен тест, который проверяет только
наличие строк в Markdown. Контракт проверяется семантическим audit документов в шагах 3–4.

- [x] **Step 2: Обновить docs**

Описать naming: `<project>_snap.cf` для branch; четыре поддерживаемые формы version tag с optional `v` и separators `.`/`_` дают одинаковое `1_1_5_1.cf`. Checksum использует суффикс `.sha256` и ссылается на фактический basename. Также описать Generic Registry links, пустой Release attachment set, отсутствие ZIP, reconciliation, legacy conflict, retention и token scopes.

- [x] **Step 3: Подтвердить GREEN docs**

Run: `cargo test documentation_describes_direct_cf_release_and_tag_retention -- --exact`

Expected: PASS.

Фактически: ручной `rg` audit подтвердил все перечисленные смыслы без добавления brittle
source-text test.

- [x] **Step 4: Проверить ZIP references**

`rg -n "ReleaseArchive|release_archive|\.cf\.zip|CF ZIP" src tests README.md docs/configuration.md docs/getting-started.md v8ci.example.yaml`

Expected: только явно отмеченные legacy plan compatibility enum/test/adapter; runtime ZIP generation/publication отсутствует.

- [x] **Step 5: Static verification**

```powershell
cargo fmt --check
cargo clippy --all-targets --all-features -- -D warnings
git diff --check
```

Expected: exit 0 без warnings.

- [x] **Step 6: Full suite**

Run: `cargo test --all-targets --all-features`

Expected: все PASS, live mutation отсутствует.

Фактически: все затронутые integration suites проходят; общий lib target имеет 42 PASS и два
не относящихся к изменению Windows symlink-теста с OS error 1314 (процесс не обладает правом
создания symbolic link). Это подтверждённое ограничение окружения, а не regression feature.

- [x] **Step 7: Security/diff audit**

```powershell
git status --short
git diff --stat
git diff -- src/steps/make_cf.rs src/integrations/gitflic.rs src/integrations/mod.rs src/composition.rs src/integrations/telegram.rs src/planner.rs src/domain/plan.rs src/domain/step.rs docs/configuration.md docs/getting-started.md v8ci.example.yaml
```

Проверить отсутствие credential URL/token literal/wildcard refspec/force push, unrelated refactoring, version/CHANGELOG edits.

- [x] **Step 8: Остановиться перед commit/release**

Передать пользователю результаты. Commit/push/version/tag/release не выполнять без нового указания.

#### Live acceptance 2026-09-06

- [x] Текущий Windows/Linux binary собран вне корня репозитория; `v8.prepare` и `v8.make.cf`
  прошли на Linux-host для commit `56f5d78a1258…` из текущей ветки SPPR.
- [x] Сформированы `sppr_snap.cf` и `sppr_snap.cf.sha256`; локальный SHA-256 совпал с
  содержимым checksum.
- [x] Generic Registry live: отдельный transport token из `GITFLIC_REGISTRY_TOKEN` принят
  `registry.gitflic.ru`. Pipeline 499 создал Release без attachments и загрузил
  `sppr_snap.cf`/`sppr_snap.cf.sha256`; оба файла скачаны с HTTP 200, `sha256sum -c` — OK.
- [x] Созданные probe Release/tag удалены и повторно проверены через API; исходные counts
  `6` automatic tags / `5` snapshot Releases восстановлены.
