"""Заглушка Cisco IOS XE (привилегии, enable, running-config)."""

from __future__ import annotations

from . import config
from .base import DeviceMode, StubState

# IOS XE 17.9.4a — в NVD есть CVE для cpe:2.3:o:cisco:ios_xe:17.9.4a
SHOW_VERSION = """Cisco IOS XE Software, Version 17.9.4a
Cisco IOS Software [Cupertino], Catalyst L3 Switch Software (CAT9K_IOSXE), Version 17.9.4a, RELEASE SOFTWARE (fc3)
Technical Support: http://www.cisco.com/techsupport
Copyright (c) 1986-2023 by Cisco Systems, Inc.
Compiled Fri 21-Jul-23 10:12 by mcpre


Cisco IOS-XE software, Copyright (c) 2005-2023 by cisco Systems, Inc.
All rights reserved.  Certain components of Cisco IOS-XE software are
licensed under the GNU General Public License ("GPL") Version 2.0.  The
software code licensed under GPL Version 2.0 is free software that comes
with ABSOLUTELY NO WARRANTY.  You can redistribute and/or modify such
GPL code under the terms of GPL Version 2.0.  For more details, see the
documentation or "License Notice" file accompanying the IOS-XE software,
or the applicable URL provided on the flyer accompanying the IOS-XE
software.


ROM: IOS-XE ROMMON
BOOTLDR: System Bootstrap, Version 17.9.1r, RELEASE SOFTWARE (P)

lab-sw01 uptime is 42 weeks, 3 days, 5 hours, 12 minutes
Uptime for this control processor is 42 weeks, 3 days, 5 hours, 14 minutes
System returned to ROM by Reload Command
System image file is "flash:packages.conf"
Last reload reason: Reload Command



This product contains cryptographic features and is subject to United
States and local country laws governing import, export, transfer and
use. Delivery of Cisco cryptographic products does not imply
third-party authority to import, export, distribute or use encryption.
Importers, exporters, distributors and users are responsible for
compliance with U.S. and local country laws. By using this product you
agree to comply with applicable laws and regulations. If you are unable
to comply with U.S. and local laws, return this product immediately.

A summary of U.S. laws governing Cisco cryptographic products may be found at:
http://www.cisco.com/wwl/export/crypto/tool/stqrg.html

If you require further assistance please contact us by sending email to
export@cisco.com.

Technology Package License Information:
------------------------------------------------------------------------------
Technology-package                                     Technology-package
Current                        Type                       Next reboot
------------------------------------------------------------------------------
network-advantage       Smart License                    network-advantage
dna-advantage           Subscription Smart License       dna-advantage
AIR License Level: AIR DNA Advantage
Next reload AIR license Level: AIR DNA Advantage


Smart Licensing Status: Registration Not Applicable/Not Applicable

cisco C9300-48P (X86) processor with 1418141K/6147K bytes of memory.
Processor board ID FCW2345L0AB
1 Virtual Ethernet interface
48 Gigabit Ethernet interfaces
8 Ten Gigabit Ethernet interfaces
2 TwentyFive Gigabit Ethernet interfaces
2 Forty Gigabit Ethernet interfaces
2048K bytes of non-volatile configuration memory.
8388608K bytes of physical memory.
1638400K bytes of Crash Information at crashinfo:.
11264000K bytes of Flash at flash:.

Base Ethernet MAC Address          : 00:1a:2b:3c:4d:5e
Motherboard Assembly Number        : 73-18270-03
Motherboard Serial Number          : FOC23456XYZ
Model Revision Number              : A0
Motherboard Revision Number        : A0
Model Number                       : C9300-48P
System Serial Number               : FCW2345L0AB


Configuration register is 0x102
"""


