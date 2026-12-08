#!/usr/bin/env bash
# Запуск трёх заглушек netstub в podman на стенде (порты 2201–2203).
# Пароли только из /etc/netstub/netstub.env — файл в git не класть.
set -euo pipefail

ROOT="$(cd "$(dirname "$0")" && pwd)"
ENV_FILE="${NETSTUB_ENV_FILE:-/etc/netstub/netstub.env}"
IMAGE="${NETSTUB_IMAGE:-localhost/netstub:latest}"
PREFIX="${NETSTUB_CONTAINER_PREFIX:-netstub}"

if [[ ! -f "$ENV_FILE" ]]; then
  echo "Нет $ENV_FILE — создайте (образец в README). Пароли в репозиторий не писать." >&2
  exit 1
fi

# shellcheck disable=SC1090
set -a
# Читаем KEY=VALUE без выполнения shell из значений
while IFS= read -r line || [[ -n "$line" ]]; do
  [[ -z "$line" || "$line" =~ ^[[:space:]]*# ]] && continue
  export "$line"
done < "$ENV_FILE"
set +a

build_image() {
  echo "Сборка образа $IMAGE …"
  podman build -t "$IMAGE" "$ROOT"
}

run_one() {
  local mode="$1" port="$2" name="${PREFIX}-${mode}"
  if podman container exists "$name" 2>/dev/null; then
    echo "Пересоздание $name …"
    podman rm -f "$name" >/dev/null
  fi
  podman run -d \
    --name "$name" \
    --restart=always \
    -p "${port}:${port}" \
    --env-file "$ENV_FILE" \
    -e "NETSTUB_HOST_KEY=/var/lib/netstub/${mode}_host_key" \
    -v netstub-data:/var/lib/netstub:Z \
    "$IMAGE" \
    --mode "$mode" --port "$port"
  echo "  $name → 0.0.0.0:${port} ($mode)"
}

case "${1:-up}" in
  build)
    build_image
    ;;
  up|start)
    build_image
    run_one cisco 2201
    run_one f5 2202
    run_one checkpoint 2203
    echo "Готово. Проверка: ssh -p 2201 ${NETSTUB_USER:-admin}@127.0.0.1"
    ;;
  down|stop)
    for mode in cisco f5 checkpoint; do
      podman rm -f "${PREFIX}-${mode}" 2>/dev/null || true
    done
    echo "Контейнеры остановлены."
    ;;
  status)
    podman ps -a --filter "name=${PREFIX}-"
    ;;
  *)
    echo "Использование: $0 {build|up|down|status}" >&2
    exit 1
    ;;
esac
