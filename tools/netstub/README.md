# netstub — SSH-заглушки сетевых устройств

Лабораторные SSH-серверы под LinuxOps Web (тип хоста «сетевое устройство»).  
Режимы: **cisco** (IOS XE), **f5** (BIG-IP), **checkpoint** (Gaia).  
Настоящих паролей лабы в репозитории нет — только переменные окружения.

## Порты (типичные)

| Режим        | Порт | Версия в образце                          |
|--------------|------|-------------------------------------------|
| cisco        | 2201 | Cisco IOS XE **17.9.4a** (есть CVE в NVD) |
| f5           | 2202 | BIG-IP **15.1.5** (есть CVE в NVD)        |
| checkpoint   | 2203 | Gaia **R81.20** Jumbo Take 76             |

В Inventory: адрес стенда, порт из таблицы, учётка из env.

## Переменные окружения

| Переменная                 | По умолчанию | Назначение |
|----------------------------|--------------|------------|
| `NETSTUB_USER`             | `admin`      | Логин SSH |
| `NETSTUB_PASSWORD`         | `changeme`*  | Пароль SSH |
| `NETSTUB_ENABLE_PASSWORD`  | `enable`*    | Cisco `enable` |
| `NETSTUB_CISCO_PRIVILEGE`  | `1`          | `1` — нужен enable для `show running-config`; `15` — сразу привилегии |
| `NETSTUB_F5_SHELL`         | `bash`       | Стартовая оболочка F5: `bash` или `tmsh` |
| `NETSTUB_CP_SHELL`         | `clish`      | Стартовая оболочка CP: `clish` или `expert` |
| `NETSTUB_HOST_KEY`         | `/var/lib/netstub/ssh_host_key` | Файл host key (создаётся сам) |

\* Значения по умолчанию — **только для локальной отладки**, если переменная не задана.  
На стенде обязательно задать свои пароли в `/etc/netstub/netstub.env` (образец — `netstub.env.example`). **Не коммитить** `.env` с паролями.

## Команды

### Cisco
- `terminal length 0` — без постраничного вывода  
- `show version` — IOS XE 17.9.4a  
- `enable` → пароль из `NETSTUB_ENABLE_PASSWORD`  
- `show running-config` — только при privilege ≥ 15  
- `stub-change [note]` — меняет текст конфига (для проверки diff снимков)

### F5
- из bash: `tmsh`, `tmsh show sys version`, `tmsh list`, `tmsh list sys provision`  
- в tmsh: `show sys version`, `list sys provision`, `list`, `quit`  
- `stub-change [note]`

### Check Point
- в clish: `show version all`, `show configuration`, `expert`  
- в expert (bash): `clish -c "show version all"`, `clish`, `stub-change`  
- `stub-change [note]`

Exec-канал SSH (без TTY) тоже обрабатывается — одной командой.

## Локальный запуск

```powershell
cd tools\netstub
python -m venv .venv
.\.venv\Scripts\Activate.ps1
pip install -r requirements.txt
$env:NETSTUB_PASSWORD = "changeme"
$env:NETSTUB_ENABLE_PASSWORD = "enable"
python -m netstub --mode cisco --port 2201
```

Проверка:

```text
ssh -p 2201 admin@127.0.0.1
# show version
# enable
# show running-config
# stub-change test1
```

## Стенд: podman

На хосте лабы (AlmaLinux и т.п.):

```bash
# 1. Каталог и env
sudo mkdir -p /opt/netstub /etc/netstub /var/lib/netstub
sudo cp -a tools/netstub/. /opt/netstub/   # или rsync с рабочей машины
sudo cp /opt/netstub/netstub.env.example /etc/netstub/netstub.env
sudo chmod 600 /etc/netstub/netstub.env
sudo nano /etc/netstub/netstub.env          # задать пароли стенда

# 2. Сборка и три контейнера
sudo chmod +x /opt/netstub/run-podman.sh
cd /opt/netstub
sudo ./run-podman.sh up
# status / down — смотреть и останавливать
```

После `up` слушают `2201`, `2202`, `2203`. Host key хранится в томе `netstub-data`.

### systemd + podman quadlet (опционально)

```bash
sudo podman build -t localhost/netstub:latest /opt/netstub
sudo cp /opt/netstub/systemd/*.container /etc/containers/systemd/
sudo systemctl daemon-reload
sudo systemctl start netstub-cisco netstub-f5 netstub-checkpoint
sudo systemctl enable netstub-cisco netstub-f5 netstub-checkpoint
```

Шаблон `netstub@.service` — для запуска **без** контейнера (`pip install` в `/opt/netstub`, пользователь `netstub`). На стенде предпочтительнее `run-podman.sh` или quadlet.

## Inventory (LinuxOps Web)

| Хост (пример)     | DistroHint       | Адрес:порт          |
|-------------------|------------------|---------------------|
| lab-sw01          | `net-cisco`      | `<stand>:2201`      |
| lab-bigip01       | `net-f5`         | `<stand>:2202`      |
| lab-cp01          | `net-checkpoint` | `<stand>:2203`      |

Учётка — `NETSTUB_USER` / `NETSTUB_PASSWORD`.  
Для Cisco с `NETSTUB_CISCO_PRIVILEGE=1` в карточке хоста указать пароль enable (`NETSTUB_ENABLE_PASSWORD`).

Сценарий diff: снять конфиг → `stub-change` по SSH → снять снова → должна появиться новая версия.

## Состав

```
tools/netstub/
  Dockerfile
  README.md
  requirements.txt
  run-podman.sh
  netstub.env.example
  netstub@.service
  systemd/*.container
  netstub/
    __main__.py
    server.py
    cisco.py / f5.py / checkpoint.py
```
