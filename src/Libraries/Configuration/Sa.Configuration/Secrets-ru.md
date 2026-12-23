# Секреты и подстановки

[← Sa.Configuration](Readme-ru.md) · [English](Secrets.md)

## Секреты

### Откуда берутся секреты

Источники проверяются по порядку, побеждает первый найденный:

| # | Источник | Пример |
|---|----------|--------|
| 1 | Аргументы командной строки | `--sa_pg_password=...` |
| 2 | Переменные окружения | `SA_PG_PASSWORD=...` |
| 3 | `.env.{env}` / `.env` | `SA_SECRETS_DECRYPTION_KEY=...` |
| 4 | `secrets.{client}.{env}.pub` / `secrets.{client}.pub` | зашифрованные секреты клиента |
| 5 | `secrets.{env}.pub` / `secrets.pub` | зашифрованные значения по умолчанию |
| 6 | `secrets.{env}.txt` | обычный файл для конкретной среды |
| 7 | `secrets.txt` | обычный базовый файл |

Коротко: командная строка перекрывает всё, переменные окружения — файлы, файл среды — базовый файл.

`{env}` — это `DOTNET_ENVIRONMENT` → `ASPNETCORE_ENVIRONMENT` → `environment`; если нигде не задано, используется `Production`. Для короткого имени вроде `dev` задайте `DOTNET_ENVIRONMENT=dev` — имена файлов последуют за ним.

### Плейсхолдеры

Обычный `{{key}}` требует, чтобы секрет существовал. Если настройка нужна «если есть», пишите `{{?key}}`:

```json
{
  "optional_feature": "{{?feature_flag}}"
}
```

Если `feature_flag` не найден ни в одном хранилище, вся строка становится `null`, исключения нет. Более того, в цепочке конфигурации (`AddSaConfiguration` / `AddSaPostSecretProcessing`) **любой** отсутствующий секрет даёт `null`, а не ошибку; строгий режим — только при прямом вызове `PopulateSecrets`.

Значение при подстановке обрезается по краям и освобождается от кавычек `'`, `"`, `` ` ``. Глубина вложенных плейсхолдеров — до 3 уровней, цикл даёт понятный `InvalidOperationException`.

### Зашифрованные секреты

Файлы `secrets*.pub` можно коммитить: значения зашифрованы AES-256-GCM, имена ключей и комментарии остаются читаемыми. Ключ расшифровки задаётся переменными окружения:

```bash
export SA_SECRETS_DECRYPTION_CLIENT=lsr
export SA_SECRETS_DECRYPTION_KEY=...        # или base64:<32-байтный ключ>
# те же переменные можно положить в .env (сам .env в репозиторий не коммитится)
```

```bash
./build-sh/do-secrets.sh encrypt secrets.txt --client lsr --env dev -o secrets.lsr.dev.pub
./build-sh/do-secrets.sh decrypt secrets.lsr.dev.pub
./build-sh/do-secrets.sh check
```

Если зашифрованный файл есть, а ключа нет, приложение **падает на старте** — молчаливого отката на plaintext не будет.

Как устроен формат, какие бывают проблемы с кодировками и как ведёт себя расшифровка — в [SecretStore/Readme-ru.md](SecretStore/EncryptedFiles-ru.md#кодировки-и-формат-значений).

### Секреты без `IConfiguration`

Иногда секреты нужны вне конфигурации — например, в консольной утилите. Тогда `Secrets` используется напрямую:

```csharp
using Sa.Configuration.SecretStore;

// Цепочка по умолчанию: CLI → ENV → .env → secrets*.pub → secrets.{env}.txt → secrets.txt
var secrets = Secrets.CreateDefault();

string? connection = secrets.PopulateSecrets("Server={{host}};Pwd={{sa_pg_password}}");
string? password   = secrets.GetSecret("sa_pg_password");
```

Своя цепочка — это любое хранилище `ISecretStore` (файл, переменные окружения, аргументы, in-memory) плюс `AddStore(...)`; приоритет LIFO, побеждает добавленное последним. Имя базового файла и среду можно задать опциями:

```csharp
var secrets = new Secrets(new FileSecretStore("my-secrets.txt"));
secrets.AddStore(new InMemorySecretStore().AddSecret("override_key", "override_value"));

var custom = Secrets.CreateDefault(new SecretOptions
{
    FileName = "app-secrets.txt",
    EnvironmentName = "Staging",
});
```

Подробности и список встроенных хранилищ — в [SecretStore/Readme-ru.md](SecretStore/Readme-ru.md).

## Кодировки и формат значений

Кодировки, формат `ENC1:`, длина payload, поведение с Unicode и правила `.env` описаны в [SecretStore/Readme-ru.md](SecretStore/EncryptedFiles-ru.md#кодировки-и-формат-значений).
