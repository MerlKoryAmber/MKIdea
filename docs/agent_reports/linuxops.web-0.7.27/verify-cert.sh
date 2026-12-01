#!/usr/bin/env bash
# Проверка помощника сертификата 0.7.27 на стенде. Запускать root: bash verify-cert.sh
set -euo pipefail
WORKDIR=$(mktemp -d /tmp/cert-test.XXXXXX)
cd "$WORKDIR"
echo "WORKDIR=$WORKDIR"

req_id() { openssl rand -hex 16; }
wait_result() {
  local id="$1" n=0
  while (( n < 50 )); do
    if [[ -f /run/linuxops-web-cert/result ]]; then
      local rid; rid=$(jq -r .id /run/linuxops-web-cert/result 2>/dev/null || true)
      if [[ $rid == "$id" ]]; then
        cat /run/linuxops-web-cert/result
        return 0
      fi
    fi
    sleep 0.4; n=$((n+1))
  done
  echo "{\"ok\":false,\"message\":\"timeout waiting for $id\"}"
  return 1
}
submit() {
  local mode="$1" kind="${2:-}" pass="${3:-}"
  local id; id=$(req_id)
  local dir=/var/lib/linuxops-web/cert
  local json
  if [[ $mode == status ]]; then
    json=$(jq -n --arg id "$id" --arg mode "$mode" '{id:$id, mode:$mode}')
  elif [[ -n $pass ]]; then
    json=$(jq -n --arg id "$id" --arg mode "$mode" --arg kind "$kind" --arg password "$pass" \
      '{id:$id, mode:$mode, kind:$kind, password:$password}')
  else
    json=$(jq -n --arg id "$id" --arg mode "$mode" --arg kind "$kind" '{id:$id, mode:$mode, kind:$kind}')
  fi
  # path-юнит срабатывает на появление файла — убрать хвост и дать паузу
  rm -f "$dir/request"
  sleep 0.3
  systemctl reset-failed linuxops-web-cert.service linuxops-web-cert.path 2>/dev/null || true
  systemctl start linuxops-web-cert.path 2>/dev/null || true
  printf '%s' "$json" | runuser -u linuxops-web -- tee "$dir/request.tmp" >/dev/null
  runuser -u linuxops-web -- chmod 600 "$dir/request.tmp" 2>/dev/null || true
  runuser -u linuxops-web -- mv -f "$dir/request.tmp" "$dir/request"
  wait_result "$id"
}
put_svc() { # put_svc SRC NAME — от root в каталог службы, владелец linuxops-web
  local dst="/var/lib/linuxops-web/cert/$2"
  install -o linuxops-web -g linuxops-web -m 600 "$1" "$dst"
}
expect_ok() { local f="$1"; echo "--- $f"; jq . "$f"; jq -e .ok "$f" >/dev/null; }
expect_fail() { local f="$1"; echo "--- $f"; jq . "$f"; jq -e '.ok == false' "$f" >/dev/null; }

echo "=== 0. status ==="
submit status | tee status.json
expect_ok status.json
ORIG_FP=$(jq -r .fingerprint status.json)
echo "ORIG_FP=$ORIG_FP"

openssl genrsa -out ca.key 2048 2>/dev/null
openssl req -x509 -new -key ca.key -sha256 -days 3650 -subj "/CN=Test CA" -out ca.crt
openssl genrsa -out server.key 2048 2>/dev/null
openssl req -new -key server.key -subj "/CN=cert-test" -out server.csr
cat >server.ext <<'EOF'
basicConstraints=CA:FALSE
keyUsage=digitalSignature,keyEncipherment
extendedKeyUsage=serverAuth
subjectAltName=DNS:cert-test,DNS:linuxops-web,IP:192.168.0.169
EOF
openssl x509 -req -in server.csr -CA ca.crt -CAkey ca.key -CAcreateserial -days 30 -sha256 \
  -extfile server.ext -out server.crt 2>/dev/null
cat server.crt ca.crt > full.pem

openssl genrsa -out other.key 2048 2>/dev/null

openssl req -new -key server.key -subj "/CN=expired" -out exp.csr
openssl x509 -req -in exp.csr -CA ca.crt -CAkey ca.key -CAcreateserial -sha256 -extfile server.ext \
  -not_before 20200101000000Z -not_after 20200102000000Z -out exp.crt 2>/dev/null
cat exp.crt ca.crt > exp-full.pem

openssl pkcs8 -topk8 -v2 aes-256-cbc -in server.key -out server.key.enc -passout pass:keypass 2>/dev/null
openssl pkcs12 -export -inkey server.key -in server.crt -certfile ca.crt -out server-aes.pfx -passout pass:pfxpass 2>/dev/null
if ! openssl pkcs12 -export -inkey server.key -in server.crt -certfile ca.crt -out server-leg.pfx -passout pass:legpass \
  -keypbe PBE-SHA1-3DES -certpbe PBE-SHA1-3DES -macalg sha1 2>/dev/null; then
  echo "WARN: legacy PFX not created by this openssl — reuse AES with note"
  cp server-aes.pfx server-leg.pfx
  LEGPASS=pfxpass
  LEG_NOTE=reused-aes
else
  LEGPASS=legpass
  LEG_NOTE=legacy-3des
fi

echo "=== 1. PEM check ==="
put_svc full.pem file.crt; put_svc server.key file.key
submit check pem | tee pem-check.json
expect_ok pem-check.json

echo "=== 2. PEM + password check ==="
put_svc full.pem file.crt; put_svc server.key.enc file.key
submit check pem keypass | tee pem-pass-check.json
expect_ok pem-pass-check.json

echo "=== 3. PFX AES check ==="
put_svc server-aes.pfx file.pfx
submit check pfx pfxpass | tee pfx-check.json
expect_ok pfx-check.json

echo "=== 4. PFX legacy check ($LEG_NOTE) ==="
put_svc server-leg.pfx file.pfx
submit check pfx "$LEGPASS" | tee pfx-leg-check.json
expect_ok pfx-leg-check.json

echo "=== 5. wrong key ==="
put_svc full.pem file.crt; put_svc other.key file.key
submit check pem | tee wrong-key.json
expect_fail wrong-key.json

echo "=== 6. expired ==="
put_svc exp-full.pem file.crt; put_svc server.key file.key
submit check pem | tee expired.json
expect_fail expired.json

echo "=== 7. wrong PFX password ==="
put_svc server-aes.pfx file.pfx
submit check pfx wrongpass | tee bad-pass.json
expect_fail bad-pass.json

echo "=== 8. garbage PEM ==="
printf 'not a cert\n' > garbage.txt
put_svc garbage.txt file.crt; put_svc server.key file.key
submit check pem | tee garbage.json
expect_fail garbage.json

echo "=== 9. apply PEM ==="
put_svc full.pem file.crt; put_svc server.key file.key
submit apply pem | tee apply.json
expect_ok apply.json
NEW_FP=$(jq -r .fingerprint apply.json)
echo "NEW_FP=$NEW_FP"
sleep 1
FP_LIVE=$(echo | openssl s_client -connect 127.0.0.1:443 -servername cert-test 2>/dev/null \
  | openssl x509 -noout -fingerprint -sha256 | sed 's/.*=//' | tr -d ':' | tr 'A-F' 'a-f')
echo "FP_LIVE=$FP_LIVE"
[[ "$FP_LIVE" == "$NEW_FP" ]]

echo "ALL_OK"
echo "ORIG_FP=$ORIG_FP"
echo "LEG_NOTE=$LEG_NOTE"
echo "WORKDIR=$WORKDIR"
