# Сравнение способов обслуживания партиций

## Общий реестр на схему

Повторный запуск на той же конфигурации с независимым набором разделов. Команда и описание стенда приведены ниже. На каждый размер три повтора. Время в мс, медиана и диапазон. Восстановление общего реестра после прямой генерации тестовых таблиц и ANALYZE находятся вне измерения. В столбце «Обход» прямой count по размеченным листьям через pg_inherits. «Поиск» включает получение метаданных через GetPartsToDateAsync. Оба пути находили ровно один лист. План и удаление вызваны через IPartitionManager. Последний столбец включает индексы служебной таблицы.

| Листья | Обход | Поиск | Обход / поиск | План | Удаление | Повторная миграция | Байты реестра |
|---:|---|---|---:|---|---|---|---:|
| 100 | 37.892 (28.247–42.428) | 5.340 (2.665–49.036) | 7.1× | 33.658 (13.783–477.665) | 35.144 (17.749–43.490) | 20.863 (8.443–136.127) | 98304 |
| 1000 | 101.361 (97.889–111.259) | 7.903 (5.926–14.960) | 12.8× | 13.866 (8.672–17.780) | 21.435 (16.596–24.879) | 10.190 (8.214–13.399) | 401408 |
| 10000 | 919.514 (895.044–940.565) | 2.665 (2.223–3.561) | 345.0× | 7.373 (6.974–11.449) | 9.657 (8.652–16.367) | 5.080 (4.476–11.649) | 3473408 |
| 50000 | 5667.978 (3128.606–6618.331) | 2.422 (1.741–5.843) | 2340.2× | 12.594 (5.465–327.095) | 11.242 (7.061–201.995) | 9.890 (4.884–101.490) | 19431424 |
| 100000 | 4016.555 (4009.776–4088.303) | 3.282 (2.350–5.118) | 1223.8× | 8.317 (7.702–10.513) | 9.459 (8.482–9.518) | 5.409 (4.367–6.097) | 38944768 |

В каждом прогоне зарегистрирована одна SQL-команда на холодный Ensure и десять на десять адресных промахов. Серия из 10 000 прогретых вызовов не выполняла SQL. Ниже время вызова на пустом кэше и после прогрева. Выделения измерены по процессу, поэтому могут включать фоновую активность.

| Листья | Холодный, мс | Промах, мс | Прогретый, мкс | Выделено на холодном, байты |
|---:|---|---|---|---:|
| 100 | 9.284 (7.295–20.855) | 8.143 (6.055–9.248) | 4.819 (4.104–5.134) | 68000 |
| 1000 | 5.860 (4.606–13.191) | 7.388 (6.393–16.895) | 3.133 (1.936–3.537) | 67736 |
| 10000 | 3.815 (3.136–5.732) | 3.774 (3.629–4.394) | 2.235 (1.627–2.996) | 67552 |
| 50000 | 6.700 (2.151–7.720) | 2.855 (2.211–8.804) | 1.358 (0.702–7.220) | 68248 |
| 100000 | 4.116 (3.110–4.907) | 2.881 (2.692–3.979) | 1.533 (0.819–2.406) | 68584 |

