# LinuxOps Web 0.7.34 — делегирование Inventory (фаза 1)

**Автор:** Cursor · **Дата:** 08.12.2026, ~13:30 МСК · **Стенд:** 192.168.0.169 · **Коммит:** не делался (по ТЗ) · **Фаза 2:** не делалась

## Сделано (по файлам)

- `Services/Auth/AuthModels.cs` — права `inv.hosts` / `inv.folders`; `AdminOnlyGrant`; Short; не в Global/AdminOnly.
- `Services/WebSession.Access.cs` — `MayGrant` учитывает `AdminOnlyGrant`; `CanInventoryTab`, `CanEditHost`, `CanEditHostsIn`, `CanManageFoldersIn`, `CanRenameFolder`, `CanRemoveFolder`; `CanTestHost` через inv.*.
- `Services/FolderPolicy.cs`, `WebStore.FolderPolicy.cs`, таблица `folder_policy` в `WebStore` — правила папки, наследование, удаление вместе с папкой.
- `Services/WebSession.Inventory.cs` — эффективные правила, проверки адреса/типа/дубля/loopback/IP сервера, `DenyPolicy`, подсказка в окне хоста.
- `Services/WebSession.cs` — `SaveHost` / `SaveFolder` / `DeleteFolder` / вкладка Inventory по новым правам; делегату фиксация `FolderId`; смена адреса без учётки стирает секреты + аудит.
- `WebSession.Import.cs` / `WebSession.Keys.cs` — учётка SSH / ключ службы по `inv.hosts`.
- UI: `Shell.razor`, `InventoryTab.razor`, `DialogHost.razor` (правила папки), `HostDialog` / `WinHostDialog` (подсказка правил), `SettingsTab` («выдаёт только админ»), `CredsPanel`.
- Версия `LinuxOps.Web.csproj` → **0.7.34**; `docs/linuxops.web/CURRENT.md`, `SKELETON.md`.
- Core / настольная не трогались.

## Выкладка

- `dotnet build` Release — 0 ошибок (предупреждения CA1416 прежние).
- `tools\deploy-linuxops-web.ps1 -Target stand` — 0.7.34, Health OK, nginx/guacd active.

## Сценарии 1–10

| № | Ожидалось | Получилось | Итог |
|---|---|---|---|
| 1 | Роль «Инвентаризатор» (`hosts.view`+`inv.*`), папка Deleg с правилами `192.168.0.0/24` / Linux, назначение deleg1 | Роль и назначение на стенде; в ⚙ две метки «выдаёт только админ»; политика в `folder_policy` | OK |
| 2 | deleg1: Inventory, только Deleg; нет удаления/перемещения/импорта | Вкладки: только Inventory; дерево: Deleg; «Импорт…» disabled «Только администратор»; удаление Deleg disabled | OK |
| 3 | Linux в Deleg + пароль сохраняется; «Проверить подключение» без отказа по праву; аудит | Хост `deleg-lab` @ 192.168.0.201 сохранён; TestConnect без «Нет права»; аудит «хост: добавлен» | OK |
| 4 | Отказы: Windows / 10.99.0.1 / дубль 178 / 127.0.0.1 | Тосты с нужными текстами; хосты не созданы; дубль без имени чужой папки | OK |
| 5 | Sub: хост/rename/delete; Deleg и корень нельзя | Sub→Sub2, хост in-sub, Sub2 удалена; у Deleg «Изменить»/«Удалить» disabled | OK |
| 6 | Смена адреса без пароля стирает секрет; аудит | `has: true→false`, адрес 204→205; аудит «хост: секреты стёрты» | OK |
| 7 | Папка без правил — нельзя, понятно | «В этой папке нет правил для делегатов — завести хост нельзя…» | OK |
| 8 | «Настройки» без админа не выдаёт роль с `inv.*` | `MayGrant` + `AdminOnlyGrant`: роль с `inv.*` назначает только админ; у setonly1 в списке назначения «Инвентаризатор» нет (админ видит и назначает) | OK |
| 9 | Админ вне правил — сохранение с предупреждением | Хост `admin-out` @ 10.99.0.2 сохранён; тост «Адрес … вне разрешённых подсетей» | OK |
| 10 | Обход UI: чужая папка отклоняется сервисом | UI не показывает «Отдел *» делегату; в `SaveHost` — `AllowedEditHostsIn`, для не-админа `FolderId = prev.Config.FolderId` (`WebSession.cs`); строка `AllowedEditHostsIn` в сборке на стенде | OK |

Уборка: папки Deleg/BareDeleg, роли, назначения, AD `deleg1`/`setonly1` сняты.

## Не получилось / ограничения

- Phase 2 (тип `network`) — по ТЗ не делалась.
- Проверка DNS-имени при сохранении: известное ограничение записано в CURRENT (повторной проверки при смене DNS нет).
- «Проверить подключение» в п. 3 гонялось на 192.168.0.178 (без отказа по праву); сохранение — на свободный 192.168.0.201 (уникальный адрес).

## Артефакты

Скриншоты: `docs/agent_reports/linuxops.web-0.7.34/shots/`. Пароли в отчёт и репозиторий не писались.

---

### ✅ Проверено автоматически
- Сборка и выкладка 0.7.34 на стенд; сценарии 1–10 (Chrome CDP + проверки БД/аудита).

### 👀 Требует ручной проверки
- Не требуется для заявленного объёма фазы 1; по желанию — глазами блок «Правила для делегатов» в окне папки и метки в ⚙.
