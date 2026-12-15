import asyncio
import base64
import json
import sqlite3
from concurrent.futures import ThreadPoolExecutor
from contextlib import closing
from time import time
from types import SimpleNamespace
from unittest.mock import AsyncMock
from urllib.parse import parse_qs

import httpx
import pytest
from fastapi.testclient import TestClient

import copilot
import main as server_main
from config import ServerConfig
from main import create_app
from memory_store import MemoryStore
from messages import SpeechSegment, TextSpeak
from pipeline import CopilotConversation, Pipeline, translation_prompt

PNG = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aQMsAAAAASUVORK5CYII="
AUTH = {"Authorization": "Bearer test-voicebridge-token"}
LEGACY_TERMS = [{"source": "弹力丝袜", "target": "compression socks"}]
RISK = {
    "level": "yellow", "reason": "语气容易误解", "rescue_text": "I meant earlier.",
    "rescue_zh": "我是说早一点。", "rewrites": [{"label": "温和", "text_trg": "Earlier?", "text_zh": "早一点？"}],
}


def jwt(**claims):
    encoded = base64.urlsafe_b64encode(json.dumps(claims).encode()).decode().rstrip("=")
    return f"header.{encoded}.signature"


@pytest.fixture
def auth_file(tmp_path, monkeypatch):
    path = tmp_path / ".codex" / "auth.json"
    path.parent.mkdir()
    monkeypatch.setattr(copilot, "codex_auth_path", lambda: path)
    path.write_text(json.dumps({
        "auth_mode": "chatgpt", "other": "preserved",
        "tokens": {"access_token": jwt(exp=time() + 3600, email="test@example.invalid"),
                   "refresh_token": "fake-refresh-token", "account_id": "fake-account"},
    }), encoding="utf-8")
    return path


@pytest.fixture
def wingman(tmp_path):
    path = tmp_path / "wingman.db"
    with closing(sqlite3.connect(path)) as db, db:
        db.executescript("""
            CREATE TABLE contacts (
                id INTEGER PRIMARY KEY, name TEXT NOT NULL, alias TEXT NOT NULL,
                timezone TEXT NOT NULL, native_language TEXT NOT NULL, target_language TEXT NOT NULL,
                tier INTEGER NOT NULL CHECK (tier BETWEEN 1 AND 3), profile_json TEXT NOT NULL,
                notes TEXT NOT NULL, created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
            );
            CREATE TABLE messages (
                id INTEGER PRIMARY KEY, contact_id INTEGER NOT NULL REFERENCES contacts(id) ON DELETE CASCADE,
                direction TEXT NOT NULL CHECK (direction IN ('incoming', 'outgoing', 'unknown')),
                text TEXT NOT NULL, sent_at TEXT NOT NULL DEFAULT '',
                created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP, UNIQUE (contact_id, direction, text, sent_at)
            );
            CREATE TABLE open_loops (
                id INTEGER PRIMARY KEY, contact_id INTEGER NOT NULL REFERENCES contacts(id) ON DELETE CASCADE,
                title TEXT NOT NULL, title_key TEXT NOT NULL, detail TEXT NOT NULL,
                status TEXT NOT NULL CHECK (status IN ('open', 'closed')),
                created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP, UNIQUE (contact_id, title_key)
            );
            INSERT INTO contacts (id, name, alias, timezone, native_language, target_language, tier, profile_json, notes)
                VALUES (1, 'Test Contact', 'Test Alias', 'UTC', 'en', 'en', 2, '{}', 'Likes live music'),
                       (2, 'Other Contact', '', 'UTC', 'en', 'en', 1, '{}', '');
            INSERT INTO open_loops (contact_id, title, title_key, detail, status)
                VALUES (1, 'Concert', 'concert', 'Ask about Friday', 'open'),
                       (1, 'Old plan', 'old', '', 'closed'), (2, 'Other', 'other', '', 'open');
            INSERT INTO messages (id, contact_id, direction, text, sent_at, created_at)
                VALUES (42, 2, 'unknown', 'Legacy message', '19:01', '2026-12-07 19:02:00');
        """)
    return path


@pytest.fixture
def memory(wingman, tmp_path):
    return MemoryStore(tmp_path / "data" / "memory.db", legacy_path=wingman, translation_terms=LEGACY_TERMS)


def sse(*events):
    body = "".join(f"data: {json.dumps(event, ensure_ascii=False)}\n\n" for event in events) + "data: [DONE]\n\n"
    return httpx.Response(200, text=body, headers={"Content-Type": "text/event-stream"})


