# Быстрый старт — примеры

[English](README.md)

Для запуска нужен SDK .NET 10. Команды в подробных инструкциях выполняйте из `src/Samples`.

## Запуск без Docker

Из корня репозитория с .NET SDK 10 и 11

```bash
dotnet run --project src/Samples/InMemoryOutbox.ConsoleApp
```

Ожидайте четыре сообщения и строку `All messages delivered`.

## Выберите пример

- [Веб-приложение и настройки](Configuration-ru.md)
- [FFmpeg и подавление эха](Media-ru.md)
- [SpeakerSplit — два голоса из моно WAV без ONNX и моделей (FFT)](SpeakerSplit/Readme-ru.md)
- [SpeakerSplitOnnx — два голоса из MP3 или моно WAV с ONNX](SpeakerSplitOnnx/Readme-ru.md)
- [Файловое хранилище и партиции](Storage-ru.md)
- [Доставка в памяти и через PostgreSQL](Outbox-ru.md)
- [Планировщик и очереди задач](Background-ru.md)

## Остановка инфраструктуры

```powershell
docker compose -f src/Samples/docker-compose.yml stop db
```
