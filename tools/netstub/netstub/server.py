"""SSH-сервер заглушки на asyncssh: shell + exec."""

from __future__ import annotations

import argparse
import asyncio
import logging
import os
import sys
from pathlib import Path

import asyncssh

from . import config
from .base import DeviceMode, StubState
from .checkpoint import CheckpointMode
from .cisco import CiscoMode
from .f5 import F5Mode

log = logging.getLogger("netstub")

MODES = {
    "cisco": CiscoMode,
    "f5": F5Mode,
    "checkpoint": CheckpointMode,
    "cp": CheckpointMode,
    "gaia": CheckpointMode,
    "bigip": F5Mode,
}

DEFAULT_PORTS = {
    "cisco": 2201,
    "f5": 2202,
    "checkpoint": 2203,
}


def make_device(mode: str, state: StubState) -> DeviceMode:
    key = mode.lower().strip()
    cls = MODES.get(key)
    if cls is None:
        raise SystemExit(f"Неизвестный режим: {mode}. Доступны: cisco, f5, checkpoint")
    return cls(state)


class NetStubServer(asyncssh.SSHServer):
    def __init__(self, mode: str, state: StubState) -> None:
        self._mode = mode
        self._state = state

    def connection_made(self, conn: asyncssh.SSHServerConnection) -> None:
        peer = conn.get_extra_info("peername")
        log.info("connect from %s mode=%s", peer, self._mode)

    def connection_lost(self, exc: Exception | None) -> None:
        if exc:
            log.debug("disconnect: %s", exc)

    def begin_auth(self, username: str) -> bool:
        return True

    def password_auth_supported(self) -> bool:
        return True

    def validate_password(self, username: str, password: str) -> bool:
        ok = username == config.USER and password == config.PASSWORD
        if not ok:
            log.warning("auth failed user=%r", username)
        return ok

    def public_key_auth_supported(self) -> bool:
        return False


def _crlf(text: str) -> str:
    """Интерактивная консоль настоящих устройств шлёт CRLF; голый LF даёт «лесенку» в терминале."""
    return text.replace("\r\n", "\n").replace("\n", "\r\n")


async def _read_line(process: asyncssh.SSHServerProcess, buf: list[str]) -> str | None:
    """Читать до \\n / \\r; поддержка простой редакции Backspace."""
    while True:
        try:
            data = await process.stdin.read(1)
        except asyncssh.TerminalSizeChanged:
            continue
        except (asyncssh.BreakReceived, asyncssh.SignalReceived):
            return None
        if not data:
            return None
        ch = data if isinstance(data, str) else data.decode("utf-8", errors="replace")
        for c in ch:
            code = ord(c)
            if code == 3:  # Ctrl-C
                process.stdout.write("^C\r\n")
                buf.clear()
                return ""
            if code == 4:  # Ctrl-D
                if not buf:
                    return None
                continue
            if code in (8, 127):  # BS / DEL
                if buf:
                    buf.pop()
                    process.stdout.write("\b \b")
                continue
            if c in ("\r", "\n"):
                process.stdout.write("\r\n")
                line = "".join(buf)
                buf.clear()
                return line
            if code < 32:
                continue
            buf.append(c)
            process.stdout.write(c)


async def handle_session(
    process: asyncssh.SSHServerProcess,
    mode: str,
    state: StubState,
) -> None:
    device = make_device(mode, state)
    command = process.command

    if command:
        # Exec-канал: одна команда, без приглашений.
        try:
            out = device.handle_exec(command)
            if out:
                process.stdout.write(out if out.endswith("\n") else out + "\n")
        except Exception as exc:  # noqa: BLE001
            process.stderr.write(f"% error: {exc}\n")
            process.exit(1)
            return
        process.exit(0)
        return

    # Интерактивная оболочка
    process.stdout.write(_crlf(device.banner()))
    buf: list[str] = []
    while True:
        process.stdout.write(_crlf(device.prompt()))
        line = await _read_line(process, buf)
        if line is None:
            break
        try:
            out, done = device.handle(line)
        except Exception as exc:  # noqa: BLE001
            process.stdout.write(f"% internal error: {exc}\r\n")
            continue
        if out:
            process.stdout.write(_crlf(out if out.endswith("\n") else out + "\n"))
        if done:
            break
    process.exit(0)


def ensure_host_key(path: str | None) -> asyncssh.SSHKey:
    if path:
        p = Path(path)
        p.parent.mkdir(parents=True, exist_ok=True)
        if p.exists():
            return asyncssh.read_private_key(str(p))
        key = asyncssh.generate_private_key("ssh-rsa", key_size=2048)
        key.write_private_key(str(p))
        try:
            os.chmod(p, 0o600)
        except OSError:
            pass
        log.info("host key written: %s", p)
        return key
    return asyncssh.generate_private_key("ssh-rsa", key_size=2048)


async def start_server(
    mode: str,
    port: int,
    host: str = "0.0.0.0",
    host_key_path: str | None = None,
) -> asyncssh.SSHAcceptor:
    state = StubState()
    key = ensure_host_key(host_key_path)

    def factory() -> NetStubServer:
        return NetStubServer(mode, state)

    async def process_factory(process: asyncssh.SSHServerProcess) -> None:
        await handle_session(process, mode, state)

    return await asyncssh.create_server(
        factory,
        host,
        port,
        server_host_keys=[key],
        process_factory=process_factory,
        encoding="utf-8",
        line_editor=False,
    )


async def amain(argv: list[str] | None = None) -> None:
    parser = argparse.ArgumentParser(
        description="SSH-заглушка сетевого устройства (cisco / f5 / checkpoint)"
    )
    parser.add_argument(
        "--mode",
        "-m",
        required=True,
        choices=["cisco", "f5", "checkpoint"],
        help="Тип устройства",
    )
    parser.add_argument(
        "--port",
        "-p",
        type=int,
        default=0,
        help="Порт (по умолчанию 2201 cisco / 2202 f5 / 2203 checkpoint)",
    )
    parser.add_argument("--host", default="0.0.0.0", help="Адрес прослушивания")
    parser.add_argument(
        "--host-key",
        default=config.HOST_KEY_PATH,
        help="Путь к SSH host key (создаётся при отсутствии)",
    )
    parser.add_argument("-v", "--verbose", action="store_true")
    args = parser.parse_args(argv)

    logging.basicConfig(
        level=logging.DEBUG if args.verbose else logging.INFO,
        format="%(asctime)s %(levelname)s %(name)s: %(message)s",
    )

    mode = args.mode
    port = args.port or DEFAULT_PORTS.get(mode, 2201)
    host_key = args.host_key
    # Нет прав на каталог ключа — эфемерный файл во временном каталоге
    if host_key:
        key_dir = os.path.dirname(host_key) or "."
        try:
            os.makedirs(key_dir, exist_ok=True)
        except OSError:
            pass
        if not os.access(key_dir, os.W_OK):
            import tempfile

            host_key = os.path.join(tempfile.gettempdir(), f"netstub_{mode}_host_key")

    log.info(
        "netstub mode=%s listen=%s:%s user=%s privilege/shell from env",
        mode,
        args.host,
        port,
        config.USER,
    )
    server = await start_server(mode, port, args.host, host_key)
    async with server:
        await server.wait_closed()


def main() -> None:
    try:
        asyncio.run(amain())
    except KeyboardInterrupt:
        sys.exit(0)