def completed(*text_parts):
    return {"type": "response.completed", "response": {"output": [
        {"type": "message", "content": [{"type": "output_text", "text": text} for text in text_parts]},
    ]}}


def test_sse_request_payload_and_deltas(auth_file):
    access = copilot.load_codex_auth().access_token

    def upstream(request):
        assert str(request.url) == copilot.CODEX_URL
        assert request.method == "POST"
        assert request.headers["authorization"] == f"Bearer {access}"
        assert request.headers["chatgpt-account-id"] == "fake-account"
        assert request.headers["openai-beta"] == "responses=experimental"
        assert request.headers["accept"] == "text/event-stream"
        assert request.headers["originator"] == "codex_cli_rs"
        payload = json.loads(request.content)
        assert payload == {
            "model": "gpt-6-luna", "instructions": "Instruction", "store": False, "stream": True,
            "reasoning": {"effort": "low"}, "input": [{"role": "user", "content": [
                {"type": "input_text", "text": "User text"},
                {"type": "input_image", "image_url": f"data:image/png;base64,{PNG}"},
            ]}],
        }
        return sse({"type": "response.output_text.delta", "delta": "早"},
                   {"type": "response.output_text.delta", "delta": "上好。"}, completed("duplicate text"))

    async def run():
        async with httpx.AsyncClient(transport=httpx.MockTransport(upstream)) as http:
            return await copilot.codex_respond(
                http, "gpt-6-luna", "Instruction", "User text", images=[f"data:image/png;base64,{PNG}"],
            )

    assert asyncio.run(run()) == "早上好。"


@pytest.mark.parametrize("expired", [True, False], ids=["jwt-expired", "http-401"])
def test_refresh_and_completed_text(auth_file, expired):
    payload = json.loads(auth_file.read_text())
    old = jwt(exp=time() + (-10 if expired else 3600))
    payload["tokens"]["access_token"] = old
    auth_file.write_text(json.dumps(payload))
    new = jwt(exp=time() + 3600, **{"https://api.openai.com/profile": {"email": "refreshed@example.invalid"}})
    calls = []

    def upstream(request):
        calls.append(str(request.url))
        if str(request.url) == copilot.TOKEN_URL:
            assert parse_qs(request.content.decode()) == {
                "grant_type": ["refresh_token"], "client_id": [copilot.CLIENT_ID],
                "refresh_token": ["fake-refresh-token"],
            }
            return httpx.Response(200, json={"access_token": new, "refresh_token": "rotated-fake-token"})
        assert str(request.url) == copilot.CODEX_URL
        if request.headers["authorization"] == f"Bearer {old}":
            return httpx.Response(401)
        assert request.headers["authorization"] == f"Bearer {new}"
        return sse(completed("O", "K"))

    async def run():
        async with httpx.AsyncClient(transport=httpx.MockTransport(upstream)) as http:
            return await copilot.codex_respond(http, "gpt-6-luna", "Reply OK", "Test")

    assert asyncio.run(run()) == "OK"
    assert calls == ([copilot.CODEX_URL] if not expired else []) + [copilot.TOKEN_URL, copilot.CODEX_URL]
    assert copilot.load_codex_auth().email == "refreshed@example.invalid"
    saved = json.loads(auth_file.read_text())
    assert saved["tokens"] == {"access_token": new, "refresh_token": "rotated-fake-token", "account_id": "fake-account"}
    assert saved["other"] == "preserved" and saved["last_refresh"]
    assert list(auth_file.parent.iterdir()) == [auth_file]


