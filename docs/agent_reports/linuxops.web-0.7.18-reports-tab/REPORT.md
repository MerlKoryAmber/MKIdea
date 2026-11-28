# LinuxOps Web 0.7.18 — вкладка Reports

**Когда:** 2026-11-28 ~21:20 МСК  
**Ветка:** `feature/linuxops-web` (не коммитил)  
**Задача:** `docs/linuxops.web/TASK-cursor-reports-tab.md`

## Файлы

| Файл | Что сделано |
|------|-------------|
| `Components/ReportsTab.razor` | **новый** — форма на странице + предпросмотр + скачивание |
| `Components/Shell.razor` | вкладка `Reports` после History; рендер `ReportsTab`; видимость по правам |
| `Components/FleetTab.razor` | убрана кнопка «Отчёт» и `OpenReport` |
| `Components/DialogHost.razor` | убраны `case "report"` и `"report"` из `wide` |
| `Services/UiDialogs.cs` | убран `"report"` из `TabForms` |
| `Services/FleetReport.cs` | в `Build` добавлен `can` — разделы без права отбрасываются |
| `Components/ReportDialog.razor` | **удалён** |
| `wwwroot/app.css` | стили `.reports` / iframe; столбик при ≤1024 |
| `docs/agent_reports/linuxops.web-0.7.18-reports-tab/shots/` | снимки локального UI |

Не трогал: csproj/версии, CURRENT/SKELETON/руководства, `SessionSearch.razor`, `RecordingSearch.cs`.

## Видимость вкладки и галок

**Вкладка `Reports`** в `VisibleTabs` отдельно от общего `HostsView`:

- видна, если есть хотя бы одно: `FleetView` | `HostsView` | `AuditView`;
- остальные вкладки — как раньше: сначала `HostsView`, затем свои условия (`inventory` → `HostsEdit`, `fleet` → `FleetView`, …).

Переход из адреса / `sessionStorage` (`lo.tab`) — через тот же `VisibleTabs.Any(...)`. `KeepAlive` для Reports нет.

**Галки разделов** (только при праве; без права разметки нет):

| Раздел | Право |
|--------|--------|
| Хосты и уязвимости | `FleetView` |
| Запуски | `HostsView` |
| Сеансы | `AuditView` |

На сервере то же в `FleetReport.Build(..., can, ...)`: флаги `Hosts`/`Runs`/`Sessions` сбрасываются, если `can` не подтверждает право. Хосты в разделах по-прежнему фильтруются через `canOn`.

## Предпросмотр

iframe с атрибутом `sandbox` (без `allow-scripts`) и `srcdoc` = тот же HTML, что `FleetReport.ToHtml` / скачивание HTML.

Почему так: отчёт — статичный HTML без скриптов; `srcdoc` не требует отдельного URL и раздачи с CSP. Светлый документ в iframe на тёмной/светлой теме оболочки — нормально (стили отчёта зашиты в `ToHtml`).

**Аудит:** строка «отчёт: сформирован» только при «Скачать HTML/CSV». «Показать» в аудит не пишется (предпросмотр — чтение уже доступных данных).

## Проверка

- `dotnet build` `src/LinuxOps.Web` и `src/LinuxOps` — без ошибок; у Web — прежнее предупреждение CA1416 в `RecordingsKeeper` (не новое).
- Локально: `dotnet run` → `http://127.0.0.1:5080`, lab `admin`/`admin`.
- Снимки: `shots/01`…`07` — вкладка Reports, предпросмотр, узкая ширина (~1000), Vulnerabilities без «Отчёт», светлая тема оболочки.
- Роли auditor/viewer глазами не гонял — только админ; матрица прав — по коду.

## Что поправить в документах (после приёмки)

1. **Руководство пользователя** — раздел «Отчёт» сейчас внутри Vulnerabilities; перенести во вкладку **Reports** (параметры на странице, «Показать» / скачивание).
2. Снимок `docs/linuxops.web/guide/img/u42-report.jpg` — переснять с вкладки Reports.
3. **SKELETON.md** — вместо окна `ReportDialog` / кнопки в `FleetTab` указать `ReportsTab` + `FleetReport`.
4. **CURRENT.md** — кратко: отчёт вынесен на вкладку Reports (когда закроют задачу).
