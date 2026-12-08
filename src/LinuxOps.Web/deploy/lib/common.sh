#!/usr/bin/env bash
# Общие функции install / update / uninstall / меню LinuxOps Web.
# Подключается через source; пути и константы — здесь, в одном месте.
# shellcheck disable=SC2034

set -euo pipefail

APP_DIR=/opt/linuxops-web
RELEASES_DIR=$APP_DIR/releases
CURRENT_LINK=$APP_DIR/current
PREVIOUS_FILE=$APP_DIR/previous
DATA_DIR=/var/lib/linuxops-web
ETC_DIR=/etc/linuxops-web
PKI_DIR=/etc/pki/linuxops-web
BACKUP_DIR=/var/backups/linuxops-web
SVC_USER=linuxops-web
REC_DIR=/var/lib/linuxops-web-rec
UNIT=linuxops-web
UNIT_FILE=/etc/systemd/system/linuxops-web.service
NGINX_CONF=/etc/nginx/conf.d/linuxops-web.conf
CLI=/usr/bin/linuxops-web
RELEASE_CONF=$ETC_DIR/release.conf
TOKEN_FILE=$ETC_DIR/git-token
LOCAL_URL=http://127.0.0.1:5080/

if [[ -t 1 && -z "${NO_COLOR:-}" ]]; then green=$'\033[0;32m'; red=$'\033[0;31m'; plain=$'\033[0m'; else green=""; red=""; plain=""; fi

log()  { printf '[linuxops-web] %s\n' "$*"; }
warn() { printf '[linuxops-web] WARN: %s\n' "$*" >&2; }
die()  { printf '[linuxops-web] ERROR: %s\n' "$*" >&2; exit 1; }
have_cmd() { command -v "$1" >/dev/null 2>&1; }
need_root() { [[ "${EUID}" -eq 0 ]] || die "root required (use sudo). uid=${EUID}"; }

# Ввод: /dev/tty, если он реально есть (в pipe/агенте его нет), иначе stdin.
_tty_ok() { { printf '' >/dev/tty; } 2>/dev/null; }
ask() { # ask VAR "prompt" [default]
  local __v __p="$2" __d="${3:-}"
  [[ -n "$__d" ]] && __p="$__p [$__d]"
  if _tty_ok; then read -r -p "$__p: " __v </dev/tty || true; else read -r -p "$__p: " __v || true; fi
  printf -v "$1" '%s' "${__v:-$__d}"
}
ask_secret() { # ask_secret VAR "prompt"
  local __v
  if _tty_ok; then read -r -s -p "$2: " __v </dev/tty || true; else read -r -s -p "$2: " __v || true; fi
  echo >&2
  printf -v "$1" '%s' "$__v"
}
confirm() { # confirm "question" → 0 = yes; LINUXOPS_WEB_ASSUME_YES=1 — без вопроса
  [[ "${LINUXOPS_WEB_ASSUME_YES:-}" == 1 ]] && return 0
  local a; ask a "$1 [y/N]"
  [[ "$a" =~ ^[yY]([eE][sS])?$ ]]
}

# Версия релиза: deploy/VERSION, иначе имя каталога.
release_version() {
  local d="$1"
  if [[ -f "$d/deploy/VERSION" ]]; then tr -d ' \r\n' <"$d/deploy/VERSION"; else basename "$d" | sed -E 's/^LinuxOps\.Web-//'; fi
}
current_version() { [[ -L "$CURRENT_LINK" ]] && basename "$(readlink -f "$CURRENT_LINK")" || echo "-"; }
previous_version() { [[ -f "$PREVIOUS_FILE" ]] && basename "$(cat "$PREVIOUS_FILE")" || echo "-"; }

health_check() { # health_check [seconds]
  local i n="${1:-30}"
  for ((i = 0; i < n; i++)); do
    curl -fs -o /dev/null --max-time 3 "$LOCAL_URL" && return 0
    sleep 1
  done
  return 1
}

# Обёртка /usr/bin/linuxops-web: меню всегда из текущего релиза.
ensure_cli() {
  cat >"$CLI" <<EOF
#!/bin/bash
# LinuxOps Web — меню управления. Логика: $CURRENT_LINK/deploy/linuxops-web.sh
exec bash $CURRENT_LINK/deploy/linuxops-web.sh "\$@"
EOF
  chmod 755 "$CLI"
}

# Имена и адреса сервера — для сертификата.
server_names() { { hostname -s; hostname -f 2>/dev/null; } | sort -u | grep -v '^localhost' || true; }
server_ips() { hostname -I 2>/dev/null | tr ' ' '\n' | grep -E '^[0-9]+\.' || true; }
san_list() {
  local s="" n
  for n in $(server_names); do s+="DNS:$n,"; done
  for n in $(server_ips); do s+="IP:$n,"; done
  [[ -n "${1:-}" ]] && s+="$1,"
  echo "${s%,}"
}

# Свой CA сервера: подписывает только имена и адреса этого сервера (nameConstraints),
# поэтому его можно добавить в «Доверенные корневые» без риска для чужих сайтов.
local_ca_ensure() {
  local ca=$PKI_DIR/ca perm="" n
  [[ -f $ca/ca.key ]] && return 0
  install -d -m 700 "$ca"
  for n in $(server_names); do perm+="permitted;DNS:$n,"; done
  for n in $(server_ips); do perm+="permitted;IP:$n/255.255.255.255,"; done
  cat >"$ca/ca.cnf" <<EOF
[req]
distinguished_name=dn
prompt=no
x509_extensions=v3
[dn]
CN=LinuxOps Web CA ($(hostname -s))
[v3]
basicConstraints=critical,CA:TRUE,pathlen:0
keyUsage=critical,keyCertSign,cRLSign
subjectKeyIdentifier=hash
nameConstraints=critical,${perm%,}
EOF
  openssl genrsa -out "$ca/ca.key" 4096 2>/dev/null
  chmod 600 "$ca/ca.key"
  openssl req -x509 -new -key "$ca/ca.key" -sha256 -days 3650 -config "$ca/ca.cnf" -out "$ca/ca.crt"
}