def test_memory_migration_wal_and_deduplication(wingman, memory):
    assert [entry["name"] for entry in memory.list_contacts()] == ["Test Contact", "Other Contact"]
    assert memory.find_contact_by_name_or_alias("  tEST aLIAS ")["id"] == 1
    assert json.loads(memory.get_contact_detail(1)["contact"]["aliases_json"]) == ["Test Alias"]
    migrated = memory.get_contact_detail(2)["messages"][0]
    assert (migrated["id"], migrated["direction"], migrated["source"]) == (42, "unknown", "wingman")
    with closing(sqlite3.connect(memory.path)) as db:
        assert db.execute("PRAGMA journal_mode").fetchone()[0] == "wal"
    items = [{"direction": "incoming", "text": str(i), "sent_at": ""} for i in range(34)]
    assert memory.append_messages(1, items + items[:2]) == 34
    assert memory.append_messages(1, items, source="android") == 0
    assert memory.append_messages(2, items[:1]) == 1
    assert memory.append_messages(1, [{"direction": "outgoing", "text": "33", "sent_at": ""}]) == 1
    detail = memory.get_contact_detail(1)
    assert detail["contact"]["notes"] == "Likes live music"
    assert [(loop["title"], loop["status"]) for loop in detail["open_loops"]] == [
        ("Concert", "open"), ("Old plan", "done"),
    ]
    assert [row["text"] for row in detail["messages"]] == [str(i) for i in range(5, 34)] + ["33"]
    assert detail["messages"][-1]["direction"] == "outgoing"
    assert memory.get_contact_detail(9) is None
    assert all(memory.delete_contact(contact["id"]) for contact in memory.list_contacts())
    term = memory.list_glossary()[0]
    assert memory.delete_glossary_term(term["id"])
    reopened = MemoryStore(memory.path, legacy_path=wingman, translation_terms=LEGACY_TERMS)
    assert reopened.list_contacts() == [] and reopened.list_glossary() == []
    assert reopened.effective_terms(None, LEGACY_TERMS) == []
    with closing(sqlite3.connect(wingman)) as db:
        assert db.execute("SELECT count(*) FROM contacts").fetchone()[0] == 2
        assert db.execute("SELECT count(*) FROM messages").fetchone()[0] == 1


def test_memory_contact_crud_scopes_and_cascade(tmp_path):
    store = MemoryStore(tmp_path / "memory.db", legacy_path=tmp_path / "absent.db")
    assert store.list_contacts()[0]["name"] == "Default Contact"
    contact = store.create_contact("Other", aliases=["Öther"], profile_json={"tone": "warm"}, target_language="ja")
    cid = contact["id"]
    assert store.find_contact_by_name_or_alias("öTHER")["id"] == cid
    updated = store.update_contact(cid, name="New Name", aliases=[], notes="Notes")
    assert updated["target_language"] == "ja" and json.loads(updated["profile_json"]) == {"tone": "warm"}
    assert store.find_contact_by_name_or_alias("Öther") is None
    assert store.find_contact_by_name_or_alias("new name")["notes"] == "Notes"

    world = store.add_glossary_term("Town", "city")
    personal = store.add_glossary_term("town", "village", scope="contact", contact_id=cid, avoid_term="city",
                                       notes="Her home")
    legacy = [{"source": "Town", "target": "metropolis"}, {"source": "Dog", "target": "hound"}]
    assert store.effective_terms(1, legacy) == [
        {"source": "Town", "target": "city", "avoid": "", "notes": ""},
        {"source": "Dog", "target": "hound", "avoid": "", "notes": ""},
    ]
    assert store.effective_terms(cid) == [
        {"source": "town", "target": "village", "avoid": "city", "notes": "Her home"},
    ]
    assert [entry["id"] for entry in store.list_glossary(cid)] == [world["id"], personal["id"]]
    loop = store.add_open_loop(cid, "Next call")
    assert store.close_open_loop(loop["id"])["status"] == "done"
    assert store.append_messages(cid, [{"direction": "incoming", "text": "Hi"}]) == 1
    assert store.delete_contact(cid) and not store.delete_contact(cid)
    assert store.list_glossary(cid) == [world]
    assert not store.delete_open_loop(loop["id"])
    with closing(sqlite3.connect(store.path)) as db:
        assert db.execute("SELECT COUNT(*) FROM messages").fetchone()[0] == 0


def test_retrying_identical_batches_across_threads(memory):
    item = {"direction": "incoming", "text": "Hello", "sent_at": "12:00"}
    with ThreadPoolExecutor(max_workers=8) as threads:
        inserted = list(threads.map(lambda _: memory.append_messages(1, [item]), range(16)))
    assert sum(inserted) == 1
    assert len(memory.get_contact_detail(1)["messages"]) == 1


def speech(**updates):
    return TextSpeak.model_validate({
        "type": "text_speak", "req_id": "speech-1", "channel": "speak", "text": "早点？",
        "src_lang": "zh", "trg_lang": "en", **updates,
    })


