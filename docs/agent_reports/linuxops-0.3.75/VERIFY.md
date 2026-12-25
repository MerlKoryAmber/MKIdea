# LinuxOps 0.3.75 — независимая проверка «Mail», переписка между списками

**Когда:** 25.12.2026, 20:12–20:34 МСК  
**Исполнитель:** Cursor (только проверка; код проекта не менялся, не коммитилось, `dist` не запускался)  
**ТЗ:** `docs/linuxops/TASK-cursor-verify-0.3.75.md`  
**Скриншоты:** `docs/agent_reports/linuxops-0.3.75/shots/`  
**Снимки ящиков и diff:** `docs/agent_reports/linuxops-0.3.75/snaps/`

## Среда

| Что | Где |
|---|---|
| Окно | копия `docs/agent_reports/linuxops-0.3.75/app/LinuxOps.exe`, FileVersion **0.3.75.0**, из рабочей копии lo75 с подключением |
| Exchange | `exchange.merl.loc`, учётка `MERL\svc-mailsearch`, ящики `lo-mail1/2/3@merl.loc`, группа `lo-mailgroup@merl.loc` |
| Пароль | Import-Clixml из файла ТЗ, в файлы и отчёт не писался |
| Исходные письма | снимок `snaps/00-baseline-wide.txt`: 88 писем (Поставка 11, Pairprobe 17, Twinprobe 4 и остальные). После всех удалений: `snaps/95-final-wide.txt` — все 88 на месте, папка и ящик те же |
| Удаления | только мягкие, только темы `Cursorprobe…`. Лишнего не ушло: остановка по «ушло чужое» не потребовалась |

## Таблица

| Проверка | Что сделано | Что получилось | Итог |
|---|---|---|---|
| 1. Код | `MailPair.Merge`, поиск, окно удаления, `Delete` в ядре, пропуск письма без `.eml` | Склейка по Message-ID + тема + время отправки. Два разных письма с одинаковыми тремя полями становятся одной строкой и удаляются вместе. Остальные пункты ТЗ по коду сходятся с живыми прогонами 4а–4е, 4и, 4к | **ОШИБКА** (склейка) |
| 2. Тесты | `dotnet test src/LinuxOps.Web.Tests` | Passed 281 / 281. Тест `Merge_OneRowPerLetter…` берёт разное время отправки; случай «то же время» не покрыт | **OK** (тесты зелёные; дыра в покрытии — в находке) |
| 3. Живой поиск | Отправлены Cursorprobe 01–11, del-*, plain, twin-*. Сверка API `cursor-pair` и окна | Кому, копия, скрытая копия, два адресата второго списка, группа с галкой («через lo-mailgroup»), группа+лично, ответ, пересечение списков — найдены. Себе, похожий адрес `xlo-mail2@…`, группа без галки, пересылка 2→3 при списках 1\|2,3 — не показаны | **OK** |
| 4а | Одна строка del-a, все ящики | Ушли 2 копии del-a в восстановимые | **OK** |
| 4б | del-b, снят lo-mail1 | Ушла только копия Inbox lo-mail2; в lo-mail1 Sent Items письмо осталось, строка указывает на него | **OK** |
| 4в | del-c1 и del-c2, снят lo-mail3 | Ушли 3 копии из mail1/mail2; Sent Items lo-mail3 у del-c2 остался, строка осталась за ним | **OK** |
| 4г | «Отметить все» минус del-d2 | Ушёл только del-d1 (2 копии), del-d2 на месте | **OK** |
| 4д | del-e в Inbox и в папке Cursorprobe у lo-mail2 плюс Sent у lo-mail1 | Ушли все 3 копии | **OK** |
| 4е | Повторное удаление оставшейся копии del-b | Ушла оставшаяся копия Sent Items lo-mail1 | **OK** |
| 4ж, разное время | twin-diff: один Message-ID и тема, время разное | Две строки. Удаление одной строки убрало одно письмо, второе осталось в Inbox | **OK** |
| 4ж, одно время | twin-same: один Message-ID, тема и время, тела «номер 1» и «номер 2» | Одна строка, сводка «копиями: 2». Окно: «Писем: 2, ящиков: 1 (разных писем: 1)». Ушли **оба** письма | **ОШИБКА** |
| 4з | Неверное число; все ящики сняты | Кнопка «Удалить» неактивна в обоих случаях | **OK** |
| 4и | «Отмена» на del-i | Diff: без изменений, 142 письма | **OK** |
| 4к | del-j с копией `.eml` | Удалено 2, файлов `.eml` 2, `index.csv` без ошибок | **OK** |
| 5. Обычный поиск | Без галки пары: 50 отправителей + тема plain; столбец «Получатель»; удаление одной копии 01 to | Найдено 2 письма plain, «Найдено 0» нет. Столбец «Получатель» есть. Ушла только отмеченная копия Sent Items lo-mail1 | **OK** |
| 6. Запрос, отчёты, темы, 1080 | Сохранить запрос с галкой, «Новый запрос», вернуть; HTML и CSV; ночная и дневная; ширина 1080 | Запрос `Cursorprobe-query` сохранил With, WithGroups, тему. После «Новый запрос» поля пустые, галка снята. Возврат восстановил галку, группы, списки и тему. HTML: столбцы «Направление» и «Получатель». CSV: «Кому» и «Направление». Обе темы на вкладке Mail. При 1080×780 кнопки переносятся на вторую строку, колонки списка на месте | **OK** |