# Сертификат сервиса от своего CA (825 дней).
cert_issue_local() {
  local ca=$PKI_DIR/ca tmp
  local_ca_ensure
  tmp=$(mktemp -d)
  cat >"$tmp/web.cnf" <<EOF
[req]
distinguished_name=dn
prompt=no
[dn]
CN=$(hostname -f 2>/dev/null || hostname)
[ext]
basicConstraints=critical,CA:FALSE
keyUsage=critical,digitalSignature,keyEncipherment
extendedKeyUsage=serverAuth
subjectAltName=$(san_list)
authorityKeyIdentifier=keyid
subjectKeyIdentifier=hash
EOF
  openssl genrsa -out "$tmp/web.key" 3072 2>/dev/null
  openssl req -new -key "$tmp/web.key" -config "$tmp/web.cnf" -out "$tmp/web.csr"
  openssl x509 -req -in "$tmp/web.csr" -CA "$ca/ca.crt" -CAkey "$ca/ca.key" -CAcreateserial \
    -days 825 -sha256 -extfile "$tmp/web.cnf" -extensions ext -out "$tmp/web.crt" 2>/dev/null
  cat "$ca/ca.crt" >>"$tmp/web.crt"
  cert_put "$tmp/web.crt" "$tmp/web.key"
  rm -rf "$tmp"
}

# Ядро без IPv6 (нет /proc/net/if_inet6): listen [::] даёт EAFNOSUPPORT и nginx -t падает.
nginx_drop_ipv6() {
  [[ -e /proc/net/if_inet6 ]] && return 0
  local f
  for f in /etc/nginx/nginx.conf "$NGINX_CONF"; do
    [[ -f $f ]] || continue
    sed -i -E '/^[[:space:]]*listen[[:space:]]+\[::\]/d' "$f"
  done
}

# Поставить сертификат с проверкой; при ошибке nginx — вернуть старый.
cert_put() {
  local crt="$1" key="$2"
  [[ "$(openssl x509 -in "$crt" -noout -pubkey 2>/dev/null | sha256sum)" == "$(openssl pkey -in "$key" -pubout 2>/dev/null | sha256sum)" ]] \
    || die "certificate and key do not match"
  install -d -m 700 "$PKI_DIR"
  [[ -f $PKI_DIR/web.crt ]] && cp -p "$PKI_DIR/web.crt" "$PKI_DIR/web.crt.bak" && cp -p "$PKI_DIR/web.key" "$PKI_DIR/web.key.bak"
  install -m 644 "$crt" "$PKI_DIR/web.crt"
  install -m 600 "$key" "$PKI_DIR/web.key"
  if have_cmd nginx && [[ -f $NGINX_CONF ]]; then
    if ! nginx -t >/dev/null 2>&1; then
      [[ -f $PKI_DIR/web.crt.bak ]] && mv -f "$PKI_DIR/web.crt.bak" "$PKI_DIR/web.crt" && mv -f "$PKI_DIR/web.key.bak" "$PKI_DIR/web.key"
      die "nginx rejected the certificate, previous one restored"
    fi
    systemctl reload nginx 2>/dev/null || true
  fi
  rm -f "$PKI_DIR/web.crt.bak" "$PKI_DIR/web.key.bak"
}

cert_ensure() { [[ -f $PKI_DIR/web.crt && -f $PKI_DIR/web.key ]] || cert_issue_local; }

# Текущий сертификат выпущен своим CA сервера?
cert_from_local_ca() {
  [[ -f $PKI_DIR/ca/ca.crt && -f $PKI_DIR/web.crt ]] || return 1
  openssl verify -CAfile "$PKI_DIR/ca/ca.crt" "$PKI_DIR/web.crt" >/dev/null 2>&1
}

cert_show() {
  [[ -f $PKI_DIR/web.crt ]] || { echo "  no certificate"; return; }
  openssl x509 -in "$PKI_DIR/web.crt" -noout -subject -issuer -enddate -ext subjectAltName 2>/dev/null | sed 's/^/  /'
  if cert_from_local_ca; then echo "  local CA (add to Trusted Root): $PKI_DIR/ca/ca.crt"; fi
}