@pytest.mark.parametrize("mode,level,skip", [
    ("bypass", "yellow", False), ("intercept", "yellow", False), ("intercept", "red", False),
    ("intercept", "green", False), ("intercept", "yellow", True),
])
def test_speech_guard_flow(auth_file, memory, monkeypatch, mode, level, skip):
    async def run():
        entered, release = asyncio.Event(), asyncio.Event()

        async def check(_, config, store, history, source, target):
            assert source == "早点？" and target == "Earlier?"
            assert config.copilot_guard_mode == mode and store is memory
            assert history == [{"direction": "incoming", "src": "Hello", "trg": "你好"}]
            entered.set()
            await release.wait()
            return {**RISK, "level": level}

        monkeypatch.setattr(copilot, "check_speech_risk", check)
        config = ServerConfig(copilot_enabled=True, copilot_auto_save_voice=True, engine_mode="local_offline", copilot_guard_mode=mode)
        pipeline = Pipeline(SimpleNamespace(config=config, http=None), memory)
        pipeline.translate = AsyncMock(return_value="Earlier?")
        pipeline.synthesize_wav = AsyncMock(return_value=b"test audio")
        peer = CopilotConversation()
        peer.history(config)
        peer.recent_turns.append({"direction": "incoming", "src": "Hello", "trg": "你好"})
        events = []

        async def send(event):
            events.append(event)

        handle = asyncio.create_task(pipeline.handle(speech(skip_copilot_guard=skip), send, conversation=peer))
        if skip or mode == "bypass":
            await asyncio.wait_for(handle, 3)
            pipeline.synthesize_wav.assert_awaited_once()
        if not skip:
            await asyncio.wait_for(entered.wait(), 3)
            if mode == "intercept":
                pipeline.synthesize_wav.assert_not_awaited()
        release.set()
        await asyncio.wait_for(handle, 3)
        await asyncio.wait_for(asyncio.gather(*peer.tasks), 3)
        types = [event["type"] for event in events]
        blocked = mode == "intercept" and level in {"yellow", "red"} and not skip
        if blocked:
            assert types == ["stage_translate", "copilot_intercept"]
            assert events[-1]["original_text"] == "Earlier?" and events[-1]["rewrites"] == RISK["rewrites"]
            assert len(peer.recent_turns) == 1
            assert memory.get_contact_detail(1)["messages"] == []
        else:
            assert types == ["stage_translate", "stage_tts"] + (["copilot_risk"] if mode == "bypass" else [])
            if mode == "bypass":
                assert events[-1]["mode"] == "bypass" and events[-1]["rescue_text"] == RISK["rescue_text"]
            assert peer.recent_turns[-1] == {"direction": "outgoing", "src": "早点？", "trg": "Earlier?"}
            assert [row["text"] for row in memory.get_contact_detail(1)["messages"]] == ["Earlier?"]

    asyncio.run(run())


def test_listen_tts_finishes_while_suggestions_wait(auth_file, memory, monkeypatch):
    async def run():
        config = ServerConfig(copilot_enabled=True, copilot_auto_save_voice=True, engine_mode="local_offline")
        pipeline = Pipeline(SimpleNamespace(config=config, http=None), memory)
        pipeline.synthesize_wav = AsyncMock(return_value=b"test audio")
        pipeline.asr_engine = lambda _: "test_asr"
        pipeline.engines.specs = {"test_asr": SimpleNamespace(model_id="test_asr")}
        pipeline.transcribe = AsyncMock(return_value="Hello there!")
        monkeypatch.setattr("pipeline.read_segment", lambda _: b"test audio")
        peer = CopilotConversation()
        peer.history(config)
        peer.recent_turns.extend({"direction": "outgoing", "src": str(i), "trg": str(i)} for i in range(10))
        other_peer = CopilotConversation()
        entered, release = asyncio.Event(), asyncio.Event()
        suggestions = [{"style": "short", "text_trg": "Sounds good.", "text_zh": "好。", "tone_note": "简短"}]

        async def suggest(_, config, store, history, latest):
            assert latest == "Hello there!"
            assert len(history) == 10 and history[-1]["src"] == "9"
            entered.set()
            await release.wait()
            return {"suggestions": suggestions}

        events = []

        async def send(event):
            events.append(event)

        monkeypatch.setattr(copilot, "suggest_replies", suggest)
        await asyncio.wait_for(pipeline.handle(
            SpeechSegment(
                type="speech_segment", req_id="speech-1", channel="listen", src_lang="en", trg_lang="zh",
                audio_format="wav_base64", audio_b64="d2F2", translate_enabled=False,
            ), send, conversation=peer,
        ), 3)
        await asyncio.wait_for(entered.wait(), 3)
        assert [event["type"] for event in events] == ["stage_asr", "stage_tts"]
        assert len(peer.recent_turns) == 10 and peer.recent_turns[-1]["direction"] == "incoming"
        assert not other_peer.recent_turns
        release.set()
        await asyncio.wait_for(asyncio.gather(*peer.tasks), 3)
        assert events[-1] == {
            "type": "copilot_suggestions", "req_id": "speech-1", "channel": "listen", "suggestions": suggestions,
        }
        saved = memory.get_contact_detail(1)["messages"][0]
        assert saved["text"] == "Hello there!" and saved["direction"] == "incoming"

    asyncio.run(run())


