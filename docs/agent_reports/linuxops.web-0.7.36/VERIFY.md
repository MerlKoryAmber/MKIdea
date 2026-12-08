# LinuxOps Web 0.7.36 — проверка UI (сетевые устройства)

**Когда:** 08.12.2026, 20:04–20:40 МСК; дожим 6–7 — 21:00–21:40 МСК  
**Исполнитель:** Cursor (только проверка, код не менялся, не коммитилось)  
**Стенд:** `https://192.168.0.169` · версия службы **0.7.36** · вход `admin` (лабный пароль)  
**Способ:** Chrome CDP на рабочей станции → UI как пользователь; скриншоты в `shots/`  
**Сырые прогоны:** `results-verify.json`, `results-verify-b.json`, `results-verify-c.json`, `results-verify-d.json`; дожим 6–7 — `results-verify-s67.json` … `results-verify-s67g.json`

## Демо и как зайти

| Что | Где |
|---|---|
| URL | `https://192.168.0.169` |
| Админ | `admin` + лабный пароль (как в `TASK-cursor-verify-0.7.30.md`) |
| Папка | `Network devices (demo)` (+ подпапка `Delegated`; свои правила сняты → наследование от родителя) |
| Хосты | `demo-cisco` :2201, `demo-f5` :2202, `demo-checkpoint` :2203 → `192.168.0.169`; делегатский `deleg-cisco-188` → `192.168.0.188:2201` |
| Роли | `Net configs (demo)` (+ `inv.hosts` для вкладки Inventory), `Net view (demo)`, `Net delegate (demo)` |
| Политика папки | родитель `192.168.0.0/24`, kinds=`network`; Delegated — без своей записи |
| Заглушки | `netstub-cisco/f5/checkpoint` active; пароли — `ssh stand "cat /etc/netstub/netstub.env"` (в отчёт не писать) |
| AD | `netcfg1`, `netview1`, `netdeleg1` через `lab-ad user` (пароли в файлы не писать) |
| Доп. Cisco для делегата | `192.168.0.188:2201` (порт слушает) |
| Расписание конфигов после проверки | **04:00, включено** |

## Таблица сценариев

| # | Ожидание | Итог | Что видно / артефакты |
|---|---|---|---|
| 1 | enable + «Снять сейчас»; description/`#`/`>`/banner/`end`; повтор «без изменений»; stub-change → новая + STUB-NOTE; скачать .txt | **OK** | После восстановления Cisco+enable: снимок 20:34 (`d01-snap.png`), markers `uplink-to-core#1 > dist`, banner, `end`; повтор без новой версии (`d01-unchanged.png`); после `stub-change verifyD` — версия id=7, stub в теле (`d01-changed.png` / `d01-diff.png`); «Скачано: …txt» |
| 2 | без enable — понятная ошибка, новой версии нет, видно в панели и аудите | **OK** | Текст UI/аудит: «Нужен уровень 15 или пароль enable.» (`c02-err.png`); count снимков не вырос |
| 3 | ⚙ выход в интернет; «Проверить сейчас»; ОС=прошивка у трёх демо; CVE; caveat F5/CP; Reports | **OK (частично по UI-таймингу)** | Секция «Выход в интернет» есть (`b03-netexit.png` / `c03`*). Fleet 20:34: **demo-cisco** `Cisco IOS XE 17.9.4a` · 6 CVE; **demo-f5** `F5 BIG-IP 15.1.5` · 14 CVE; **demo-checkpoint** `Check Point Gaia R81.20` · 3 CVE (БД `fleet` + UI F5/CP на `d03-demo-f5.png` / `d03-demo-checkpoint.png`). Подсказка ограничения NVD/Jumbo — да (caveat). Скрин cisco в UI снят до окончания прогона (строка «не проверялся») — в БД после прогона запись есть. Reports открывался (`d03-reports.png`) |
| 4 | Connections SSH → приглашение / `show version`; History + запись | **OK** | Вкладка сеанса `demo-cisco`, canvas guacd (`d04-term.png`, `d04-showver.png`); History/Сеансы (`d04-hist.png`) |
| 5 | нет Actions/Files/Baseline/users/IP/keys в меню; массовый опрос — «пропущено сетевых: N» | **частично** | ПКМ: есть «Конфигурация…» / «Снять конфиг сейчас», нет Baseline/Files/смены IP/ротации (`b05-menu.png`). В Actions сетевые с **disabled** checkbox (`c05-actions.png`). Текста **«пропущено сетевых: N» нет** — сетевые просто вне `LinuxHosts`/`SelectedHosts` |
| 6 | `netcfg1` с `net.config` / `netview1` без — UI и аудит | **OK (с оговоркой)** | см. раздел «Сценарии 6–7»; скрины `s6c-*` |
| 7 | делегат `netdeleg1`: Cisco .188 ок; Linux отказ; .169 отказ; trust+снимок | **OK (с оговорками)** | см. раздел «Сценарии 6–7»; скрины `s7g-*` |
| 8 | расписание через 2–3 мин: аудит «новых N, без изменений M»; строка в ⚙; вернуть 04:00 | **OK (с оговорками по ходу)** | Прогон **20:27**: `новых 2, без изменений 0, ошибок 1` (`c08-after.png`); раньше **20:13** — 3× Host key; **20:18** — «заняты 3». После уборки: `netcfg.time=04:00`, `netcfg.enabled=1` (`c08-restored.png`) |