~~~text
Server 15.19 shared_buffers=134217728 locks=64
COMPARE 100 0 coldCommands=1 warmCommands=0 miss10=10 coldAlloc=81416 oldPlan=4.664 oldClean=9.098 oldMigration=5.951
SCALE 100 0 cold=20.8549 miss=9.2484 warm=0.004104 oldCold=22.5714 oldMiss=0.8161 alloc=70960 migration=136.127 legacyFind=2.503 scan=37.892 find=49.036 plan=477.665 clean=43.490 legacyBytes=65536 sharedBytes=98304
COMPARE 100 1 coldCommands=1 warmCommands=0 miss10=10 coldAlloc=68000 oldPlan=1.423 oldClean=2.371 oldMigration=9.722
SCALE 100 1 cold=7.2952 miss=8.1426 warm=0.004819 oldCold=3.5723 oldMiss=0.0989 alloc=66736 migration=20.863 legacyFind=0.789 scan=42.428 find=5.340 plan=33.658 clean=35.144 legacyBytes=65536 sharedBytes=98304
COMPARE 100 2 coldCommands=1 warmCommands=0 miss10=10 coldAlloc=67848 oldPlan=2.885 oldClean=3.941 oldMigration=2.610
SCALE 100 2 cold=9.2839 miss=6.0548 warm=0.005134 oldCold=3.5842 oldMiss=0.0051 alloc=67256 migration=8.443 legacyFind=2.909 scan=28.247 find=2.665 plan=13.783 clean=17.749 legacyBytes=65536 sharedBytes=98304
COMPARE 1000 0 coldCommands=1 warmCommands=0 miss10=10 coldAlloc=65768 oldPlan=7.156 oldClean=6.274 oldMigration=5.167
SCALE 1000 0 cold=13.1915 miss=16.8946 warm=0.003537 oldCold=25.9368 oldMiss=0.0106 alloc=643552 migration=13.399 legacyFind=4.248 scan=101.361 find=5.926 plan=17.780 clean=24.879 legacyBytes=237568 sharedBytes=401408
COMPARE 1000 1 coldCommands=1 warmCommands=0 miss10=10 coldAlloc=67752 oldPlan=8.237 oldClean=5.397 oldMigration=2.753
SCALE 1000 1 cold=4.6064 miss=6.3931 warm=0.001936 oldCold=5.7875 oldMiss=0.0109 alloc=555456 migration=8.214 legacyFind=12.350 scan=97.889 find=14.960 plan=8.672 clean=21.435 legacyBytes=237568 sharedBytes=401408
COMPARE 1000 2 coldCommands=1 warmCommands=0 miss10=10 coldAlloc=67736 oldPlan=7.564 oldClean=17.647 oldMigration=2.162
SCALE 1000 2 cold=5.8604 miss=7.3882 warm=0.003133 oldCold=4.5968 oldMiss=0.0057 alloc=555456 migration=10.190 legacyFind=7.772 scan=111.259 find=7.903 plan=13.866 clean=16.596 legacyBytes=237568 sharedBytes=401408
COMPARE 10000 0 coldCommands=1 warmCommands=0 miss10=10 coldAlloc=66248 oldPlan=5.859 oldClean=8.323 oldMigration=2.467
SCALE 10000 0 cold=5.7319 miss=4.3942 warm=0.001627 oldCold=43.0191 oldMiss=0.0182 alloc=5637280 migration=11.649 legacyFind=3.252 scan=895.044 find=2.665 plan=7.373 clean=16.367 legacyBytes=2154496 sharedBytes=3473408
COMPARE 10000 1 coldCommands=1 warmCommands=0 miss10=10 coldAlloc=67560 oldPlan=5.188 oldClean=4.088 oldMigration=1.036
SCALE 10000 1 cold=3.1363 miss=3.7737 warm=0.002235 oldCold=35.1213 oldMiss=0.0086 alloc=5627376 migration=5.080 legacyFind=5.261 scan=940.565 find=3.561 plan=11.449 clean=8.652 legacyBytes=2154496 sharedBytes=3473408
COMPARE 10000 2 coldCommands=1 warmCommands=0 miss10=10 coldAlloc=67552 oldPlan=2.348 oldClean=2.931 oldMigration=1.086
SCALE 10000 2 cold=3.8146 miss=3.6288 warm=0.002996 oldCold=30.6997 oldMiss=0.0047 alloc=5625584 migration=4.476 legacyFind=2.768 scan=919.514 find=2.223 plan=6.974 clean=9.657 legacyBytes=2154496 sharedBytes=3473408
COMPARE 50000 0 coldCommands=1 warmCommands=0 miss10=10 coldAlloc=66920 oldPlan=122.986 oldClean=127.411 oldMigration=148.152
SCALE 50000 0 cold=6.7004 miss=2.8550 warm=0.000702 oldCold=232.6636 oldMiss=0.0423 alloc=28176248 migration=101.490 legacyFind=241.346 scan=6618.331 find=2.422 plan=327.095 clean=201.995 legacyBytes=10846208 sharedBytes=19431424
COMPARE 50000 1 coldCommands=1 warmCommands=0 miss10=10 coldAlloc=69912 oldPlan=49.044 oldClean=53.824 oldMigration=0.847
SCALE 50000 1 cold=7.7202 miss=8.8044 warm=0.007220 oldCold=253.7789 oldMiss=0.0306 alloc=28172064 migration=4.884 legacyFind=43.986 scan=5667.978 find=1.741 plan=5.465 clean=7.061 legacyBytes=10846208 sharedBytes=19431424
COMPARE 50000 2 coldCommands=1 warmCommands=0 miss10=10 coldAlloc=68248 oldPlan=12.407 oldClean=11.543 oldMigration=1.361
SCALE 50000 2 cold=2.1509 miss=2.2111 warm=0.001358 oldCold=448.2488 oldMiss=0.1085 alloc=28175928 migration=9.890 legacyFind=12.074 scan=3128.606 find=5.843 plan=12.594 clean=11.242 legacyBytes=10846208 sharedBytes=19431424
COMPARE 100000 0 coldCommands=1 warmCommands=0 miss10=10 coldAlloc=67256 oldPlan=15.578 oldClean=23.462 oldMigration=1.772
SCALE 100000 0 cold=4.9072 miss=2.6918 warm=0.000819 oldCold=390.8633 oldMiss=0.0681 alloc=56427528 migration=5.409 legacyFind=16.563 scan=4016.555 find=5.118 plan=10.513 clean=9.459 legacyBytes=21684224 sharedBytes=38944768
COMPARE 100000 1 coldCommands=1 warmCommands=0 miss10=10 coldAlloc=99120 oldPlan=24.561 oldClean=17.289 oldMigration=1.026
SCALE 100000 1 cold=4.1160 miss=3.9788 warm=0.002406 oldCold=393.8564 oldMiss=0.0509 alloc=56422264 migration=4.367 legacyFind=15.537 scan=4088.303 find=2.350 plan=7.702 clean=8.482 legacyBytes=21684224 sharedBytes=38944768
COMPARE 100000 2 coldCommands=1 warmCommands=0 miss10=10 coldAlloc=68584 oldPlan=21.690 oldClean=15.439 oldMigration=0.885
SCALE 100000 2 cold=3.1099 miss=2.8809 warm=0.001533 oldCold=431.3421 oldMiss=0.0771 alloc=56427552 migration=6.097 legacyFind=24.749 scan=4009.776 find=3.282 plan=8.317 clean=9.518 legacyBytes=21684224 sharedBytes=38944768
~~~

