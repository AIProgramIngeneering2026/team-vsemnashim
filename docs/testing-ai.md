# Что предложил ИИ

Модель прочитала код и тесты на базе `c027580`. Входные файлы — [Job](../src/FairfaxStat.Core/Jobs/Job.cs), [Dispatcher](../src/FairfaxStat.Core/Execution/Dispatcher.cs), [ToolRegistry](../src/FairfaxStat.Core/Execution/ToolRegistry.cs), [FetchMatchMetadataTool](../src/FairfaxStat.Core/MatchAnalysis/Metadata/FetchMatchMetadataTool.cs) и [модульные тесты](../tests/FairfaxStat.Core.Tests).

## Промпт

> Прочитай в командном коммите c027580 исходники Job, Dispatcher, ToolRegistry и FetchMatchMetadataTool и соответствующие тесты FairfaxStat.Core.Tests. Уже проверены успешное выполнение, повторный Start, запоздалая публикация после recovery, три исчерпанные попытки, одиночная ошибка Tool, неверные входные данные, Retry-After 4/120/121 с и отказ Complete ровно на дедлайне. Найди до четырёх конкретных пропущенных граничных случаев по повторам, гонкам, времени и отказам внешнего источника. Для каждого укажи вход, наблюдаемый результат и чем он отличается от существующего теста. Отметь, если поведение уже проверено.

## Решения по находкам

| Предложение модели | Что проверяет добавленный тест |
|---|---|
| Завершить Job за тик до дедлайна и ровно на границе. Раньше отдельно проверяли только отказ на границе. | `test_complete_at_deadline_boundary_only_publishes_before_deadline` проверяет содержимое опубликованного отчёта при −1 тике и `INVALID_JOB_TRANSITION` при 0. |
| Повторить публикацию старым токеном между Recover и следующим Start. Ранее старый токен проверяли уже после нового Start. | `test_complete_after_recovery_rejects_previous_owner_before_next_start` проверяет `STALE_ATTEMPT` и отсутствие артефактов в обоих состояниях, RetryWait и Queued. |
| Передать дробный Retry-After рядом с нижней задержкой и верхним пределом. | `test_reject_with_fractional_retry_after_rounds_up_or_exhausts_limit` проверяет, что 5 секунд + 1 тик дают задержку 6 секунд, а 120 секунд + 1 тик завершают Job с `SOURCE_RATE_LIMITED`. |
| Вернуть ошибку ограничения частоты из источника и проверить её передачу через Tool. | `test_fetch_when_source_is_rate_limited_preserves_retry_and_reads_once` проверяет код, Retryable, RetryAt и единственный вызов с исходными ID и токеном отмены. |

Первые три проверки находятся в [JobRecoveryTests](../tests/FairfaxStat.Core.Tests/Jobs/JobRecoveryTests.cs), четвёртая — в [FetchMatchMetadataTests](../tests/FairfaxStat.Core.Tests/MatchAnalysis/FetchMatchMetadataTests.cs).