Удаления 4а–4е, 4и, 4к, обычный поиск и шаг 6 чужих писем не трогали. Исходные 88 писем после финального снимка совпали с baseline по ItemId, папке и признаку восстановимых.

## Находки

### 1. Критично для удаления: два разных письма склеиваются в одну строку

> **Исправлено после отчёта (Claude, 25.12.2026):** перед склейкой сверяются текст и вложения (`MailSearch.Content.cs`). Три письма с одной секундой отправки — три строки, удаление одной убрало одно письмо.

**Где:** `src/LinuxOps.Core/Services/Mail/MailPair.cs`, строки 90–101 (`Merge`). Ключ: Message-ID + тема + `Sent`. Комментарий в коде сам говорит, что бывают программы с одинаковыми Message-ID и темой у разных писем; время добавлено как отличие. Если время тоже совпало, отличия нет.

Окно удаления считает все элементы строки копиями одного письма: `src/LinuxOps/Views/MailDialogs.cs`, строки 45–50 и 112. Сводка пишет «разных писем: 1», хотя писем два. Удаление строки забирает оба: `MailViewModel.Actions.cs`, `plan.Hits` — все копии отмеченных ящиков.

**Как повторить:** в Inbox `lo-mail2` положить два письма с одним Message-ID `<cursor-twin-same@merl.loc>`, темой `Cursorprobe twin-same` и одним `Date`, тела разные. Поиск: где `lo-mail1`, второй список `lo-mail2`, тема twin-same. В списке одна строка. Отметить её, в окне удаления оставить lo-mail2, ввести 2. Оба письма уходят в восстановимые. Снимки: `shots/10-twin-same.png`, `shots/11-twin-same-dialog.png`. Diff: `snaps/diff-g-same.txt`.

**Чем грозит:** удаляется письмо, которое оператор не видел отдельной строкой. Подтверждение числом не спасает: число 2 выглядит как «две копии одного письма». В деталях строки видно тело только главной копии («twin-same номер 1»).

Контроль: те же Message-ID и тема, время разное (`twin-diff`) — две строки, удаление одной строки второе письмо не трогает.

### 2. Замечаний ниже критичных по сценарию удаления нет

Живые прогоны 4а–4е и обычное удаление одной копии: снятый ящик не удаляется; неотмеченная строка не удаляется; после частичного удаления строка указывает на оставшуюся копию с тем же Message-ID; «Отмена» ничего не двигает; число файлов `.eml` равно числу удалённых.

## Что смотрели в коде и не воспроизводили вживую

- Письмо без копии `.eml` не удаляется: `MailViewModel.Actions.cs` строки 148–151, пропуск по `ReferenceEquals` той же ссылки `MailHit`, что вернул `ExportEml`. Успешная выгрузка проверена (4к). Сбой выгрузки (нет прав на папку, обрыв) в этом прогоне не устраивали — **не проверено**.
- Ошибка одного письма, приписанная другому: `MailActions.Delete` сопоставляет ответы Exchange по индексу в порции одного ящика (строка 82). Порции идут по ящикам, в порции до 50 писем. Ответы в этом прогоне были успешными; перестановку ответов Exchange не вызывали — **не проверено**.
- Чужая копия в строке при скрытой копии: копия BCC у lo-mail2 приклеилась к строке 03 bcc (в строке три места: Inbox и Sent у mail1, Inbox у mail2). Это ожидаемая склейка одного письма. Отдельного случая «чужое письмо попало в Copies» на обычных Cursorprobe не было; случай twin-same — та же склейка, находка 1.

## Не проверялось

- Большие ящики, вложенные группы рассылки, Exchange 2019 — как в CURRENT 0.3.75.
- Безвозвратное удаление.
- Удаление вложений.
- Сбой сохранения `.eml` перед удалением.
- Порция DeleteItem, где Exchange вернул ошибку не на то письмо.

Окна LinuxOps закрыты. Оставшиеся Cursorprobe (кроме уже удалённых в проверке) в ящиках не трогались: ТЗ разрешает удалять только письма этой проверки и не требует убирать остаток.

## Diff по каждому удалению

Снимки: все письма трёх ящиков, архив и восстановимые. «Исчезло N» — письмо ушло из обычной папки; «появилось R» — оно же в восстановимых. Чужих тем в diff нет.

### Отмена (4и), `snaps/diff-cancel.txt`

```
без изменений: 142
```

### 4а, `snaps/diff-a.txt`

