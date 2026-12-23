# Веб-приложение и настройки

[← Быстрый старт — примеры](README-ru.md) · [English](Configuration.md)

## 1. Configuration.Web

Демонстрирует чтение конфигурации из аргументов командной строки и таблицы PostgreSQL, подаваемую как минимальный ASP.NET Core API.

### Что делает

1. Создаёт slim-ASP.NET приложение.
2. Парсит аргументы CLI через `Sa.Configuration.Arguments`.
3. Читает секреты (например, connection strings) из переменных окружения / файлов.
4. Инициализирует таблицу `settings` в PostgreSQL.
5. Hot-reload настроек из БД — изменения отражаются без перезапуска.
6. Выставляет `GET /settings` со всеми ключами конфигурации.

### Запуск

```powershell
# 1. Убедитесь, что PostgreSQL запущен
docker compose up -d db

# 2. Установите connection string (или передайте как аргумент CLI)
$env:sa__pg__connection = "Host=localhost;Username=postgres;Password=postgres;Database=postgres"

# 3. Запуск
dotnet run --project Configuration.Web
```

### Тест

```powershell
curl http://localhost:5000/settings
```

Ожидаемый ответ:

```json
[
  { "key": "sa:pg:connection", "value": "Host=localhost;..." },
  { "key": "theme",       "value": "dark" },
  { "key": "language",    "value": "en" },
  { "key": "notifications","value": "enabled" },
  { "key": "secret",      "value": null }
]
```