## Контроль до возврата реестра

Ниже приведён первый прогон, где все кандидаты выбирались из дерева PostgreSQL. В актуальном тесте сохранён прямой замер обхода дерева (scan), методы обслуживания теперь используют общий реестр.

Изолированный Testcontainers, PostgreSQL 15.19, shared_buffers 128 МиБ, max_locks_per_transaction 64. Linux x86-64, 15,48 ГиБ памяти на общем хосте. Схема LIST(tenant) → RANGE(ts bigint), 100 дневных листьев в каждой ветке. Данные не вставлялись. DDL выполнялся порциями до 100 листьев. В каждом измерении очистки добавлялся один просроченный раздел. На каждом размере три повтора. Время в миллисекундах, медиана и диапазон. Результаты относятся к этому стенду.

~~~bash
DOTNET_PROCESSOR_COUNT=2 dotnet run --no-restore --project src/Tests/Sa.Partitional.PostgreSqlTests -f net10.0 -- -method '*CatalogScaleTests.Compare' -explicit only -showLiveOutput
~~~

## Ensure

Холодный старт означает пустой локальный кэш разделов, PostgreSQL и пул соединений остаются запущенными. Контроль воспроизводит вычитку прежнего реестра в снимок и поиск в нём на тех же листьях. Промах по уже существующему листу — среднее 10 вызовов, тёплый путь — среднее 10 000 вызовов. Число команд измерено через ActivitySource Npgsql. Тёплое время в микросекундах. Выделения в байтах по GC.GetTotalAllocatedBytes включают процесс тестов, это не RSS и не размер удерживаемой памяти. Сравнение со старым подходом использует модель в тестовом коде, без запуска бинарника прежнего релиза.

