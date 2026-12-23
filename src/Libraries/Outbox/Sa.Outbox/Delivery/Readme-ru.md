# Delivery

**Русский** | [English](Readme.md)

## Содержание

- [Обзор](#обзор)
- [Структура файлов](#структура-файлов)
- [Конвейер доставки](#конвейер-доставки)
- [Политика приёма по статусам](#политика-приёма-по-статусам)
  - [1. Какие статусы вообще берутся в обработку](#1-какие-статусы-вообще-берутся-в-обработку)
  - [2. Кто и что ставит](#2-кто-и-что-ставит)
  - [3. Правила `PostHandle`](#3-правила-posthandle)
  - [4. Что стоит помнить](#4-что-стоит-помнить)
  - [5. Что сообщается наружу](#5-что-сообщается-наружу)
- [Отмена](#отмена)
  - [Где остановка отличается от сбоя](#где-остановка-отличается-от-сбоя)
  - [Что происходит с батчем](#что-происходит-с-батчем)
  - [Продление аренды и запись результата](#продление-аренды-и-запись-результата)
  - [Единственный видимый побочный эффект](#единственный-видимый-побочный-эффект)
- [Backoff пустой очереди](#backoff-пустой-очереди)
  - [Настройка политики ожидания](#настройка-политики-ожидания)
- [Настройки потребителя](#настройки-потребителя)
  - [Инварианты блокировки](#инварианты-блокировки)
- [Управление во время выполнения](#управление-во-время-выполнения)
- [DI-развёртывание](#di-развёртывание)

## Обзор

В этой папке находится вся **сторона доставки** (потребления) исключающего почтового ящика: от фоновой задачи, которая будит группу потребителей, до пообъектного учёта статусов и решений о ретраях и DLQ. Папка не зависит от хранилища — SQL живёт в `Sa.Outbox.PostgreSql`, а здесь работа идёт только через `IOutboxDeliveryManager` / `IOutboxContextFactory`.

Весь конвейер состоит из трёх слоёв:

| Слой | Тип | Ответственность |
|---|---|---|
| Цикл | `DeliveryProcessor` | Обходит тенанты, пока бэклог не опустеет или не исчерпан бюджет итераций |
| Проход по тенанту | `DeliveryTenant` | Арендует батч, удерживает блокировку, отдаёт сообщения потребителю, записывает результат |
| Сообщение | `DeliveryCourier` | Вызывает потребителя, превращает исключения в статусы, применяет политику приёма |

## Структура файлов

| Файл | Назначение |
|---|---|
| `IDeliveryBuilder.cs` / `DeliveryBuilder.cs` | Fluent-регистрация групп потребителей (`AddDelivery` / `AddDeliveryScoped`) |
| `Job/Setup.cs` | `AddDeliveryJob` — строит настройки, регистрирует потребителя по ключу, подключает задачу Sa.Schedule |
| `Job/DeliveryJob.cs` | `DeliveryJob<TMessage>` — точка входа `IJob`; находит настройки по имени задачи, вызывает `ProcessMessages` и сообщает исход прогона в idle-состояние |
| `Job/DeliveryJobInterceptor.cs` | Интерцептор Sa.Schedule, навешенный на каждую задачу доставки |
| `IDeliveryProcessor.cs` / `DeliveryProcessor.cs` | Жадный цикл по тенантам; владеет учётом итераций и батчей |
| `IDeliveryTenant.cs` / `DeliveryTenant.cs` | Один проход по тенанту: фильтр → размер батча → аренда → доставка → возврат |
| `IDeliveryCourier.cs` / `DeliveryCourier.cs` | Вызывает потребителя, превращает исключения в `Warn` (отмена цикла пробрасывается), применяет политику постобработки |
| `IDeliveryLifetimeInvoker.cs` / `DeliveryLifetimeInvoker.cs` | Разрешает `IConsumer<TMessage>` — один закешированный синглтон или новый DI-scope на батч |
| `IDeliveryBatcher.cs` / `DeliveryBatcher.cs` | Калькулятор размера батча по умолчанию (заглушка, возвращает `MaxBatchSize`) |
| `DeliveryStatusCode.cs` | Шкала статусов и классификаторы `IsPending` / `IsSuccess` / `IsWarning` / `IsError` |
| `DeliveryStatus.cs` | `readonly record struct`, описывающий результат одной попытки доставки |
| `OutboxContext.cs` | `IOutboxContextOperations<TMessage>` — API, которым потребитель принимает, ретраит или отклоняет сообщение |
| `IOutboxContextFactory.cs` / `OutboxContextFactory.cs` | Создаёт контексты для арендованных строк |
| `OutboxConsumerSettings.cs` | Неизменяемый снимок настроек (`record`) — единственный источник истины для группы потребителей |
| `OutboxConsumerSettingsBuilder.cs` | Fluent-билдер, используемый и при старте, и для частичных изменений во время работы |
| `OutboxDefaults.cs` | Значения по умолчанию для всех настроек в одном месте |
| `IOutboxConsumerManager.cs` / `OutboxConsumerManager.cs` | Потокобезопасный реестр времени выполнения: регистрация / изменение / пауза / возобновление / подписка |
| `IDeliverySnapshot.cs` / `DeliverySnapshot.cs` | Лениво материализуемое представление задач, частей сообщений и настроек потребителей (используется на этапе загрузки outbox) |
| `IDeliveryBackoffStrategy.cs` / `ExponentialDeliveryBackoffStrategy.cs` | Экспоненциальный backoff с джиттером по умолчанию: `min(maxDelay, baseDelay * 2^(attempt-1)) * jitter` |
| `IEmptyQueueWaitStrategy.cs` / `FixedIntervalWaitStrategy.cs` / `ExponentialIdleWaitStrategy.cs` | Ожидание между опросами пустой очереди: фиксированное или экспоненциальное с джиттером (DI-значение по умолчанию) |
| `OutboxIdleState.cs` | Счётчик пустых опросов на группу, питающий адаптивное расписание |
| `AdaptiveIdleTiming.cs` | `IJobTiming`, читающий `OutboxIdleState.CurrentInterval` для следующего запуска |
| `OutboxIdleStateRegistry.cs` | Реестр `OutboxIdleState` по группам потребителей (интерфейс + реализация по умолчанию) |
| `FilterFactory.cs` | Собирает `OutboxMessageFilter` из настроек |
| `OutboxDeliveryMessage.cs` | Арендованная строка: полезная нагрузка плюс информация о доставке |
| `OutboxTaskDeliveryInfo.cs` | Информация о доставке на уровне задачи (`TaskId`, `DeliveryId`, `Attempt`, `LastErrorId`, `Status`) |
| `IConsumerGroupNamingStrategy.cs` | Стратегия именования группы потребителей (по умолчанию `cg_{hash}` от типа потребителя); своё имя должно быть `[a-z0-9_]`, потому что используется без изменений |
| `Setup.cs` | `AddOutboxDelivery` — DI-развёртывание всего перечисленного |

## Конвейер доставки

1. **`DeliveryJob<TMessage>.Execute`** находит `OutboxConsumerSettings` в `IOutboxConsumerManager` по имени задачи и вызывает `IDeliveryProcessor.ProcessMessages`. Отсутствие регистрации — жёсткая ошибка, а не молчаливый no-op. После прогона он сообщает число обработанных в `OutboxIdleState` группы, откуда его читает адаптивный тайминг на следующей итерации (см. *Backoff пустой очереди* ниже).
2. **`DeliveryProcessor.ProcessMessages`** выполняет жадный цикл. Каждая итерация: при необходимости пауза `IterationDelay`, обработка всех тенантов, затем `ShouldContinueProcessing`. Если группа на паузе, цикл ждёт 5 с и возвращается, не опрашивая базу.
3. **`DeliveryTenant.ProcessInTenant`** строит фильтр, спрашивает у `IDeliveryBatcher` размер, арендует буфер из `MemoryPool`, вызывает `RentDelivery` (переводя строки в `Processing` под `FOR UPDATE SKIP LOCKED`), запускает `LockRenewer` с интервалом `LockRenewal`, доставляет, затем вызывает `ReturnDelivery`.
4. **`DeliveryCourier.Deliver`** вызывает потребителя, превращает брошенное исключение в `Warn` с backoff — кроме отмены самого цикла, которая пробрасывается (см. *Отмена*), — затем выполняет `PostHandle` — см. ниже.

Тенанты обрабатываются последовательно при `PerTenantMaxDegreeOfParallelism == 1` (значение по умолчанию) и через `Parallel.ForEachAsync` иначе; `-1` означает «по одному на ядро». Каждый проход по тенанту получает собственный связанный `CancellationTokenSource` с `PerTenantTimeout`.

## Политика приёма по статусам

Статусы образуют HTTP-подобную шкалу, и любое решение принимается на **двух независимых осях**: может ли задача быть взята в аренду вообще и считается ли исход успешной доставкой.

### 1. Какие статусы вообще берутся в обработку

`LockAndSelectStatusCodes` в `SqlOutboxBuilder` перечисляет ровно пять:

| Код | Статус | Смысл |
|---|---|---|
| 0 | `Pending` | Свеже опубликованное сообщение |
| 100 | `Processing` | Истёкший лок — воркер упал, задача берётся заново |
| 103 | `Postpone` | Отложено потребителем |
| 104 | `Retry` | Явный ретрай, запрошенный потребителем |
| 400 | `Warn` | Упало, ждёт окончания своего backoff |

Всё, что ≥ 500, терминально. Терминален и весь диапазон 2xx: приняв сообщение, потребитель выводит его из игры. Поверх статуса задача арендуется только при `task_lock_expires_on < @to` (лок истёк) и `msg_created_at >= @frm` (попадает в lookback-окно).

### 2. Кто и что ставит

| Ситуация | Статус | Кто ставит |
|---|---|---|
| Потребитель не тронул сообщение | `Ok` (200) | `PostHandle` — неявный успех |
| Потребитель вызвал `Ok` / `Created` / `Accepted` / `Ok203` / `NoContent` / `Aborted` | 200–299 | потребитель |
| Потребитель бросил исключение | `Warn` (400) + backoff | `HandleError` — **не** отмена цикла: она пробрасывается (см. *Отмена*) |
| Потребитель вызвал `Warn(ex, message, postpone)` | 400 + своя задержка | потребитель |
| `Attempt + 1 > MaxDeliveryAttempts` при статусе `Warn` | `MaximumAttemptsError` (508) | `PostHandle` |
| Потребитель вызвал `Error` / `Error501`…`Error507` | 500–507 | потребитель |
| Потребитель вызвал `Postpone(delay)` / `Retry(delay)` | 103 / 104 + задержка | потребитель |

### 3. Правила `PostHandle`

Порядок здесь важен и является несущей конструкцией:

1. **`IsAttemptsError` → 508, проверяется первым.** Требует состояния-предупреждения (400–499) *и* `Attempt + 1 > MaxDeliveryAttempts`. Эта проверка обязана выполняться **до** шорт-циркута «уже обработано», иначе статус 400 никогда не дошёл бы до DLQ и сообщение ретраилось бы вечно.
2. **Статус не `Pending` → не трогаем.** Решение потребителя окончательно.
3. **Остался `Pending` → `Ok()`.** Потребитель не задал статус и ничего не бросил — доставка успешна неявно.

`IsAttemptsError` — это `Code.IsWarning() && DeliveryInfo.Attempt + 1 > maxDeliveryAttempts`. Причина `+ 1` в том, что счётчик попыток в базе ещё не инкрементирован для обрабатываемого сбоя.

### 4. Что стоит помнить

- **`MovedPermanently` (301) — не успех.** Он находится вне `IsSuccess()` (200–299), но при этом вне `IsWarning()` и `IsError()`. Поэтому он терминален, не ретраится и **не** пишется в лог ошибок. Выбор этого статуса — осознанное утверждение, что сообщению нужен другой потребитель. При этом в счётчик обработанных он входит.
- **`Postpone` (103) намеренно не тратит попытку.** `SqlFinishDelivery` инкрементит `delivery_attempt` через `CASE WHEN 103 <> code THEN 1 ELSE 0 END`. Это сделано осознанно: отложкой полностью управляет потребитель, который сам решает, когда и нужно ли сдаваться. Поэтому `MaxDeliveryAttempts` относится к сбоям (`Warn`), а не к отложкам. Всё остальное, включая отложку, выраженную через `Warn`, попытку тратит. Если потребитель откладывает бесконечно, решение о попадании в DLQ остаётся за ним: он обязан в итоге вызвать `Error`/`Error5xx` (терминальный статус) или начать падать, и тогда в дело вступит `MaxDeliveryAttempts`.
- **Лок равен `result.CreatedAt + PostponeDelay`.** При успехе `PostponeDelay` равен нулю, но статус уже не берётся в аренду, так что это неважно. Для `Warn` с backoff лок держится ровно на длину backoff — именно это не даёт второму воркеру схватить ту же задачу.
- **В лог ошибок попадает только 5xx.** `GetErrors` фильтрует по `Exception != null && DeliveryResult.Code.IsError()`, поэтому transient-`Warn` больше не пишет строку в `__error$` и не проставляет `task.error_id`.
- **`Warn` без явной задержки ретраится не после backoff, а после batching window.** `PostponeDelay` по умолчанию равен нулю, поэтому потребитель, вызвавший `Warn(ex)` и забывший про задержку, вообще не получает экспоненциальный откат — задача просто снова становится доступной, как только `ToDate = now - BatchingWindow` сдвинется за неё. Всегда передавайте задержку (или позвольте курьеру вычислить её, бросив исключение).
- **Критические исключения не проглатываются.** `Deliver` ловит с фильтром `when (!ex.IsCritical())`. OOM / StackOverflow пролетают до того, как выполнится `PostHandle`, лок остаётся до истечения своего TTL, и сообщение берётся заново. Повтор предпочтительнее, чем запись мусора из умирающего процесса.

### 5. Что сообщается наружу

Проход по тенанту возвращает обычный `int` — количество обработанных сообщений. Парного «успешных» намеренно нет: именно этим счётчиком управляется `ShouldContinueProcessing`, а батч, в котором все сообщения ушли в `Warn` или в DLQ, — это всё равно разобранная работа. Счётчик успехов сделал бы полностью проваленный батч неотличимым от пустой очереди и остановил цикл. `ProcessMessages` возвращает накопленный счётчик, то есть сообщает объём обработанного, а не число успешных доставок.

Один счётчик вместо двух — тоже намеренно: «успех» в 200–299 ничего не решал вверх по стеку. Раньше он попадал в `Succeeded`, но на решение о продолжении цикла не влиял, а наверх уезжал как «доставлено», хотя батч из сплошных `Warn` отчитывался нулём.

## Отмена

Отмена — это **остановка, а не исход**. `IDeliveryProcessor.ProcessMessages` бросает
`OperationCanceledException` с токеном вызывающего — отменённый цикл никогда не отчитывается как
пустой — а проход по тенанту останавливается, **не записав ни одного статуса**.

### Где остановка отличается от сбоя

Два фильтра, оба намеренные:

1. **`DeliveryCourier.Deliver`** пробрасывает `OperationCanceledException`, если отменён токен самого
   цикла, — *до* того, как `HandleError` успеет превратить его в `Warn`. Без этого фильтра остановка
   хоста превращалась в `Warn(backoff)` для каждого нетронутого сообщения: сжигалась попытка на
   сообщение, а на `MaxDeliveryAttempts` батч, который даже не пытались обработать, уходил в DLQ.
2. **`DeliveryProcessor.ProcessTenantWithTimeout`** поглощает `OperationCanceledException` **только
   когда токен самого цикла не отменён** — это связанный источник `PerTenantTimeout`, — иначе
   пробрасывает. Последовательный цикл по тенантам ещё и проверяет токен между тенантами, поэтому
   остановка не открывает аренду следующего тенанта.

Оба места пробрасывают исключение с токеном вызывающего
(`new OperationCanceledException(ex.Message, ex, cancellationToken)`): `Sa.Schedule` распознаёт
остановку по `ex.CancellationToken == cancellationToken` и молча завершает прогон, а внутренний
связанный токен потребителя прочитался бы как сбой задачи и привёл бы в действие политику ошибок.

Отмена, поднятая **самим потребителем** (его собственный таймаут, свой связанный источник), пока цикл
жив, — это настоящий сбой попытки, и поведение прежнее: `Warn` + backoff.

### Что происходит с батчем

`ReleaseMessagesAsync` не вызывается, поэтому не пишется ни один статус и ничего не подтверждается.
Сообщения остаются арендованными и будут доставлены следующим проходом — **отмена задерживает работу,
но не теряет её**.

| | Сообщение | Счётчик попыток | Когда повторится |
|---|---|---|---|
| PostgreSQL | остаётся `Processing` с `task_transact_id` отменённого прохода | **не тратится** — `delivery_attempt` инкрементирует только `SqlFinishDelivery` | `task_lock_expires_on < now - BatchingWindow`, то есть примерно `LockDuration + BatchingWindow` (13 с по умолчанию) |
| Redis | остаётся в списке ожидающих записей группы (PEL) | **тратится** — Redis считает доставку в момент выдачи записи (`XREADGROUP`/`XAUTOCLAIM`), другого счётчика у провайдера нет | `PendingClaimIdle` (10 мин по умолчанию), через `XAUTOCLAIM` |

Асимметрию Redis стоит учитывать в планировании: хост, который перезапускается посреди длинных
батчей, тратит по одной попытке на батч, поэтому одними отменами можно дойти до
`MaxDeliveryAttempts` (со стороны Redis, по умолчанию 5) и отправить сообщение в poison-обработчик.
Если рестарты частые — поднимите его или уменьшите `PendingClaimIdle`. PostgreSQL к этому
неуязвим: отменённый проход стоит задержки, но не попыток.

Сообщения, у которых статус уже записан (`Warn`, `Postpone`, `Retry`), отмена вообще не затрагивает:
аренда и счётчик попыток лежат в строке, и следующий проход заберёт их по их собственному расписанию.

То же относится и к `PerTenantTimeout`: его связанный источник срабатывает, проход бросается, статусы
не пишутся, а батч забирается заново на более позднем опросе — с ровно той же бухгалтерией попыток,
что описана выше.

### Продление аренды и запись результата

`LockRenewer` падает только если делегат продления *бросил* исключение, поэтому конвейер смотрит и на
возвращённое число: `DeliveryTenant` считает `renewed == 0` потерей аренды и поднимает
`LockRenewalException` (поглощается на уровне тенанта, как и раньше). Один случай исключён намеренно:
продление, которое сработало **после** того, как проход закончил потребление. В этот момент строки уже
не `Processing`, и провайдер законно не продлевает ничего — `RenewalState` переключается до
`ReturnDelivery`, иначе последний тик продления гоняется с записью результата и обрывает батч,
который уже был доставлен.

### Единственный видимый побочный эффект

Проход, отменённый до коммита `ReturnDelivery`, оставляет свой батч на повторную доставку — то есть
сообщение, уже переданное внешней системе, будет передано ещё раз. Это обычное окно at-least-once
(падение, остановка, отнятая аренда), а не новое: ничего не теряется, а потребитель обязан быть
идемпотентным.

Обе половины зафиксированы тестами: `DeliveryCancellationRetryTests` (PostgreSQL — потери нет,
попытка не тронута) и `OutboxRedisCancelledRentTests` (Redis — потери нет, попытка израсходована).

## Backoff пустой очереди

Задача доставки запускается по таймеру `Sa.Schedule`. На каждом тике она жадно сливает бэклог; когда работы нет, ожидание до следующего тика иначе было бы фиксированным `Interval`. `IEmptyQueueWaitStrategy` позволяет группе потребителей откатываться назад, пока её очередь пуста, вместо вечного опроса базы с базовой частотой.

- **`FixedIntervalWaitStrategy`** — явный отказ от backoff: всегда возвращает `Interval`, прежнее поведение. Регистрируется явно через `WithIdleWaitStrategy<FixedIntervalWaitStrategy>()`; DI-значение по умолчанию — экспоненциальная стратегия ниже.
- **`ExponentialIdleWaitStrategy`** (DI-значение по умолчанию) увеличивает ожидание с каждым пустым опросом: после `n` пустых опросов возвращает `min(IdleMaxInterval, Interval * multiplier^(n-1))`, со сдвигом вниз на джиттер и зажимом в `[Interval, IdleMaxInterval]`.

Адаптивный backoff **по умолчанию выключен**: `IdleMaxInterval` по умолчанию равен `TimeSpan.Zero`, и обе стратегии в этом случае возвращают `Interval` без изменений. Включается на группу через `WithIdleBackoff(maxInterval)` (или явно выключается через `WithFixedInterval()`); `maxInterval` обязан быть `>= Interval`. Заменить алгоритм глобально можно через DI или `IOutboxBuilder.WithIdleWaitStrategy<T>()` (или `WithIdleWaitStrategy(instance)`).

Состояние группы живёт по одному `OutboxIdleState` на группу потребителей (`IOutboxIdleStateRegistry`). `DeliveryJob` после каждого прогона сообщает число обработанных: любая работа сбрасывает состояние к `Interval`, пустой прогон продвигает его на шаг, а прогон на паузе сбрасывает, чтобы после возобновления стартовать с `Interval`. `AdaptiveIdleTiming` (реализация `IJobTiming`) читает `CurrentInterval` перед каждой итерацией. Снимок настроек фиксирован на цикл, поэтому изменение во время работы учитывается на следующей итерации.

### Настройка политики ожидания

Политика состоит из двух независимых частей: **верхняя граница на группу** (`IdleMaxInterval`), которая включает backoff для группы, и **глобальный алгоритм** (`IEmptyQueueWaitStrategy`), вычисляющий каждый шаг.

**1. Включение на группу со встроенной экспоненциальной политикой.** Короткий базовый интервал, пока идёт работа, и рост до предела, пока очередь пуста:

```csharp
services.AddSaOutbox(builder => builder
    .WithDeliveries(d => d
        .AddDelivery<OrderConsumer, OrderPlaced>("orders", (_, cs) => cs
            .WithInterval(TimeSpan.FromSeconds(5))      // опрос раз в 5 с, пока идёт работа
            .WithIdleBackoff(TimeSpan.FromMinutes(2))   // рост (x2) до 2 мин, пока пусто
        )
    ));
```

Последовательность ожиданий: `5 с → 10 с → 20 с → 40 с → 80 с → 120 с → 120 с …` (каждый шаг со сдвигом вниз на джиттер до 20%). Первое доставленное сообщение сбрасывает её к `5 с`.

**2. Оставить группу с фиксированным интервалом.** Backoff включается по желанию, поэтому группа, которой важна отзывчивость, просто не вызывает `WithIdleBackoff`; `WithFixedInterval()` выражает это намерение явно:

```csharp
.AddDelivery<OrderConsumer, OrderPlaced>("orders", (_, cs) => cs
    .WithInterval(TimeSpan.FromSeconds(1))
    .WithFixedInterval());     // всегда 1 с — то же, что не включать backoff
```

**3. Настроить встроенный алгоритм глобально.** Передайте экземпляр, чтобы изменить параметры (медленнее рост, больше джиттер):

```csharp
services.AddSaOutbox(builder => builder
    .WithIdleWaitStrategy(new ExponentialIdleWaitStrategy(multiplier: 1.5, jitter: 0.3))
    .WithDeliveries(/* … группы, вызывающие WithIdleBackoff … */));
```

**4. Подключить свой алгоритм.** Реализуйте `IEmptyQueueWaitStrategy` и зарегистрируйте его по типу — его будут использовать все включившие backoff группы:

```csharp
public sealed class LinearIdleWaitStrategy : IEmptyQueueWaitStrategy
{
    public TimeSpan GetNextWait(TimeSpan baseInterval, TimeSpan maxInterval, int consecutiveEmptyPolls)
    {
        if (maxInterval <= baseInterval) return baseInterval;            // выключено

        var grown = baseInterval * Math.Max(1, consecutiveEmptyPolls);   // линейный шаг
        return grown >= maxInterval ? maxInterval : grown;
    }
}

services.AddSaOutbox(builder => builder
    .WithIdleWaitStrategy<LinearIdleWaitStrategy>()
    .WithDeliveries(/* … */));
```

> `WithIdleWaitStrategy<T>()` поручает создание алгоритма DI-контейнеру; `WithIdleWaitStrategy(instance)` нужен только чтобы передать аргументы конструктора встроенному типу. Если не вызывать ни один из них, DI-значение по умолчанию — `ExponentialIdleWaitStrategy.Shared`, и он неактивен, пока группа не включит backoff.

## Настройки потребителя

`OutboxConsumerSettings` — неизменяемый `record`; `OutboxConsumerManager` хранит и подменяет целые снимки, поэтому настройка не может измениться посреди доставки.

| Настройка | По умолчанию | Билдер | Примечания |
|---|---|---|---|
| `ConsumerGroupId` | — | `WithConsumerGroupId` | Обязателен; также служит ключом DI для потребителя |
| `AsSingleton` | `true` | `AddDelivery` / `AddDeliveryScoped` | Один экземпляр на ключ в DI-контейнере или отдельная область DI на батч |
| `Interval` | 1 мин | `WithInterval` | Периодичность задачи |
| `InitialDelay` | 10 с | `WithInitialDelay` / `StartImmediately` | Задержка перед первым запуском после старта |
| `ConcurrencyLimit` | 1 | `WithConcurrencyLimit` | Параллелизм расписания на уровне группы |
| `MaxConcurrency` | 48 | `WithMaxConcurrency` | Потолок запланированного параллелизма группы |
| `MaxBatchSize` | 128 | `WithMaxBatchSize` | Верхняя граница для `IDeliveryBatcher` |
| `MaxProcessingIterations` | 10 | `WithMaxProcessingIterations` / `WithSingleIteration` / `WithUnlimitedIterations` | `-1` — жадно, пока очередь не опустеет |
| `IterationDelay` | ноль | `WithIterationDelay` | Вместе с нулём и `-1` цикл превращается в горячий слив |
| `LockDuration` | 10 с | `WithLockDuration` / `WithNoLockDuration` | Должен быть `> 0` |
| `LockRenewal` | 3 с | `WithLockRenewal` | Должно выполняться `0 < LockRenewal < LockDuration` |
| `LookbackInterval` | 7 дней | `WithLookbackInterval` | Нижняя граница окна выборки |
| `MaxDeliveryAttempts` | 3 | `WithMaxDeliveryAttempts` | Исчерпание превращает `Warn` в 508 |
| `BatchingWindow` | 3 с | `WithBatchingWindow` / `WithNoBatchingWindow` | `ToDate = now - BatchingWindow` — компромисс между задержкой и батчингом |
| `PerTenantTimeout` | ноль | `WithPerTenantTimeout` | Ноль = без таймаута |
| `PerTenantMaxDegreeOfParallelism` | 1 | `WithPerTenantMaxDegreeOfParallelism` / `WithTenantSequentialProcessing` / `WithTenantMaxParallelism` | `1` — последовательно, `-1` — по ядрам; `0` отклоняется |
| `Paused` | `false` | `Paused` / `Resumed` | Проверяется на каждой итерации цикла |
| `IdleMaxInterval` | ноль (выключено) | `WithIdleBackoff(max)` / `WithFixedInterval` | Верхняя граница backoff-а пустой очереди; при установке должен быть `>= Interval` |

При первом разрешении `IOutboxConsumerManager` менеджер применяет настройки по умолчанию, затем настройки провайдера и секции группы. После этого `configure` вызывается один раз на группу с корневым `IServiceProvider`. Для чтения результата используйте `GetSettings` после построения контейнера.

Регистрация определяет `ConsumerGroupId`, `ProviderKey` и `AsSingleton`. Попытка изменить их через `Apply` вызывает `InvalidOperationException`. Если для одной группы одного провайдера указать и `AddDelivery`, и `AddDeliveryScoped`, менеджер сообщит об ошибке при первом разрешении. `Unregister` удаляет настройки и сохраняет время жизни, заданное в DI. Для провайдера по умолчанию доступен старый строковый ключ группы. Для потребителей с `Dispose` или `DisposeAsync` он возвращает обёртку, которая передаёт вызовы исходному потребителю. Время жизни экземпляра контролирует регистрация с составным ключом.

### Инварианты блокировки

```csharp
LockDuration  > TimeSpan.Zero
LockRenewal   > TimeSpan.Zero  &&  LockRenewal < LockDuration
```

Оба проверяются в `OutboxConsumerSettings.Validate()`, который вызывается в `TryRegister` и при каждом `Apply`. Нулевой `LockDuration` оставил бы задачу в `Processing` навсегда после падения воркера; нулевой `LockRenewal` приводит к исключению внутри `PeriodicTimer`. `WithNoLockDuration()` выставляет TTL 50 мс (`OutboxConsumerSettingsBuilder.NoLockDuration`) — фактически без блокировки, ценой возможной повторной доставки.

## Управление во время выполнения

`IOutboxConsumerManager` — реестр, из которого читает задача доставки, и одновременно ручка операционного управления:

| Член | Поведение |
|---|---|
| `TryRegister` | Проверяет настройки, добавляет их, если группа неизвестна, возвращает `false`, если группа уже есть. Подписчиков уведомляет **вне** лока |
| `Apply` | Выполняет преобразование под локом, проверяет результат, сохраняет новый снимок. Бросает, если группа не зарегистрирована |
| `Get` / `IsRegistered` / `IsPaused` | Чтение под локом |
| `Pause` / `Resume` | `Apply(group, s => s with { Paused = ... })` — вступает в силу на следующей итерации цикла |
| `Unregister` | Удаляет настройки и подписчиков |
| `GetAllConsumerGroupIds` | Возвращает **копию**, а не живое представление — лок отпускается до того, как вызывающий перечислит коллекцию, поэтому выдача живого набора ключей открыла бы конкурентные мутации и привела бы к исключению |
| `Subscribe` | Возвращает дескриптор `IDisposable`; исключения подписчиков проглатываются и пишутся в `Debug`, чтобы один плохой подписчик не сломал доставку |

Поскольку настройки подменяются атомарно, изменение во время работы видно на следующей итерации и никогда посреди батча.

## DI-развёртывание

`Setup.AddOutboxDelivery` регистрирует через `TryAdd*` — любой из этих элементов можно переопределить до вызова:

```
FilterFactory (singleton)
IOutboxContextFactory      → OutboxContextFactory
IDeliveryBatcher           → DeliveryBatcher
IDeliveryProcessor         → DeliveryProcessor
IDeliveryCourier           → DeliveryCourier
IDeliveryTenant            → DeliveryTenant
IDeliveryLifetimeInvoker   → DeliveryLifetimeInvoker
IDeliverySnapshot          → DeliverySnapshot
IOutboxConsumerManager     → OutboxConsumerManager
IEmptyQueueWaitStrategy    → ExponentialIdleWaitStrategy
IOutboxIdleStateRegistry   → OutboxIdleStateRegistry
```

Дополнительно вызываются `AddOutboxPartitional()` (поддержка тенантов) и `AddMessagesMetadata()`, затем выполняется ваш колбэк `IDeliveryBuilder`.
