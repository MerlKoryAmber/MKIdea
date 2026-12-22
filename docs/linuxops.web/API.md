# LinuxOps Web — интеграция с API

Внешний сервис по токену запускает действия на хостах Linux и забирает результат:

- **чтение** — встроенные действия, которые собирают информацию (версии ПО и CVE, доступные обновления, учётки, прокси);
- **установка обновлений** (с 0.7.42) — всех сразу или только названных пакетов, на одном хосте или на многих. Нужно отдельное право «API: ставить обновления»; без него эти действия не видны и не запускаются.
- **отчёты проектов** (с 0.7.44) — готовые результаты вкладки Projects: уязвимости и обновления зависимостей в репозиториях GitHub и GitLab. Нужно отдельное право «API: читать отчёты проектов»; прав на хосты не нужно.

Прочие действия, которые что-то меняют, через API недоступны.

- Адрес: `https://<сервер LinuxOps Web>/api/v1`.
- Машинное описание (OpenAPI 3.0) — `GET /api/v1/openapi.json`, без токена. Файл в репозитории: `src/LinuxOps.Web/wwwroot/api/openapi.json`.
- Код: `src/LinuxOps.Web/Services/Api/` — `ApiEndpoints.cs` (маршруты и вход), `ApiJobs.cs` (запуск и лимиты).

## 1. Подготовка в панели (делает «Админ»)

1. ⚙ → «Сервисы API» → имя (латиница, цифры, `. _ -`; например `svc-siem`) и назначение → «Завести и выдать токен».
2. Токен `lo_…` показывается **один раз**. Положите его в хранилище секретов сервиса. В LinuxOps хранится только хэш, восстановить токен нельзя — только выпустить новый.
3. ⚙ → «Права» → «Назначения» → «сервису API» → учётка → роль на хост или папку. Права в роли:
   - «Видеть хосты» — хост попадает в `/hosts`; нужно всегда;
   - «Опрос и Dry-run» — на хосте можно запускать действия чтения;
   - «API: ставить обновления» — на хосте можно ставить обновления. Во встроенных ролях оно есть только у «Админ»: заведите свою роль (⚙ → «Права» → «Роли»), например «API-обновления» с правами «Видеть хосты», «Опрос и Dry-run» и «API: ставить обновления», и назначайте её только на те папки, где сервису можно менять хосты. Право «Применять» установку через API не открывает.
   - «API: читать отчёты проектов» — методы `/projects` и `/projects/report`. Действует только из назначения на «всё». Из встроенных ролей есть лишь у «Админ»: для сервиса, которому нужны только отчёты, заведите свою роль с одним этим правом. **Учтите:** оно открывает отчёты всех проектов, и в них могут быть имена хостов и контейнеров, если у проекта заданы развёртывания.
4. Ключ SSH каждого хоста должен быть уже подтверждён в панели. Через API подтвердить его некому — хост с новым ключом не проверится.

Управление учёткой там же:
- «Новый токен» — старый перестаёт работать сразу;
- «Выключить» — все запросы получают `401`;
- «Удалить» — снимаются и её назначения.

## 2. Вход

Каждый запрос — с заголовком `Authorization: Bearer lo_…`. Cookie панели не принимаются.

Всё, что делает учётка, пишется в History и аудит от имени `api:<учётка> (<IP>)`. Там же — отказы, но не чаще раза в минуту с одного адреса или от одной учётки.

## 3. Порядок работы

```
GET  /actions        что можно запустить
GET  /hosts          где можно запустить (id хостов)
POST /jobs           запустить → 202 и id задания (установка — с "apply": true)
GET  /jobs/{id}      опрашивать, пока status = running; потом — результаты
```

### curl

```bash
T='lo_…'; U='https://linuxops-web/api/v1'
curl -s -H "Authorization: Bearer $T" "$U/actions"
curl -s -H "Authorization: Bearer $T" "$U/hosts"
curl -s -H "Authorization: Bearer $T" -H 'Content-Type: application/json' \
     -d '{"action":"versions-check","hosts":["<id хоста>"],"params":{"UPD_CVE":"да"}}' "$U/jobs"
curl -s -H "Authorization: Bearer $T" "$U/jobs/<id задания>"
```

### PowerShell

