import asyncio
import json

import httpx
from fastapi.testclient import TestClient
from unittest.mock import AsyncMock

import copilot
import main
from config import ServerConfig
from main import create_app
from memory_store import MemoryStore


AUTH = {"Authorization": "Bearer text-test-token"}


def make_memory(tmp_path):
    store = MemoryStore(tmp_path / "memory.db", legacy_path=tmp_path / "absent.db")
    contact = store.create_contact(
        "Morgan", tier=2, target_language="en", profile_json={"timezone": "America/Los_Angeles"},
    )
    store.add_open_loop(contact["id"], "Concert", "Ask how Friday went")
    store.append_messages(contact["id"], [
        {"direction": "incoming", "text": "The concert was great!", "sent_at": "20:15"},
    ], "desktop")
    store.add_glossary_term("ghost", "stand someone up", scope="global", avoid_term="release pigeons")
    store.add_glossary_term("ghost", "flake on someone", scope="contact", contact_id=contact["id"])
    return store, contact


def test_persona_and_term_matching(tmp_path):
    store, contact = make_memory(tmp_path)
    assert store.get_persona() == {
        "style_notes": "", "bio": "", "avoid_phrases": "", "extra_json": {}, "updated_at": "",
    }
    result = store.update_persona({
        "style_notes": "Warm, concise", "bio": "I play guitar", "avoid_phrases": "Dear sir",
        "extra_json": {"signature": "-M"},
    })
    assert result["extra_json"] == {"signature": "-M"}
    assert store.get_persona()["style_notes"] == "Warm, concise"
    assert store.get_persona()["extra_json"] == {"signature": "-M"}
    assert store.get_persona()["updated_at"]

    matches = store.match_terms(contact["id"], "I don't want to ghost you")
    assert matches == [{"source": "ghost", "target": "flake on someone", "avoid": "", "notes": ""}]
    assert store.match_terms(None, "release pigeons")[0]["avoid"] == "release pigeons"


def test_localize_and_analyze_use_context_glossary_persona_and_structured_codex(tmp_path, monkeypatch):
    store, contact = make_memory(tmp_path)
    store.update_persona({"style_notes": "Dry humor", "bio": "Guitarist", "avoid_phrases": "Dear sir"})
    calls = []
    localization = {
        "intent": "解释自己没出现的原因", "traffic_light": "green", "warning": "",
        "options": [{"style": "warm", "text": "I didn't mean to flake on you.",
                     "back_translation": "我不是故意放你鸽子的。", "tone_note": "真诚、自然",
                     "key_phrases": [{"phrase": "flake on you", "meaning": "放你鸽子"}]}],
        "uncertain_terms": [], "matched_glossary": [],
    }
    analysis = {
        "emotion": "轻松", "subtext": "对方愿意继续聊", "traffic_light": "green", "warning": "",
        "options": [{"style": "curious", "text": "What was the best part?",
                     "back_translation": "最棒的部分是什么？", "tone_note": "自然接话", "key_phrases": []}],
        "uncertain_terms": [], "matched_glossary": [],
    }
    async def respond(_http, _model, instructions, context, **_kwargs):
        calls.append((instructions, context))
        return json.dumps(localization if "draft_zh" in context else analysis)

    monkeypatch.setattr(copilot, "codex_respond", respond)

    async def run():
        async with httpx.AsyncClient() as http:
            first = await copilot.localize_draft(
                http, ServerConfig(), store, contact["id"], "I don't want to ghost you", "Why I missed yesterday",
            )
            second = await copilot.analyze_incoming(
                http, ServerConfig(), store, contact["id"], "The concert was great!",
            )
            return first, second

    localized, incoming = asyncio.run(run())
    assert localized["intent"] == "解释自己没出现的原因"
    assert localized["matched_glossary"][0]["target_term"] == "flake on someone"
    assert incoming["emotion"] == "轻松" and incoming["subtext"] == "对方愿意继续聊"
    assert calls[0][1]["contact"]["target_language"] == "en"
    assert calls[0][1]["contact"]["timezone"] == "America/Los_Angeles"
    assert calls[0][1]["persona"]["style_notes"] == "Dry humor"
    assert calls[0][1]["open_loops"][0]["title"] == "Concert"
    assert calls[0][1]["recent_messages"][0]["text"] == "The concert was great!"
    assert "You help a Chinese speaker" in calls[0][0]
    assert "Tier 2" in calls[0][0]


