# Prompt for the owner's local Claude Code session (Windows PC)

Copy everything inside the block below into the Claude Code session in your WireSnd folder.

```text
Продолжаем WireSnd: в ветке feature/home-cinema облачный агент сделал режим «Домашний кинотеатр» (локальный
многоканальный вывод: Realtek 4 канала → Logitech Z-540 и центр на Samsung TV по HDMI). Он работал на Linux без звука,
поэтому всё, что касается устройств Windows, только собрано и ни разу не запускалось. Твоя задача: вместе со мной
поставить эту версию на мой ПК, проверить на реальном железе и починить найденное.

Не перечитывай весь проект. Прочитай только:
- docs/home-cinema/PROGRESS.md — что сделано
- docs/home-cinema/NEXT-STEPS.md — что осталось и как собрать
- docs/home-cinema/HARDWARE-TESTS.md — чек-лист проверок на железе
- docs/home-cinema/ARCHITECTURE.md — схема пути звука
- docs/home-cinema/SETUP-RU.md — подключение и тест каналов
Остальное открывай только когда нужно для конкретной ошибки.

Шаги:
1. git fetch origin && git checkout feature/home-cinema && git pull. Мои локальные изменения не трогай; если они есть,
   сначала спроси меня.
2. Закрой WireSnd, если он запущен (спроси меня). Собери: dotnet build -c Release. Прогони тесты:
   dotnet test tests\WireSnd.Tests -c Release. Покажи итог одной строкой (два старых теста на тайминг могут падать).
3. Поставь новую версию так же, как я ставил WireSnd раньше: скопируй src\WireSnd.App.WinForms\bin\Release\net48\
   WireSnd.exe и WireSnd.exe.config поверх моих, а старые сначала сохрани рядом в папку backup-<дата>. Запусти
   WireSnd. Скажи мне, куда положил резервную копию.
4. Иди по HARDWARE-TESTS.md по одному пункту. Для каждого: скажи мне в 1–2 строках, что сделать руками и что я
   должен услышать; дождись моего ответа; запиши результат в HARDWARE-TESTS.md. Начни с тихой громкости (−20 дБ).
   Из отчёта «Форматы устройств» запиши в HARDWARE-TESTS.md только каналы, частоту, маску и период, без ID устройств. Логи WireSnd читай сам, не проси меня их пересказывать.
5. Найденные ошибки чини сразу: маленький коммит в feature/home-cinema с понятным сообщением, сборка, тесты,
   переустановка как в шаге 3, повтор проверки. Если что-то не выходит дважды, опиши это в KNOWN-ISSUES.md и иди
   к следующему пункту.
6. В конце обнови PROGRESS.md, TEST-RESULTS.md и LATENCY-REPORT.md реальными цифрами и запушь ветку.

Нельзя без моего отдельного согласия: устанавливать или удалять драйверы, отключать Secure Boot, Memory Integrity
или проверку подписи драйверов, сливать в main, делать релиз, менять историю git (reset --hard, force push),
класть в git мои настройки (%AppData%\WireSnd\homecinema.json) и диагностику с моими устройствами.
Multiroom должен работать как раньше; Домашний кинотеатр и Multiroom не запускаются одновременно.
Пиши мне по-русски, на «вы», коротко.
```