def _base_running_config(state: StubState) -> str:
    # Строки, которые нормализатор LinuxOps Web должен выкидывать при сравнении.
    last_change = "Mar 15 2024 10:22:01 MSK"
    if state.change_token:
        last_change = f"Dec 8 2026 19:3{state.change_token % 10}:00 MSK"
    body_lines = [
        "version 17.9",
        "service timestamps debug datetime msec",
        "service timestamps log datetime msec",
        "service password-encryption",
        "hostname lab-sw01",
        "!",
        "boot-start-marker",
        "boot-end-marker",
        "!",
        "vrf definition Mgmt-vrf",
        " !",
        " address-family ipv4",
        " exit-address-family",
        " !",
        " address-family ipv6",
        " exit-address-family",
        "!",
        "aaa new-model",
        "!",
        "username admin privilege 15 secret ********",
        "username operator privilege 1 secret ********",
        "!",
        "ip domain name lab.local",
        "!",
        "interface GigabitEthernet1/0/1",
        " description uplink-to-core#1 > dist",
        " switchport mode trunk",
        " no shutdown",
        "!",
        "interface GigabitEthernet1/0/2",
        " description access-vlan10",
        " switchport access vlan 10",
        " switchport mode access",
        " spanning-tree portfast",
        "!",
        "interface Vlan10",
        " description users",
        " ip address 10.10.10.1 255.255.255.0",
        " no shutdown",
        "!",
        "interface Vlan99",
        " description management",
        " ip address 192.168.99.10 255.255.255.0",
        " no shutdown",
        "!",
        "ip route 0.0.0.0 0.0.0.0 192.168.99.1",
        "!",
        "ntp server 192.168.0.10",
        "ntp clock-period 36028785",
        "!",
        "banner motd #",
        "Lab switch> authorized access only",
        "#",
        "!",
        "line con 0",
        " exec-timeout 0 0",
        "line vty 0 4",
        " transport input ssh",
        "!",
    ]
    for note in state.notes:
        body_lines.append(f"! STUB-NOTE: {note}")
    body_lines.append("end")
    body = "\n".join(body_lines) + "\n"
    # Current configuration : N bytes — размер «сырого» тела без шапки
    nbytes = len(body.encode("utf-8"))
    header = (
        f"Building configuration...\n\n"
        f"Current configuration : {nbytes} bytes\n"
        f"!\n"
        f"! Last configuration change at {last_change} by admin\n"
        f"! NVRAM config last updated at Mar 15 2024 10:22:05 MSK by admin\n"
        f"!\n"
    )
    return header + body


class CiscoMode(DeviceMode):
    mode = "cisco"
    hostname = "lab-sw01"

    def __init__(self, state: StubState | None = None) -> None:
        super().__init__(state)
        self.privilege = config.CISCO_PRIVILEGE
        self._awaiting_enable = False

    def banner(self) -> str:
        return (
            "\n########################################\n"
            "#  Cisco IOS XE lab stub (netstub)     #\n"
            "#  authorized access only > logged     #\n"
            "########################################\n\n"
        )

    def prompt(self) -> str:
        if self._awaiting_enable:
            return "Password: "
        mark = "#" if self.privilege >= 15 else ">"
        return f"{self.hostname}{mark}"

    def handle(self, line: str) -> tuple[str, bool]:
        if self._awaiting_enable:
            self._awaiting_enable = False
            if line == config.ENABLE_PASSWORD:
                self.privilege = 15
                return "", False
            return "% Bad secrets\n", False

        cmd = self.normalize_cmd(line)
        if not cmd:
            return "", False

        low = cmd.lower()

        if low in ("exit", "logout", "quit"):
            return "\n", True

        if low == "enable" or low.startswith("enable "):
            if self.privilege >= 15:
                return "", False
            self._awaiting_enable = True
            return "", False

        if low.startswith("disable"):
            self.privilege = 1
            return "", False

        if low in ("terminal length 0", "term length 0", "terminal pager 0"):
            return "", False

        if low.startswith("terminal length ") or low.startswith("term length "):
            return "", False

        if low == "show version" or low == "sh ver" or low == "show ver":
            return SHOW_VERSION + "\n", False

        if low in ("show running-config", "show run", "sh run", "show running"):
            if self.privilege < 15:
                return (
                    "% Error: privilege level 15 required "
                    "(enter enable or use privilege 15 account)\n"
                ), False
            return _base_running_config(self.state), False

        if low == "show privilege":
            return f"Current privilege level is {self.privilege}\n", False

        if low.startswith("stub-change"):
            arg = cmd[len("stub-change") :].strip()
            return self.stub_change(arg), False

        if low in ("?", "help"):
            return (
                "Commands: show version | show running-config | enable | "
                "terminal length 0 | stub-change [note] | exit\n"
            ), False

        return f"% Invalid input detected at '^' marker.\n% Unknown command: {cmd}\n", False
