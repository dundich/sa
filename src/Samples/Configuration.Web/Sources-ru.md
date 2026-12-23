# Порядок источников конфигурации

[← Configuration.Web](Readme-ru.md) · [English](Sources.md)

## Цепочка Разрешения Секретов

Формат плейсхолдера `{{key}}` разрешает значения из цепочки хранилищ по порядку:

1. **Переменные Окружения** — например, `SA_SECRET="Мой Секрет"`
2. **Аргументы CLI** — например, `/sa_secret:"Переопределение из CLI"`
3. **secrets.txt** — текстовый файл с парами `ключ=значение` (комментарии с `#`, автоматическая обрезка кавычек)

Опциональный вариант `{{?key}}` возвращает `null` вместо исключения, если ключ отсутствует.

### Пример: secrets.txt

```
sa_pg_host=localhost
sa_pg_user=postgres
sa_pg_password=postgres
sa_pg_port=5432
sa_pg_database=postgres
sa_pg_schema=public

sa_secret= "ТОП СЕКРЕТ!"
```

### Пример: appsettings.json с Плейсхолдерами

```json
{
  "secret": "{{sa_secret}}",
  "sa": {
    "pg": {
      "connection": "User ID={{sa_pg_user}};Password={{sa_pg_password}};Host={{sa_pg_host}}"
    }
  }
}
```
