"""Заглушка F5 BIG-IP (bash / tmsh)."""

from __future__ import annotations

from . import config
from .base import DeviceMode, StubState

# BIG-IP 15.1.5 — в NVD есть CVE для a:f5:big-ip*
SHOW_SYS_VERSION = """Sys::Version
Main Package
  Product     BIG-IP
  Version     15.1.5
  Build       0.0.10
  Edition     Final
  Date        Mon May 16 14:22:31 PDT 2022

Hotfix List
  none installed
"""

LIST_SYS_PROVISION = """sys provision afm {
    level none
}
sys provision am {
    level none
}
sys provision apm {
    level none
}
sys provision asm {
    level none
}
sys provision avr {
    level none
}
sys provision fps {
    level none
}
sys provision gtm {
    level none
}
sys provision ilx {
    level none
}
sys provision lc {
    level none
}
sys provision ltm {
    level nominal
}
sys provision pem {
    level none
}
sys provision swg {
    level none
}
sys provision urldb {
    level none
}
"""


def _tmsh_list(state: StubState) -> str:
    note_lines = "\n".join(f"# STUB-NOTE: {n}" for n in state.notes)
    note_block = f"{note_lines}\n" if note_lines else ""
    # «плавающая» строка — после stub-change второй снимок отличается
    gen = 1000 + state.change_token
    return f"""# TMSH-VERSION: 15.1.5
# STUB-GENERATION: {gen}
{note_block}sys global-settings {{
    gui-setup disabled
    hostname lab-bigip01.lab.local
}}
sys db provision.1nic {{
    value false
}}
net self 10.10.20.10 {{
    address 10.10.20.10/24
    traffic-group traffic-group-local-only
    vlan internal
}}
net self 10.10.30.10 {{
    address 10.10.30.10/24
    traffic-group traffic-group-local-only
    vlan external
}}
net vlan internal {{
    interfaces {{
        1.1 {{ }}
    }}
    tag 20
}}
net vlan external {{
    interfaces {{
        1.2 {{ }}
    }}
    tag 30
}}
ltm pool /Common/web_pool {{
    members {{
        /Common/web1:80 {{
            address 10.10.20.21
        }}
        /Common/web2:80 {{
            address 10.10.20.22
        }}
    }}
    monitor /Common/http
}}
ltm virtual /Common/web_vs {{
    destination 10.10.30.100:80
    ip-protocol tcp
    mask 255.255.255.255
    pool /Common/web_pool
    profiles {{
        /Common/http {{ }}
        /Common/tcp {{ }}
    }}
    source 0.0.0.0/0
    translate-address enabled
    translate-port enabled
}}
sys ntp {{
    servers {{ 192.168.0.10 }}
    timezone Europe/Moscow
}}
auth user admin {{
    description "Admin User"
    partition-access {{
        all-partitions {{
            role admin
        }}
    }}
    shell bash
}}
"""


class F5Mode(DeviceMode):
    mode = "f5"
    hostname = "lab-bigip01"

    def __init__(self, state: StubState | None = None) -> None:
        super().__init__(state)
        shell = config.F5_SHELL
        self.in_tmsh = shell in ("tmsh", "tm")

    def banner(self) -> str:
        return (
            "\nLast login: Mon Dec  8 19:00:00 2026 from 192.168.0.1\n"
            "Welcome to the F5 BIG-IP lab stub (netstub)\n\n"
        )

    def prompt(self) -> str:
        if self.in_tmsh:
            return f"{self.hostname}(tmos)# "
        return f"[{config.USER}@{self.hostname}:Active:Standalone] ~ # "

    def handle(self, line: str) -> tuple[str, bool]:
        cmd = self.normalize_cmd(line)
        if not cmd:
            return "", False

        low = cmd.lower()

        if low in ("exit", "quit", "logout"):
            if self.in_tmsh:
                self.in_tmsh = False
                return "", False
            return "\n", True

        if low.startswith("stub-change"):
            arg = cmd[len("stub-change") :].strip()
            return self.stub_change(arg), False

        # Переход bash → tmsh
        if not self.in_tmsh and low in ("tmsh", "tmsh -e"):
            self.in_tmsh = True
            return "", False

        if not self.in_tmsh and (low.startswith("tmsh ") or low.startswith("tmsh\t")):
            inner = cmd[4:].lstrip()
            return self._tmsh_cmd(inner)

        if self.in_tmsh:
            return self._tmsh_cmd(cmd)

        if low in ("bash", "exit tmsh"):
            self.in_tmsh = False
            return "", False

        if low in ("?", "help"):
            return (
                "bash: tmsh | tmsh show sys version | tmsh list | stub-change | exit\n"
                "tmsh: show sys version | list sys provision | list | quit\n"
            ), False

        return f"-bash: {cmd.split()[0]}: command not found\n", False

    def _tmsh_cmd(self, cmd: str) -> tuple[str, bool]:
        low = self.normalize_cmd(cmd).lower()
        if not low:
            return "", False

        # Если уже в tmsh, а прислали «tmsh show …» — отрезать префикс.
        if low.startswith("tmsh "):
            return self._tmsh_cmd(cmd[4:].lstrip())

        if low in ("quit", "exit", "bash"):
            self.in_tmsh = False
            return "", False

        if low in (
            "show sys version",
            "show /sys version",
            "list sys version",
        ):
            return SHOW_SYS_VERSION + "\n", False

        if low in ("list sys provision", "list /sys provision"):
            return LIST_SYS_PROVISION + "\n", False

        if low in ("list", "list /", "list all-properties"):
            return _tmsh_list(self.state), False

        if low.startswith("stub-change"):
            arg = cmd[len("stub-change") :].strip()
            return self.stub_change(arg), False

        if low in ("?", "help"):
            return (
                "show sys version | list sys provision | list | stub-change | quit\n"
            ), False

        return f"Syntax Error: unexpected argument \"{cmd}\"\n", False

    def handle_exec(self, command: str) -> str:
        """Exec часто приходит как 'tmsh show sys version' из bash-учётки."""
        out, _ = self.handle(command)
        return out
