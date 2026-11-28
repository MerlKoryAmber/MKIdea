# Отчёт: «Сменить IP» (LinuxOps Web + настольная)

**Когда:** 28.11.2026, ~21:40 МСК  
**Ветка:** `feature/linuxops-web`  
**Задание:** `docs/linuxops.web/TASK-cursor-change-ip.md`  
**Коммит:** не делался (по заданию).

## Файлы

### Core (`src/LinuxOps.Core`)
- `Services/ChangeIp.cs` — модели, валидация IPv4/подсети/маски, `Probe` / `ApplyAsync`, переподключение
- `Services/ChangeIp.Probe.cs` — скрипт проверки, `ParseProbe` (для модульных тестов)
- `Services/ChangeIp.Apply.cs` — подготовка бэкапа, `systemd-run` apply/rollback, отмена отката
- `Services/KnownHostsStore.cs` — добавлен `Move` (отпечаток со старого адреса на новый)

### Web (`src/LinuxOps.Web`)
- `Services/WebSession.ChangeIp.cs` — права `RunCheck`/`RunApply`, `HostLocks`, Inventory, History, аудит
- `Components/ChangeIpDialog.razor` — окно «Проверить» / «Применить»
- `Components/ActionsTab.razor` — кнопка «Сменить IP…»
- `Components/DialogHost.razor`, `Services/UiDialogs.cs` — kind `changeip` в TabForms
- `wwwroot/app.css` — класс `.change-ip-body`

### Настольная (`src/LinuxOps`)
- `ChangeIpWindow.xaml` / `.xaml.cs` — окно в стиле Access/AddUser
- `Views/ActionsView.xaml` — кнопка рядом с «Закрыть доступ»
- `ViewModels/ActionsViewModel.cs` — команда `ChangeHostIp` (имя не `ChangeIp`, чтобы не конфликтовать с классом ядра)

### Инструменты
- `tools/ChangeIpCheck/` — модульные тесты на фикстурах вывода
- `tools/ChangeIpShot/` — снимки окна в Light/Dark

### Снимки
- `docs/agent_reports/linuxops.web-change-ip/change-ip-light.png`
- `docs/agent_reports/linuxops.web-change-ip/change-ip-dark.png`

**Не трогались:** версии csproj, CURRENT/SKELETON/руководства, BuiltinActions/VersionsCheck, ReportsTab/SessionSearch/RecordingSearch.

## Как определяется менеджер сети

Скрипт пробы (только чтение, через `SshRunner` + sudo при необходимости):

1. **NetworkManager** — есть `nmcli` и `NetworkManager` active → `manager=nmcli`; соединение по DEVICE интерфейса; DHCP если `IP4.METHOD` = auto/dhcp.
2. **netplan** — есть `/etc/netplan/*.yaml|yml` → `manager=netplan`; DHCP если у iface `dhcp4: true/yes`.
3. **ifcfg** — есть `/etc/sysconfig/network-scripts/ifcfg-*` → `manager=ifcfg`; DHCP по `BOOTPROTO=dhcp`.
4. **interfaces** — есть `/etc/network/interfaces` → `manager=interfaces`; DHCP по `iface … inet dhcp`.
5. Иначе — `unsupported`, смена не предлагается.

Интерфейс — тот, у которого адрес = адрес подключения LinuxOps (`ip -o -4 addr`). Плюс шлюз (`ip route`), DNS (`resolv.conf` / NM), grep старого IP по `/etc` (лимит файлов/времени), `/etc/hosts` всегда в списке и по умолчанию отмечен. Занятость нового адреса — `arping` (если есть) и `ping`.

## Как меняется адрес

После «Применить» (значения в env через `SshRunner.EncodeEnv`, не склейка в argv):

| Менеджер | Действие |
|----------|----------|
| nmcli | `nmcli connection modify` → manual + addresses/gateway/dns → `nmcli connection up` |
| netplan | правка yaml / `netplan set` → `netplan apply` |
| ifcfg | перезапись BOOTPROTO/IPADDR/PREFIX/GATEWAY/DNS* → restart `network` или ifdown/ifup |
| interfaces | dhcp→static или замена адреса → restart `networking` или ifdown/ifup |

Отмеченные файлы — литеральная замена старого IP на новый (`sed`). DHCP при применении всегда переводится на static.

## Откат

1. Копии изменяемых файлов (и профилей NM) → `/var/lib/linuxops/ip-change-<unit>/`.
2. `systemd-run --on-active=180s` → `rollback.sh` (вернуть копии + поднять сеть).
3. `systemd-run --on-active=5s` → `apply.sh` (смена адреса; SSH к этому моменту уже закрыт).
4. LinuxOps ждёт ~5+2 с, затем до 120 с подключается по новому адресу (тот же ключ).
5. **Успех:** `systemctl stop` таймера/сервиса отката, `rm -rf` workdir; Inventory/`Persist` + `KnownHostsStore.Move`.
6. **Неудача:** ждать срок отката, проверить старый адрес, сообщить результат.

Хост в Web под `HostLocks` на всё время, включая ожидание.

## Проверено автоматически

- `dotnet build` Core / Web / Desktop — 0 ошибок, новых предупреждений нет.
- `dotnet run --project tools/ChangeIpCheck` — 6/6 фикстур (nmcli dhcp/static, netplan, ifcfg, interfaces, unsupported) + SameSubnet/маски.
- Снимки ChangeIpWindow Light и Dark (фикстура nmcli-static, без SSH).

## Что не проверено

- Живая смена IP на лабном хосте (по заданию — Claude на лабе).
- Реальный обрыв SSH и переподключение / срабатывание systemd-run rollback.
- netplan на Ubuntu с нестандартной структурой yaml (renderer NetworkManager и т.п.).
- Хосты без `systemd-run`.
- Конфликт unit-имён при параллельных сменах (маловероятно: суффикс GUID).
- UI Web в браузере (кнопка/диалог собраны, визуально на стенде не смотрел).

## Что поправить в документах

После приёмки (делает Claude / владелец — этот агент docs кроме отчёта не трогал):

1. `docs/linuxops.web/CURRENT.md` — запись о «Сменить IP», аудит `хост: смена IP`, History `change-ip`.
2. `docs/linuxops.web/SKELETON.md` и корневой/desktop SKELETON — `ChangeIp`, диалог, кнопка Actions.
3. Руководства user/admin — кнопка, DHCP→static, авто-откат 180 с, напоминание про DNS вручную.
4. `docs/linuxops/CURRENT.md` (настольная) — та же кнопка в Actions.
5. При релизе — bump версий Web/desktop (в этом задании версии не трогались).