```powershell
$h = @{ Authorization = "Bearer $env:LINUXOPS_TOKEN" }
$u = 'https://linuxops-web/api/v1'
$hosts = Invoke-RestMethod "$u/hosts" -Headers $h | Where-Object can_run
$body = @{ action = 'versions-check'; hosts = @($hosts.id) } | ConvertTo-Json
$job = Invoke-RestMethod "$u/jobs" -Method Post -Headers $h -ContentType 'application/json; charset=utf-8' -Body $body
do { Start-Sleep 10; $job = Invoke-RestMethod "$u/jobs/$($job.id)" -Headers $h } while ($job.status -eq 'running')
$job.results | Select-Object host, status, summary
```

Опрашивать раз в 5–15 секунд. Время действия ограничено его `timeout_seconds` (до 300 с у «Версий ПО», до 1800 с у установки обновлений — на каждый хост).

## 4. Установка обновлений

| Что | `action` | `params` |
|---|---|---|
| Все обновления хоста | `install-updates` | — |
| Только определённое ПО | `update-selected` | `UPD_PKGS` — имена пакетов через пробел, от 1 до 100 |

`"apply"` решает, что будет сделано:

- нет или `false` — **предпросмотр**: что поставится, на хосте ничего не меняется;
- `true` — **установка**.

Оба действия принимают до 50 хостов в одном задании; одновременно идут до 4 хостов, остальные ждут внутри задания.

### Порядок

1. `check-updates` или `versions-check` — узнать, что обновлять. Имя пакета для `UPD_PKGS` — поле `package` в `report.items[]` у `versions-check`; берите строки с пустым `container` и непустым `update`. ПО внутри контейнеров так не обновляется — оно меняется пересборкой образа.
2. Задание без `apply` — предпросмотр. Проверьте `report.changes[]` и `report.removal_count` (сколько пакетов удалится).
3. То же задание с `"apply": true` — установка.
4. `report.restart_services[]` — службы, которые ещё работают на старых файлах. Через API они не перезапускаются: это делает человек.
5. `versions-check` ещё раз — новые версии попадут и в Vulnerabilities панели.

### curl

```bash
# всё сразу на двух хостах: предпросмотр, потом установка
curl -s -H "Authorization: Bearer $T" -H 'Content-Type: application/json' \
     -d '{"action":"install-updates","hosts":["<id 1>","<id 2>"]}' "$U/jobs"
curl -s -H "Authorization: Bearer $T" -H 'Content-Type: application/json' \
     -d '{"action":"install-updates","hosts":["<id 1>","<id 2>"],"apply":true}' "$U/jobs"

# только nginx и openssl
curl -s -H "Authorization: Bearer $T" -H 'Content-Type: application/json' \
     -d '{"action":"update-selected","hosts":["<id 1>","<id 2>"],"params":{"UPD_PKGS":"nginx openssl"},"apply":true}' "$U/jobs"
```

### PowerShell: обновить nginx везде, где он есть и где разрешено

```powershell
$ids = @((Invoke-RestMethod "$u/hosts" -Headers $h | Where-Object can_update).id)
$req = @{ action = 'update-selected'; hosts = $ids; params = @{ UPD_PKGS = 'nginx' }; apply = $true } | ConvertTo-Json
$job = Invoke-RestMethod "$u/jobs" -Method Post -Headers $h -ContentType 'application/json; charset=utf-8' -Body $req
do { Start-Sleep 10; $job = Invoke-RestMethod "$u/jobs/$($job.id)" -Headers $h } while ($job.status -eq 'running')
$job.results | Select-Object host, status, summary, @{ n = 'restart'; e = { $_.report.restart_services -join ', ' } }
```

Для первого раза уберите `apply = $true` — придёт предпросмотр.

### Что важно знать

- `update-selected` обновляет названный пакет и пакеты той же сборки (к `openssl` — `openssl-libs`, к `php-fpm` — `php-common`, `php-cli`…) и то, что нужно им по зависимостям.
- Новое ПО не ставится: пакет, которого на хосте нет, пропускается и попадает в `report.missing[]`. Поэтому один список можно слать на разные хосты.
- Имена — только латиница, цифры и `. _ + : -`; маски (`nginx*`) и ключи (`--…`) не принимаются — `400`.
- На Debian и Ubuntu установка берёт списки пакетов, которые уже есть на хосте. Сначала запустите `check-updates` — он их обновит.
- Не отвечает один из репозиториев хоста — dnf не ставит ничего: хост получит `FAIL`, причина — в `summary` и `output`.
- Свои правки в файлах настроек apt не затирает (`--force-confold`), dnf кладёт новый вариант рядом (`.rpmnew`).
- Хост не перезагружается, даже если обновилось ядро. Но сам пакет при установке может перезапустить свою службу.
- `install-updates` обновляет и podman / docker. Работающие контейнеры после этого могут стать «unhealthy» до своего перезапуска — на хостах с контейнерами ставьте в окно обслуживания и проверяйте их после.
- Задание с `apply` не отменяется. Если LinuxOps Web перезапустили посреди установки, задание станет `failed` — проверьте хост: `versions-check` покажет, что успело обновиться.

