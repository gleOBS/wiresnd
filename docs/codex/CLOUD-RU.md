# WireSnd · продолжение в облаке

> **Обновление.** Последняя проверенная версия кода — `3e40e78`, [отчёт этапа](../audit/STAGE-3-RU.md). Задание ниже описывает прошлую передачу и выполнено.

Открыть [gleOBS/wiresnd, ветка codex/quality-and-ui](https://github.com/gleOBS/wiresnd/tree/codex/quality-and-ui) в облачной среде с доступом к GitHub. Рабочая версия кода на момент передачи — `1edacd56a2d0db2819b0af0da7dbbfb1eec82964`. Сверить с вершиной [PR №1](https://github.com/gleOBS/wiresnd/pull/1), включая более поздние документы и исправления. Локальные каталоги, результаты из out и данные с домашнего ПК для продолжения не нужны.

## Готовое задание для облачной сессии

> Продолжи WireSnd из текущей вершины codex/quality-and-ui в существующем PR №1 с базой feature/home-cinema. Сначала прочитай AGENTS.md, docs/codex/CLOUD-RU.md, docs/audit/ANALYZERS-RU.md и docs/codex/CHECKLIST-RU.md. Затем сверяйся с NEXT-RU.md, PROMPT.md и историческим HANDOFF-RU.md. Задания из исходной передачи уже выполнялись. Работай из корня облачной копии этого репозитория. Путь Windows в старом промпте относился к локальной сессии. Проверь статус, индекс, SHA, ветку, адрес назначения и права на отправку в существующий PR. Не меняй другие ветки или настройки. Если доступ только для чтения, сохрани проверяемый патч и укажи ограничение. Не создавай новый PR, не сливай, не переписывай историю, не выпускай релиз.
>
> Сначала сверь Windows CI именно на последнем SHA. При сбое локализуй его и сохрани исходный результат. При повторе нехватки UDP-буферов исследуй владение сокетами в тестах и число одновременно живущих сетевых узлов. Не ослабляй тесты и не увеличивай повторы без измерений. Затем проверь оставшиеся риски по отчёту. Сохрани профиль v1, полные имена тестов, запрет доступа телефонов и ограничения на изменения синхронизации. Не подавляй предупреждения. Без новых наблюдений не объявляй исчезновение мерцания подтверждённым.
>
> Не запускай WireSnd или Probe, не трогай реальные устройства, микрофон, громкость, личные настройки и данные пользователя. Только имитации и локальные тесты. На Linux нет проверки WinForms и WASAPI. Для каждого шага — Release с предупреждениями как ошибками, целевые тесты с проверкой фактических чисел, просмотр diff и индекса, отдельный английский коммит и немедленный обычный push в codex/quality-and-ui с проверкой удалённого SHA. Не включай секреты, TRX, журналы и пользовательские данные. Отчёт кратко по-русски.

## Проверки в облаке

Нужен .NET SDK 10. Локальное сравнение анализаторов делалось на 10.0.403. На другом SDK возможны отличия. Команды ниже подходят для Bash из корня проекта. В PowerShell используй [чек-лист](CHECKLIST-RU.md) с фактическим корнем облачной копии.

```bash
set -e
git status --short --branch
git diff --cached --stat
git rev-parse HEAD
git log -5 --oneline
mkdir -p out/test-temp
export TMPDIR="$PWD/out/test-temp" TEMP="$PWD/out/test-temp" TMP="$PWD/out/test-temp"
dotnet --version
dotnet build WireSnd.slnx -c Release -warnaserror
dotnet build WireSnd.slnx -c Release --no-incremental --no-restore -p:EnableNETAnalyzers=true -p:AnalysisLevel=latest-recommended -v:q > out/cloud-analysis.txt
tail -n 6 out/cloud-analysis.txt
dotnet build WireSnd.slnx -c Release --no-incremental -warnaserror
dotnet test tests/WireSnd.Tests -c Release --no-build --results-directory out/cloud-tests --logger "trx;LogFileName=results.trx"
```

Контрольные цифры для кода `1edacd5` и причины оставшихся предупреждений см. в [отчёте](../audit/ANALYZERS-RU.md). Для публикации на исходном ПК использовалось имя удалённого репозитория `github`. В облаке сначала сверь доступный репозиторий с `gleOBS/wiresnd` и нужной веткой. Итог последней проверки см. на [вкладке проверок PR](https://github.com/gleOBS/wiresnd/pull/1/checks).
