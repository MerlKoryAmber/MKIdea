#!/bin/sh
# Один сеанс: виртуальный экран → VNC только localhost → Chromium kiosk/app без адресной строки.
set -eu
URL="${LINUXOPS_URL:?}"
W="${LINUXOPS_WIDTH:-1280}"
H="${LINUXOPS_HEIGHT:-800}"
VNC_PASS="${LINUXOPS_VNC_PASS:?}"
PASSFILE=/tmp/vnc.pass

# политики Chromium монтируются в /etc/chromium/policies/managed (ro)

printf '%s' "$VNC_PASS" > "$PASSFILE"
chmod 600 "$PASSFILE"

rm -rf /tmp/chrome-profile
mkdir -p /tmp/chrome-profile /tmp/.X11-unix
chmod 700 /tmp/chrome-profile

Xvfb :99 -screen 0 "${W}x${H}x24" -ac -nolisten tcp >/tmp/xvfb.log 2>&1 &
XVFB_PID=$!
sleep 0.4

openbox >/tmp/openbox.log 2>&1 &
sleep 0.2

# VNC: на хосте порт проброшен только на 127.0.0.1 (podman -p 127.0.0.1:…), внутри — пароль на сеанс; -localhost нельзя: проброс идёт на адрес контейнера
x11vnc -display :99 -rfbport 5900 -passwdfile "$PASSFILE" -forever -shared -noxdamage -quiet >/tmp/x11vnc.log 2>&1 &
VNC_PID=$!
sleep 0.3

# Chromium: без загрузок/печати/диалогов файлов (политики + флаги)
CHROME_BIN=""
for c in chromium-browser chromium google-chrome-stable; do
  command -v "$c" >/dev/null 2>&1 && CHROME_BIN=$c && break
done
[ -n "$CHROME_BIN" ] || { echo "chromium not found" >&2; exit 1; }

# --kiosk: на весь экран Xvfb, без адресной строки и рамки окна; no-sandbox нужен в ограниченном контейнере
# --disable-gpu: в контейнере нет Vulkan/EGL — без флага рендерер на части страниц крутится на 100% CPU («Page Unresponsive»)
exec "$CHROME_BIN" \
  --user-data-dir=/tmp/chrome-profile \
  --no-first-run \
  --no-default-browser-check \
  --disable-sync \
  --disable-translate \
  --disable-extensions \
  --disable-background-networking \
  --disable-features=TranslateUI,MediaRouter \
  --disable-print-preview \
  --no-sandbox \
  --disable-gpu \
  --disable-dev-shm-usage \
  --window-size="${W},${H}" \
  --window-position=0,0 \
  --start-maximized \
  --kiosk "$URL"
