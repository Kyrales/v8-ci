# Кэш инструментов Linux musl

`build-release.ps1` использует локальный образ `v8-ci-build-musl:rust-1.98`.
В нём один раз устанавливаются `musl-tools` и target `x86_64-unknown-linux-musl`.
`rustup` уже есть в базовом образе.
GNU и musl собираются в этом же образе, чтобы использовать одну версию Rust.

Перед сборкой `docker build --pull` проверяет базовый образ `rust:1.98`.
Если база и Dockerfile не изменились, Docker использует готовый слой.
Изменение базы или команды установки пересоздаёт слой инструментов.

Чтобы принудительно обновить системные пакеты при неизменной базе:

```powershell
docker build --pull --no-cache --tag v8-ci-build-musl:rust-1.98 tools/release-linux
```

Кэш хранится локально в Docker и не публикуется в registry.