| Листья / ветки | Снимок | Каталог | Δ холодного | Промах | Тёплый мкс | Выделено снимок / каталог | SQL холодный / промах / тёплый |
|---|---|---|---:|---|---|---|---|
| 100 / 1 | 7.531 (1.252–45.573) | 9.224 (3.320–10.049) | +22.5% | 13.766 (3.224–16.391) | 3.044 (2.979–7.210) | 67256 / 75944 | 1 / 1 / 0 |
| 1000 / 10 | 4.258 (2.783–9.133) | 4.861 (4.043–7.111) | +14.2% | 3.183 (2.696–4.119) | 0.750 (0.686–1.504) | 595552 / 56976 | 1 / 1 / 0 |
| 10000 / 100 | 25.203 (24.827–41.412) | 5.487 (3.020–5.741) | -78.2% | 2.663 (2.628–3.285) | 1.520 (0.967–1.870) | 5626960 / 57360 | 1 / 1 / 0 |
| 50000 / 500 | 278.264 (227.036–532.596) | 3.737 (2.241–4.472) | -98.7% | 2.437 (2.359–3.677) | 0.856 (0.850–3.261) | 28172064 / 57248 | 1 / 1 / 0 |
| 100000 / 1000 | 445.635 (355.983–783.165) | 5.208 (2.714–9.490) | -98.8% | 2.924 (2.628–15.685) | 2.019 (0.682–22.970) | 56427048 / 58120 | 1 / 1 / 0 |

## Обслуживание

Контроль измеряет SQL на имитации прежнего реестра. Повторная миграция одного существующего листа, отбор по времени, проверка кандидата и отдельный транзакционный DROP с удалением записи. Каталоги измерены через реальные MigrateAsync, GetPartsToDateAsync, PlanCleanupAsync и CleanAsync. В стоимость новых методов вошли координация, проверка принадлежности и меток, отчёт и дополнительные обращения к серверу. Это сравнение полных путей с нижней оценкой стоимости прежней реализации. Время поиска и обслуживания не следует переносить на штатный Ensure. При большом числе истёкших листьев последующие страницы могут повторно читать дерево. Проверка всех размеров и статистики не входила в замер.

| Листья | Этап | Контроль, мс | Каталоги, мс | Отношение |
|---|---|---|---|---:|
| 100 | migration | 4.792 (0.866–5.143) | 13.777 (4.630–87.768) | 2.88× |
| 100 | find | 0.840 (0.412–4.258) | 18.741 (10.486–101.423) | 22.31× |
| 100 | plan | 5.516 (0.673–5.723) | 35.282 (17.212–291.658) | 6.40× |
| 100 | clean | 3.628 (1.218–7.549) | 27.211 (21.567–117.276) | 7.50× |
| 1000 | migration | 0.775 (0.606–2.577) | 3.406 (2.870–5.708) | 4.39× |
| 1000 | find | 0.831 (0.503–1.598) | 103.599 (72.527–105.203) | 124.67× |
| 1000 | plan | 1.328 (0.701–1.972) | 144.127 (130.242–228.906) | 108.53× |
| 1000 | clean | 1.713 (1.147–2.304) | 104.003 (73.948–128.446) | 60.71× |
| 10000 | migration | 1.046 (0.651–1.549) | 4.358 (4.252–4.638) | 4.17× |
| 10000 | find | 2.456 (1.637–4.271) | 449.137 (389.405–640.196) | 182.87× |
| 10000 | plan | 3.887 (2.408–7.913) | 627.764 (398.755–634.975) | 161.50× |
| 10000 | clean | 3.296 (2.409–10.778) | 521.651 (452.282–889.406) | 158.27× |
| 50000 | migration | 1.155 (1.096–1.790) | 4.928 (3.114–5.524) | 4.27× |
| 50000 | find | 13.215 (6.129–17.525) | 2959.179 (2710.787–3265.894) | 223.93× |
| 50000 | plan | 13.145 (10.876–19.239) | 2912.766 (2565.818–2970.052) | 221.59× |
| 50000 | clean | 12.706 (8.932–20.821) | 2722.603 (2712.977–2983.790) | 214.28× |
| 100000 | migration | 2.145 (1.622–2.936) | 6.030 (5.767–7.856) | 2.81× |
| 100000 | find | 29.194 (13.858–42.643) | 4951.835 (4371.914–6840.710) | 169.62× |
| 100000 | plan | 24.995 (16.166–50.116) | 5855.767 (4787.723–8452.768) | 234.28× |
| 100000 | clean | 40.389 (28.909–42.929) | 7454.890 (4637.683–8569.467) | 184.58× |

