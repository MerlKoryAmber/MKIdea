#!/usr/bin/env bash
# Сертификат веб-интерфейса из ⚙ (0.7.27): служба без root кладёт запрос в $CERT_DIR,
# linuxops-web-cert.path → `linuxops-web cert apply-request` (root). Итог — $CERT_RESULT_DIR/result
# (каталог root, служба только читает). Пароль и ключ в журнал не пишутся; файлы запроса удаляются сразу.
# shellcheck disable=SC2034

CERT_DIR=$DATA_DIR/cert
CERT_RESULT_DIR=/run/linuxops-web-cert
CERT_UNIT=linuxops-web-cert
CERT_MAX=65536

# Юниты помощника (не путать с cert_ensure в common.sh — тот выпускает локальный сертификат).
cert_units_ensure() {
  local dir="$1"
  [[ -L $CERT_DIR ]] && rm -f "$CERT_DIR"
  install -d -o "$SVC_USER" -g "$SVC_USER" -m 700 "$CERT_DIR"
  _cert_result_dir
  install -m 644 "$dir/deploy/$CERT_UNIT.service" "/etc/systemd/system/$CERT_UNIT.service"
  install -m 644 "$dir/deploy/$CERT_UNIT.path" "/etc/systemd/system/$CERT_UNIT.path"
  systemctl daemon-reload
  systemctl enable --now "$CERT_UNIT.path" >/dev/null 2>&1 || warn "cannot enable $CERT_UNIT.path"
}

cert_units_remove() {
  systemctl disable --now "$CERT_UNIT.path" >/dev/null 2>&1 || true
  rm -f "/etc/systemd/system/$CERT_UNIT.service" "/etc/systemd/system/$CERT_UNIT.path"
  systemctl daemon-reload 2>/dev/null || true
}

_cert_result_dir() {
  [[ -L $CERT_RESULT_DIR ]] && rm -f "$CERT_RESULT_DIR"
  install -d -o root -g "$SVC_USER" -m 750 "$CERT_RESULT_DIR"
  chown root:"$SVC_USER" "$CERT_RESULT_DIR"; chmod 750 "$CERT_RESULT_DIR"
}

_cert_result() { # _cert_result ID OK MESSAGE [EXTRA_JSON]
  _cert_result_dir
  local tmp; tmp=$(mktemp "$CERT_RESULT_DIR/.result.XXXXXX")
  jq -n --arg id "$1" --argjson ok "$2" --arg msg "$3" --argjson extra "${4:-{\}}" \
    '{id:$id, ok:$ok, message:$msg, at:(now|todate)} + $extra' >"$tmp" \
    || printf '{"id":"%s","ok":false,"message":"internal error"}\n' "$1" >"$tmp"
  chown root:"$SVC_USER" "$tmp"; chmod 640 "$tmp"
  mv -f "$tmp" "$CERT_RESULT_DIR/result"
}

_cert_rm_req() {
  rm -f -- "$CERT_DIR/request" "$CERT_DIR/file.pfx" "$CERT_DIR/file.crt" "$CERT_DIR/file.key" \
    "$CERT_RESULT_DIR/.request" 2>/dev/null || true
}