## 5. Методы

### `GET /projects`

Проекты вкладки Projects и итоги последней проверки, без пакетов. Только чтение сохранённого: ни проверку, ни опрос хостов метод не запускает. Проверяют проекты люди на вкладке Projects.

```bash
curl -s -H "Authorization: Bearer $T" "$U/projects"
```

```json
[
  {
    "key": "gitlab:git.example.ru/group/app", "source": "gitlab", "server": "https://git.example.ru", "repo": "group/app",
    "has_report": true, "last_error": "",
    "branch": "master", "commit": "99bb744", "checked_at": "2026-12-22T12:09:00Z",
    "summary": "Пакетов: 22, образов: 1 · уязвимы: 1 (серьёзно: 1) · устарели: 2",
    "vuln_packages": 1, "serious_packages": 1, "outdated_packages": 2, "bad_images": 0, "problems_count": 1
  },
  {
    "key": "gitlab:git.example.ru/group/new", "source": "gitlab", "server": "https://git.example.ru", "repo": "group/new",
    "has_report": false, "last_error": ""
  }
]
```

- `source` — `github` или `gitlab`; `server` — адрес GitLab, у GitHub пусто.
- `has_report: false` — проект ещё не проверялся, полей с `branch` и дальше нет.
- `last_error` — последняя проверка не удалась, и показан прежний отчёт. После перезапуска службы поле пустое до следующей проверки.
- `stale_since` — есть, только если часть ответов баз взята из кэша: с какого времени.
- Насколько отчёт свежий, смотрите по `checked_at`: по расписанию проекты не проверяются.

### `GET /projects/report?key=<key>`

Отчёт одного проекта. `key` — из `/projects`, **с URL-кодированием** (в нём есть `/` и `:`); регистр не важен.

```bash
curl -s -G -H "Authorization: Bearer $T" --data-urlencode "key=gitlab:git.example.ru/group/app" "$U/projects/report"
```

```powershell
$key = [uri]::EscapeDataString('gitlab:git.example.ru/group/app')
(Invoke-RestMethod "$u/projects/report?key=$key" -Headers $h).items | Where-Object severity -eq 'bad' | Select-Object name, version, fix_to
```

Те же поля, что в списке, и ещё:

```json
{
  "files": ["src/requirements.txt"],
  "problems": ["последняя версия не получена для 16 пакетов (реестр не ответил)"],
  "items": [ {
    "eco": "PyPI", "name": "cryptography", "version": "49.0.0", "spec": ">=49.0.0", "range": true, "direct": true, "dev": false,
    "where": "src/requirements.txt", "from_host": false,
    "latest": "51.0.1", "latest_same": "", "next_platform": false, "fix_to": "50.0.0",
    "severity": "bad", "state_text": "…", "note": "",
    "vulns": [ { "id": "GHSA-…", "cve": "CVE-…", "also": "", "severity": "HIGH", "score": 7.5, "kev": false, "serious": true, "fixed": "50.0.0", "summary": "…" } ]
  } ]
}
```

- `items[]` — все пакеты и образы Docker, а не только «Требуют внимания». `severity`: `bad` | `warn` | `ok` | `none`; `fix_to` — версия, закрывающая все известные уязвимости.
- `range: true` — в файле задан диапазон (`spec`), проверена его нижняя граница `version`.
- `from_host: true` — пакет найден на хосте, где проект развёрнут; `where` — «хост · контейнер» или файл на хосте. Имена хостов бывают и в `problems`. Сам список развёртываний и токены GitHub и GitLab не выдаются.
- `vulns[].serious` — есть в CISA KEV, `CRITICAL` или `HIGH` (без уровня — CVSS от 7).
- Знаки `<`, `>`, `&`, `+` в строках приходят как `\u003E` и т. п. — любой разбор JSON их вернёт.

