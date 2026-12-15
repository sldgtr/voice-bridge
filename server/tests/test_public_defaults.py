import asyncio
from pathlib import Path

import pytest

import copilot
from config import ConfigStore, ROOT, ServerConfig


def test_example_generates_token_once(tmp_path):
    path = tmp_path / "config.json"
    path.write_bytes((ROOT / "config.example.json").read_bytes())
    config = ConfigStore(path).value
    assert config.auth_token and ConfigStore(path).value.auth_token == config.auth_token
    for settings in (config, ServerConfig()):
        assert settings.host == "127.0.0.1"
        assert not settings.copilot_enabled and not settings.copilot_auto_save_voice
        assert not settings.dashscope_api_key and not settings.minimax_api_key


def test_codex_requires_local_opt_in(monkeypatch, tmp_path):
    monkeypatch.delenv("VOICEBRIDGE_ALLOW_CODEX_AUTH", raising=False)
    monkeypatch.setattr(Path, "home", lambda: pytest.fail("unexpected home directory access"))
    assert not copilot.load_codex_auth().ready
    with pytest.raises(copilot.CopilotError, match="disabled"):
        asyncio.run(copilot.refresh_codex_auth(None))
    monkeypatch.setenv("VOICEBRIDGE_ALLOW_CODEX_AUTH", "1")
    monkeypatch.setattr(Path, "home", lambda: tmp_path)
    assert copilot.codex_auth_path() == tmp_path / ".codex" / "auth.json"