def test_copilot_routes_and_image_ingest(auth_file, wingman, tmp_path):
    config = tmp_path / "bridge.json"
    config.write_text(json.dumps({"auth_token": "test-voicebridge-token", "wingman_db_path": str(wingman), "copilot_enabled": True}))
    extracted = [
        {"direction": "incoming", "text": "Original\nline", "sent_at": "18:30"},
        {"direction": "outgoing", "text": "Got it.", "sent_at": ""},
    ]
    calls = []

    def upstream(request):
        assert str(request.url) == copilot.CODEX_URL
        payload = json.loads(request.content)
        content = payload["input"][0]["content"]
        calls.append(content)
        if content[0]["text"] == "Reply OK":
            return sse(completed("OK"))
        assert json.loads(content[0]["text"]) == {"app": "QQ"}
        assert content[1] == {"type": "input_image", "image_url": f"data:image/png;base64,{PNG}"}
        return sse(completed(json.dumps({"messages": extracted})))

    app = create_app(config, supervise=False, transport=httpx.MockTransport(upstream))
    with TestClient(app) as client:
        root = "/api/v1/copilot"
        image = {"contact_id": 1, "app": "QQ", "image_b64": PNG}
        for path in ("/status", "/contacts/1"):
            assert client.get(root + path).status_code == 401
        assert client.post(root + "/test").status_code == 401
        assert client.post(root + "/ingest-image", json=image).status_code == 401

        status = client.get(root + "/status", headers=AUTH)
        assert status.headers["cache-control"] == "no-store"
        data = status.json()
        assert data["oauth_ready"] and data["wingman_db_ready"]
        assert data["email"] == "test@example.invalid" and data["model"] == "gpt-6-luna"
        assert data["guard_mode"] == "bypass" and data["contacts"][0]["id"] == data["contact_id"] == 1
        assert client.get(root + "/contacts/999", headers=AUTH).status_code == 404
        test = client.post(root + "/test", headers=AUTH).json()
        assert test["ok"] and test["detail"] == "OK" and test["elapsed_ms"] >= 0

        invalid = client.post(root + "/ingest-image", headers=AUTH, json={**image, "image_b64": "not-base64"})
        assert invalid.status_code == 422 and "not-base64" not in invalid.text
        assert client.post(root + "/ingest-image", headers=AUTH, json={**image, "contact_id": 999}).status_code == 404
        assert len(calls) == 1

        response = client.post(root + "/ingest-image", headers=AUTH, json=image)
        assert response.json() == {"ok": True, "app": "QQ", "extracted": 2, "inserted": 2, "messages": extracted}
        response = client.post(root + "/ingest-image", headers=AUTH, json={**image, "image_b64": f"data:image/png;base64,{PNG}"})
        assert response.status_code == 200 and response.json()["inserted"] == 0
        detail = client.get(root + "/contacts/1", headers=AUTH).json()
        assert detail["contact"]["name"] == "Test Contact" and detail["open_loops"][0]["title"] == "Concert"
        assert [message["text"] for message in detail["messages"]] == ["Original\nline", "Got it."]

        changed = client.put("/api/v1/cloud-config", headers=AUTH, json={
            "copilot_guard_mode": "intercept", "copilot_contact_id": 2, "copilot_auto_save_voice": False,
            "wingman_db_path": str(tmp_path / "missing.db"), "copilot_enabled": False,
        })
        assert changed.status_code == 200 and changed.json()["copilot_guard_mode"] == "intercept"
        assert changed.json()["copilot_auto_save_voice"] is False
        status = client.get(root + "/status", headers=AUTH).json()
        assert status["contact_id"] == 2 and len(status["contacts"]) == 2 and status["memory_db_ready"]
        assert status["contact"]["name"] == "Other Contact"
        assert client.get(root + "/contacts/1", headers=AUTH).status_code == 200
        assert client.post(root + "/ingest-image", headers=AUTH, json=image).status_code == 409


