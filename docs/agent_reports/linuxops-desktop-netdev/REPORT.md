# Отчёт: сетевые устройства в настольной LinuxOps + Net* в ядре

**Дата:** 08.12.2026, ~22:40 МСК  
**Исполнитель:** Cursor  
**ТЗ:** `docs/linuxops/TASK-cursor-desktop-network-devices.md`  
**Версии:** настольная **0.3.65**, веб **0.7.37** (ветка `feature/linuxops-web`)  
**Коммит:** не делался (по ТЗ).

## Сделано

### 1. Общий код → `LinuxOps.Core`
- Перенесены в `src/LinuxOps.Core/Services/Net/`: `NetSsh`, `NetFirmware` (+ `NetFirmwareInfo`), `NetConfigNorm`, `NetFirmwareCheck` (только `Run`; `ToFleet` убран — в веб инлайн в `FleetCheck`).
- Пространство имён: `LinuxOps.Services.Net`.
- У `HostConfig`: `NetPrefix`, `IsNetwork`, `NetVendor`, `NetHint` / `NetVendorLabel` / `NetLetter` / `NetColor`, `DistroHintLocked`, поле `EnablePassword`.
- `DistroLabel` учитывает `net-*` для буквы/цвета/подписи.
- Веб: `StoredHost` делегирует сетевые признаки в `HostConfig`; удалены дубликаты `Services/Net/*`; usings и вызовы обновлены.
- `NetConfigStore` (Core) — снимки на диске для настольной (DPAPI CurrentUser, meta.json, retention).

### 2. Настольная 0.3.65
- `HostEditWindow`: тип Linux / Сетевое устройство, производитель, enable (Cisco), проверка → прошивка.
- Исключение сетевых из Files (`Scope=Linux`), пользователей, смены IP, bash-плана (кроме `versions-check`); DistroHint не затирается опросом.
- Actions: «Версии ПО» для сетевых через `NetFirmwareCheck` + CVE.
- `NetConfigWindow`, меню Inventory «Конфигурация…» / «Снять конфиги сейчас»; при удалении — вопрос про снимки.
- ⚙: путь к снимкам и срок хранения (дней, по умолчанию 365).
- Publish: `dist\LinuxOps-0.3.65\LinuxOps.exe` (0.3.65.0).

### 3. Веб 0.7.37
- Bump + `package` + выкладка на стенд после `linuxops-web backup` (`/var/backups/linuxops-web/20261208-222521`).
- Служба: **0.7.37**, Health OK. В DLL ядра есть `LinuxOps.Services.Net` / `NetSsh`.

## Проверка

| Проверка | Итог |
|---|---|
| `dotnet build` Core / Desktop / Web | OK, без новых предупреждений (Desktop 0 Warning) |
| `dotnet test` filter `Net` (unit + live stubs) | **18 Passed** (заглушки на `192.168.0.169:2201–2203`; пароли из `NETSTUB_*` / стенд `netstub.env`, в файлы не писались) |
| Smoke Core: firmware / snap / encrypt / stub-change / diff / F5 / CP | OK (`DISK encrypted`, повтор — без изменений, после `stub-change` — новая версия, DIFF≠0) |
| Desktop exe `dist\LinuxOps-0.3.65` | Запускается (процесс жив ~4 с, затем остановлен) |
| Web на стенде: логин admin, demo-cisco «Проверить подключение» | **Подключено. Cisco IOS XE 17.9.4a** |
| Web: снимок demo-cisco | **Без изменений — новая версия не создана.** (ожидаемо после прежних снимков) |
| Артефакты CDP | `docs/agent_reports/linuxops-desktop-netdev/results-web.json`, `shots/web-demo-cisco.png` |

Заглушки на стенде перед прогоном были `inactive` — подняты `netstub-cisco|f5|checkpoint`.

## Документация
- `docs/linuxops/CURRENT.md` — 0.3.65  
- `docs/linuxops.web/CURRENT.md` — 0.7.37  
- `docs/linuxops/SKELETON.md`, фрагмент `docs/linuxops.web/SKELETON.md`

## Не автоматизировано кликами WPF
Полный клик-путь Inventory → три заглушки → терминал → «Версии ПО» → окно конфигов в WPF не гонялся UI-автоматизацией (нет FlaUI в репо). Логика тех же кнопок покрыта Core-smoke + сборкой UI; exe стартует. Ручной проход по ТЗ — желателен на `dist\LinuxOps-0.3.65`.

## Хвосты
- Нет (кроме ручного WPF-сценария выше).
