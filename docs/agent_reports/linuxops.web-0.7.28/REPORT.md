# LinuxOps Web 0.7.28 — отдельные права Actions / History / Reports

**Автор:** Cursor · **Дата:** 01.12.2026, ~14:10 МСК · **Стенд:** 192.168.0.169 · **Коммит:** не делался (по ТЗ)

## Сделано
- Константы `actions.view`, `history.view`, `reports.view`; подписи и Short («Actions», «History», «Reports»); встроенные: Админ — всё; Оператор и Аудитор — все три; «Просмотр» — без.
- `Shell`: вкладки только с правами; default — Actions → Connections → первая доступная → ⚙; сохранённая `lo.tab` только если доступна; `switch`/Go/OpenOn без права не открывают.
- Actions: дерево через `HostTree.Filter` + `CanOn(Actions)`; пустые ветки скрыты; SelectedHosts / RunPlan / Probe требуют Actions.
- History: строки запусков только по хостам с `history.view` (мультихост — отдельные строки; чужие не видны).
- Reports / `FleetReport`: вкладка и охват по `reports.view`; разделы хосты/сеансы — ещё FleetView / AuditView.
- Миграция `GrantActionsHistoryReports` (`perm_tabs_0728=1`): свои роли с RunCheck/RunApply получают три права один раз. `EnsureAuthSchema` — из конструктора `WebStore` (при старте).
- Docs: CURRENT 0.7.28, SKELETON, admin-guide (список прав и встроенные роли). Версия csproj 0.7.28.

## До выкладки (роли на стенде)
| Роль | Права до |
|---|---|
| Linux-оператор отдела | hosts.view, fleet.view, run.check |
| GRP-LOWEB-Host188 — проверка | hosts.view, fleet.view, run.check |
| Встроенные | в коде (без новых констант до обновления) |
| Флаг | `perm_tabs_0728` отсутствовал |

Бэкап: `/var/backups/linuxops-web/20261201-135743`.

## После миграции
| Роль | Права после |
|---|---|
| Linux-оператор отдела | + actions.view, history.view, reports.view |
| GRP-LOWEB-Host188 — проверка | + те же три |
| Флаг | `perm_tabs_0728=1` |

Повторный старт права не дублирует. Чужие назначения не менялись.

## Проверка (Chrome CDP, 44/44 OK)
Снимки: `shots/`. Результаты: `results.json`.

| Учётка | Первая вкладка | Actions/History/Reports | Дерево Actions |
|---|---|---|---|
| admin | Actions | все есть | vm-188, dc-01, lab-178 |
| lo-oper-test | Actions | все есть | то же |
| lo-audit-test | Actions | все есть; Connections нет | то же |
| lo-dept-test | Actions | все есть | только **vm-188** (lab-178 нет — только «Просмотр» на хост) |
| lo-verify-siem (временная: просмотр, терминал, RDP: пул пользователей) | **Connections** | **нет** | — |
| lo-host-test после снятия actions.view | Vulnerabilities | Actions нет; History/Reports есть | — |

После проверки Host188-роль восстановлена; `lo-verify-siem` (AD) и роль `loverify0728siem` удалены.

## API
`/api/v1` не отдаёт историю/отчёты — новых проверок прав там нет.

## Не коммитил
По задаче. Артефакты: `docs/agent_reports/linuxops.web-0.7.28/`, правки в `src/LinuxOps.Web`, docs.

---

### ✅ Проверено автоматически
- Сборка Release 0.7.28, выкладка на стенд, health OK.
- Миграция двух своих ролей с `run.check`.
- Вкладки и первая вкладка по admin / oper / audit / dept / SIEM; дерево dept без lab-178.
- Снятие `actions.view` → новый вход без Actions; восстановление роли.

### 👀 Требует ручной проверки
- Не требуется для заявленного объёма; по желанию — снятие галки в ⚙ UI глазами (эквивалент проверен правкой роли в БД + новый вход).
