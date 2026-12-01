#!/usr/bin/env bash
# Помощник root для сеансов Browser: читает запросы службы из очереди, запускает/останавливает podman.
# Вызов: browser-ctl.sh apply   (из linuxops-browser.service)
# Запросы: $DATA_DIR/browser/queue/<id>.req (JSON). Ответ: /run/linuxops-browser/<id>.json
set -euo pipefail
SRC="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
# shellcheck source=lib/common.sh
if [[ -f "$SRC/deploy/lib/common.sh" ]]; then
  # при вызове из /opt/linuxops-web/current
  source "$SRC/deploy/lib/common.sh"
else
  DATA_DIR=/var/lib/linuxops-web
  ETC_DIR=/etc/linuxops-web
  SVC_USER=linuxops-web
fi

QUEUE_DIR=${LINUXOPS_BROWSER_QUEUE:-$DATA_DIR/browser/queue}
RESULT_DIR=${LINUXOPS_BROWSER_RESULT:-/run/linuxops-browser}
WORK_ROOT=${LINUXOPS_BROWSER_WORK:-/var/lib/linuxops-web/browser/work}
IMAGE=${LINUXOPS_BROWSER_IMAGE:-localhost/linuxops-browser:1}
LABEL=linuxops.browser=1

_id_ok() { [[ "$1" =~ ^[a-fA-F0-9]{8,64}$ || "$1" == boot ]]; }

_result() { # _result ID OK MESSAGE [PORT]
  # путь ответа — только из проверенного id: иначе root пишет куда скажут (../../…)
  if ! _id_ok "$1"; then
    logger -t linuxops-browser "rejected request: bad id ($3)" 2>/dev/null || true
    return 0
  fi
  install -d -o root -g "$SVC_USER" -m 750 "$RESULT_DIR"
  local tmp port="${4:-0}"
  tmp=$(mktemp "$RESULT_DIR/.res.XXXXXX")
  jq -n --arg id "$1" --argjson ok "$2" --arg msg "$3" --argjson port "$port" \
    '{id:$id, ok:$ok, message:$msg, port:$port, at:(now|todate)}' >"$tmp"
  chown root:"$SVC_USER" "$tmp"; chmod 640 "$tmp"
  mv -f "$tmp" "$RESULT_DIR/$1.json"
}

_free_port() {
  # rootful podman пробрасывает порт правилом nftables, а не сокетом — ss его не видит:
  # занятые берём и из проброса работающих контейнеров
  local p used
  used=" $(podman ps -a --format '{{.Ports}}' 2>/dev/null | grep -o ':[0-9]*->' | tr -d ':>-' | tr '\n' ' ') "
  for p in $(seq 15900 16900); do
    [[ $used == *" $p "* ]] && continue
    if ! ss -ltn "( sport = :$p )" 2>/dev/null | grep -q ":$p"; then
      echo "$p"; return 0
    fi
  done
  return 1
}

# Корневые сертификаты, которым доверяет сервер, — JSON-массив base64 DER для политики Chromium CACertificates.
# Главный источник — собранный системой список доверенных для TLS (как бы ни добавили: файл в anchors, `trust anchor`
# (.p11-kit в /etc/pki/ca-trust/source), BEGIN TRUSTED CERTIFICATE; отозванные из blocklist туда не попадают):
# RHEL/Alma — tls-ca-bundle.pem (update-ca-trust), Debian — ca-certificates.crt, SUSE — ca-bundle.pem.
# Нет списка — папки anchors (в файле может быть несколько PEM; DER — по одному; прочее пропускается).
# 0.7.29 читал только anchors — корень, добавленный `trust anchor`, браузер не видел (замечание владельца 01.12.2026).
HOST_CA_BUNDLES=${LINUXOPS_BROWSER_CA_BUNDLES:-"/etc/pki/ca-trust/extracted/pem/tls-ca-bundle.pem /etc/ssl/certs/ca-certificates.crt /var/lib/ca-certificates/ca-bundle.pem"}
HOST_CA_DIRS=${LINUXOPS_BROWSER_CA_DIRS:-"/etc/pki/ca-trust/source/anchors /usr/share/pki/ca-trust-source/anchors /usr/local/share/ca-certificates"}
_pem_bodies() { # FILE… — тело каждого PEM-блока сертификата одной строкой (это и есть base64 DER)
  awk '/-----BEGIN CERTIFICATE-----/{c="";on=1;next} /-----END CERTIFICATE-----/{if(on&&c!="")print c;on=0;next} on{gsub(/[\r \t]/,"");c=c $0}' "$@"
}
_host_cas() {
  local d f b
  for b in $HOST_CA_BUNDLES; do
    if [[ -s "$b" ]] && grep -q -- '-----BEGIN CERTIFICATE-----' "$b" 2>/dev/null; then
      _pem_bodies "$b" | { grep -E '^[A-Za-z0-9+/]{100,}={0,2}$' || true; } | sort -u | jq -R . | jq -s .
      return
    fi
  done
  for d in $HOST_CA_DIRS; do
    [[ -d "$d" ]] || continue
    while IFS= read -r -d '' f; do
      if grep -q -- '-----BEGIN CERTIFICATE-----' "$f" 2>/dev/null; then
        _pem_bodies "$f"
      else
        openssl x509 -inform DER -in "$f" -outform DER 2>/dev/null | base64 -w0 && echo
      fi
    done < <(find -L "$d" -maxdepth 1 -type f -print0 2>/dev/null)
  done | { grep -E '^[A-Za-z0-9+/]{100,}={0,2}$' || true; } | sort -u | jq -R . | jq -s .
}

