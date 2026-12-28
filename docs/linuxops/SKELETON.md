# LinuxOps — скелет

## Контуры

| Контур | Содержимое |
|--------|------------|
| Inventory | дерево: хосты Linux, сетевые устройства (Cisco/F5/Check Point, `DistroHint` `net-*`), хосты Windows (RDP) и vCenter по папкам (вложенные, сворачиваются, перетаскивание мышью) → defaults.json (испорченный файл откладывается в `LinuxOps.defaults.broken-<время>.json` с предупреждением при старте; занятый — только чтение; запись атомарная через .tmp) |
| Actions | дерево ресурсов с галочками (у папки — все внутри) · каталог · план · редактор действия; Bash по SSH на хостах Linux, «Версии ПО» ещё и для сетевых (прошивка + CVE), PowerShell на отмеченных vCenter |
| SSH Files | дерево хостов Linux (без vCenter, Windows и сетевых) + SFTP dual-pane + terminal command; sudo — просмотр чужих папок от root |
| Подключения | дерево хостов Linux, сетевых устройств и Windows (без vCenter), общие вкладки сессий: SSH — xterm-эмулятор (`TerminalScreen` + `TerminalCanvas`), мышь для mc/htop; RDP — встроенный mstscax (`RdpControl` в `WindowsFormsHost`), окно подключения при каждом входе, Remote Credential Guard / Restricted Admin — галочки, с ними вход текущей учёткой Windows без логина и пароля; `app.manifest` подключает Common Controls 6 (без него mstscax падает на TaskDialogIndirect); класс клиента — первый, что реально создаётся, из MsRdpClient10, MsRdpClient9 (в Windows 10 1809 CLSID 10 зарегистрирован, но не создаётся) |
| PowerShell | как VS Code: скрипты (AvalonEdit, подсказки по мере набора, Ctrl+F, автоотступ) + настоящая консоль PowerShell с PSReadLine (ConPTY): список подсказок у курсора, серый хвост из истории; F5/F8 — в эту консоль; «vSphere…» — модули PowerCLI |
| History | LinuxOps.history.json |

## Процессы