~~~text
Server 15.19 shared_buffers=134217728 locks=64
COMPARE 100 0 coldCommands=1 warmCommands=0 miss10=10 coldAlloc=75944 oldPlan=5.723 oldClean=7.549 oldMigration=5.143
SCALE 100 0 cold=10.0490 miss=13.7656 warm=0.003044 oldCold=45.5731 oldMiss=1.4850 alloc=70880 migration=87.768 legacyFind=4.258 find=101.423 plan=291.658 clean=117.276 legacyBytes=65536
COMPARE 100 1 coldCommands=1 warmCommands=0 miss10=10 coldAlloc=85112 oldPlan=5.516 oldClean=3.628 oldMigration=4.792
SCALE 100 1 cold=9.2238 miss=16.3907 warm=0.007210 oldCold=7.5306 oldMiss=0.0031 alloc=67256 migration=13.777 legacyFind=0.840 find=18.741 plan=35.282 clean=27.211 legacyBytes=65536
COMPARE 100 2 coldCommands=1 warmCommands=0 miss10=10 coldAlloc=56344 oldPlan=0.673 oldClean=1.218 oldMigration=0.866
SCALE 100 2 cold=3.3201 miss=3.2237 warm=0.002979 oldCold=1.2516 oldMiss=0.0024 alloc=67256 migration=4.630 legacyFind=0.412 find=10.486 plan=17.212 clean=21.567 legacyBytes=65536
COMPARE 1000 0 coldCommands=1 warmCommands=0 miss10=10 coldAlloc=55696 oldPlan=1.972 oldClean=2.304 oldMigration=2.577
SCALE 1000 0 cold=7.1111 miss=4.1185 warm=0.001504 oldCold=9.1327 oldMiss=0.0074 alloc=643696 migration=5.708 legacyFind=1.598 find=103.599 plan=228.906 clean=104.003 legacyBytes=237568
COMPARE 1000 1 coldCommands=1 warmCommands=0 miss10=10 coldAlloc=57072 oldPlan=1.328 oldClean=1.713 oldMigration=0.606
SCALE 1000 1 cold=4.8606 miss=3.1828 warm=0.000750 oldCold=2.7833 oldMiss=0.0019 alloc=595552 migration=2.870 legacyFind=0.831 find=105.203 plan=144.127 clean=128.446 legacyBytes=237568
COMPARE 1000 2 coldCommands=1 warmCommands=0 miss10=10 coldAlloc=56976 oldPlan=0.701 oldClean=1.147 oldMigration=0.775
SCALE 1000 2 cold=4.0431 miss=2.6962 warm=0.000686 oldCold=4.2580 oldMiss=0.0030 alloc=555456 migration=3.406 legacyFind=0.503 find=72.527 plan=130.242 clean=73.948 legacyBytes=237568
COMPARE 10000 0 coldCommands=1 warmCommands=0 miss10=10 coldAlloc=55392 oldPlan=7.913 oldClean=10.778 oldMigration=1.549
SCALE 10000 0 cold=5.7412 miss=2.6628 warm=0.000967 oldCold=24.8271 oldMiss=0.0175 alloc=5631152 migration=4.358 legacyFind=4.271 find=640.196 plan=398.755 clean=452.282 legacyBytes=2146304
COMPARE 10000 1 coldCommands=1 warmCommands=0 miss10=10 coldAlloc=58120 oldPlan=2.408 oldClean=2.409 oldMigration=0.651
SCALE 10000 1 cold=3.0201 miss=2.6283 warm=0.001870 oldCold=25.2030 oldMiss=0.0079 alloc=5626960 migration=4.252 legacyFind=1.637 find=389.405 plan=627.764 clean=521.651 legacyBytes=2154496
COMPARE 10000 2 coldCommands=1 warmCommands=0 miss10=10 coldAlloc=57360 oldPlan=3.887 oldClean=3.296 oldMigration=1.046
SCALE 10000 2 cold=5.4865 miss=3.2853 warm=0.001520 oldCold=41.4117 oldMiss=0.0035 alloc=5626520 migration=4.638 legacyFind=2.456 find=449.137 plan=634.975 clean=889.406 legacyBytes=2154496
COMPARE 50000 0 coldCommands=1 warmCommands=0 miss10=10 coldAlloc=56032 oldPlan=13.145 oldClean=8.932 oldMigration=1.155
SCALE 50000 0 cold=3.7372 miss=2.3591 warm=0.000850 oldCold=532.5964 oldMiss=0.0304 alloc=28172064 migration=3.114 legacyFind=6.129 find=2959.179 plan=2565.818 clean=2712.977 legacyBytes=10846208
COMPARE 50000 1 coldCommands=1 warmCommands=0 miss10=10 coldAlloc=57248 oldPlan=19.239 oldClean=20.821 oldMigration=1.790
SCALE 50000 1 cold=4.4720 miss=3.6767 warm=0.003261 oldCold=278.2644 oldMiss=0.0470 alloc=28172064 migration=5.524 legacyFind=17.525 find=3265.894 plan=2912.766 clean=2722.603 legacyBytes=10846208
COMPARE 50000 2 coldCommands=1 warmCommands=0 miss10=10 coldAlloc=58216 oldPlan=10.876 oldClean=12.706 oldMigration=1.096
SCALE 50000 2 cold=2.2414 miss=2.4371 warm=0.000856 oldCold=227.0365 oldMiss=0.0539 alloc=28175560 migration=4.928 legacyFind=13.215 find=2710.787 plan=2970.052 clean=2983.790 legacyBytes=10846208
COMPARE 100000 0 coldCommands=1 warmCommands=0 miss10=10 coldAlloc=56512 oldPlan=16.166 oldClean=40.389 oldMigration=1.622
SCALE 100000 0 cold=5.2081 miss=2.6277 warm=0.000682 oldCold=355.9834 oldMiss=0.0408 alloc=56426128 migration=7.856 legacyFind=13.858 find=4951.835 plan=5855.767 clean=4637.683 legacyBytes=21684224
COMPARE 100000 1 coldCommands=1 warmCommands=0 miss10=10 coldAlloc=58120 oldPlan=24.995 oldClean=28.909 oldMigration=2.936
SCALE 100000 1 cold=2.7142 miss=2.9239 warm=0.002019 oldCold=445.6346 oldMiss=0.1239 alloc=56429520 migration=5.767 legacyFind=29.194 find=4371.914 plan=4787.723 clean=7454.890 legacyBytes=21684224
COMPARE 100000 2 coldCommands=1 warmCommands=0 miss10=10 coldAlloc=59608 oldPlan=50.116 oldClean=42.929 oldMigration=2.145
SCALE 100000 2 cold=9.4898 miss=15.6855 warm=0.022970 oldCold=783.1651 oldMiss=0.0731 alloc=56427048 migration=6.030 legacyFind=42.643 find=6840.710 plan=8452.768 clean=8569.467 legacyBytes=21684224
~~~
