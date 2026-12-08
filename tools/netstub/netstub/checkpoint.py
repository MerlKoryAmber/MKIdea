"""Заглушка Check Point Gaia (clish / expert bash)."""

from __future__ import annotations

from . import config
from .base import DeviceMode, StubState

# R81.20 + Jumbo — версия для разбора и CPE (ограничение NVD по Jumbo — в ТЗ)
SHOW_VERSION_ALL = """Product version Check Point Gaia R81.20
OS build 654
OS kernel version 3.10.0-1160.53.1.cpx86_64
OS edition 64-bit

Hotfix Take: 76
Jumbo Hotfix Accumulator for R81.20 (Take_76)

Blade Packages
--------------
fw1               R81.20 take 76
vpn1              R81.20 take 76
cvpn              R81.20 take 76
ppak              R81.20 take 76

Firewall module installed
This is a StandAlone machine
"""


def _show_configuration(state: StubState) -> str:
    gen = 2000 + state.change_token
    notes = [f"# STUB-NOTE: {n}" for n in state.notes]
    note_lines = ("\n".join(notes) + "\n") if notes else ""
    return f"""#
# Configuration of lab-cp01
# Exported by admin on Mon Dec  8 19:00:00 2026
# STUB-GENERATION: {gen}
#
{note_lines}set hostname lab-cp01
set timezone Asia / Moscow
set ntp active on
set ntp server primary 192.168.0.10 version 4
set ntp server secondary 192.168.0.11 version 4
set interface eth0 state on
set interface eth0 ipv4-address 192.168.99.20 mask-length 24
set interface eth1 state on
set interface eth1 ipv4-address 10.10.40.1 mask-length 24
set static-route default nexthop gateway address 192.168.99.1 on
set user admin shell /etc/cli.sh
set user admin homedir /home/admin
set password-controls min-password-length 8
set password-controls complexity 2
add allowed-client host ipv4-address 192.168.0.0/24
set ssh server enable-tcp-forwarding true
set core-dump enable
"""


class CheckpointMode(DeviceMode):
    mode = "checkpoint"
    hostname = "lab-cp01"

    def __init__(self, state: StubState | None = None) -> None:
        super().__init__(state)
        shell = config.CP_SHELL
        # clish = Gaia CLI; expert = bash
        self.in_clish = shell not in ("expert", "bash")

    def banner(self) -> str:
        return (
            "\nThis system is for authorized use only.\n"
            "Check Point Gaia lab stub (netstub)\n\n"
        )

    def prompt(self) -> str:
        if self.in_clish:
            return f"{self.hostname}> "
        return f"[Expert@{self.hostname}:0]# "

    def handle(self, line: str) -> tuple[str, bool]:
        cmd = self.normalize_cmd(line)
        if not cmd:
            return "", False

        low = cmd.lower()

        if low.startswith("stub-change"):
            arg = cmd[len("stub-change") :].strip()
            return self.stub_change(arg), False

        if self.in_clish:
            return self._clish_cmd(cmd)

        # expert / bash
        if low in ("exit", "logout", "quit"):
            return "\n", True

        if low in ("clish", "cli"):
            self.in_clish = True
            return "", False

        # clish -c "show version all"
        if low.startswith("clish -c ") or low.startswith("clish -c\t"):
            inner = cmd.split("-c", 1)[1].strip()
            if (inner.startswith('"') and inner.endswith('"')) or (
                inner.startswith("'") and inner.endswith("'")
            ):
                inner = inner[1:-1]
            saved = self.in_clish
            self.in_clish = True
            out, done = self._clish_cmd(inner)
            self.in_clish = saved
            return out, done

        if low in ("?", "help"):
            return (
                "expert: clish | clish -c \"show version all\" | stub-change | exit\n"
            ), False

        return f"-bash: {cmd.split()[0]}: command not found\n", False

    def _clish_cmd(self, cmd: str) -> tuple[str, bool]:
        low = self.normalize_cmd(cmd).lower()
        if not low:
            return "", False

        if low in ("exit", "quit", "logout"):
            return "\n", True

        if low in ("expert", "expert on"):
            # На реальном Gaia спрашивает пароль expert — здесь сразу в bash.
            self.in_clish = False
            return "", False

        if low in ("show version all", "show version"):
            return SHOW_VERSION_ALL + "\n", False

        if low in ("show configuration", "show config", "show configuration all"):
            return _show_configuration(self.state), False

        if low.startswith("stub-change"):
            arg = cmd[len("stub-change") :].strip()
            return self.stub_change(arg), False

        if low in ("?", "help"):
            return (
                "show version all | show configuration | expert | stub-change | exit\n"
            ), False

        return f"CLINFR0329  Invalid command: '{cmd}'.\n", False

    def handle_exec(self, command: str) -> str:
        out, _ = self.handle(command)
        return out
