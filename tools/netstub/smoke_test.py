"""Локальная проверка режимов без SSH. Запуск: python smoke_test.py"""

from __future__ import annotations

import os
import sys

os.environ.setdefault("NETSTUB_PASSWORD", "changeme")
os.environ.setdefault("NETSTUB_ENABLE_PASSWORD", "enable")

from netstub.base import StubState
from netstub.checkpoint import CheckpointMode
from netstub.cisco import CiscoMode
from netstub.f5 import F5Mode


def main() -> None:
    c = CiscoMode(StubState())
    assert "17.9.4a" in c.handle("show version")[0]
    err = c.handle("show running-config")[0]
    assert "15" in err

    c.handle("enable")
    assert c._awaiting_enable
    c.handle("enable")  # пароль из NETSTUB_ENABLE_PASSWORD
    assert c.privilege == 15
    cfg1 = c.handle("show running-config")[0]
    assert "Current configuration" in cfg1
    assert "ntp clock-period" in cfg1
    assert "Last configuration change" in cfg1
    c.handle("stub-change note-a")
    cfg2 = c.handle("show running-config")[0]
    assert cfg1 != cfg2
    assert "STUB-NOTE: note-a" in cfg2

    f = F5Mode(StubState())
    assert "15.1.5" in f.handle("tmsh show sys version")[0]
    assert "ltm" in f.handle("tmsh list sys provision")[0].lower()
    lst1 = f.handle("tmsh list")[0]
    f.handle("stub-change f5-a")
    assert lst1 != f.handle("tmsh list")[0]

    # tmsh-сессия
    f2 = F5Mode(StubState())
    f2.handle("tmsh")
    assert f2.in_tmsh
    assert "15.1.5" in f2.handle("show sys version")[0]

    cp = CheckpointMode(StubState())
    ver = cp.handle("show version all")[0]
    assert "R81.20" in ver and "Jumbo" in ver
    cfg = cp.handle("show configuration")[0]
    cp.handle("stub-change cp-a")
    assert cfg != cp.handle("show configuration")[0]

    cp2 = CheckpointMode(StubState())
    cp2.in_clish = False
    assert "R81.20" in cp2.handle('clish -c "show version all"')[0]

    print("OK smoke_test")


if __name__ == "__main__":
    try:
        main()
    except Exception as exc:
        print("FAIL:", exc, file=sys.stderr)
        raise