def test_android_update_endpoints_are_authenticated_and_report_artifact(tmp_path, monkeypatch):
    config = tmp_path / "config.json"
    config.write_text(json.dumps({"auth_token": "test-voicebridge-token", "copilot_enabled": False}))
    apk = tmp_path / "VoiceBridgeSync.apk"
    apk.write_bytes(b"test-apk-payload")
    version = tmp_path / "android_version.json"
    version.write_text(json.dumps({"version_code": 7, "version_name": "2.1.0", "changelog": "更新内容"}), encoding="utf-8")
    monkeypatch.setattr(server_main, "ANDROID_APK", apk)
    monkeypatch.setattr(server_main, "ANDROID_VERSION", version)
    app = create_app(config, supervise=False)

    with TestClient(app) as client:
        assert client.get("/api/v1/android/version").status_code == 401
        assert client.get("/api/v1/android/apk").status_code == 401
        data = client.get("/api/v1/android/version", headers=AUTH).json()
        assert data == {
            "ok": True, "available": True, "version_code": 7, "version_name": "2.1.0",
            "changelog": "更新内容", "size_bytes": len(b"test-apk-payload"),
            "sha256": __import__("hashlib").sha256(b"test-apk-payload").hexdigest(),
        }
        response = client.get("/api/v1/android/apk", headers=AUTH)
        assert response.status_code == 200
        assert response.headers["content-type"] == "application/vnd.android.package-archive"
        assert response.content == b"test-apk-payload"


def test_android_update_metadata_defaults_and_apk_missing(tmp_path, monkeypatch):
    config = tmp_path / "config.json"
    config.write_text(json.dumps({"auth_token": "test-voicebridge-token", "copilot_enabled": False}))
    monkeypatch.setattr(server_main, "ANDROID_APK", tmp_path / "missing.apk")
    monkeypatch.setattr(server_main, "ANDROID_VERSION", tmp_path / "missing.json")
    app = create_app(config, supervise=False)

    with TestClient(app) as client:
        assert client.get("/api/v1/android/version", headers=AUTH).json() == {
            "ok": True, "available": False, "version_code": 1, "version_name": "1.0.0",
            "changelog": "初始版本", "size_bytes": 0, "sha256": "",
        }
        response = client.get("/api/v1/android/apk", headers=AUTH)
        assert response.status_code == 404 and response.json()["detail"] == "APK not found"


def test_suggestions_use_memory_and_glossary(auth_file, memory):
    config = ServerConfig(translation_terms=LEGACY_TERMS)
    memory.add_glossary_term("弹力丝袜", "support socks", scope="contact", contact_id=1,
                             avoid_term="silk stockings", notes="At work")
    turns = [{"direction": "incoming", "src": str(i), "trg": str(i)} for i in range(10)]
    suggestions = [
        {"style": "casual", "text_trg": "How was it?", "text_zh": "怎么样？", "tone_note": "随意"},
        {"style": "warm", "text_trg": "Tell me more.", "text_zh": "再多说说。", "tone_note": "亲切"},
    ]

    def upstream(request):
        payload = json.loads(request.content)
        context = json.loads(payload["input"][0]["content"][0]["text"])
        assert context["contact"]["notes"] == "Likes live music"
        assert [loop["title"] for loop in context["open_loops"]] == ["Concert"]
        assert "support socks" in payload["instructions"] and "silk stockings" in payload["instructions"]
        assert "compression socks" not in payload["instructions"] and "At work" in payload["instructions"]
        assert context["recent_turns"] == turns[-8:]
        if "latest_incoming" in context:
            assert context["latest_incoming"] == "I went last night."
            return sse(completed(json.dumps({"suggestions": suggestions})))
        assert context["utterance_trg"] == "silk stockings"
        return sse(completed(json.dumps(RISK)))

    async def run():
        async with httpx.AsyncClient(transport=httpx.MockTransport(upstream)) as http:
            assert await copilot.suggest_replies(http, config, memory, turns, "I went last night.") == {
                "suggestions": suggestions,
            }
            assert await copilot.check_speech_risk(http, config, memory, turns, "弹力丝袜", "silk stockings") == RISK

    asyncio.run(run())

