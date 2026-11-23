# Диагностика брони серверной ИБ в `v8.prepare`

При отказе до запуска подготовки обычный журнал CI должен сообщить, какая ИБ недоступна и что установила проверка durable reservations. Оператор должен иметь возможность найти pipeline владельца и конкретный файл брони прямо из журнала задания.

## Что увидит оператор

```text
[v8-ci] [ERROR] v8.prepare: [prepare.reservation] Infobase "sppr_ci_prepare" is reserved by pipeline 9213 (run 3cd3e3ef-c3d8-4c7e-8a3e-0c05bbd3553d). DT restore was not started. Dependent tests were not started.
[v8-ci] [INFO] Owner pipeline: https://gitlab.paas.sgk.eis/ck1c/sppr/-/pipelines/9213
[v8-ci] [INFO] Reservation file: /srv/sppr-ci/locks/continuation/7f6488a468791ad3e1a729f5e93020eab4c4d8ae4ab5d6701bef781d7797b3ec.json
[v8-ci] [INFO] Before removing the reservation JSON file, verify that the owning run has finished and that no lock or lease is active.
[v8-ci] [ERROR] Step completed: v8.prepare; outcome=infra-failed [prepare.reservation]
[v8-ci] [INFO] Step skipped: v8.test.yaxunit; reason=v8.prepare failed [prepare.reservation]
```

- Для CI-владельца печатать pipeline ID и run ID из записи. Для локального владельца печатать доступный run ID. Ссылку GitLab строить по проверенному контексту CI того же проекта и числовому pipeline ID владельца. Имя пользователя в записи отсутствует.
- При отсутствии записи сообщать `No reservation was found for this run.` При нескольких подходящих записях сообщать `Multiple reservation records match this infobase; the owner could not be determined.` При других ошибках проверки сообщать, что проверка брони не удалась. Путь и подсказка по ручному снятию относятся только к однозначно подтверждённой чужой записи.
- Сообщение `DT restore was not started.` относится к отказам до вызова подготовки. Строка пропуска появляется, когда планировщик действительно пропускает зависимый шаг. Действительная бронь текущего запуска допускает обычное выполнение.

## Подходы

Согласованный вариант получает владельца и путь во время существующей проверки под блокировкой. Это сохраняет связь между причиной отказа и конкретным файлом, в том числе при старом регистре имени ИБ. Дополнительный поиск после отказа дал бы те же поля для вывода, но мог бы увидеть изменившуюся запись.

## Границы изменения

Сохраняются `infra-failed`, код `prepare.reservation` в `run.json`, действующий порядок подготовки, правила пропуска и повторов, владение, формат записей и политика очистки. Информация проходит через штатное скрытие секретов. Диагностика не проверяет состояние чужого pipeline и не меняет файлы брони, `*.lock` или `run.json` вручную. Подсказка применима без `unlock_bases`.