# Разбор уже готовых PEM (серверный сертификат первым, цепочка за ним) + ключ без пароля в файле.
# Печатает JSON-объект полей; код возврата 0 — ок, иначе сообщение на stderr.
_cert_info_json() {
  local crt="$1" key="$2" leaf tmp chain_n=0
  tmp=$(mktemp -d)
  # путь подставить сейчас: на RETURN локальный tmp уже снят (set -u)
  # shellcheck disable=SC2064
  trap "rm -rf '$tmp'" RETURN
  # первый сертификат — серверный
  awk 'BEGIN{n=0} /BEGIN CERTIFICATE/{n++} n==1{print} n>1{exit}' "$crt" >"$tmp/leaf.pem"
  [[ -s $tmp/leaf.pem ]] || { echo "no certificate in PEM" >&2; return 1; }
  # цепочка — остальные
  awk 'BEGIN{n=0} /BEGIN CERTIFICATE/{n++; if(n==1) next} n>=2{print}' "$crt" >"$tmp/chain.pem" || true
  grep -q BEGIN "$tmp/chain.pem" 2>/dev/null && chain_n=1

  openssl x509 -in "$tmp/leaf.pem" -noout -checkend 0 >/dev/null 2>&1 \
    || { echo "certificate has expired" >&2; return 1; }

  local subj issuer end fp san_raw days
  subj=$(openssl x509 -in "$tmp/leaf.pem" -noout -subject -nameopt RFC2253 2>/dev/null | sed 's/^subject=//')
  issuer=$(openssl x509 -in "$tmp/leaf.pem" -noout -issuer -nameopt RFC2253 2>/dev/null | sed 's/^issuer=//')
  end=$(openssl x509 -in "$tmp/leaf.pem" -noout -enddate 2>/dev/null | sed 's/^notAfter=//')
  fp=$(openssl x509 -in "$tmp/leaf.pem" -noout -fingerprint -sha256 2>/dev/null | sed 's/^sha256 Fingerprint=//;s/://g' | tr 'A-F' 'a-f')
  san_raw=$(openssl x509 -in "$tmp/leaf.pem" -noout -ext subjectAltName 2>/dev/null | grep -v 'X509v3' | tr -d '\n' | sed 's/^ *//')
  # дни до конца (UTC)
  local end_epoch now_epoch
  end_epoch=$(date -u -d "$end" +%s 2>/dev/null || date -u -j -f "%b %d %T %Y %Z" "$end" +%s 2>/dev/null || echo 0)
  now_epoch=$(date -u +%s)
  days=$(( (end_epoch - now_epoch) / 86400 ))

  local pub_c pub_k
  pub_c=$(openssl x509 -in "$tmp/leaf.pem" -noout -pubkey 2>/dev/null | openssl pkey -pubin -outform DER 2>/dev/null | sha256sum | awk '{print $1}')
  pub_k=$(openssl pkey -in "$key" -pubout -outform DER 2>/dev/null | sha256sum | awk '{print $1}')
  [[ -n $pub_c && -n $pub_k && $pub_c == "$pub_k" ]] || { echo "certificate and key do not match" >&2; return 1; }

  local local_ca=false
  if [[ -f $PKI_DIR/ca/ca.crt ]]; then
    openssl verify -CAfile "$PKI_DIR/ca/ca.crt" "$tmp/leaf.pem" >/dev/null 2>&1 && local_ca=true
  fi

  # SAN → JSON-массив строк (DNS:… / IP:…)
  local san_json='[]'
  if [[ -n $san_raw ]]; then
    san_json=$(printf '%s' "$san_raw" | tr ',' '\n' | sed 's/^ *//;s/ *$//' | grep -E '^(DNS|IP Address|IP):' \
      | sed 's/^IP Address:/IP:/' | jq -R -s -c 'split("\n") | map(select(length>0))')
  fi

  jq -n \
    --arg subject "$subj" --arg issuer "$issuer" --arg not_after "$end" \
    --arg fingerprint "$fp" --argjson days "$days" --argjson san "$san_json" \
    --argjson has_chain "$chain_n" --argjson local_ca "$local_ca" --argjson key_matches true \
    '{subject:$subject, issuer:$issuer, not_after:$not_after, days_left:$days, fingerprint:$fingerprint,
      san:$san, has_chain:($has_chain==1), local_ca:$local_ca, key_matches:$key_matches}'
}

# Разобрать PFX → full.pem + key.pem в каталоге $1; исходник — $2; пароль в CERTPASS (env).
_cert_unpack_pfx() {
  local out="$1" f="$2"
  _p12() {
    openssl pkcs12 -in "$f" -passin env:CERTPASS "$@" 2>/dev/null \
      || openssl pkcs12 -legacy -in "$f" -passin env:CERTPASS "$@" 2>/dev/null
  }
  _p12 -clcerts -nokeys -out "$out/leaf.pem" || { echo "cannot open PFX (wrong password?)" >&2; return 1; }
  _p12 -cacerts -nokeys -out "$out/chain.pem" || true
  _p12 -nocerts -nodes -out "$out/k.pem" || { echo "no private key in PFX" >&2; return 1; }
  { openssl x509 -in "$out/leaf.pem"; grep -q BEGIN "$out/chain.pem" 2>/dev/null && cat "$out/chain.pem"; } >"$out/full.pem"
  mv -f "$out/k.pem" "$out/key.pem"
}