def test_memory_api_crud_and_android_ingest(auth_file, wingman, tmp_path):
    config = tmp_path / "config.json"
    config.write_text(json.dumps({
        "auth_token": "test-voicebridge-token", "wingman_db_path": str(wingman),
        "translation_terms": LEGACY_TERMS, "copilot_enabled": False,
    }), encoding="utf-8")
    app = create_app(config, supervise=False)
    with TestClient(app) as client:
        mem = "/api/v1/memory"
        cop = "/api/v1/copilot"
        for method, path in [
            ("GET", f"{mem}/contacts"), ("POST", f"{mem}/contacts"),
            ("PUT", f"{mem}/contacts/1"), ("DELETE", f"{mem}/contacts/1"),
            ("POST", f"{mem}/contacts/1/loops"), ("PATCH", f"{mem}/loops/1"), ("DELETE", f"{mem}/loops/1"),
            ("GET", f"{mem}/glossary"), ("POST", f"{mem}/glossary"), ("DELETE", f"{mem}/glossary/1"),
            ("POST", f"{cop}/ingest-messages"),
        ]:
            assert client.request(method, path, json={}).status_code == 401

        contacts = client.get(f"{mem}/contacts", headers=AUTH)
        assert contacts.headers["cache-control"] == "no-store"
        assert len(contacts.json()["contacts"]) == 2
        assert client.get(f"{mem}/glossary", headers=AUTH).json()["glossary"][0]["target_term"] == "compression socks"

        response = client.post(f"{mem}/contacts", headers=AUTH, json={
            "name": "Phone Contact", "aliases": ["  Phone Alias  ", "PHONE ALIAS"],
            "target_language": "ja", "profile": {"tone": "casual"},
        })
        assert response.status_code == 201
        cid = response.json()["id"]
        detail_url = f"{cop}/contacts/{cid}"
        contact = client.put(f"{mem}/contacts/{cid}", headers=AUTH, json={"notes": "Edited notes"}).json()
        assert json.loads(contact["aliases_json"]) == ["Phone Alias"]
        assert json.loads(contact["profile_json"]) == {"tone": "casual"} and contact["target_language"] == "ja"
        loop = client.post(f"{mem}/contacts/{cid}/loops", headers=AUTH, json={"title": "Follow up"}).json()
        loop_url = f"{mem}/loops/{loop['id']}"
        assert client.patch(loop_url, headers=AUTH, json={"status": "done"}).json()["status"] == "done"
        assert client.patch(loop_url, headers=AUTH, json={"status": "done"}).json()["status"] == "done"
        assert client.patch(loop_url, headers=AUTH, json={}).json()["status"] == "open"
        term = client.post(f"{mem}/glossary", headers=AUTH, json={
            "scope": "contact", "contact_id": cid, "source_term": "弹力丝袜", "target_term": "support socks",
            "avoid_term": "silk stockings",
        }).json()
        assert len(client.get(f"{mem}/glossary", headers=AUTH, params={"contact_id": cid}).json()["glossary"]) == 2
        assert len(client.get(f"{mem}/glossary", headers=AUTH).json()["glossary"]) == 1

        ingest_url = f"{cop}/ingest-messages"
        item = {"direction": "incoming", "text": "Hi", "sent_at": "18:00"}
        assert client.post(ingest_url, headers=AUTH, json={"messages": [item]}).status_code == 422
        for identity in [
            {"contact_name": "Wrong Chat"}, {"contact_id": 1, "contact_name": "Phone Alias"},
            {"contact_id": cid, "contact_name": "Wrong Chat"}, {"contact_id": 999},
        ]:
            response = client.post(ingest_url, headers=AUTH, json={**identity, "messages": [item]})
            assert response.status_code == 404
        assert client.get(f"{cop}/contacts/1", headers=AUTH).json()["messages"] == []
        payload = {"contact_name": "  phone ALIAS", "messages": [item, item]}
        response = client.post(ingest_url, headers=AUTH, json=payload)
        assert response.json() == {"ok": True, "contact_id": cid, "inserted": 1}
        assert client.post(ingest_url, headers=AUTH, json=payload).json()["inserted"] == 0
        assert client.post(ingest_url, headers=AUTH, json={"contact_name": "PHONE CONTACT", "messages": [item]}
                           ).json()["inserted"] == 0
        assert client.post(ingest_url, headers=AUTH, json={"contact_id": cid, "messages": [
            {**item, "direction": "outgoing"},
        ]}).json()["inserted"] == 1

        duplicate = client.post(f"{mem}/contacts", headers=AUTH, json={"name": "Duplicate", "aliases": ["Phone Alias"]})
        assert duplicate.status_code == 201
        assert client.post(ingest_url, headers=AUTH, json={
            **payload, "messages": [{**item, "text": "Ambiguous"}],
        }).status_code == 404

        detail = client.get(detail_url, headers=AUTH).json()
        assert [row["source"] for row in detail["messages"]] == ["android", "android"]
        assert detail["open_loops"][0]["title"] == "Follow up"
        assert {row["target_term"] for row in detail["glossary"]} == {"compression socks", "support socks"}

        assert client.delete(loop_url, headers=AUTH).json()["ok"]
        assert client.delete(f"{mem}/glossary/{term['id']}", headers=AUTH).json()["ok"]
        assert client.delete(f"{mem}/contacts/{cid}", headers=AUTH).json()["ok"]
        assert client.get(detail_url, headers=AUTH).status_code == 404

    assert (tmp_path / "data" / "memory.db").is_file()


