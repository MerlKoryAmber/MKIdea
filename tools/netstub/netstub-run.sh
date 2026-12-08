#!/usr/bin/env bash
# Обёртка для systemd без контейнера: netstub-run.sh cisco
set -euo pipefail
mode="${1:?mode: cisco|f5|checkpoint}"
case "$mode" in
  cisco) port=2201 ;;
  f5) port=2202 ;;
  checkpoint) port=2203 ;;
  *) echo "unknown mode: $mode" >&2; exit 1 ;;
esac
exec python3 -m netstub --mode "$mode" --port "$port"
