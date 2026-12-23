# Configuration.Web

[English](README.md)

ASP.NET Core Minimal API sample, демонстрирующий работу **Sa.Configuration** — разбор аргументов командной строки, управление секретами из файлов и переменных окружения с подстановкой `{{placeholder}}`, а также динамическая конфигурация из PostgreSQL.

## Быстрый старт

```bash
# 1. Запустите PostgreSQL (или используйте общий docker compose из Samples)
cd src/Samples
docker compose up db -d

# 2. Запустите пример
dotnet run --project Configuration.Web
```

Откройте `http://localhost:5245/settings` в браузере, чтобы увидеть все значения конфигурации, загруженные из трёх источников: аргументы CLI, файл секретов и база данных PostgreSQL.

## Что Демонстрирует Этот Пример

1. **Управление Секретами** — плейсхолдеры `{{sa_secret}}` в `appsettings.json` разрешаются из цепочки хранилищ: переменные окружения → аргументы CLI → файл `secrets.txt`.
2. **Динамическая Конфигурация из PostgreSQL** — общие настройки (`s3_url`, `theme`, `language`, `notifications`) хранятся в таблице `setting` и отражаются внутри приложения без перезапуска.
3. **Настройки клиентов** — общие значения лежат в `setting`, переопределения каждого клиента — в `client_settings` с разбиением по `client_id`; `GET /settings/{client}` накладывает их поверх ядра, а фоновая служба не регистрируется. Известного клиента можно ещё и внедрить по ключу (`GET /settings/acme`).
4. **Разбор Аргументов Командной Строки** — класс `Arguments` подключается через `AddSaConfiguration()` для переопределения секретов из CLI.
5. **Без ORM** — ни EF Core, ни миграций. Только чистый Npgsql с `CREATE TABLE IF NOT EXISTS`.

## Зависимости

| Пакет | Назначение |
|-------|-----------|
| `Sa.Configuration` | Управление секретами, настройки клиентов, разбор аргументов CLI |
| `Sa.Configuration.PostgreSql` | Динамическая конфигурация из PostgreSQL, включая настройки клиентов |
| `Sa.Data.PostgreSql` | Обёртка клиента Npgsql |
| `Npgsql` | `NpgsqlConnectionStringBuilder` для маскирования пароля; приходит транзитивно, но сэмпл использует его напрямую |
| `Microsoft.AspNetCore.OpenApi` | Поддержка OpenAPI (только для разработки) |

## Оглавление

- [Порядок источников конфигурации](Sources-ru.md)
- [Код и ответы HTTP-методов](Endpoints-ru.md)

## Лицензия

MIT