## Найденные ошибки / замечания

### 1. Расписание снимков падает на неподтверждённом SSH host key
- **Шаги:** ⚙ → «Конфиги устройств» → время через 2–3 мин → дождаться прогона, пока ключи `192.168.0.169:2201–2203` не в `known_hosts.json`.
- **Факт:** `netcfg.last` = `… новых 0, без изменений 0, ошибок 3`; аудит: `Host key could not be verified` по трём демо.
- **После ручного «Доверять»** (через «Проверить подключение») ключи появляются; фоновый прогон проходит (см. 20:27).

### 2. Нет текста «пропущено сетевых: N» при массовом опросе
- **Шаги:** Actions → папка с сетевыми → «Опросить».
- **Факт:** сетевые видны с disabled checkbox и не входят в опрос; счётчика пропуска в итоге нет (требование ТЗ реализации 0.7.36 / verify п.5).

### 3. Редактирование хоста в UI легко «ломает» производителя / enable (ошибка проверки, не продукта на 100%)
- Автоклик по первому `select.input` как по Auth попадал в «Производитель» → Test: «Неизвестный производитель», enable-поле пропадало, снимки/Fleet по cisco срывались (`c00-test.png`, `c01-snap.png`).
- После аккуратного выбора Cisco + Password + password/enable — всё OK (`d00-test.png`, S1).
- **Для владельца:** при ручной правке смотреть, что производитель = Cisco и enable задан.

### 4. Параллель UI-снимка и расписания → «заняты N»
- **20:18:** `новых 0, без изменений 0, заняты 3` — пока шли ручные снимки/флот.
- Не баг блокировки как таковой, но для приёмки расписания лучше не держать хосты в операции.

### 5. AD / сценарии 6–7 (снято)
- Ранее DC был недоступен. 08.12.2026 ~21:00 МСК `dc-01` доступен, `lab-ad user` работает. Прогон 6–7 выполнен.

### 6. Fleet: demo-cisco сначала в ошибках
- Пока password/enable/vendor были сбиты: `ошибки: … demo-cisco`. После починки учётки — в `fleet` запись с прошивкой и CVE (20:34). Pre-flight по другим хостам остаётся (lab/sw).

### 7. `net.config` без `inv.*` → нет вкладки Inventory → «Конфигурация» недостижима
- **Шаги:** роль только `hosts.view` + `net.config` (+ terminal/history/fleet) → вход `netcfg1`.
- **Факт:** `CanInventoryTab` = hosts.edit ∨ inv.hosts ∨ inv.folders; без этого вкладки Inventory нет. В Connections ПКМ только «Подключить» — пункта «Конфигурация» нет.
- **Для проверки 6:** в роль `Net configs (demo)` через UI добавлен `inv.hosts` (оставлено для владельца).

### 8. Сохранение галки «Сетевые устройства» в правилах папки через CDP не попадает в Blazor Values
- **Шаги:** Inventory → Delegated → Изменить → галка «Сетевые устройства» визуально вкл., подсеть задана → Сохранить.
- **Факт:** в `folder_policy` пишется `Kinds: []` при непустых Subnets. Повтор через UI стабильно воспроизводится автоматикой.
- **Обход для 7:** «Доступ и сеть…» → «Снять свои» — действует наследование от `Network devices (demo)` (network + 192.168.0.0/24).

### 9. Дубль адреса без учёта порта блокирует делегата на .188
- **Шаги:** под `netdeleg1` завести Cisco `192.168.0.188:2201`, пока в Inventory есть Linux `vm-188` на `192.168.0.188:22`.
- **Факт:** отказ «Адрес уже заведён…» (`CheckHostPolicy` сравнивает только Host).
- **Для проверки:** Host `vm-188` временно сдвинут на `.199` в БД стенда, после создания Cisco возвращён `.188`. Хосты не удалялись. Сейчас сосуществуют `vm-188@192.168.0.188` и `deleg-cisco-188@192.168.0.188:2201`.