# PEM: сертификат (+ цепочка) $2 и ключ $3 → full.pem + key.pem в $1; пароль ключа — CERTPASS (может быть пустым).
_cert_unpack_pem() {
  local out="$1" crt="$2" key="$3"
  grep -q "BEGIN CERTIFICATE" "$crt" || { echo "not a PEM certificate" >&2; return 1; }
  if [[ -n ${CERTPASS:-} ]]; then
    openssl pkey -in "$key" -passin env:CERTPASS -out "$out/key.pem" 2>/dev/null \
      || { echo "cannot open private key (wrong password?)" >&2; return 1; }
  else
    # пустой пароль явно: без -passin openssl спросил бы его с терминала
    openssl pkey -in "$key" -passin pass: -out "$out/key.pem" 2>/dev/null \
      || { echo "cannot open private key (password required?)" >&2; return 1; }
  fi
  # нормализовать: каждый сертификат через openssl x509
  : >"$out/full.pem"
  local block="" line
  while IFS= read -r line || [[ -n $line ]]; do
    block+="$line"$'\n'
    if [[ $line == *"END CERTIFICATE"* ]]; then
      printf '%s' "$block" | openssl x509 2>/dev/null >>"$out/full.pem" || { echo "bad certificate in PEM" >&2; return 1; }
      block=""
    fi
  done <"$crt"
  grep -q "BEGIN CERTIFICATE" "$out/full.pem" || { echo "no certificate in PEM" >&2; return 1; }
}

_cert_current_json() {
  [[ -f $PKI_DIR/web.crt && -f $PKI_DIR/web.key ]] || { echo "no certificate installed" >&2; return 1; }
  _cert_info_json "$PKI_DIR/web.crt" "$PKI_DIR/web.key"
}

