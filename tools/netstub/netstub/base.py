"""Общая логика интерактивной сессии заглушки."""

from __future__ import annotations

import re
from abc import ABC, abstractmethod
from dataclasses import dataclass, field


@dataclass
class StubState:
    """Мутируемое состояние конфига (для stub-change)."""

    change_token: int = 0
    notes: list[str] = field(default_factory=list)

    def bump(self, note: str | None = None) -> str:
        self.change_token += 1
        text = note or f"stub-change #{self.change_token}"
        self.notes.append(text)
        return text


class DeviceMode(ABC):
    mode: str
    hostname: str

    def __init__(self, state: StubState | None = None) -> None:
        self.state = state or StubState()

    @abstractmethod
    def banner(self) -> str:
        ...

    @abstractmethod
    def prompt(self) -> str:
        ...

    @abstractmethod
    def handle(self, line: str) -> tuple[str, bool]:
        """Обработать строку команды. Возврат: (вывод, закрыть_сессию)."""

    def handle_exec(self, command: str) -> str:
        """Одноразовая exec-команда (без интерактива)."""
        out, _ = self.handle(command)
        return out

    def stub_change(self, arg: str = "") -> str:
        note = self.state.bump(arg.strip() or None)
        return f"% stub config mutated: {note}\n"

    @staticmethod
    def normalize_cmd(line: str) -> str:
        return re.sub(r"\s+", " ", line.strip())