Чтение и отказы пишутся в аудит не чаще раза в минуту на учётку и метод (чтение и отказ считаются отдельно).

### `GET /actions`

Действия, доступные учётке. Чтение видно всем, установка обновлений — если право «API: ставить обновления» есть хотя бы на один хост:

| id | Что | Параметры |
|---|---|---|
| `check-updates` | доступные обновления пакетов (apt / dnf / zypper) | — |
| `list-users` | аудит учёток: sudo, блокировки, ключи SSH | — |
| `proxy-check` | прокси пакетного менеджера и окружения, доступен ли репозиторий | — |
| `versions-check` | версии nginx, PHP, OpenSSL, OpenSSH, СУБД и др. на хосте и в контейнерах; обновления пакетов; сверка CVE | `UPD_CVE` — `да` / `нет`, по умолчанию `да` |
| `install-updates` | **меняет хост:** поставить все обновления | — |
| `update-selected` | **меняет хост:** обновить только названные пакеты | `UPD_PKGS` — имена через пробел, обязательно |

Поля: `id`, `name`, `description`, `distros`, `timeout_seconds`, `changes` (`true` — меняет хост, нужен `"apply": true`), `params[]` (`name`, `label`, `kind` — `bool` или `text`, `default`). Значения `bool` — строки `да` / `нет`.

Параметр `UPD_VIA_PC` (туннель в интернет через сервер для хостов без выхода) через API закрыт. Его включает только человек в панели, по согласованию с ИБ.

### `GET /hosts`

Хосты Linux, которые видит учётка: `id`, `name`, `address`, `port`, `folder` (`Отдел А / Отдел Б`), `can_run` — можно ли запускать чтение, `can_update` — можно ли ставить обновления.

### `POST /jobs`

```json
{ "action": "versions-check", "hosts": ["<id>", "<id>"], "params": { "UPD_CVE": "нет" } }
```

- `hosts` — от 1 до 50 id из `/hosts`.
- `params` — только объявленные у действия. Чего нет — берётся значение по умолчанию.
- Ответ `202` — задание без результатов, `status: running`.
- `apply` — `true` или `false`, по умолчанию `false`. Только для `install-updates` и `update-selected`; `true` у действия чтения — `400`.

### `GET /jobs`

До 50 последних заданий учётки, свежие сверху, без результатов. Задания хранятся 7 дней.

### `GET /jobs/{id}`

Задание с результатами. Чужое задание — `404`, как несуществующее.

```json
{
  "id": "4f1bc53c…", "client": "svc-siem", "action": "versions-check", "action_name": "Версии ПО: nginx, PHP… и контейнеры", "apply": false,
  "params": { "UPD_VIA_PC": "нет", "UPD_CVE": "да" }, "hosts": ["vm-188"],
  "status": "done", "message": "0 OK, 1 WARN, 0 FAIL, 0 SKIP",
  "started": "2026-11-22T11:07:02Z", "finished": "2026-11-22T11:08:10Z",
  "results": [ {
    "host_id": "…", "host": "vm-188", "status": "WARN",
    "summary": "nginx 1.20.1, OpenSSL 3.5.9, … · внимание: 1 (…) · есть новее: 1 (…)",
    "reasons": [
      "OpenSSL 3.0.13 в web — ветка 3.0 без поддержки с 07.09.2026",
      "Python 3.9.25 — есть обновление 3.9.25-18.el9"
    ],
    "connect": "SSH OK · CentOS Stream 9 (rhel)",
    "output": "<вывод с хоста>",
    "report": { "…": "…" }
  } ]
}
```

- `status` задания: `running` | `done` | `failed`. `failed` — сбой самого задания (в том числе «прервано: служба перезапускалась»), текст в `message`.
- `reasons` хоста (с 0.7.45) — за что `WARN`, `FAIL` или `SKIP`, по строке на причину; у `OK` пусто. У `versions-check` `WARN` не ошибка: опрос прошёл, есть замечания.
- `apply` — была ли это установка.
- `status` хоста: `OK` | `WARN` | `FAIL` | `SKIP`. У `update-selected` `WARN` — обновилось, но службам нужен перезапуск; у предпросмотра `install-updates` — вывод менеджера пакетов не разобран, смотрите `output`. `SKIP` — хост занят другим действием (`занят: <кто>, <что>`) или тот же адрес и порт уже есть в задании под другим именем.
- Время — UTC, ISO 8601. Имена полей — `snake_case`, кириллица без `\u`.