- `LinuxOps.exe` — WPF, .NET 8, single-file. Логика (SSH, план, каталог, «Версии ПО», CVE, обновление, учётки, прокси, история) — в проекте `src/LinuxOps.Core` (net8.0), общем с веб-версией (`docs/linuxops.web/SKELETON.md`); вопросы ядра к пользователю — `IUserPrompts` → `WpfPrompts`.
- `pwsh\LinuxOps.PsHost.exe` — движок PowerShell 7.4 (`Microsoft.PowerShell.SDK`), отдельный процесс: модули (PowerCLI) не делят сборки с LinuxOps, зависший вызов снимается вместе с процессом. Связь — анонимные каналы, строки JSON (`PsProtocol`). Встроенные модули PowerShell — `pwsh\Modules` ($PSHOME).
- `LinuxOps.PsHost.exe --console --suggest <канал>` — консоль вкладки PowerShell: `ConsoleShell.Start` (как pwsh.exe) с PSReadLine 2.3.6 (`pwsh\Modules\PSReadLine`, вложен в репозиторий) внутри псевдоконсоли Windows (ConPTY). Предиктор `CompletionPredictor` шлёт дополнения набранной строки по именованному каналу, список рисует LinuxOps.
- `Modules\` рядом с LinuxOps.exe — модули пользователя (PowerCLI), первыми в PSModulePath. Переносится вместе с папкой LinuxOps на машины без интернета.

## Ключевые типы

- `SshRunner` / `SshAuth` (пароль — `SshPasswordAuth`: password и keyboard-interactive) / `SftpBrowser`
- `PlanRunner` — план параллельно (до 4 хостов), отмена и прогресс
- `UserProvisioning` + `AddUserWindow` — учётка на отмеченных хостах; с ключом и sudo — `/etc/sudoers.d/linuxops-<логин>` NOPASSWD, без ключа — группа sudo/wheel
- `UserListStore` + `UserListWindow` — базовый список пользователей
- `ChangeIp` (Core, общий с Web) + `ChangeIpWindow` — «Сменить IP…» в Actions (команда `ChangeHostIp`): один отмеченный хост Linux, проверка, смена с таймером отката на хосте, переподключение, адрес в Inventory и `known_hosts`
- `AppSession` — общий Inventory: `Hosts`, `VCenters`, `WindowsHosts`, `Folders` (плоские списки; папка — `FolderId` у ресурса), событие `TreeChanged`; `LinuxHosts` / `NetworkHosts`; `Items` — для Actions (хосты вкл. сетевые + vCenter), `AllItems` — всё, `ConnectItems` — Linux + сеть + Windows
- `IInventoryItem` (`HostConfig`, `VCenterProfile`, `WindowsHost`), `HostFolder`; у `HostConfig` — `IsNetwork` / `NetVendor` / `EnablePassword`; `InventoryTree` (`FolderNode` / `ItemNode`) + `ResourceTree` — одно дерево на все вкладки (`Scope`: All / Actions / Linux / Connect): папки, галочки, поиск, перетаскивание
- `HostDialogs` — добавить / изменить / дублировать / удалить ресурс и папку; `NetConfigWindow` — снимки конфигов сетевых; `VCenterEditWindow`, `WindowsHostEditWindow`
- `LinuxOps.Services.Mail` (Core) + `MailView` / `MailViewModel` / `MailDialogs` — вкладка «Mail»: поиск писем Exchange 2019 / SE. `EwsClient` (SOAP, от имени ящика), `MailSearch` (условия, папки, архив), `MailDirectory` (ящики из AD по LDAP), `MailReportWriter` (HTML, CSV), `MailActions` (.eml, удаление), `MailAttachments` (удаление вложений, `MailAttachWindow`), `ExchangeShell` → `LinuxOps.PsHost --exchange`: `MailTracking` (журнал доставки, `MailTrackWindow`), `MailPst` (`MailPstWindow`) `MailMatch` — какое слово нашлось и где (`MailHit.Found`), подсветка (`Mark`). `MailProgress` — ход поиска. `MailList` — сортировка и поиск по найденному (`MailViewModel.List.cs`), `MailSeenName` — имена из непоказанных писем. `MailHit.SentBy` — фактический отправитель, если в «От» другой. `MailPair` — переписка ящиков (первый список) с адресами, именами и их частями (второй, `Parse`; его ящики не открываются): направление, группы рассылки, одно письмо из разных ящиков одной строкой (`MailHit.Copies`). `LinuxOps.Services.MailPstFile` (настольная) — найденные письма в файл PST.
- `LinuxOps.Services.Net` (Core): `NetSsh`, `NetFirmware`, `NetConfigNorm`, `NetFirmwareCheck`, `NetConfigStore` — прошивка, CVE, снимки на диске (DPAPI)
- RDP: `RdpControl` (AxHost над mstscax, события `IMsTscAxEvents`, `IMsRdpExtendedSettings`) + `RdpSessionView` / `RdpSessionViewModel` (вкладка сессии, размер по вкладке, «Открыть в mstsc») + `RdpConnectWindow` (учётка, пароль — в памяти до закрытия вкладки, галочки); `TestCredential` — только Debug, учётка для проверки на лабе из DPAPI-файла владельца
- ViewModels вкладок (`CommunityToolkit.Mvvm`)
- `ActionCatalog` + `BuiltinActions` + `VsphereActions` + `ActionEditWindow`; `ActionDefinition.Kind` = bash | powershell, `Parameters` (у Bash — переменные окружения через `SshRunner.EncodeEnv`, base64)
- `VersionsCheck` + `Eol` — «Версии ПО»: проба версий (POSIX sh, та же в контейнерах docker/podman через exec; без оболочки — переменные и тег образа), обновления пакетов хоста (dnf/yum check-update + updateinfo security, apt list --upgradable, zypper lu), сроки поддержки веток (встроенные + `LinuxOps.eol.json`); таблица в «Деталях» (`ResultRow.Versions`); сеть до репозиториев — до 60 с, затем кэш хоста (строка `UPATH`)
- `CveCheck` (+ `Evr`, `Nevra`, `Rpm.VerCmp`) — сверка «Версий ПО» с базами уязвимостей с ПК (галка `UPD_CVE`, по умолчанию «да»): пакеты RHEL / CentOS Stream / Rocky / Alma / Oracle — Red Hat Security Data API (список CVE пакета + карточки CVE без исправления), сравнение сборки rpm без эпохи; пакеты Alpine / Debian / Ubuntu (хост и контейнеры) — OSV.dev (`CveCheck.Osv.cs`: `querybatch` + `vulns/{id}`, ecosystem из `ID`/`VERSION_ID`, имя — dpkg source / apk origin, CVSS по вектору 3.x, без вектора — NVD по CVE); сборки разработчика — NVD (`virtualMatchString` по CPE); срочность — CISA KEV, EPSS; источник — `VersionItem.CveSource`, в `CveTooltip`; кэш ответов на сутки — `LinuxOps.cve-cache` рядом с exe; ключ NVD — `LINUXOPS_NVD_API_KEY` или `LinuxOps.nvd-key.txt`
- `PcProxy` — прокси на 127.0.0.1 ПК (только 80/443, дальше системный прокси / PAC, Negotiate/NTLM текущей учёткой) для галки «через этот ПК» у «Версий ПО»; `SshRunner.OpenRemoteForward` — обратный проброс на хост, `UPD_PROXY` в скрипт
- `PackageUpdate` — «Обновить отмеченное» из таблицы «Версии ПО»: скрытые действия `update-selected` (пакеты + пакеты той же сборки; предпросмотр `LINUXOPS_DRY=1`: dnf --assumeno / apt-get -s / zypper --dry-run; установка; службы со старыми файлами по /proc/*/maps) и `restart-services` (sshd — после `sshd -t`); `PlanRunner.Tunnel` — туннель через ПК для проверки и обновления
- `ProxyScripts` — прокси на хостах: проверить / прописать / убрать (apt, dnf·yum, zypper, окружение; dry-run — `LINUXOPS_DRY=1`). «Прописать» заменяет чужой прокси (строки отключаются пометкой LinuxOps-disabled, profile.d перекрывается `zz-linuxops-proxy.sh`), «убрать» возвращает его; `ProxyCheck` — разбор «проверить» в таблицу (`ResultRow.Proxy`)
- `PsEngineClient` — процесс движка, события в UI-поток; `PsPrompts` — Read-Host / Get-Credential / выбор окнами
- `PowerShellViewModel` + `PowerShellView` — вкладка PowerShell; `PsEditorAssist` (подсказки, поиск, автоотступ, отмена по словам) + `PsHighlighting` — редактор; `ScriptFile` — чтение .ps1 и ключей с определением кодировки (BOM, UTF-16 без BOM, UTF-8, ANSI), `PsScript.UnreadableEncoding` → F5 через копию в UTF-8; `PsEngineClient` в режиме «только дополнения» — подсказки редактора
- `ConPty` (псевдоконсоль Windows) + `PsConsoleSession` (консоль: ConPTY + `TerminalScreen`, канал подсказок, перезапуск) + `PsConsoleView` (холст терминала, список подсказок у курсора, копирование/вставка); `TerminalKeys` — клавиши в VT и win32-input-mode (общие с SSH-сессиями «Подключений»)
- `PsActionRunner` — PowerShell-действия: свой движок, подключение к vCenter держится до закрытия, пароль vCenter только в памяти
- `PowerCliInstaller` — PowerCLI из PowerShell Gallery (nupkg + зависимости), из ZIP/папки, экспорт в ZIP
- `VsphereWindow` (модули PowerCLI), `PsRunWindow` («Параметры действий» — Bash и PowerShell, перед запуском, если они есть)
- `DistroLabel` + цветные монограмм-иконки в списке хостов
- `HistoryStore`
- `CrashLog` (ядро) + `CrashReporter` (окно, нативная ловушка) — `LinuxOps.crash.log` рядом с exe: ошибки .NET (WPF и встроенного WinForms) — запись и окно, программа работает; нативное падение (ActiveX) — код, модуль, для отложенной загрузки — DLL и функция

## Publish

`dist\LinuxOps-<ver>\LinuxOps.exe` + `pwsh\` (движок PowerShell, кладётся целью `BundlePsHost` после publish).