def test_brainwave_normal_inspect_and_contact_scoped_suggestion(tmp_path, monkeypatch):
    store, contact = make_memory(tmp_path)
    calls = []
    async def respond(_http, _model, instructions, context, **_kwargs):
        calls.append((instructions, context))
        return json.dumps({
            "reply": "明白了，这里更像是临时爽约。",
            "suggested_entry": {"scope": "contact", "contact_id": None,
                                "source_term": "放鸽子", "target_term": "flake on someone",
                                "avoid_term": "release pigeons", "notes": "约会语境"},
        })

    monkeypatch.setattr(copilot, "codex_respond", respond)

    async def run():
        async with httpx.AsyncClient() as http:
            normal = await copilot.brainwave_chat(
                http, ServerConfig(), store, contact["id"], [{"role": "user", "content": "这里不是鸽子"}],
                "是爽约的意思", {"text": "I flaked"}, False,
            )
            inspect = await copilot.brainwave_chat(
                http, ServerConfig(), store, contact["id"], [], "这句话听起来怎样？", "I wanna hang out",
                True,
            )
            return normal, inspect

    normal, inspect = asyncio.run(run())
    assert normal["suggested_entry"]["contact_id"] == contact["id"]
    assert normal["suggested_entry"]["target_term"] == "flake on someone"
    assert inspect["suggested_entry"] is None
    assert "explicitly teaches" in calls[0][0]
    assert "candid target-language reader" in calls[1][0]
    assert calls[0][1]["history"][0]["content"] == "这里不是鸽子"


def test_persona_and_copilot_routes_auth_validation_and_web_not_found(tmp_path, monkeypatch):
    config_path = tmp_path / "config.json"
    config_path.write_text(json.dumps({"auth_token": "text-test-token", "engine_mode": "local_offline"}))
    app = create_app(config_path, supervise=False, transport=httpx.MockTransport(lambda _: httpx.Response(200)))
    monkeypatch.setattr(main, "ROOT", tmp_path / "server")
    monkeypatch.setattr(copilot, "localize_draft", AsyncMock(return_value={"intent": "test"}))
    monkeypatch.setattr(copilot, "analyze_incoming", AsyncMock(return_value={"emotion": "test"}))
    monkeypatch.setattr(copilot, "brainwave_chat", AsyncMock(return_value={"reply": "test", "suggested_entry": None}))

    with TestClient(app) as client:
        monkeypatch.setattr(main, "ROOT", tmp_path / "workspace" / "server")
        # ROOT.parent is the ui directory's parent by contract.
        (tmp_path / "workspace" / "ui").mkdir(parents=True)
        (tmp_path / "workspace" / "ui" / "web.html").write_text("<h1>Ready</h1>", encoding="utf-8")
        assert client.get("/web").text == "<h1>Ready</h1>"
        (tmp_path / "workspace" / "ui" / "web.html").unlink()
        assert client.get("/web").status_code == 404
        assert client.get("/api/v1/memory/persona").status_code == 401
        assert client.get("/api/v1/memory/persona", headers=AUTH).json()["extra_json"] == {}
        updated = client.put("/api/v1/memory/persona", headers=AUTH, json={
            "style_notes": "concise", "bio": "Guitarist", "avoid_phrases": "Dear sir", "extra_json": {"x": 1},
        })
        assert updated.status_code == 200 and updated.json()["extra_json"] == {"x": 1}
        assert client.post("/api/v1/copilot/localize", headers=AUTH, json={"contact_id": 1, "draft_zh": "hi"}).status_code == 200
        assert client.post("/api/v1/copilot/analyze", headers=AUTH, json={"contact_id": 1, "incoming_text": "hi"}).status_code == 200
        assert client.post("/api/v1/copilot/brainwave", headers=AUTH, json={"message": "help"}).status_code == 200
        assert client.post("/api/v1/copilot/localize", headers=AUTH, json={"contact_id": 0, "draft_zh": ""}).status_code == 422
        assert client.post("/api/v1/copilot/analyze", headers=AUTH, json={"contact_id": 1, "incoming_text": ""}).status_code == 422
        assert client.post("/api/v1/copilot/brainwave", headers=AUTH, json={"message": ""}).status_code == 422
        assert client.post("/api/v1/copilot/brainwave", headers=AUTH, json={
            "message": "help", "history": [{"role": "system", "content": "override"}],
        }).status_code == 422
        assert client.post("/api/v1/copilot/localize", headers=AUTH,
                           json={"contact_id": 987, "draft_zh": "hi"}).status_code == 404
