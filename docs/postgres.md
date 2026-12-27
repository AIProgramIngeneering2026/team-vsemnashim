# PostgreSQL и доступность

API и worker выбирают одно хранилище при старте. Если задана `ConnectionStrings__Jobs`, приложение подключается к PostgreSQL через Npgsql. При сбое оно не переключается на SQLite. Без этой переменной локальный запуск использует SQLite по пути `Fairfax__DatabasePath`. Для новой установки с PostgreSQL создайте пустую БД. У пользователя должны быть права на миграции в целевой схеме.

При запуске API применяет [миграции PostgreSQL](../src/FairfaxStat.Storage/Migrations/Postgres). У SQLite своя история миграций. Обе СУБД работают через [EfJobStore](../src/FairfaxStat.Storage/EfJobStore.cs). Сервис рассчитан на одного активного worker. Перед проверкой ключа, лимита очереди и прав на смену состояния транзакция в PostgreSQL берёт блокировку `SHARE ROW EXCLUSIVE` на jobs. Она сериализует записи и допускает чтение. Внешний HTTP выполняется за пределами транзакции.

## Проверки состояния

| Запрос без авторизации | Условия для 200 | При недоступной БД |
|---|---|---|
| `GET /health/live` | Kestrel обслуживает запросы | 200, `ok` |
| `GET /health/ready` | Выполнены запросы к jobs и submissions, даже если обе таблицы пусты | 503, `unavailable` |

У readiness общий срок ожидания 3 с. Каждое обращение проверяет БД заново. Проба не создаёт Job, не гарантирует право записи и не проверяет Deadlock API. При первоначальном запуске БД нужна для применения миграций до открытия порта.

Только на тестовом стенде Compose выполните `pwsh ./scripts/check-health.ps1`. [Скрипт](../scripts/check-health.ps1) опрашивает обе пробы, останавливает `db`, повторяет запросы, запускает `db` и ждёт восстановления. На каждом этапе сравнивает ID, время запуска и число перезапусков контейнера `api`. Вручную из корня проекта это можно проверить так.

```powershell
function Show-FairfaxHealth {
    docker inspect --format '{{.Id}} {{.State.StartedAt}} {{.RestartCount}}' (docker compose ps -q api)
    foreach ($probe in 'live', 'ready') {
        (Invoke-WebRequest "http://127.0.0.1:5080/health/$probe" -SkipHttpErrorCheck).StatusCode
    }
}
Show-FairfaxHealth
try {
    docker compose stop db
    Show-FairfaxHealth
} finally {
    docker compose start db
}
# После запуска PostgreSQL повторите до получения двух ответов 200.
Show-FairfaxHealth
```

## Проверка переноса без личных данных

Нужны Docker с Linux-контейнерами, PowerShell 7 и .NET SDK 10.

```powershell
pwsh ./scripts/test-postgres.ps1
```

[Скрипт](../scripts/test-postgres.ps1) запускает отдельную PostgreSQL 16 на свободном порту loopback и останавливает контейнер в конце. [Тест](../tests/FairfaxStat.Service.Tests/DatabaseTests.cs) создаёт через POST тестовую Job в SQLite с локальным ответом источника, дожидается отчёта, останавливает API и вызывает [SqliteImport.Run](../src/FairfaxStat.Storage/SqliteImport.cs). После запуска API с PostgreSQL тест ожидает тот же статус, тот же отчёт и прежний ID при повторе. Другой владелец получает 404. Шесть одновременных POST с новым общим ключом создают одну Job. Тест также проверяет отказ при повторном импорте в занятую БД.

## Перенос существующего файла

Остановите запись в исходную SQLite и в целевую PostgreSQL, сохраните резервную копию. Нужна пустая целевая БД. Укажите её строку подключения через окружение процесса. Исходник открывается только для чтения. Миграции SQLite выполняются на копии в памяти, поэтому для большого файла понадобится запас RAM. Импорт в одной транзакции сохраняет порядок, ID, состояния, ключи, снимки, отчёты, предложения и решения операторов. При ошибке данные откатываются, схема может уже существовать.

Обе миграции П8 добавляют пустую таблицу `proposals`. Завершённые Job не меняются. [Хранилище](../src/FairfaxStat.Storage/ProposalStore.cs) записывает совет через `INSERT … ON CONFLICT DO NOTHING` по уникальной паре `(job_id, attempt)`. Обе стороны гонки читают сохранённую строку. Обновление решения возможно только по ID предложения для той же попытки, пока `choice IS NULL`. Повтор сверяет выбор и точный текст комментария с сохранёнными, время остаётся исходным. Отдельная транзакция на весь вызов Tool не нужна.

```powershell
dotnet run --project src/FairfaxStat.Service -- --import-sqlite ./old.sqlite
dotnet run --project src/FairfaxStat.Service -- --urls http://127.0.0.1:5080
```

В Compose с уже запущенной `db` вместо локальной команды используйте следующие шаги. Монтируйте согласованную резервную копию, которой не нужны отдельные файлы WAL. Каталог `/tmp` позволяет SQLite создать вспомогательные файлы.

```powershell
docker compose stop api
docker compose run --rm --no-deps -v "${PWD}/old.sqlite:/tmp/old.sqlite:ro" api --import-sqlite /tmp/old.sqlite
# После успешного импорта
docker compose start api
```

В сеансе PowerShell с сохранёнными при создании Job переменными из [README](../README.md) сделайте запросы с исходным секретом. Для завершённой успешно Job оба GET возвращают 200. Повтор POST с тем же ключом должен вернуть прежний ID и код 200.

```powershell
Invoke-RestMethod "$api/jobs/$($job.job_id)" -Headers $headers
Invoke-RestMethod "$api/jobs/$($job.job_id)/result" -Headers $headers
Invoke-WebRequest "$api/jobs" -Headers $headers -Method Post -ContentType application/json -Body $body
```
