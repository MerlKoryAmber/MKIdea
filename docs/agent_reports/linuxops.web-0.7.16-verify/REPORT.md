# LinuxOps Web 0.7.13–0.7.16 — независимая проверка

Проверяющий, не автор. Код продукта и docs продукта не менялись, «принято» не ставится, коммитов нет.

- Версия на стенде: **0.7.16** (`/opt/linuxops-web/current/deploy/VERSION`), ветка `feature/linuxops-web`.
- Продуктовый коммит на ветке: `d014426` (0.7.15); **0.7.16 — рабочая копия**, на стенде уже выложена.
- Стенд: `192.168.0.169` (`ssh stand`), UI через туннель `http://localhost:15080/`.
- Когда: 28.11.2026, примерно 16:45–17:30 МСК.
- Скриншоты: `shots/` рядом с этим файлом.

---

## 1. Часть 1 — ревью кода

Области смотрели независимо (параллельные субагенты), без отчётов автора и без CURRENT 0.7.13–0.7.16. Diff `9fddc6c` + рабочая копия 0.7.16.

### Важно

1. **`deploy/browser-ctl.sh:120`** — shell-инъекция через URL в root-помощнике.  
   Сценарий: host в белом списке; URL `https://allowed.example/?x=$(id)` проходит `BrowserAllowlist.Check`, в очередь уходит `AbsoluteUri`; `podman run … -e "LINUXOPS_URL=$url"` в двойных кавычках раскрывает `$(…)` **от root**. Ожидалось: URL только как данные (без shell-раскрытия).  
   То же для `password` / `width` / `height` при отравленном `.req` в очереди (`:81–88`, `:121–123`) — defense-in-depth у root-скрипта.

2. **`deploy/browser-ctl.sh:85` + `_result` (`:23–30`)** — path traversal по `id` при ответе.  
   Сценарий: в очередь (владелец `linuxops-web`) кладут `.req` с `"id":"../../tmp/pwn"` → regex id падает, но `_result "$id" false "bad id"` всё равно пишет `$RESULT_DIR/$1.json` **от root** вне `/run/linuxops-browser`. Ожидалось: при bad id не писать по непроверенному пути.

3. **`deploy/browser-ctl.sh:144–151` (`do_stop`)** — нет проверки `name`.  
   Сценарий: `"op":"stop","name":"any-container"` → `podman rm -f` любого имени + `rm -rf "$WORK_ROOT/$name"`. На start имя валидируется (`^linuxops-browser-[a-fA-F0-9]+$`), на stop — нет.

4. **`Components/BrowserTab.razor` (~198/205)** — закрытие вкладки во время «запуск…» до WS.  
   Сценарий: контейнер уже поднят и ticket выдан; UI делает return без `Browsers.StopAsync` → контейнер живёт до OrphanLoop (~90 с).

5. **`WebSession.Browser.cs` + `GuacTunnel.cs:59–64`** — контейнер стартует до `TryReserve` по пределу сеансов.  
   Сценарий: лимит=1, два окна почти одновременно проходят pre-check → два `podman run`, второй на WS получает отказ и stop. Лишний контейнер на время старта (RAM).

6. **`BrowserHost.cs:79–92`** — `StopAsync` сначала снимает запись из памяти, потом зовёт помощника.  
   Сценарий: helper таймаут → контейнер в podman остаётся, OrphanLoop его не видит; спасёт только cleanup на следующем старте службы.

7. **`BrandLogo.cs:105–111` (`SvgOk`)** — неполный фильтр SVG.  
   Сценарий: админ с «Настройки» загружает SVG с `<use href="data:…">` / `foreignObject` / префиксным `*script` / `javascript&#58;` → `SvgOk` пропускает. Смягчение: логотип в `<img>` + CSP на ответе `/brand/logo`. Практический XSS в UI маловероятен; defense-in-depth слабый.

8. **`CveCheck.Osv.cs:119–120`, `:165–170`** — отсев advisory-id до чтения aliases.  
   Сценарий: OSV вернул только `USN-*` / `DSA-*` / `GHSA-*` без `CVE` в id → aliases не читаются → реальная CVE не попадает в отчёт.

9. **`CveCheck.Osv.cs:146–160` + `CveCheck.cs:228–230`** — score 0 при отсутствии CVSS 3.x и мёртвом NVD.  
   Сценарий: вектор без числа / CVSS 4.0 → null score → 0; NVD недоступен → срочная дыра не становится `now`, при этом `CveFailed` не ставится.

10. **`WebSession.HostUsers.cs:155` (и соседние Save/Enable/Delete/Import)** — общий список базовых пользователей правится при любом scope `RunApply`.  
    Сценарий: право «Применить» только на папку «Тест» → каталог базовых для всех операторов всё равно меняется (`Allowed(RunApply)` без `CanOn` на объект). Комментарий в коде это закрепляет; при folder-scoped делегировании — дыра модели.

### Мелочь

