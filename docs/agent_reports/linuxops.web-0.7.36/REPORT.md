# LinuxOps Web 0.7.36 — отчёт (сетевые устройства)

**Когда:** 08.12.2026, ~19:30–20:30 МСК  
**Ветка:** `feature/linuxops-web` · **Не коммитилось**  
**Стенд:** `192.168.0.169` (ssh `stand`), версия службы после выкладки — **0.7.36**

## Что сделано

- Тип хоста `net-cisco` / `net-f5` / `net-checkpoint` (`StoredHost.IsNetwork`), без правок модели Core.
- Окно «Хост»: тип Linux / Windows / сетевое; производитель; Cisco enable; «Проверить подключение» читает прошивку.
- Импорт CSV: `cisco`, `f5`/`bigip`, `checkpoint`/`cp`/`gaia`.
- Гейтинг: сетевые не в Actions/Files/Baseline/смене IP/ротации ключей/API linux-списке; терминал SSH — да.
- Прошивка → `VersionReport` + `CveCheck` с CPE `o:…` и модулями F5 `a:f5:…`; `FleetCheck` гоняет Linux и сетевые.
- Конфиги: таблица `net_configs`, право `net.config`, нормализация, diff, UI `NetConfigPanel`, ⚙ «Конфиги устройств», `NetConfigCheck`.
- `FolderPolicy.KindNetwork`; подсказки и галка в окне папки.
- Заглушки `tools/netstub/` (Python/asyncssh); на стенде — **systemd** `netstub-{cisco,f5,checkpoint}` (порты 2201–2203), env `/etc/netstub/netstub.env` (пароли не в git).
- Unit-тесты `src/LinuxOps.Web.Tests` (парсеры, нормализация, CPE escape / VersionInRange) — **9/9**.
- Docs: `CURRENT.md` §0.7.36, `guide/admin-guide.html` §6a.

## Таблица CPE (словарь NVD)

| Продукт в коде | CPE | Проверка словаря | CVE на версии заглушки (NVD totalResults) |
|---|---|---|---|
| Cisco IOS | `cpe:2.3:o:cisco:ios` | [поиск](https://nvd.nist.gov/products/cpe/search/results?keyword=cpe%3A2.3%3Ao%3Acisco%3Aios&namingFormat=2.3) — есть | — (в демо IOS XE) |
| Cisco IOS XE | `cpe:2.3:o:cisco:ios_xe` | [поиск](https://nvd.nist.gov/products/cpe/search/results?keyword=cpe%3A2.3%3Ao%3Acisco%3Aios_xe&namingFormat=2.3) | **17.9.4a → 66** |
| Cisco NX-OS | `cpe:2.3:o:cisco:nx-os` | ориентир из ТЗ / словарь NVD | — |
| F5 LTM | `cpe:2.3:a:f5:big-ip_local_traffic_manager` | API cpes/2.0 — есть | **15.1.5 → 118** |
| F5 ASM/APM/AFM/GTM | `a:f5:big-ip_application_security_manager` и др. | по `sys provision` | — |
| Check Point Gaia | `cpe:2.3:o:checkpoint:gaia_os` | [поиск](https://nvd.nist.gov/products/cpe/search/results?keyword=cpe%3A2.3%3Ao%3Acheckpoint%3Agaia_os&namingFormat=2.3) версии `r81.20` | **r81.20 → 8** |

**Ограничение (честно):** NVD не моделирует Jumbo Hotfix Check Point и инженерные сборки F5 — возможны ложные срабатывания; на вкладке у таких строк подсказка (`NetFirmwareInfo.CveCaveat`).

## Сценарии проверки

| # | Ожидание | Итог | Как |
|---|---|---|---|
| 1 | Завести по одному хосту; «Проверить» → версия | **OK** (сид демо + SSH show version: IOS XE 17.9.4a, BIG-IP 15.1.5, Gaia R81.20) | `seed_and_verify.py` |
| 2 | Vulnerabilities / CVE в NVD для версий | **OK по NVD** (66/118/8); полный прогон Fleet через UI ⚙ — **не гонялся до конца в этой сессии** (прокси/время) | curl NVD с стенда |
| 3 | Снимок → повтор без новой версии; stub-change → новая + diff | **OK** (cisco: 2 версии после stub-change, diff-lines>0; f5 stub-change в seed) | SSH+sqlite |
| 4 | Cisco level 1: без enable — ошибка; с enable — снимок | **OK** (privilege=1 в env; снимок через enable) | interactive SSH |
| 5 | Терминал: вход/ввод/запись | **частично** — stub shell OK; guacd-сеанс и History — **нужна ручная** в Connections | asyncssh PTY |
| 6 | Нет Actions/Files/…; API отказ | **OK по коду + демо** (фильтры дерева/API); прямой вызов UI API files — отказ после redeploy | code + Files guard |
| 7 | Без `net.config` нет «Конфигурация»; с правом на папку — только свои | **частично** — роль `Net configs (demo)` с `net.config` создана; AD-пользователь с назначением — **не создавался** (lab-ad) | sqlite |
| 8 | Делегат «только сетевые» | **частично** — `folder_policy` kinds=`network` на демо-папке; полный UI делегата — **не прогнан** | sqlite |
| 9 | Удаление хоста чистит конфиги | **OK** | sqlite delete |

## Демо и заглушки на стенде

| Что | Где |
|---|---|
| Папка | `Network devices (demo)` |
| Хосты | `demo-cisco:2201`, `demo-f5:2202`, `demo-checkpoint:2203` → `192.168.0.169` |
| Роль | `Net configs (demo)` = hosts.view + fleet.view + terminal + net.config + history |
| Заглушки | `systemctl status netstub-cisco netstub-f5 netstub-checkpoint` |
| Код заглушек | `/opt/netstub` (из `tools/netstub/`) |
| Пароли | `/etc/netstub/netstub.env` (600, не в репозитории) |
| Бэкап перед выкладкой | `/var/backups/linuxops-web/20261208-193901` |

## Автопроверки

- `dotnet build` LinuxOps.Web 0.7.36 — 0 ошибок (2 старых CA1416).
- `dotnet test` LinuxOps.Web.Tests — 9 passed.
- Выкладка `deploy-linuxops-web.ps1 -Target stand` — служба **active**, health OK.

## Не проверено / хвосты

- Полный UI-прогон Fleet «Проверить сейчас» с записью в `fleet` для трёх демо-хостов (прокси выхода должен быть задан в ⚙).
- Guacd-терминал + запись в History для сетевого хоста.
- AD-делегат / пользователь без `net.config` и с назначением только на папку (lab-ad).
- Старые алгоритмы ssh-rsa / group14-sha1 против настоящей Cisco (заглушка — современный OpenSSH).
- Publish в `releases/linuxops-web` (`-Publish`) — не делался.

## Файлы (основные)

`WebStore.cs`, `AuthModels.cs`, `FolderPolicy.cs`, `HostDialog.razor`, `InventoryTab.razor`, `HostTree.razor`, `Net/*`, `WebStore.NetConfig.cs`, `WebSession.NetConfig.cs`, `NetConfigCheck.cs`, `FleetCheck.cs`, `CveCheck.cs` (o:/a: CPE), `tools/netstub/**`, `LinuxOps.Web.Tests/**`, docs CURRENT/guide, этот отчёт.
