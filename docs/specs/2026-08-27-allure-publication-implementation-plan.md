# План реализации публикации Allure средствами v8-ci

1. **JSON-план.** Оставить полный pretty JSON и добавить `publish_mode` только
   publication-узлам. Покрыть configured/unconfigured режимы тестами planner.
2. **Policy и URL.** Удалить `trusted_endpoint_origins` и `trusted_pipeline` из
   модели и проверок. Сохранить `allowed_env`, mount-ограничения и
   `approved_shared_lock_roots`; принимать HTTP и HTTPS без credentials,
   fragment и query.
3. **Allure adapter.** Реализовать контракт Allure Docker Service:
   `GET projects`, при необходимости `POST projects`, `GET clean-results`,
   multipart `POST send-results` с `files[]` и batching/streaming, затем
   `GET generate-report`; разобрать `.data.report_url` и вывести
   `Report publication: published; project=...; url=...`.
4. **Конфигурация.** В SPPR передавать `${ALLURE_SERVICE_URL}`,
   `${ALLURE_PROJECT_ID}` и `${ALLURE_LOCK_ROOT}`; project ID всегда строить из
   текущей ветки; использовать shared lock.
5. **Проверки.** Выполнить `cargo +1.98.0 fmt --check`, `cargo +1.98.0 test`,
   `cargo +1.98.0 clippy --all-targets --all-features -- -D warnings` и
   `git diff --check`; проверить shell contracts.
6. **Поставка.** Опубликовать v8-ci `v0.1.3`, затем использовать закреплённый
   `version=v0.1.3` в SPPR. До release не запускать pipeline.
7. **Live gate.** На runner-е добавить три переменные в `allowed_env`,
   `ALLURE_LOCK_ROOT` в `approved_shared_lock_roots`, выполнить pipeline и
   подтвердить URL отчёта и оба источника результатов.
8. **Удаление дублирования.** Только после live gate удалить отдельную
   GitFlic-job публикации; сохранить уведомления, метрики и диагностику.