### `report` — разобранный отчёт

Есть у `versions-check`, `list-users`, `proxy-check` и `update-selected`. У `check-updates` и `install-updates` его нет — смотрите `summary` и `output`. Основные поля:

- **versions-check:**
  - `host`, `package_manager`, `security_info`, `update_error`;
  - `items[]` — `container` (пусто — сам хост), `product`, `version`, `package`, `package_version`, `update`, `security_update`, `severity` (`bad` | `warn` | `ok` | `none`), `state_text`;
  - у каждого из `items[]` — CVE: `cve_level` (`now` — закрыть сейчас, `plan`, `ok`, `none`), `cves[]` (`id`, `score`, `network`, `kev`, `epss`, `level`, `fix`, `title`), `cve_note`;
  - `containers[]` (`name`, `image`, `runtime`, `mode`), `bad_count`, `warn_count`, `cve_done`, `cve_errors`.
- **list-users:** учётки (`login`, `uid`, `home`, `shell`, `groups`, `sudo`, `password`, `expired`) и их ключи SSH (`type`, `bits`, `fingerprint`, `comment`, `file`).
- **proxy-check:** `host`, `package_manager`, `proxy`, где он прописан, `repo_url`, `repo_code`.
- **update-selected:**
  - `host`, `package_manager`, `preview` (`true` — предпросмотр), `nothing_to_do`, `exit_code`, `error`;
  - `packages[]` — что обновлялось вместе с пакетами той же сборки, `missing[]` — чего на хосте нет;
  - `changes[]` (`section` — «обновление», «установка», «зависимость», «удаление»…, `name`, `version`) и `removal_count` — в предпросмотре;
  - `installed[]` (`name`, `version`) — что действительно обновилось и новая версия (пусто и `nothing_to_do: true` — всё уже было свежим), `restart_services[]` — кому нужен перезапуск.

Набор полей отчёта может расширяться. Неизвестные поля пропускайте.

## 6. Ошибки

Тело ошибки: `{"error":{"code":"…","message":"…"}}`.

| HTTP | code | Когда |
|---|---|---|
| 400 | `bad_request` | у `/projects/report` нет `key`; нет `action`, не JSON, хостов 0 или больше 50, у действия нет такого параметра, `apply` у действия чтения, `UPD_PKGS` пуст или с недопустимым именем |
| 401 | `unauthorized` | нет токена, токен неверный или учётка выключена |
| 403 | `no_access` | у учётки нет назначений |
| 403 | `action_not_readonly` | действие меняет хост (кроме установки обновлений) или не встроенное |
| 403 | `param_forbidden` | параметр закрыт для API (`UPD_VIA_PC`) |
| 403 | `forbidden` | на хосте нет права: «Опрос и Dry-run» для чтения, «API: ставить обновления» для обновлений (и для их предпросмотра); нет «API: читать отчёты проектов» на «всё» — для `/projects` и `/projects/report`, даже если такого проекта нет |
| 404 | `action_not_found` / `host_not_found` / `job_not_found` | нет такого (или учётка его не видит) |
| 404 | `project_not_found` | проекта с таким `key` нет |
| 429 | `too_many_jobs` | у учётки уже идут 3 задания — дождитесь окончания |
| 503 | `store_busy` | задание не записалось — повторите позже |

## 7. Ограничения

- Проекты — только чтение отчётов: запустить проверку, добавить или убрать проект через API нельзя.
- Только встроенные действия «только чтение» и установка обновлений. Перезапуск служб, перезагрузка, прокси, пользователи, свои действия каталога и PowerShell через API недоступны.
- До 3 одновременно идущих заданий на учётку, до 50 хостов в задании. Задание, где все хосты получили `SKIP`, заканчивается сразу и место не занимает. Ограничения частоты запросов нет — не опрашивайте чаще раза в 5 секунд.
- На время задания хосты под замком, как у людей. Занятый хост — `SKIP`, а не очередь: запустите позже.
- Результат «Версий ПО» попадает и в «Парк» панели от имени учётки.
- Сверка CVE идёт с сервера LinuxOps (нужен его выход в интернет). Наружу уходят только имена пакетов, версии и номера CVE.