_write_policies() { # DIR PAC_BASE64
  local dir="$1" pac="$2" casf
  install -d -m 755 "$dir"
  # список корней — через файл вне папки политик (Chromium читает в ней каждый .json): 100+ сертификатов
  # аргументом jq не влезают в предел длины командной строки («Argument list too long», 0.7.30 до выпуска)
  casf=$(mktemp)
  _host_cas 2>/dev/null >"$casf" || true
  jq -e 'type == "array"' "$casf" >/dev/null 2>&1 || echo '[]' >"$casf"
  # Адреса — PAC-скриптом (из белого списка напрямую, остальное — на мёртвый прокси): URLBlocklist «*» не годится,
  # Chromium с ним зависает. file:// — запрещён; настройки, история, загрузки, DevTools, инкогнито — выключены
  jq -n --arg pac "data:application/x-ns-proxy-autoconfig;base64,$pac" --slurpfile cas "$casf" '{
    "CACertificates": $cas[0],
    "ProxySettings": {"ProxyMode": "pac_script", "ProxyPacUrl": $pac},
    "URLBlocklist": ["file://*", "chrome://*", "chrome-untrusted://*", "devtools://*", "view-source:*", "filesystem:*"],
    "DeveloperToolsAvailability": 2,
    "IncognitoModeAvailability": 1,
    "BrowserGuestModeEnabled": false,
    "BrowserAddPersonEnabled": false,
    "DownloadRestrictions": 3,
    "AllowFileSelectionDialogs": false,
    "PrintingEnabled": false,
    "DefaultBrowserSettingEnabled": false,
    "BrowserSignin": 0,
    "SyncDisabled": true,
    "PasswordManagerEnabled": false,
    "AutofillAddressEnabled": false,
    "AutofillCreditCardEnabled": false,
    "CommandLineFlagSecurityWarningsEnabled": false
  }' >"$dir/linuxops.json"
  rm -f "$casf"
  chmod 644 "$dir/linuxops.json"
}