# Источник релизов. По умолчанию (0.7.3) — папка releases/linuxops-web в ветке репозитория, как у MK Adm:
# архивы там лежат через Git LFS, рядом .sha256 и LATEST (номер последней версии). Внутренний GitLab — сменить RAW_BASE.
# Старые варианты (раздел Releases GitHub или GitLab) — PROVIDER=github | gitlab.
RELEASE_CONF_REV=2
release_conf_default() {
  etc_dir_ensure
  if [[ -f $RELEASE_CONF && ! -L $RELEASE_CONF ]]; then
    grep -q "^CONF_REV=$RELEASE_CONF_REV" "$RELEASE_CONF" && return 0
    # свой источник (GitLab, свой API) — не затирать: только отметить ревизию, настройки остаются
    if grep -qE '^PROVIDER=gitlab|^API_URL=' "$RELEASE_CONF" && ! grep -qE '^API_URL=https://api\.github\.com([[:space:]#]|$)' "$RELEASE_CONF"; then
      install -m 600 "$RELEASE_CONF" "$RELEASE_CONF.bak"
      printf 'CONF_REV=%s\n' "$RELEASE_CONF_REV" >>"$RELEASE_CONF"
      warn "release source kept as is (custom: $(grep -E '^(PROVIDER|API_URL)=' "$RELEASE_CONF" | tr '\n' ' ')); copy: $RELEASE_CONF.bak"
      return 0
    fi
    # настройка до 0.7.3 указывала на раздел Releases GitHub, где сборок не было; токен — в отдельном файле и остаётся
    install -m 600 "$RELEASE_CONF" "$RELEASE_CONF.bak"
  fi
  rm -f "$RELEASE_CONF"
  cat >"$RELEASE_CONF" <<'EOF'
# Источник релизов LinuxOps Web. Токен (если репозиторий закрытый) — в /etc/linuxops-web/git-token (600), только на чтение.
CONF_REV=2
PROVIDER=repo              # repo — папка в ветке репозитория; github | gitlab — раздел Releases
# repo: папка с LATEST, <архив> и <архив>.sha256. GitLab: https://gitlab.test.loc/группа/проект/-/raw/ветка/releases/linuxops-web
RAW_BASE=https://github.com/MerlKoryAmber/MKIdea/raw/feature/linuxops-web/releases/linuxops-web
# github | gitlab:
API_URL=https://api.github.com   # gitlab: https://gitlab.test.loc/api/v4
PROJECT=MerlKoryAmber/MKIdea     # gitlab: группа/проект
TAG_PREFIX=linuxops-web-v
ASSET_SUFFIX=linux-x64.tar.gz
EOF
  # get.sh с другим источником (внутренний GitLab) — запомнить его
  if [[ -n "${LINUXOPS_WEB_RAW_BASE:-}" ]]; then
    local esc=${LINUXOPS_WEB_RAW_BASE//|/\\|}
    sed -i "s|^RAW_BASE=.*|RAW_BASE=$esc|" "$RELEASE_CONF"
  fi
  chmod 600 "$RELEASE_CONF"
}

# repo: имя архива версии
release_asset_name() { echo "LinuxOps.Web-$1-$ASSET_SUFFIX"; }

# Не source: файл читает root — только известные ключи KEY=VALUE, значения без пробелов, кавычек и $ ` \ ; адреса — https.
release_conf_load() {
  release_conf_default
  [[ $(stat -c %u "$RELEASE_CONF") == 0 && ! -L $RELEASE_CONF ]] || die "$RELEASE_CONF must be a regular file owned by root"
  CONF_REV=""; PROVIDER=""; RAW_BASE=""; API_URL=""; PROJECT=""; TAG_PREFIX=""; ASSET_SUFFIX=""
  local line k v
  while IFS= read -r line || [[ -n $line ]]; do
    line=${line%%#*}; line=${line//$'\r'/}
    line="${line#"${line%%[![:space:]]*}"}"; line="${line%"${line##*[![:space:]]}"}"
    [[ -z $line ]] && continue
    [[ $line =~ ^([A-Z_]+)=([^[:space:]\"\'\$\`\\\;]*)$ ]] || die "$RELEASE_CONF: bad line: $line"
    k=${BASH_REMATCH[1]}; v=${BASH_REMATCH[2]}
    case $k in
      CONF_REV|PROVIDER|RAW_BASE|API_URL|PROJECT|TAG_PREFIX|ASSET_SUFFIX) printf -v "$k" '%s' "$v" ;;
      *) warn "$RELEASE_CONF: unknown key $k ignored" ;;
    esac
  done <"$RELEASE_CONF"
  [[ $PROVIDER =~ ^(repo|github|gitlab)$ ]] || die "$RELEASE_CONF: PROVIDER must be repo, github or gitlab"
  [[ -z $RAW_BASE || $RAW_BASE == https://* ]] || die "$RELEASE_CONF: RAW_BASE must be https://"
  [[ -z $API_URL || $API_URL == https://* ]] || die "$RELEASE_CONF: API_URL must be https://"
  TOKEN=""
  if [[ -f $TOKEN_FILE && ! -L $TOKEN_FILE && $(stat -c %u "$TOKEN_FILE") == 0 ]]; then TOKEN=$(tr -d ' \r\n' <"$TOKEN_FILE"); fi
  # токен уходит строкой заголовка — только знаки, что бывают в токенах GitHub и GitLab
  if [[ -n $TOKEN && ! $TOKEN =~ ^[A-Za-z0-9_.:-]{1,512}$ ]]; then warn "$TOKEN_FILE: unexpected characters — token ignored"; TOKEN=""; fi
}

# /etc/linuxops-web: root:linuxops-web 0750 — служба читает свои ключи, но не может создать, удалить или подменить файлы
# (release.conf, git-token, учётку SMB читает root). Мастер-ключ создаёт установщик; ссылки в каталоге удаляются.
etc_dir_ensure() {
  id "$SVC_USER" >/dev/null 2>&1 || return 0
  if [[ -L $ETC_DIR ]]; then rm -f "$ETC_DIR"; fi
  install -d -o root -g "$SVC_USER" -m 750 "$ETC_DIR"
  chown root:"$SVC_USER" "$ETC_DIR"; chmod 750 "$ETC_DIR"
  find "$ETC_DIR" -maxdepth 1 -type l -delete 2>/dev/null || true
  if [[ ! -f $ETC_DIR/master.key ]]; then
    local t; t=$(mktemp "$ETC_DIR/.mk.XXXXXX")
    head -c 32 /dev/urandom >"$t"
    chown "$SVC_USER:$SVC_USER" "$t"; chmod 600 "$t"; mv -f "$t" "$ETC_DIR/master.key"
  fi
  local f
  for f in master.key ps_ed25519; do [[ -f $ETC_DIR/$f ]] && { chown "$SVC_USER:$SVC_USER" "$ETC_DIR/$f"; chmod 600 "$ETC_DIR/$f"; }; done
  [[ -f $ETC_DIR/ps_ed25519.pub ]] && { chown "$SVC_USER:$SVC_USER" "$ETC_DIR/ps_ed25519.pub"; chmod 644 "$ETC_DIR/ps_ed25519.pub"; }
  for f in release.conf release.conf.bak git-token smb-archive.cred; do [[ -f $ETC_DIR/$f ]] && { chown root:root "$ETC_DIR/$f"; chmod 600 "$ETC_DIR/$f"; }; done
  return 0
}

# Заголовок токена: GitLab (API или /-/raw/ в RAW_BASE) — PRIVATE-TOKEN, GitHub — Bearer.
_auth_line() {
  if [[ $PROVIDER == gitlab || ( $PROVIDER == repo && "$RAW_BASE" == */-/raw/* ) ]]; then printf 'PRIVATE-TOKEN: %s\n' "$TOKEN"
  else printf 'Authorization: Bearer %s\n' "$TOKEN"; fi
}

_url_host() { local u=${1#https://}; u=${u%%/*}; u=${u##*@}; printf '%s' "${u,,}"; }

# _fetch URL OUT MAXTIME [curl args…] → 0 при 2xx; FETCH_CODE — последний HTTP-код.
# Только https (и при переходах). Токен — из временного файла (не виден в списке процессов) и только исходному хосту:
# переход на другой хост (LFS → media.githubusercontent.com, хранилище объектов GitLab) идёт уже без токена.
FETCH_CODE=""
_fetch() {
  local url=$1 out=$2 mt=$3; shift 3
  local host0 hf w rc i
  host0=$(_url_host "$url")
  for i in 1 2 3 4 5 6 7 8; do
    [[ $url == https://* ]] || { FETCH_CODE=""; return 1; }
    local args=(-sS --proto =https --max-time "$mt" -o "$out" -w '%{http_code} %{redirect_url}')
    hf=""
    if [[ -n "$TOKEN" && $(_url_host "$url") == "$host0" ]]; then
      hf=$(mktemp); chmod 600 "$hf"; _auth_line >"$hf"; args+=(-H "@$hf")
    fi
    rc=0; w=$(curl "${args[@]}" "$@" "$url") || rc=$?
    [[ -n $hf ]] && rm -f "$hf"
    FETCH_CODE=${w%% *}
    [[ $rc -eq 0 ]] || return "$rc"
    case $FETCH_CODE in
      2??) return 0 ;;
      30[12378]) url=${w#* }; [[ -n $url ]] || return 22 ;;
      *) return 22 ;;
    esac
  done
  return 47
}

_api() { # _api URL → stdout
  local t rc=0; t=$(mktemp)
  _fetch "$1" "$t" 30 -H "Accept: application/json" || rc=$?
  [[ $rc -eq 0 ]] && cat "$t"
  rm -f "$t"; return "$rc"
}

_enc() { jq -rn --arg s "$1" '$s|@uri'; }

# release_find [version] → печатает «tag<TAB>url архива<TAB>url .sha256 (может быть пусто)»
release_find() {
  local want="${1:-}" json
  release_conf_load
  if [[ $PROVIDER == repo ]]; then
    # LATEST — одна строка с номером; версия указана — проверяем, что её .sha256 есть
    local ver="$want"
    if [[ -z "$ver" ]]; then
      ver=$(_api "$RAW_BASE/LATEST") || { _fetch "$RAW_BASE/LATEST" /dev/null 30 || true; [[ $FETCH_CODE == 404 ]] && die "nothing published in $RAW_BASE (no LATEST) or no access to a private repo (token?)"; die "release source unreachable or access denied (token?): $RAW_BASE"; }
      ver=$(tr -d ' \r\n' <<<"$ver")
      [[ "$ver" =~ ^[0-9]+(\.[0-9]+){2,3}$ ]] || die "bad LATEST in $RAW_BASE: $ver"
    fi
    local a; a=$(release_asset_name "$ver")
    # нет .sha256 этой версии — версии нет (для update --version — пусто, update скажет «не найдено»)
    _api "$RAW_BASE/$a.sha256" >/dev/null 2>&1 || { [[ -n "$want" ]] && return 0; die "release $ver listed in LATEST but $a.sha256 not found"; }
    printf '%s\t%s\t%s\n' "$TAG_PREFIX$ver" "$RAW_BASE/$a" "$RAW_BASE/$a.sha256"
    return 0
  fi
  have_cmd jq || die "jq is required"
  if [[ $PROVIDER == gitlab ]]; then
    json=$(_api "$API_URL/projects/$(_enc "$PROJECT")/releases?per_page=50") || die "release source unreachable or access denied (token?): $API_URL $PROJECT"
    jq -r --arg p "$TAG_PREFIX" --arg w "$want" --arg s "$ASSET_SUFFIX" '
      [.[] | select(.tag_name | startswith($p)) | select($w == "" or .tag_name == ($p + $w))][0] // empty
      | [.tag_name,
         ([.assets.links[] | select(.name | endswith($s))][0].url // ""),
         ([.assets.links[] | select(.name | endswith($s + ".sha256"))][0].url // "")] | @tsv' <<<"$json"
  else
    json=$(_api "$API_URL/repos/$PROJECT/releases?per_page=50") || die "release source unreachable or access denied (token?): $API_URL $PROJECT"
    jq -r --arg p "$TAG_PREFIX" --arg w "$want" --arg s "$ASSET_SUFFIX" --arg api "$API_URL/repos/$PROJECT/releases/assets/" '
      [.[] | select(.draft | not) | select(.tag_name | startswith($p)) | select($w == "" or .tag_name == ($p + $w))][0] // empty
      | [.tag_name,
         (([.assets[] | select(.name | endswith($s))][0].id // "") | if . == "" then "" else $api + tostring end),
         (([.assets[] | select(.name | endswith($s + ".sha256"))][0].id // "") | if . == "" then "" else $api + tostring end)] | @tsv' <<<"$json"
  fi
}

release_download() { # release_download URL FILE
  local h=()
  # раздел Releases GitHub отдаёт файл по API только с этим заголовком; repo и GitLab — обычная ссылка
  [[ $PROVIDER == github ]] && h+=(-H "Accept: application/octet-stream")
  # repo на GitHub: архив в LFS — github.com/…/raw/… перенаправляет на media.githubusercontent.com (туда — без токена)
  _fetch "$1" "$2" 900 "${h[@]}" || { warn "download failed: HTTP ${FETCH_CODE:-none} $1"; return 1; }
}

# Проверка доступа к проекту (для пункта «git token»): 0 — ок.
release_probe() {
  release_conf_load
  if [[ $PROVIDER == repo ]]; then _api "$RAW_BASE/LATEST" >/dev/null; return; fi
  if [[ $PROVIDER == gitlab ]]; then _api "$API_URL/projects/$(_enc "$PROJECT")" >/dev/null
  else _api "$API_URL/repos/$PROJECT" >/dev/null; fi
}

# OpenH264 для guacd (RDP): репозиторий Fedora/Cisco для EPEL, замена заглушки noopenh264.
openh264_ensure() {
  local repo=/etc/yum.repos.d/epel-cisco-openh264.repo
  [[ -f $repo ]] || cat >"$repo" <<'REPO'
[epel-cisco-openh264]
name=Extra Packages for Enterprise Linux $releasever openh264 (From Cisco) - $basearch
baseurl=https://codecs.fedoraproject.org/openh264/epel/$releasever/$basearch/
type=rpm
enabled=1
gpgcheck=1
gpgkey=file:///etc/pki/rpm-gpg/RPM-GPG-KEY-EPEL-$releasever
skip_if_unavailable=True
REPO
  # пакет из комплекта релиза (deploy/vendor) — сеть не нужна; подпись EPEL проверяется до установки
  local pkg="" el f
  el=$(rpm -E %rhel 2>/dev/null || true)
  for f in "${1:-}"/deploy/vendor/openh264-*.el"${el}"*."$(uname -m)".rpm; do [[ -f $f ]] && pkg=$f; done
  if [[ -n $pkg ]]; then
    rpm --import "/etc/pki/rpm-gpg/RPM-GPG-KEY-EPEL-$el" 2>/dev/null || true
    local chk; chk=$(rpm -K "$pkg" 2>/dev/null || true)
    if [[ $chk == *"signatures OK"* ]]; then log "OpenH264: $(basename "$pkg")"
    else warn "OpenH264: signature check failed for $(basename "$pkg") — trying the repository"; pkg=""; fi
  fi
  local src=${pkg:-openh264}
  if rpm -q noopenh264 >/dev/null 2>&1; then dnf -y -q swap noopenh264 "$src" || return 1
  else dnf -y -q install "$src" || return 1; fi
  systemctl restart guacd 2>/dev/null || true
}

# Старые sshd принимают ключ RSA только как ssh-rsa (подпись SHA-1), а политика EL9/EL10 запрещает OpenSSL такие подписи —
# терминал guacd (libssh2) не входит: «Invalid signature for supplied public key». Разрешаем только процессу guacd
# (свой OPENSSL_CONF поверх системного); система и сам сервис не меняются (сервис подписывает ssh-rsa сам, Core SshRsaSha1).
GUACD_SSL_CNF=/etc/pki/tls/linuxops-guacd.cnf
GUACD_DROPIN=/etc/systemd/system/guacd.service.d/linuxops-sha1.conf
guacd_sha1_ensure() {
  rpm -q guacd >/dev/null 2>&1 || return 0
  [[ -f /etc/pki/tls/openssl.cnf ]] || return 0
  local cnf dropin changed=0
  cnf=$'# LinuxOps Web: guacd подписывает ssh-rsa (SHA-1) для старых sshd. Только для guacd.\n.include /etc/pki/tls/openssl.cnf\n[evp_properties]\nrh-allow-sha1-signatures = yes'
  dropin=$'[Service]\nEnvironment=OPENSSL_CONF='"$GUACD_SSL_CNF"
  [[ "$(cat "$GUACD_SSL_CNF" 2>/dev/null)" == "$cnf" ]] || { printf '%s\n' "$cnf" >"$GUACD_SSL_CNF"; chmod 644 "$GUACD_SSL_CNF"; changed=1; }
  install -d -m 755 "${GUACD_DROPIN%/*}"
  [[ "$(cat "$GUACD_DROPIN" 2>/dev/null)" == "$dropin" ]] || { printf '%s\n' "$dropin" >"$GUACD_DROPIN"; chmod 644 "$GUACD_DROPIN"; changed=1; }
  if ((changed)); then
    systemctl daemon-reload
    # открытые сеансы guacd рвутся — перезапуск только при изменении
    systemctl try-restart guacd 2>/dev/null || true
    log "guacd: ssh-rsa (SHA-1) for old sshd allowed"
  fi
}

# Терминал SSH рисует guacd на этом сервере шрифтом «monospace» (fontconfig). На минимальной установке моноширинного шрифта
# нет — fontconfig отдаёт обычный, и широкие буквы (m, w, M, W) сжимаются и прыгают (владелец 08.12.2026, AlmaLinux).
# Нет ни одного моноширинного — ставим первый доступный пакет.
guacd_font_ensure() {
  rpm -q guacd >/dev/null 2>&1 || return 0
  command -v fc-list >/dev/null 2>&1 && [[ -n "$(fc-list :spacing=mono family 2>/dev/null)" ]] && return 0
  local p
  for p in google-noto-sans-mono-vf-fonts dejavu-sans-mono-fonts liberation-mono-fonts google-noto-sans-mono-fonts; do
    if dnf -y -q install "$p" >/dev/null 2>&1; then
      fc-cache -f >/dev/null 2>&1 || true
      systemctl try-restart guacd 2>/dev/null || true
      log "guacd: monospace font for SSH terminal installed ($p)"
      return 0
    fi
  done
  warn "no monospace font installed — SSH terminal letters may look squeezed (dnf install dejavu-sans-mono-fonts)"
}

# Записи сеансов: пишет guacd, сервис читает через группу (setgid — новые файлы с группой сервиса)
# и удаляет по сроку и объёму (запись в каталог группе — 2770; сами файлы guacd — 0640, сервис их не меняет).
recordings_dir_ensure() {
  id guacd >/dev/null 2>&1 || return 0
  install -d -o guacd -g "$SVC_USER" -m 2770 "$REC_DIR"
  chown guacd:"$SVC_USER" "$REC_DIR"; chmod 2770 "$REC_DIR"
  if have_cmd semanage && have_cmd restorecon; then restorecon -R "$REC_DIR" 2>/dev/null || true; fi
}

# PowerShell 7 (Ф5): RPM из комплекта релиза (deploy/vendor), сеть не нужна. Целостность — SHA-256 всего релиза.
pwsh_ensure() {
  have_cmd pwsh && return 0
  local pkg="" f
  for f in "${1:-}"/deploy/vendor/powershell-*.rh."$(uname -m)".rpm; do [[ -f $f ]] && pkg=$f; done
  [[ -n $pkg ]] || { warn "PowerShell: no package in the release for $(uname -m)"; return 1; }
  log "PowerShell: $(basename "$pkg")"
  dnf -y -q install "$pkg"
}

# Консоль PowerShell в браузере: служебная учётка ОС с оболочкой pwsh; guacd входит в неё по SSH на 127.0.0.1
# ключом сервиса (authorized_keys: только с localhost, без проброса портов и агента). Пароля у учётки нет.
# Модули (PowerCLI) ставит сервис в PS_MOD_DIR, учётка их читает. Телеметрия и проверка обновлений pwsh — выключены.
PS_USER=linuxops-ps
PS_HOME=/home/linuxops-ps
PS_MOD_DIR=/var/lib/linuxops-web-ps
PS_KEY=$ETC_DIR/ps_ed25519
PS_SHELL=/usr/local/libexec/linuxops-ps-shell
ps_account_ensure() {
  have_cmd pwsh || return 0
  install -d -m 755 "$(dirname "$PS_SHELL")"
  cat >"$PS_SHELL" <<'SH'
#!/bin/sh
# Оболочка консоли PowerShell LinuxOps Web: pwsh без телеметрии и проверки обновлений.
export POWERSHELL_TELEMETRY_OPTOUT=1 POWERSHELL_UPDATECHECK=Off DOTNET_CLI_TELEMETRY_OPTOUT=1
exec /usr/bin/pwsh -NoLogo "$@"
SH
  chmod 755 "$PS_SHELL"
  grep -qx "$PS_SHELL" /etc/shells || echo "$PS_SHELL" >>/etc/shells
  id "$PS_USER" >/dev/null 2>&1 || useradd -r -m -d "$PS_HOME" -s "$PS_SHELL" -c "LinuxOps Web PowerShell console" "$PS_USER"
  usermod -s "$PS_SHELL" "$PS_USER"
  # без пароля, но не «заблокирована»: sshd пускает только по ключу
  usermod -p '*' "$PS_USER"
  if [[ ! -f $PS_KEY ]]; then ssh-keygen -q -t ed25519 -N '' -C linuxops-web-ps -f "$PS_KEY"; fi
  chown "$SVC_USER:$SVC_USER" "$PS_KEY" "$PS_KEY.pub"; chmod 600 "$PS_KEY"; chmod 644 "$PS_KEY.pub"
  install -d -o "$PS_USER" -g "$PS_USER" -m 700 "$PS_HOME/.ssh"
  printf 'from="127.0.0.1,::1",restrict,pty %s\n' "$(cat "$PS_KEY.pub")" >"$PS_HOME/.ssh/authorized_keys"
  chown "$PS_USER:$PS_USER" "$PS_HOME/.ssh/authorized_keys"; chmod 600 "$PS_HOME/.ssh/authorized_keys"
  install -d -o "$SVC_USER" -g "$PS_USER" -m 2750 "$PS_MOD_DIR" "$PS_MOD_DIR/Modules"
  install -d -o "$PS_USER" -g "$PS_USER" -m 700 "$PS_HOME/.config" "$PS_HOME/.config/powershell"
  cat >"$PS_HOME/.config/powershell/Microsoft.PowerShell_profile.ps1" <<'PS1'
# LinuxOps Web: модули, поставленные из ⚙ (PowerCLI), — первыми в пути поиска.
$env:PSModulePath = '__PS_MODULES__' + [IO.Path]::PathSeparator + $env:PSModulePath
if (Get-Module -ListAvailable -Name VMware.VimAutomation.Core) {
    Write-Host 'PowerCLI есть: Connect-VIServer -Server <vcenter>' -ForegroundColor DarkGray
} else {
    Write-Host 'PowerCLI не установлен: шестерёнка (настройки LinuxOps Web) → «PowerShell и PowerCLI».' -ForegroundColor DarkGray
}
PS1
  sed -i "s#__PS_MODULES__#$PS_MOD_DIR/Modules#" "$PS_HOME/.config/powershell/Microsoft.PowerShell_profile.ps1"
  chown "$PS_USER:$PS_USER" "$PS_HOME/.config/powershell/Microsoft.PowerShell_profile.ps1"
  # PowerCLI: без программы сбора данных VMware (CEIP) по умолчанию. Файл уже есть — выбор админа не трогаем.
  local cli_dir="$PS_HOME/.local/share/VMware/PowerCLI"
  if [[ ! -f $cli_dir/PowerCLI_Settings.xml ]]; then
    install -d -o "$PS_USER" -g "$PS_USER" -m 700 "$PS_HOME/.local" "$PS_HOME/.local/share" "$PS_HOME/.local/share/VMware" "$cli_dir"
    printf '<Settings><Setting Name="ParticipateInCEIP" Value="False" /></Settings>' >"$cli_dir/PowerCLI_Settings.xml"
    chown "$PS_USER:$PS_USER" "$cli_dir/PowerCLI_Settings.xml"; chmod 600 "$cli_dir/PowerCLI_Settings.xml"
  fi
  if have_cmd restorecon; then restorecon -R "$PS_HOME" "$PS_MOD_DIR" "$PS_SHELL" 2>/dev/null || true; fi
  ps_sshd_check
}

# Пустит ли sshd учётку консоли с 127.0.0.1: настройки для этого входа (с учётом блоков Match) —
# AllowUsers / AllowGroups / DenyUsers / DenyGroups. Только предупреждение: sshd_config — дело админа сервера.
ps_sshd_check() {
  local cfg groups g
  cfg=$(sshd -T -C "user=$PS_USER,host=localhost,addr=127.0.0.1" 2>/dev/null) || return 0
  groups=" $(id -Gn "$PS_USER" 2>/dev/null) "
  _ps_list() { awk -v k="$1" '$1==k{ $1=""; print }' <<<"$cfg" | tr -s ' ' '\n' | sed '/^$/d'; }
  _ps_has() { local x; for x in $1; do [[ $x == "$2" || $x == "*" ]] && return 0; done; return 1; }
  local au ag du dg why=""
  au=$(_ps_list allowusers); ag=$(_ps_list allowgroups); du=$(_ps_list denyusers); dg=$(_ps_list denygroups)
  [[ -n $au ]] && ! _ps_has "$au" "$PS_USER" && why="AllowUsers"
  if [[ -n $ag ]]; then
    local ok=0; for g in $groups; do _ps_has "$ag" "$g" && ok=1; done
    (( ok )) || why="${why:+$why, }AllowGroups"
  fi
  _ps_has "$du" "$PS_USER" && why="${why:+$why, }DenyUsers"
  for g in $groups; do _ps_has "$dg" "$g" && { why="${why:+$why, }DenyGroups"; break; }; done
  [[ -z $why ]] || warn "sshd ($why) does not let $PS_USER in from 127.0.0.1 — PowerShell console will not connect"
}

# Сделать релиз текущим: юнит из него, перезапуск, проверка. Не поднялся — назад на прежний.
# activate_release DIR [norollback]
activate_release() {
  local dir="$1" old="" oldprev=""
  if [[ -L $CURRENT_LINK ]]; then old=$(readlink -f "$CURRENT_LINK"); fi
  oldprev=$(cat "$PREVIOUS_FILE" 2>/dev/null || true)
  systemctl stop "$UNIT" 2>/dev/null || true
  ln -sfn "$dir" "$CURRENT_LINK"
  if [[ -n "$old" && "$old" != "$dir" ]]; then echo "$old" >"$PREVIOUS_FILE"; fi
  recordings_dir_ensure
  etc_dir_ensure
  storage_ensure "$dir"
  cert_units_ensure "$dir"
  browser_ensure "$dir"
  # SELinux: релиз распакован во временный каталог и унёс метку user_tmp_t — служба шла бы в init_t.
  # По штатным меткам (usr_t, var_lib_t, etc_t) — в unconfined_service_t, как любая служба из /opt.
  if have_cmd restorecon; then restorecon -R "$dir" "$DATA_DIR" "$ETC_DIR" 2>/dev/null || true; fi
  install -m 644 "$dir/deploy/linuxops-web.service" "$UNIT_FILE"
  systemctl daemon-reload
  systemctl enable "$UNIT" >/dev/null 2>&1
  systemctl start "$UNIT"
  if health_check 40; then
    log "running: $(basename "$dir")"
    logger -t linuxops-web "служба: версия $(basename "$dir") запущена${old:+ (была $(basename "$old"))}" 2>/dev/null || true
    return 0
  fi
  warn "service did not answer on $LOCAL_URL"
  if [[ "${2:-}" != norollback && -n "$old" && "$old" != "$dir" && -d "$old" ]]; then
    warn "rolling back to $(basename "$old")"
    activate_release "$old" norollback || true
    # «Предыдущая» — та же, что до неудачной попытки, а не сломанная версия.
    if [[ -n "$oldprev" && "$oldprev" != "$dir" ]]; then echo "$oldprev" >"$PREVIOUS_FILE"; else rm -f "$PREVIOUS_FILE"; fi
    logger -t linuxops-web "служба: версия $(basename "$dir") не запустилась, возврат на $(basename "$old")" 2>/dev/null || true
    return 1
  fi
  return 1
}

# Оставить текущий, предыдущий и ещё один свежий релиз.
prune_releases() {
  local d n=0 cur prev
  cur=$(readlink -f "$CURRENT_LINK" 2>/dev/null || true)
  prev=$(cat "$PREVIOUS_FILE" 2>/dev/null || true)
  for d in $(ls -1dt "$RELEASES_DIR"/*/ 2>/dev/null); do
    d=${d%/}
    if [[ "$d" == "$cur" || "$d" == "$prev" ]]; then continue; fi
    n=$((n + 1))
    ((n <= 1)) && continue
    rm -rf "$d"
  done
}

# Откуда берутся релизы — для сообщений меню.
release_where() { if [[ $PROVIDER == repo ]]; then echo "$RAW_BASE"; else echo "$API_URL $PROJECT"; fi; }

# Хранилище записей сеансов (SMB, NFS, диск) — помощник root по запросу службы.
# Браузер (Chromium в podman): очередь запросов службы → path-юнит → browser-ctl.sh
BROWSER_UNIT=linuxops-browser
BROWSER_QUEUE=$DATA_DIR/browser/queue
BROWSER_RESULT=/run/linuxops-browser
BROWSER_WORK=$DATA_DIR/browser/work

browser_ensure() {
  local dir="$1"
  # откат на версию без браузера — юнитов в ней нет, ничего не делать
  [[ -f $dir/deploy/$BROWSER_UNIT.service && -f $dir/deploy/$BROWSER_UNIT.path ]] || return 0
  install -d -o "$SVC_USER" -g "$SVC_USER" -m 700 "$DATA_DIR/browser"
  install -d -o "$SVC_USER" -g "$SVC_USER" -m 700 "$BROWSER_QUEUE"
  install -d -m 700 "$BROWSER_WORK"
  install -d -o root -g "$SVC_USER" -m 750 "$BROWSER_RESULT"
  install -m 644 "$dir/deploy/$BROWSER_UNIT.service" "/etc/systemd/system/$BROWSER_UNIT.service"
  install -m 644 "$dir/deploy/$BROWSER_UNIT.path" "/etc/systemd/system/$BROWSER_UNIT.path"
  chmod 755 "$dir/deploy/browser-ctl.sh" "$dir/deploy/browser/entrypoint.sh" 2>/dev/null || true
  systemctl daemon-reload
  systemctl enable --now "$BROWSER_UNIT.path" >/dev/null 2>&1 || warn "cannot enable $BROWSER_UNIT.path"
  # образа нет (обновление со старой версии) — собрать; ошибка сборки не мешает обновлению
  if have_cmd podman && ! podman image exists localhost/linuxops-browser:1 2>/dev/null; then browser_image_build "$dir" || true; fi
}

browser_remove_units() {
  systemctl disable --now "$BROWSER_UNIT.path" >/dev/null 2>&1 || true
  systemctl stop "$BROWSER_UNIT.service" 2>/dev/null || true
  rm -f "/etc/systemd/system/$BROWSER_UNIT.service" "/etc/systemd/system/$BROWSER_UNIT.path"
  systemctl daemon-reload 2>/dev/null || true
  # контейнеры сеансов
  if have_cmd podman; then
    local c
    while read -r c; do
      [[ -n $c ]] && podman rm -f "$c" >/dev/null 2>&1 || true
    done < <(podman ps -aq --filter "label=linuxops.browser=1" 2>/dev/null || true)
  fi
}

# Образ браузера файлом — для сервера без доступа к зеркалу Alpine:
#   на машине с интернетом: linuxops-web browser-image save /tmp/linuxops-browser.tar
#   на сервере:             linuxops-web browser-image load /tmp/linuxops-browser.tar
# Файл $BROWSER_IMAGE_TAR (если лежит) установка и обновление загружают сами вместо сборки.
BROWSER_IMAGE=localhost/linuxops-browser:1
BROWSER_IMAGE_TAR="$DATA_DIR/linuxops-browser.tar"

browser_image_save() {
  local out="${1:-}"
  [[ -n $out ]] || die "usage: linuxops-web browser-image save FILE.tar"
  have_cmd podman || die "podman required"
  podman image exists "$BROWSER_IMAGE" 2>/dev/null || die "no image $BROWSER_IMAGE here — build it first: linuxops-web browser-image"
  rm -f "$out"
  podman save -o "$out" "$BROWSER_IMAGE" || die "podman save failed"
  sha256sum "$out" | awk '{print $1}' >"$out.sha256"
  log "saved $BROWSER_IMAGE → $out ($(du -h "$out" | cut -f1)), sha256 in $out.sha256"
}

browser_image_load() {
  local f="${1:-}"
  [[ -n $f && -f $f ]] || die "usage: linuxops-web browser-image load FILE.tar"
  have_cmd podman || die "podman required"
  if [[ -f $f.sha256 ]]; then
    [[ "$(sha256sum "$f" | awk '{print $1}')" == "$(tr -d ' \n' <"$f.sha256")" ]] || die "checksum mismatch: $f"
    log "checksum OK"
  else
    warn "no $f.sha256 — checksum not verified"
  fi
  podman load -i "$f" || die "podman load failed"
  # в архиве должен быть именно наш образ: помощник root запускает только его
  podman image exists "$BROWSER_IMAGE" 2>/dev/null || die "archive has no $BROWSER_IMAGE (use a file made by: linuxops-web browser-image save)"
  log "image ready: $BROWSER_IMAGE"
}

browser_image_build() {
  local dir="${1:-$CURRENT_LINK}"
  [[ -f $dir/deploy/browser/Containerfile ]] || { warn "no browser Containerfile"; return 1; }
  have_cmd podman || { warn "podman not installed — Browser tab will not start containers"; return 1; }
  # образ файлом рядом с данными — без сети
  if [[ -f $BROWSER_IMAGE_TAR ]]; then
    log "loading browser image from $BROWSER_IMAGE_TAR"
    ( browser_image_load "$BROWSER_IMAGE_TAR" ) && return 0
    warn "loading $BROWSER_IMAGE_TAR failed — trying to build"
  fi
  log "building browser image (Alpine Chromium + Xvfb + x11vnc)…"
  if bash "$dir/deploy/browser-ctl.sh" build-image; then
    log "browser image ready"
    return 0
  fi
  warn "browser image build failed: needs the Alpine mirror. Offline: on a machine with internet run 'linuxops-web browser-image save FILE.tar', copy FILE.tar (+ .sha256) here and run 'linuxops-web browser-image load FILE.tar' (or put it as $BROWSER_IMAGE_TAR before install/update)"
  return 1
}

# shellcheck source=storage.sh
source "$(dirname "${BASH_SOURCE[0]}")/storage.sh"
# shellcheck source=cert.sh
source "$(dirname "${BASH_SOURCE[0]}")/cert.sh"