```
исчезло  N | lo-mail2@merl.loc | Inbox | Cursorprobe del-a
исчезло  N | lo-mail1@merl.loc | Sent Items | Cursorprobe del-a
появилось R | lo-mail2@merl.loc | Recoverable Items/Deletions | Cursorprobe del-a
появилось R | lo-mail1@merl.loc | Recoverable Items/Deletions | Cursorprobe del-a
без изменений: 140
```

### 4б, `snaps/diff-b.txt`

```
исчезло  N | lo-mail2@merl.loc | Inbox | Cursorprobe del-b
появилось R | lo-mail2@merl.loc | Recoverable Items/Deletions | Cursorprobe del-b
без изменений: 141
```

### 4е, `snaps/diff-f.txt`

```
исчезло  N | lo-mail1@merl.loc | Sent Items | Cursorprobe del-b
появилось R | lo-mail1@merl.loc | Recoverable Items/Deletions | Cursorprobe del-b
без изменений: 141
```

### 4в, `snaps/diff-c.txt`

```
исчезло  N | lo-mail2@merl.loc | Inbox | Cursorprobe del-c1
исчезло  N | lo-mail1@merl.loc | Sent Items | Cursorprobe del-c1
исчезло  N | lo-mail1@merl.loc | Inbox | Cursorprobe del-c2
появилось R | lo-mail2@merl.loc | Recoverable Items/Deletions | Cursorprobe del-c1
появилось R | lo-mail1@merl.loc | Recoverable Items/Deletions | Cursorprobe del-c2
появилось R | lo-mail1@merl.loc | Recoverable Items/Deletions | Cursorprobe del-c1
без изменений: 139
```

### 4г, `snaps/diff-d.txt`

```
исчезло  N | lo-mail2@merl.loc | Inbox | Cursorprobe del-d1
исчезло  N | lo-mail1@merl.loc | Sent Items | Cursorprobe del-d1
появилось R | lo-mail2@merl.loc | Recoverable Items/Deletions | Cursorprobe del-d1
появилось R | lo-mail1@merl.loc | Recoverable Items/Deletions | Cursorprobe del-d1
без изменений: 140
```

### 4д, `snaps/diff-e.txt`

```
исчезло  N | lo-mail2@merl.loc | Inbox | Cursorprobe del-e
исчезло  N | lo-mail2@merl.loc | Cursorprobe folder | Cursorprobe del-e
исчезло  N | lo-mail1@merl.loc | Sent Items | Cursorprobe del-e
появилось R | lo-mail2@merl.loc | Recoverable Items/Deletions | Cursorprobe del-e
появилось R | lo-mail2@merl.loc | Recoverable Items/Deletions | Cursorprobe del-e
появилось R | lo-mail1@merl.loc | Recoverable Items/Deletions | Cursorprobe del-e
без изменений: 139
```

### 4ж, разное время, `snaps/diff-g-diff.txt`

```
исчезло  N | lo-mail2@merl.loc | Inbox | Cursorprobe twin-diff
появилось R | lo-mail2@merl.loc | Recoverable Items/Deletions | Cursorprobe twin-diff
без изменений: 141
```

### 4ж, одно время, `snaps/diff-g-same.txt`

```
исчезло  N | lo-mail2@merl.loc | Inbox | Cursorprobe twin-same
исчезло  N | lo-mail2@merl.loc | Inbox | Cursorprobe twin-same
появилось R | lo-mail2@merl.loc | Recoverable Items/Deletions | Cursorprobe twin-same
появилось R | lo-mail2@merl.loc | Recoverable Items/Deletions | Cursorprobe twin-same
без изменений: 140
```

До удаления в Inbox lo-mail2 лежали два разных ItemId с темой twin-same (`snaps/82-before-g-same.txt`). После — оба в восстановимых.

### 4к, `snaps/diff-j.txt`

```
исчезло  N | lo-mail2@merl.loc | Inbox | Cursorprobe del-j
исчезло  N | lo-mail1@merl.loc | Sent Items | Cursorprobe del-j
появилось R | lo-mail2@merl.loc | Recoverable Items/Deletions | Cursorprobe del-j
появилось R | lo-mail1@merl.loc | Recoverable Items/Deletions | Cursorprobe del-j
без изменений: 140
```

Копии: `eml/mail-20261225-202710/` — два `.eml`.

### Обычный поиск, удаление одной копии, `snaps/diff-plain.txt`

```
исчезло  N | lo-mail1@merl.loc | Sent Items | Cursorprobe 01 to
появилось R | lo-mail1@merl.loc | Recoverable Items/Deletions | Cursorprobe 01 to
без изменений: 141
```

Копия Inbox lo-mail2 у `Cursorprobe 01 to` осталась.

### Финал относительно исходных 88 писем

`00-baseline-wide.txt` → `95-final-wide.txt`: пропало исходных ItemId **0**, изменилась папка у исходных **0**. Новых ItemId 54 — все Cursorprobe этой проверки (часть уже в восстановимых после сценариев удаления).