@pytest.mark.parametrize(("engine_mode", "style"), [
    ("local_offline", "casual"), ("cloud_bailian", "casual"), ("cloud_bailian", "accurate"),
])
def test_pipeline_uses_merged_glossary_for_all_translation_engines(memory, engine_mode, style):
    memory.add_glossary_term("弹力丝袜", "support socks", scope="contact", contact_id=2,
                             avoid_term="silk stockings", notes="At work")
    config = ServerConfig(
        engine_mode=engine_mode, translation_style=style, copilot_contact_id=2, dashscope_api_key="fake-key",
        translation_terms=[*LEGACY_TERMS, {"source": "值班", "target": "on duty"}],
    )
    calls = []
    translation = {"choices": [{"message": {"content": "Support socks while on duty."}}]}

    def upstream(request):
        calls.append(json.loads(request.content))
        return httpx.Response(200, json=translation)

    async def run():
        async with httpx.AsyncClient(transport=httpx.MockTransport(upstream)) as http:
            infer = AsyncMock(return_value=httpx.Response(200, json=translation))
            engines = SimpleNamespace(config=config, http=http, specs={"hy_mt": SimpleNamespace(model_id="hy_mt")},
                                      infer=infer)
            pipeline = Pipeline(engines, memory)
            events = []

            async def send(message):
                events.append(message)

            await pipeline.handle(speech(text="值班穿弹力丝袜", tts_enabled=False), send)
            assert [event["type"] for event in events] == ["stage_translate"]
            assert events[0]["trg_text"] == "Support socks while on duty."
            if engine_mode == "local_offline":
                assert not calls
                infer.assert_awaited_once()
                return infer.await_args.kwargs["json"]
            infer.assert_not_awaited()
            assert len(calls) == 1
            return calls[0]

    payload = asyncio.run(run())
    if payload["model"] == "qwen-mt-flash":
        assert payload["translation_options"]["terms"] == [
            {"source": "弹力丝袜", "target": "support socks"}, {"source": "值班", "target": "on duty"},
        ]
    else:
        prompt = payload["messages"][0]["content"]
        assert "support socks" in prompt and "silk stockings" in prompt and "At work" in prompt
        assert "compression socks" not in prompt and "on duty" in prompt


def test_local_prompt_without_glossary_keeps_original_format():
    assert translation_prompt("Hello", "zh") == "将以下文本翻译为简体中文，注意只需要输出翻译后的结果，不要额外解释：\n\nHello"


@pytest.mark.parametrize("switch_contact", [False, True])
def test_voice_memory_is_local_and_never_reassigned(memory, monkeypatch, switch_contact):
    async def run():
        monkeypatch.setattr(copilot, "load_codex_auth", lambda: SimpleNamespace(ready=False))
        config = ServerConfig(copilot_enabled=True, copilot_auto_save_voice=True, engine_mode="local_offline")
        engines = SimpleNamespace(config=config, http=None)
        pipeline = Pipeline(engines, memory)
        conversation = CopilotConversation()

        async def translate(*_):
            if switch_contact:
                engines.config = config.model_copy(update={"copilot_contact_id": 2})
            return "Earlier?"

        async def send(_):
            pass

        pipeline.translate = translate
        await pipeline.handle(speech(tts_enabled=False), send, conversation=conversation)
        await asyncio.gather(*conversation.tasks)
        assert [row["text"] for row in memory.get_contact_detail(1)["messages"]] == (
            [] if switch_contact else ["Earlier?"]
        )
        assert [row["text"] for row in memory.get_contact_detail(2)["messages"]] == ["Legacy message"]

    asyncio.run(run())