cmd_cert_apply_request() {
  local req="$CERT_DIR/request" body id mode kind
  [[ -L $CERT_DIR || ! -d $CERT_DIR ]] && exit 0
  [[ -e $req || -L $req ]] || exit 0
  _cert_result_dir
  local mine="$CERT_RESULT_DIR/.request"
  rm -f "$mine"
  # забрать JSON к себе; файлы рядом — проверить и сразу убрать после чтения
  mv -f -- "$req" "$mine" 2>/dev/null || { _cert_rm_req; exit 0; }
  if [[ -L $mine || ! -f $mine || $(stat -c %u "$mine") != "$(id -u "$SVC_USER")" ]]; then
    _cert_rm_req; rm -f "$mine"; exit 0
  fi
  body=$(head -c "$CERT_MAX" "$mine"); rm -f "$mine"
  id=$(jq -r '.id // ""' <<<"$body" 2>/dev/null || true)
  [[ $id =~ ^[a-f0-9]{32}$ ]] || { _cert_rm_req; _cert_result "" false "bad request"; return 0; }
  mode=$(jq -r '.mode // ""' <<<"$body")
  kind=$(jq -r '.kind // ""' <<<"$body")

  # status — текущий установленный, без файлов
  if [[ $mode == status ]]; then
    _cert_rm_req
    local info err
    if info=$(_cert_current_json 2>"$CERT_RESULT_DIR/.err"); then
      _cert_result "$id" true "" "$info"
    else
      err=$(tr -d '\r' <"$CERT_RESULT_DIR/.err" | head -1); rm -f "$CERT_RESULT_DIR/.err"
      _cert_result "$id" false "${err:-cannot read certificate}"
    fi
    return 0
  fi

  [[ $mode == check || $mode == apply ]] || { _cert_rm_req; _cert_result "$id" false "mode: check | apply | status"; return 0; }
  [[ $kind == pfx || $kind == pem ]] || { _cert_rm_req; _cert_result "$id" false "kind: pfx | pem"; return 0; }

  # пароль — только в env, не в argv и не в лог
  local pw
  pw=$(jq -r '.password // ""' <<<"$body")
  # ограничить длину и печатные символы
  if [[ ${#pw} -gt 256 ]] || [[ -n $pw && ! $pw =~ ^[[:print:]]+$ ]]; then
    _cert_rm_req; _cert_result "$id" false "bad password"; return 0
  fi
  export CERTPASS="$pw"

  # файлы: только обычные, владелец — служба, размер ≤ 64 КБ, не ссылки
  _cert_take() { # _cert_take SRC DST — скопировать к себе и удалить исходник
    local src="$1" dst="$2"
    [[ -e $src || -L $src ]] || { echo "missing $src" >&2; return 1; }
    if [[ -L $src || ! -f $src || $(stat -c %u "$src") != "$(id -u "$SVC_USER")" ]]; then
      echo "bad file $src" >&2; return 1
    fi
    local sz; sz=$(stat -c %s "$src")
    (( sz > 0 && sz <= CERT_MAX )) || { echo "file too large (max 64 KiB)" >&2; return 1; }
    head -c "$CERT_MAX" "$src" >"$dst"
    rm -f -- "$src"
  }

  local work; work=$(mktemp -d)
  # shellcheck disable=SC2064
  trap "rm -rf '$work'; unset CERTPASS; _cert_rm_req" RETURN

  local err=""
  if [[ $kind == pfx ]]; then
    [[ -n $pw ]] || { _cert_rm_req; _cert_result "$id" false "PFX password required"; return 0; }
    if ! _cert_take "$CERT_DIR/file.pfx" "$work/in.pfx" 2>"$work/e"; then
      err=$(cat "$work/e"); _cert_rm_req; _cert_result "$id" false "${err:-bad PFX file}"; return 0
    fi
    if ! _cert_unpack_pfx "$work" "$work/in.pfx" 2>"$work/e"; then
      err=$(cat "$work/e"); _cert_rm_req; _cert_result "$id" false "${err:-cannot open PFX}"; return 0
    fi
  else
    if ! _cert_take "$CERT_DIR/file.crt" "$work/in.crt" 2>"$work/e"; then
      err=$(cat "$work/e"); _cert_rm_req; _cert_result "$id" false "${err:-bad certificate file}"; return 0
    fi
    if ! _cert_take "$CERT_DIR/file.key" "$work/in.key" 2>"$work/e"; then
      err=$(cat "$work/e"); _cert_rm_req; _cert_result "$id" false "${err:-bad key file}"; return 0
    fi
    if ! _cert_unpack_pem "$work" "$work/in.crt" "$work/in.key" 2>"$work/e"; then
      err=$(cat "$work/e"); _cert_rm_req; _cert_result "$id" false "${err:-cannot open PEM}"; return 0
    fi
  fi
  _cert_rm_req
  unset CERTPASS

  local info
  if ! info=$(_cert_info_json "$work/full.pem" "$work/key.pem" 2>"$work/e"); then
    err=$(tr -d '\r' <"$work/e" | head -1)
    _cert_result "$id" false "${err:-certificate check failed}"
    return 0
  fi

  if [[ $mode == check ]]; then
    _cert_result "$id" true "ok" "$info"
    return 0
  fi

  # apply — поставить через cert_put (откат при nginx -t); die в подоболочке
  local put_err
  if ! put_err=$(cert_put "$work/full.pem" "$work/key.pem" 2>&1); then
    _cert_result "$id" false "${put_err:-nginx rejected the certificate}"
    return 0
  fi
  logger -t linuxops-web "сертификат: установлен ($(jq -r .subject <<<"$info"), $(jq -r .fingerprint <<<"$info"))" 2>/dev/null || true
  _cert_result "$id" true "installed" "$info"
}