11. **`BrowserAllowlist.PacScript`** — DNS rebinding / `isInNet` после резолва для доменных правил (модель hostname-PAC).  
12. **`deploy/browser/entrypoint.sh`** — `--no-sandbox` (осознанно, с другими изоляциями).  
13. **`BrowserHost`** — VNC-пароль кратко в plaintext `.req` (dir 700).  
14. **`browser-ctl` URLBlocklist** — не все `chrome://`.  
15. **`BrowserHost.StopAsync` (hosted)** — при стопе службы контейнеры сам не гасит (cleanup на старте).  
16. **`GuacLive.Ended`** — Kill без Dispose CTS.  
17. **UI clamp высоты** BrowserTab min 500 vs хост min 600.  
18. **`BrandLogo`** — нет `nosniff`; глобального CSP у HTML нет (CSP только у SVG `/brand/logo`).  
19. **`CveCheck.Osv`** — `Math.Round` ToEven; `OsvFixedIn` берёт первый `fixed`; OSV не в `Probe` диагностики ⚙.  
20. **`BaseUsersFromAudit`** без собственной проверки права (вход из UI с Apply).  
21. **Import/Enable/Delete базовых** — тихий `return` без текста ошибки в UI.

### Было раньше / не регрессия

22. **`VersionsCheck`** — парсинг строк `O`/`own` обратно совместим со старым выводом (desktop 0.3.56 / веб). Регрессии разбора старого скана не видно.  
23. **Orphan `keyname:`/`keyat:`/`keyerr:`** при `WebStore.DeleteHost` — есть (`WebStore.cs:153–159`).  
24. **Свои действия** — всегда Destructive / не ReadOnly (UI + `HardenCustom` + load); **ApiJobs** их не запускает (только builtin ReadOnly).

### Положительное (кратко)

- Allowlist: case / trailing dot / user@host / IDN / 0x-IP — обхода не видно; редиректы на чужой host — PAC fail-closed.  
- `Perm.Browser` проверяется на сервере (`OpenBrowser` → `Allowed`).  
- Нормальный close / admin close / limit-на-WS / restart → контейнер убирается.  
- Guac ticket: one-shot, привязка к login, protocol `vnc`, аудит «браузер: …».

---

## 2. Часть 2 — что автор не проверил

| Пункт | Итог | Доказательство |
|---|---|---|
| Буфер «только вставка» / «выключен» | ✅ / 👀 | ⚙ → Браузер: режимы сохраняются (`shots/clipboard-*-settings.png`); journal: `буфер: выключен` / `в обе стороны`. Код: `WebSession.Browser.cs:97–105` ставит `disable-copy` / `disable-paste`. **Вживую копирование из VNC-страницы наружу** в headless Chrome не проверил (Clipboard API → `NotAllowedError`); параметры guacd выставляются. |
| Просмотр вживую и закрытие чужого Browser | ✅ | `lo-admin-test` → History → Сеансы → «Смотреть» на сеанс `admin`: live «LinuxOps verify page» (`shots/watch2-live-view.png`). «Закрыть» → у владельца «Сеанс закрыт администратором» (`shots/watch2-admin-after-close.png`). Наоборот: `admin` смотрит/закрывает сеанс `lo-admin-test` (`shots/reverse-watch-live.png`, `reverse-owner-after-close.png`). |
| Предел сеансов = 1 | ✅ | `sess.limit=1` в БД; второй Browser: «Открыто сеансов: 1 — это предел…» (`shots/limit-db-session2.png`); journal `сеанс: отказ — предел`. После теста возвращено `0`. |
| Узкое окно | ✅ / мелочь | При `innerWidth=900` `scrollWidth=960` (полоса справа). Canvas в момент замера часто 0×0 после обрыва/оверлея — см. ч.3. Авторский хвост подтверждается. |
| «Из аудита» + ключи с `from=` на vm-188 | ✅ | Созданы `lo-bu1`/`lo-bu2` (обычные ключи) и `lo-bu3` (`from="192.168.0.169" …`). Dry-run «Аудит пользователей / sudo» на vm-188: учёток 5, ключей 5 (History id 78). «Из аудита»: в списке **lo-bu1 и lo-bu2**, lo-bu3 с опциями не попал; текст про пропуск ключей с опциями (`shots/from-audit-final.png`). Учётки на хосте удалены. |
| Ubuntu/Debian как сам хост | 👀 | В лабе хосты CentOS Stream 9. Debian/Ubuntu пакеты видны **в контейнерах** (например `openssl …~deb13u2` в отчёте «Версий ПО»). |
| CVE-источник в подсказке «Версий ПО» | ✅ | В detail History при сбое: `CVE не проверены — база не ответила: OSV недоступна: …` (запись History id 72–73). |
| Сборка образа без интернета (`podman load`) | 👀 (только код) | `browser-ctl.sh` / `common.sh:576–586`: `podman build` нужен сети для Alpine apk; при ошибке предупреждение `podman load -i <image.tar>`. Отдельной команды/проверки checksum load в установщике нет — оператор грузит образ вручную. На стенде образ уже есть (`localhost/linuxops-browser:1`, 773 MB). |

---

## 3. Часть 3 — пользовательское тестирование

Скриншоты в `shots/`.

### Роли

