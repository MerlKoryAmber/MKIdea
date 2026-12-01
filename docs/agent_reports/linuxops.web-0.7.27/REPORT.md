# LinuxOps Web 0.7.27 — сертификат HTTPS из ⚙

01.12.2026, ~12:45 МСК. Автор (Cursor). Не коммитил.

## Что сделано

- ⚙ → «Сертификат» (`CertPanel.razor`, право «Настройки»): текущий сертификат; PFX или PEM+ключ; «Проверить» → «Установить» только после успешной проверки тех же файлов; предупреждение, если Host URI не в SAN; аудит «сертификат: установлен» / «сертификат: отказ».
- Помощник root по схеме хранилища записей: `DataDir/cert/` → `linuxops-web-cert.path/.service` → `linuxops-web cert apply-request` (`deploy/lib/cert.sh`): modes `status` / `check` / `apply`, kind `pfx` / `pem`, пароль через env, PFX с запасным `-legacy`, откат через `cert_put`, итог в `/run/linuxops-web-cert/result`.
- Юниты в `activate_release` / `uninstall`; у service `StartLimitIntervalSec=0` (иначе подряд check/apply ловят start-limit-hit).
- Docs: `CURRENT.md` 0.7.27, `INSTALL.md`, `guide/admin-guide.html`, `SKELETON.md`. Версия 0.7.27.

## Проверено на стенде 192.168.0.169

Перед выкладкой: `sudo linuxops-web backup` → `/var/backups/linuxops-web/20261201-123721`. Выкладка: `tools/deploy-linuxops-web.ps1 -Target stand`.

Скрипт `verify-cert.sh` (запросы от имени `linuxops-web` через path-юнит):

| Сценарий | Итог |
|---|---|
| status (текущий) | ok, CN=linuxops-web, Lab Root CA, SAN linuxops-web / .lan / 192.168.0.169 |
| PEM check | ok |
| PEM + ключ с паролем | ok |
| PFX AES | ok |
| PFX legacy (3DES, `-legacy`) | ok |
| чужой ключ | отказ: certificate and key do not match |
| истёкший | отказ: certificate has expired |
| неверный пароль PFX | отказ: cannot open PFX |
| мусор вместо PEM | отказ: not a PEM certificate |
| apply PEM | ok; `openssl s_client` к :443 показал новый отпечаток |

После проверки сертификат стенда возвращён из бэкапа (`cert_put` web.crt/key): снова MKIdea Lab Root CA, тот же SHA-256 `EF:CD:37:…:8D:AF`, `curl https://127.0.0.1/` → 302. Финальный redeploy 0.7.27 сертификат не тронул.

## Не проверено

- Раздел ⚙ глазами в браузере (поток check/apply гонялся через помощника, как делает UI).
- Полупрод / dc-01 / настольная (по ТЗ не трогать).

## Замечания

- В ранней правке trap `RETURN` с `$tmp` падал при `set -u` — исправлено (путь подставляется при установке trap).
- Меню `sudo linuxops-web` → `8` не менялось.