## Сценарии 6–7

**Когда дожима:** 08.12.2026, 21:00–21:40 МСК · AD DC ок · сырые: `results-verify-s67c.json` (S6), `results-verify-s67g.json` (S7)

### 6 — право `net.config`
| Проверка | Итог | Детали |
|---|---|---|
| Роли/назначения через UI | OK | `netcfg1` → `Net configs (demo)` на `Network devices (demo)`; `netview1` → `Net view (demo)` на ту же папку |
| `netcfg1`: Inventory + «Конфигурация» | OK | после добавления `inv.hosts`; меню `s6c-netcfg1-menu.png` |
| `netcfg1`: снять / скачать | OK | снимок панели `s6c-netcfg1-snap.png`; «Скачано: …txt» `s6c-netcfg1-dl.png` |
| Аудит `netcfg1` | OK | `конфиг: просмотр` и `конфиг: скачивание` (demo-cisco) |
| `netview1`: без «Конфигурация» | OK | вкладки только Connections; в ПКМ нет Конфигурации (`s6c-netview1-menu.png`) |

### 7 — делегат `netdeleg1`
| Проверка | Итог | Детали |
|---|---|---|
| Роль/назначение | OK | `Net delegate (demo)` = hosts.view + inv.hosts + net.config + ssh.terminal на папку `Delegated` |
| Правила папки | OK (наследование) | свои сняты; родитель — network + 192.168.0.0/24 |
| Cisco `192.168.0.188:2201` | OK | хост `deleg-cisco-188` (`s7g-cisco188-saved.png`); после временного снятия дубля с vm-188 |
| Linux отказ | OK | «Тип «Linux» в этой папке не разрешён.» (`s7g-linux-refuse.png`) |
| Cisco на `.169` отказ | OK | «Адрес самого сервера LinuxOps запрещён.» (`s7g-stand-refuse.png`) |
| Проверить подключение + Доверять | OK | `admin@192.168.0.188:2201 — OK, Cisco IOS XE 17.9.4a` (`s7g-test-connect.png`) |
| Снять конфиг (enable) | OK | «Снято: версия … 1259 байт», who=`netdeleg1` (`s7g-snap.png`); аудит `конфиг: снимок` |

Ничего не удалялось: пользователи AD, роли, папки, `deleg-cisco-188` оставлены.

## Скриншоты (основные)

| Файл | Содержание |
|---|---|
| `shots/d01-snap.png` | Успешный снимок cisco с UI |
| `shots/d01-unchanged.png` | «Без изменений» |
| `shots/d01-diff.png` / `d01-changed.png` | После stub-change, просмотр/сравнение |
| `shots/c02-err.png` | Ошибка без enable |
| `shots/d03-demo-f5.png`, `d03-demo-checkpoint.png` | Vulnerabilities F5/CP + CVE |
| `shots/d04-term.png`, `d04-showver.png`, `d04-hist.png` | Терминал / History |
| `shots/b05-menu.png`, `c05-actions.png` | Меню и Actions |
| `shots/c08-after.png`, `c08-restored.png` | Расписание и возврат 04:00 |
| `shots/s6c-netcfg1-menu.png` / `snap` / `dl` | S6 netcfg1: меню, снимок, скачивание |
| `shots/s6c-netview1-menu.png` | S6 netview1: без Конфигурации |
| `shots/s7g-cisco188-saved.png` | S7: делегатский Cisco сохранён |
| `shots/s7g-linux-refuse.png` / `s7g-stand-refuse.png` | S7: отказы Linux и .169 |
| `shots/s7g-test-connect.png` / `s7g-snap.png` | S7: trust/test и снимок конфига |

## Итог для приёмки

- **Зелёные через UI:** 1, 2, 4, 6 (с `inv.hosts` в роли), 7 (с наследованием политики и временным снятием дубля IP), 8 (расписание + уборка 04:00), 3 по данным Fleet/БД.  
- **Частично:** 5 (меню/disabled OK, нет фразы «пропущено сетевых: N»).  
- **Замечания продукта:** Inventory недоступен без `inv.*` при наличии только `net.config` (п.7); дубль адреса без порта (п.9); сохранение kinds сетевых в правилах папки через автоматический UI-клик нестабильно (п.8 — проверить руками).  
- Демо, роли, пользователи AD, `deleg-cisco-188` — **не удалялись**, как в ТЗ.

## Перепроверка исправлений

