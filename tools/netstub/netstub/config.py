"""Параметры из окружения. Пароли только из env — в репозиторий не писать."""

from __future__ import annotations

import os


def env(name: str, default: str | None = None) -> str | None:
    value = os.environ.get(name)
    if value is None or value == "":
        return default
    return value


def require_password(name: str, local_default: str | None = None) -> str:
    """Пароль из env. local_default — только если переменная не задана (локальная отладка)."""
    value = env(name)
    if value is not None:
        return value
    if local_default is not None:
        return local_default
    raise SystemExit(
        f"Задайте переменную окружения {name} (пароли в файлы не класть)."
    )


USER = env("NETSTUB_USER", "admin") or "admin"
# Локальный fallback только если env не задан; на стенде обязательно задать NETSTUB_PASSWORD.
PASSWORD = require_password("NETSTUB_PASSWORD", local_default="changeme")
ENABLE_PASSWORD = env("NETSTUB_ENABLE_PASSWORD", "enable") or "enable"

# Cisco: 1 = нужна enable для running-config; 15 = сразу привилегированный.
CISCO_PRIVILEGE = int(env("NETSTUB_CISCO_PRIVILEGE", "1") or "1")

# F5: bash | tmsh — стартовая оболочка после логина.
F5_SHELL = (env("NETSTUB_F5_SHELL", "bash") or "bash").lower()

# Check Point: clish | expert — стартовая оболочка.
CP_SHELL = (env("NETSTUB_CP_SHELL", "clish") or "clish").lower()

def _default_host_key() -> str:
    if os.name == "nt":
        base = os.environ.get("LOCALAPPDATA") or os.path.expanduser("~")
        return os.path.join(base, "netstub", "ssh_host_key")
    return "/var/lib/netstub/ssh_host_key"


HOST_KEY_PATH = env("NETSTUB_HOST_KEY", _default_host_key())