| Учётка | Вкладки | Browser | Заметки | Shot |
|---|---|---|---|---|
| `admin` / `lo-admin-test` | Inventory…PowerShell, History, ⚙ | есть | Админ на всё | `role-local-admin.png`, `role-admin-role.png` |
| `lo-oper-test` | Actions, Vulnerabilities, SSH Files, Connections, History, ⚙ | **нет** | PowerShell нет; ⚙ только «Тема» (`oper-settings.png`) | `role-oper.png` |
| `lo-audit-test` | Actions, Vulnerabilities, SSH Files, History, ⚙ | **нет** | Connections нет | `role-audit.png` |
| `lo-dept-test` | как у оператора + Connections | **нет** | «Linux-оператор отдела*, Оператор*, Просмотр*» | `role-dept.png` |

Browser — только у Админа (локальный и `lo-admin-test`). Объяснение пустого списка: «Адреса не заданы — браузер выключен.» + кнопка «⚙ → Браузер» (`browser-empty-allowlist-db.png`).

### Browser глазами пользователя

- Пустой белый список → понятное сообщение и путь в настройки. ✅  
- Список + избранное + открытие `http://192.168.0.169:18080/` (тестовая страница) → сеанс с canvas. ✅  
- Адрес без схемы `192.168.0.169:18080` → вкладка/запуск (`browser-url-noscheme.png`). ✅  
- Просмотр/закрытие чужого — см. ч.2. ✅  
- Навигация по ссылкам / Alt+←/→ / закрытие вкладки Chromium внутри сеанса — **👀**: headless CDP плохо эмулирует клавиши внутри guac/VNC; страница со ссылками в сеансе видна (`watch2-live-view.png`).

### Бренд

- Title / favicon: `MK LinuxOps`, `/favicon.ico?v=0.7.16.0`.  
- Шапка и вход: «MK LinuxOps» + маскот (`01-login.png`, `admin-shell.png`).  
- Светлая/тёмная тема (`brand-dark.png`); ширины 1024 / 1280 / 1920 (`brand-*-light.png`).  
- Свой PNG: «Логотип обновлён» (`logo-after-upload.png`); «Вернуть стандартный» откатил; запись `brand.logo` в конце удалена.

### Actions 0.7.14 и «Версии ПО»

- «Закрыть доступ» — диалог с режимами (блокировать / отозвать ключ / удалить), пояснения по-русски, без длинных простыней (`access-dialog2.png` / оверлей на других кадрах).  
- «Базовые пользователи» / «Из аудита» — см. ч.2; тексты понятные.  
- «Версии ПО» Dry-run на стенде (History): CVE/OSV в деталях, раскладка каталога в одну строку описаний — без ломки на 1400px.  
- **Мелочь UX:** диалог «Закрыть доступ» оставался открытым при переходах по вкладкам, пока его не закрыли «Отмена» — мешает (видно на `reverse-watch-live.png`, `browser-narrow2.png`).

### Замечания по удобству

1. Узкое окно (~900): горизонтальный overflow (`sw=960`), справа полоса — как у автора.  
2. Stuck-модал «Закрыть доступ» при смене вкладок.  
3. В headless нельзя надёжно проверить буфер VNC и Alt+стрелки внутри сеанса — нужна ручная минута в обычном браузере.

---

## 4. Что создавал на стенде и что убрал

| Что | Статус |
|---|---|
| Учётки `lo-bu1`/`lo-bu2`/`lo-bu3` + ключи на vm-188 | **убраны** (`USERS_GONE`) |
| Временный `python3 -m http.server` на `:18080` + `/tmp/lo-verify-http` | **убран** |
| `sess.limit=1`, clipboard paste/off, временный пустой allowlist, расширенный allowlist | **возвращены** к снимку до теста (`allowlist`/`favorites`/`clipboard`/`sess.limit=0`) |
| `brand.logo` после тестовой загрузки PNG | **удалён** из settings |
| Контейнеры `linuxops-browser-*` | **сняты** |
| firewalld 18080 | уже был до теста — **не трогал** |
| Избранное в snap содержит `http://192.168.0.169:18080/` (было у автора) | **оставлено как в snap** — сервера на 18080 сейчас нет |

Пароли и токены в отчёт не выписывались.

---

## 5. Предупреждения сборки

```
dotnet build src\LinuxOps.Web -c Release   → 0 Warning(s), 0 Error(s)
dotnet build src\LinuxOps.Core -c Release  → 0 Warning(s), 0 Error(s)
dotnet build src\LinuxOps -c Release       → 0 Warning(s), 0 Error(s)
```

(Первый параллельный прогон LinuxOps дал CS2012 — файл DLL занят другим процессом сборки; повтор отдельно — чисто. Новых предупреждений компилятора нет.)

---

## Итог для приёмки

Блок 0.7.16 (Browser + бренд) на стенде в целом работает: роли, пустой список, сеансы, предел, просмотр/закрытие чужого, бренд, «Из аудита» с пропуском `from=`.  
Критичные находки ревью — **root helper `browser-ctl.sh` (инъекция URL / path traversal id / stop без валидации имени)** и пробелы OSV/SVG/base-users scope; их править автору, не проверяющему.