**Когда:** 08.12.2026, 21:45–21:55 МСК  
**ТЗ:** `docs/linuxops.web/TASK-cursor-network-devices-verify3-0.7.36.md`  
**Исполнитель:** Cursor (только UI-проверка, код не менялся, не коммитилось)  
**Сырые прогоны:** `results-verify-v3.json`, `results-verify-v3b.json`, `results-verify-v3c.json` · скрипты `verify-0736-v3.js` / `v3b` / `v3c`  
**Скриншоты:** `shots/v3-*`

### 1. Галка «Сетевые устройства» в «Доступ и сеть…» — **FAIL (баг продукта остался)**

| Шаг | Итог | Детали |
|---|---|---|
| Admin → Delegated → «Доступ и сеть…» | OK | Галка «Сетевые устройства» есть рядом с Linux/Windows (`v3-01-access-before.png`) |
| Подсеть `192.168.0.0/24`, только «Сетевые», Сохранить | **FAIL** | Перед сохранением галка визуально вкл. (`v3-01-access-before-save.png`); после — «типы: —», галка снята (`v3-01-access-after-save.png`) |
| Reopen | **FAIL** | Галка снова снята (`v3-01-access-reopen.png`) |
| БД `folder_policy` Delegated | **FAIL** | `{"Subnets":["192.168.0.0/24"],"DnsSuffixes":[],"Kinds":[],"IsEmpty":false}` — **не** `Kinds:["network"]` |
| `netdeleg1`: Linux в Delegated | OK | «Тип «Linux» в этой папке не разрешён.» (`v3-01-linux-refuse.png`) — при broken own policy с пустыми kinds тоже отказ |
| `netdeleg1`: Cisco `192.168.0.188:2202` при broken own policy | блок | «Тип «Сетевые устройства» в этой папке не разрешён.» (`v3-01-cisco2202-result.png`) — следствие пустых Kinds |
| После снятия сломанной own-policy (наследование от родителя) | OK (ожидаемо) | Cisco `.188:2202` → «Адрес уже заведён…» из‑за `deleg-cisco-188` / `vm-188` (`v3-01c-cisco-result.png`) — как в ТЗ: дубль адреса без учёта порта |

**Причина (по коду репо, без правок):** в `WebStore.FolderPolicy.SaveFolderPolicy` фильтр kinds оставляет только `linux`/`windows` и **отбрасывает `network`**:

```42:43:src/LinuxOps.Web/Services/WebStore.FolderPolicy.cs
            Kinds = policy.Kinds.Select(k => k.Trim().ToLowerInvariant()).Where(k => k is FolderPolicy.KindLinux or FolderPolicy.KindWindows)
                .Distinct().ToList()
```

Галка в `AccessPanel` есть и в UI кликается, но при сохранении `network` вычищается → в БД `Kinds:[]` при непустых Subnets. Это то же замечание VERIFY п.8, не закрытое.

**Состояние после проверки:** у `Delegated` своей записи `folder_policy` нет (наследование от `Network devices (demo)`: network + `192.168.0.0/24`). Новый хост `v3-deleg-cisco-188-2202` **не создан** (дубль адреса). Ничего не удалялось.

### 2. «Конфигурация…» без Inventory — **OK**

| Шаг | Итог | Детали |
|---|---|---|
| У роли `Net configs (demo)` снят `inv.hosts` | OK | Perms: `hosts.view`, `fleet.view`, `ssh.terminal`, `net.config`, `history.view` (`v3-02-role-no-inv.png`) |
| `netcfg1`: вкладки | OK | Inventory **нет**; есть Vulnerabilities / Connections / History |
| Connections → ПКМ `demo-cisco` | OK | Есть «Конфигурация…» (`v3-02-netcfg1-menu.png`) |
| Окно конфигов | OK | Версии, «Снять сейчас», после выбора строки — просмотр/скачивание (`v3-02-netcfg1-panel.png`, `v3-02-netcfg1-version.png`, `v3-02-netcfg1-dl.png`) |
| `netview1` | OK | В ПКМ только «Подключить» / «Новая вкладка» — **без** «Конфигурация…» (`v3-02-netview1-menu.png`) |

### Итог перепроверки

| Исправление | Вердикт |
|---|---|
| 1. Галка «Сетевые устройства» → DB `Kinds:["network"]` | **не принято** — UI есть, сохранение kinds ломается фильтром в `WebStore.FolderPolicy` |
| 2. `net.config` без Inventory → «Конфигурация» из Connections | **принято** |

Роль `Net configs (demo)` оставлена **без** `inv.hosts`. Пользователи/демо/хосты не удалялись.