do_start() {
  local id name url width height password image pac port work policies
  id=$(jq -r '.id // empty' <<<"$1")
  name=$(jq -r '.name // empty' <<<"$1")
  url=$(jq -r '.url // empty' <<<"$1")
  width=$(jq -r '.width // 1280' <<<"$1")
  height=$(jq -r '.height // 800' <<<"$1")
  password=$(jq -r '.password // empty' <<<"$1")
  image=$IMAGE  # образ — только свой: служба его не выбирает
  pac=$(jq -r '.pac // empty' <<<"$1")

  [[ "$id" =~ ^[a-fA-F0-9]{8,64}$ ]] || { _result "$id" false "bad id"; return; }
  [[ "$name" =~ ^linuxops-browser-[a-fA-F0-9]+$ ]] || { _result "$id" false "bad name"; return; }
  # URL уже проверен службой (AbsoluteUri); здесь ещё раз: схема, длина, без пробелов и управляющих символов
  [[ "$url" =~ ^https?://[^[:space:][:cntrl:]]+$ && ${#url} -le 2048 ]] || { _result "$id" false "bad url"; return; }
  [[ "$password" =~ ^[a-fA-F0-9]{8,64}$ ]] || { _result "$id" false "bad password"; return; }
  [[ "$width" =~ ^[0-9]{3,4}$ && "$height" =~ ^[0-9]{3,4}$ ]] || { _result "$id" false "bad size"; return; }
  [[ "$pac" =~ ^[A-Za-z0-9+/=]{20,}$ ]] || { _result "$id" false "bad pac"; return; }
  command -v podman >/dev/null 2>&1 || { _result "$id" false "podman not installed"; return; }
  if ! podman image exists "$image" 2>/dev/null; then
    _result "$id" false "image $image missing — rebuild: linuxops-web browser-image"; return
  fi

  port=$(_free_port) || { _result "$id" false "no free VNC port"; return; }
  work="$WORK_ROOT/$name"
  policies="$work/policies"
  rm -rf "$work"
  install -d -m 700 "$work"
  _write_policies "$policies" "$pac"

  # уже есть — убрать
  podman rm -f "$name" >/dev/null 2>&1 || true

  # conmon — в своём юните (scope): иначе он остаётся в linuxops-browser.service, тот не завершается
  # (новые запросы не обрабатываются), а через 90 с systemd убивает conmon
  if ! systemd-run --quiet --scope --collect --unit="$name-run" -- podman run -d --replace \
      --name "$name" \
      --label "$LABEL" \
      --read-only \
      --tmpfs /tmp:rw,size=512m,mode=1777 \
      --tmpfs /home/browser:rw,size=64m,mode=1777 \
      --tmpfs /dev/shm:rw,size=256m \
      --memory=1536m \
      --pids-limit=256 \
      --security-opt no-new-privileges \
      --user 1000:1000 \
      -p "127.0.0.1:${port}:5900" \
      -v "$policies:/etc/chromium/policies/managed:ro,Z" \
      -e "LINUXOPS_URL=$url" \
      -e "LINUXOPS_WIDTH=$width" \
      -e "LINUXOPS_HEIGHT=$height" \
      -e "LINUXOPS_VNC_PASS=$password" \
      "$image" >/tmp/linuxops-browser-run.$$.log 2>&1; then
    _result "$id" false "podman run failed: $(tr '\n' ' ' </tmp/linuxops-browser-run.$$.log | head -c 400)"
    rm -f /tmp/linuxops-browser-run.$$.log
    return
  fi
  rm -f /tmp/linuxops-browser-run.$$.log

  # дождаться VNC
  local i
  for i in $(seq 1 40); do
    if timeout 0.3 bash -c "echo >/dev/tcp/127.0.0.1/$port" 2>/dev/null; then
      _result "$id" true "started" "$port"
      return
    fi
    sleep 0.25
  done
  podman rm -f "$name" >/dev/null 2>&1 || true
  _result "$id" false "VNC did not open on port $port"
}

do_stop() {
  local id name
  id=$(jq -r '.id // empty' <<<"$1")
  name=$(jq -r '.name // empty' <<<"$1")
  [[ "$name" =~ ^linuxops-browser-[a-fA-F0-9]+$ ]] || { _result "$id" false "bad name"; return; }
  podman rm -f "$name" >/dev/null 2>&1 || true
  rm -rf "${WORK_ROOT:?}/$name" 2>/dev/null || true
  _result "$id" true "stopped"
}

do_cleanup() {
  local id c
  id=$(jq -r '.id // "boot"' <<<"$1")
  if command -v podman >/dev/null 2>&1; then
    while read -r c; do
      [[ -n $c ]] && podman rm -f "$c" >/dev/null 2>&1 || true
    done < <(podman ps -aq --filter "label=$LABEL" 2>/dev/null || true)
  fi
  rm -rf "$WORK_ROOT" 2>/dev/null || true
  install -d -m 700 "$WORK_ROOT"
  _result "$id" true "cleaned"
}

apply_one() {
  local f="$1" raw op
  # только обычный файл службы, не ссылка
  [[ -f $f && ! -L $f ]] || { rm -f "$f"; return; }
  # владелец — служба
  local owner; owner=$(stat -c '%U' "$f" 2>/dev/null || true)
  [[ "$owner" == "$SVC_USER" || "$owner" == root ]] || { rm -f "$f"; return; }
  raw=$(cat "$f" || true)
  rm -f "$f"
  [[ -n $raw ]] || return
  op=$(jq -r '.op // empty' <<<"$raw" 2>/dev/null || true)
  case "$op" in
    start) do_start "$raw" ;;
    stop) do_stop "$raw" ;;
    cleanup) do_cleanup "$raw" ;;
    *) _result "$(jq -r '.id // "x"' <<<"$raw" 2>/dev/null || echo x)" false "unknown op" ;;
  esac
}

cmd_apply() {
  install -d -o "$SVC_USER" -g "$SVC_USER" -m 700 "$(dirname "$QUEUE_DIR")"
  install -d -o "$SVC_USER" -g "$SVC_USER" -m 700 "$QUEUE_DIR"
  install -d -o root -g "$SVC_USER" -m 750 "$RESULT_DIR"
  install -d -m 700 "$WORK_ROOT"
  local f
  shopt -s nullglob
  for f in "$QUEUE_DIR"/*.req; do
    apply_one "$f"
  done
}

cmd_build_image() {
  local dir="$SRC/deploy/browser"
  [[ -f $dir/Containerfile ]] || die "no Containerfile in $dir"
  need_root
  command -v podman >/dev/null 2>&1 || die "podman required"
  log "building $IMAGE from $dir"
  # сеть нужна для apk в Alpine (зеркало/CDN). Без интернета — загрузите образ файлом: podman load -i …
  podman build -t "$IMAGE" -f "$dir/Containerfile" "$dir"
  log "image ready: $IMAGE ($(podman image inspect -f '{{.Size}}' "$IMAGE" 2>/dev/null || echo '?'))"
}

case "${1:-}" in
  apply) cmd_apply ;;
  build-image) cmd_build_image ;;
  *) echo "usage: $0 apply | build-image" >&2; exit 1 ;;
esac
