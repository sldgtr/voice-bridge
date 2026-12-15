import asyncio
import base64
import binascii
import json
import logging
import sqlite3
from contextlib import asynccontextmanager, suppress
from dataclasses import dataclass, field
from datetime import UTC, datetime
from pathlib import Path
from time import monotonic, time_ns
from typing import Any, Literal

import httpx
from fastapi import Depends, FastAPI, HTTPException, Request, Response, WebSocket, WebSocketDisconnect
from fastapi.exceptions import RequestValidationError
from fastapi.exception_handlers import request_validation_exception_handler
from fastapi.responses import FileResponse, JSONResponse
from pydantic import BaseModel, Field, ValidationError

import cloud_bailian as bailian
import cloud_minimax as minimax
import copilot
from cloud_audio import pcm_to_wav
from config import ROOT, ConfigStore, ConfigUpdate, ServerConfig, connect_info, find_lan_ips, masked_cloud_config
from engines import AUDIO_RUNTIME, EngineError, EngineManager
from memory_store import MemoryNotFound, MemoryStore
from messages import (
    MAX_CLONE_AUDIO_BYTES, MAX_SEGMENT_BASE64, AsrStreamCancel, AsrStreamChunk, AsrStreamEnd, AsrStreamStart,
    MAX_CHAT_PNG_BYTES, PNG_DATA_PREFIX, ChatImageIngest, ChatMessagesIngest, CloudConfigUpdate,
    MemoryContactCreate, MemoryContactUpdate, MemoryGlossaryCreate, MemoryLoopCreate, MemoryLoopUpdate,
    RestartRequest, SpeechSegment, TextSpeak, TTSTest, VoiceCloneRequest,
)
from pipeline import CopilotConversation, Pipeline

log = logging.getLogger(__name__)


class PersonaUpdate(BaseModel):
    style_notes: str = Field(default="", max_length=8000)
    bio: str = Field(default="", max_length=8000)
    avoid_phrases: str = Field(default="", max_length=8000)
    extra_json: dict = Field(default_factory=dict)


class LocalizeDraftRequest(BaseModel):
    contact_id: int = Field(gt=0)
    draft_zh: str = Field(min_length=1, max_length=8000)
    context_hint: str = Field(default="", max_length=2000)


class AnalyzeIncomingRequest(BaseModel):
    contact_id: int = Field(gt=0)
    incoming_text: str = Field(min_length=1, max_length=8000)


class BrainwaveHistoryTurn(BaseModel):
    role: Literal["user", "assistant"]
    content: str = Field(min_length=1, max_length=8000)


class BrainwaveChatRequest(BaseModel):
    contact_id: int | None = Field(default=None, gt=0)
    history: list[BrainwaveHistoryTurn] = Field(default_factory=list, max_length=40)
    message: str = Field(min_length=1, max_length=8000)
    draft_or_result: str | dict | None = None
    inspect_mode: bool = False
VERSION = "1.0.0"
VOICE_NAMES = {
    "af_alloy": "Alloy (EN-US 女)", "af_heart": "Heart (EN-US 女)",
    "am_adam": "Adam (EN-US 男)", "zf_xiaoxiao": "晓晓 (ZH-CN 女)",
    "zf_xiaoyi": "晓伊 (ZH-CN 女)", "zm_yunxi": "云希 (ZH-CN 男)",
}
VOICE_LANGS = {
    "a": "en", "b": "en", "e": "es", "f": "fr", "h": "hi",
    "i": "it", "j": "ja", "p": "pt", "z": "zh",
}
SPEECH_MESSAGES = {"speech_segment": SpeechSegment, "text_speak": TextSpeak, "asr_stream_start": AsrStreamStart}
STREAM_CONTROLS = {"asr_stream_chunk": AsrStreamChunk, "asr_stream_end": AsrStreamEnd,
                   "asr_stream_cancel": AsrStreamCancel}
MAX_STREAM_PCM = MAX_SEGMENT_BASE64 * 3 // 4
ANDROID_APK = ROOT.parent / "dist" / "VoiceBridgeSync.apk"
ANDROID_VERSION = ROOT.parent / "dist" / "android_version.json"


def kokoro_voices() -> list[dict]:
    spec = AUDIO_RUNTIME / "v0.8.1-windows-x86_64-cpu" / "model_specs" / "kokoro_tts.json"
    try:
        ids = json.loads(spec.read_text(encoding="utf-8"))["ui"]["builtin_voices"]
    except (OSError, ValueError, KeyError, TypeError):
        ids = list(VOICE_NAMES)
    return [
        {
            "id": voice,
            "name": VOICE_NAMES.get(voice) or voice.split("_", 1)[1].title(),
            "lang": VOICE_LANGS[voice[0]],
        }
        for voice in ids
    ]


def decode_audio(data: str) -> bytes:
    try:
        return base64.b64decode(data, validate=True)
    except (ValueError, binascii.Error) as exc:
        raise EngineError("Invalid base64 audio", 422) from exc


async def test_cloud_config(http: httpx.AsyncClient, config: ServerConfig, terms: list[dict[str, str]]) -> dict:
    checks = {}

    async def probe(name, test, *args):
        started = monotonic()
        try:
            async with asyncio.timeout(20):
                await test(*args)
            result = {"ok": True}
        except (EngineError, TimeoutError) as exc:
            result = {"ok": False, "error": str(exc) or "Cloud service did not respond in time"}
        checks[name] = {**result, "elapsed_ms": round((monotonic() - started) * 1000)}

    text = "VoiceBridge connection test."
    silence = pcm_to_wav(bytes(bailian.ASR_RATE), bailian.ASR_RATE)
    tasks = [
        probe("cloud_asr", bailian.transcribe_wav, config, silence),
        probe("cloud_mt", bailian.translate_qwen_mt, http, config, text, "en", "zh", terms),
        probe("bailian_tts", bailian.synthesize_bailian_wav, config, text, bailian.DEFAULT_VOICE, 1.0),
    ]
    if config.minimax_api_key:
        tasks.append(probe("minimax_tts", minimax.synthesize_minimax_wav, config, text, minimax.DEFAULT_VOICE, 1.0))
    await asyncio.gather(*tasks)
    return {"ok": all(check["ok"] for check in checks.values()), "checks": checks}


@dataclass
class AsrUpload:
    session: bailian.FunAsrRealtimeSession
    channel: str
    received_bytes: int = 0


@dataclass(eq=False)
class Peer:
    socket: WebSocket
    client_id: str
    client_name: str
    updates: asyncio.Queue = field(default_factory=lambda: asyncio.Queue(maxsize=64))
    revoked: asyncio.Event = field(default_factory=asyncio.Event)
    send_lock: asyncio.Lock = field(default_factory=asyncio.Lock)
    jobs: dict[str, asyncio.Task] = field(default_factory=dict)
    retired: set[asyncio.Task] = field(default_factory=set)
    streams: dict[str, AsrUpload] = field(default_factory=dict)
    closed: bool = False
    copilot: CopilotConversation = field(default_factory=CopilotConversation)

    async def send(self, payload: dict) -> None:
        async with self.send_lock:
            if not self.closed and not self.revoked.is_set():
                await self.socket.send_json(payload)

    async def close(self, code: int, reason: str) -> None:
        async with self.send_lock:
            if not self.closed:
                self.closed = True
                await self.socket.close(code=code, reason=reason)


class Bridge:
    def __init__(self, store: ConfigStore, memory: MemoryStore, http: httpx.AsyncClient, supervise: bool):
        self.store = store
        self.memory = memory
        self.peers: set[Peer] = set()
        self.started = monotonic()
        self.engines = EngineManager(http, store.value, self.publish_status, supervise=supervise)
        self.pipeline = Pipeline(self.engines, memory)
        self.lan_addresses: list[str] = []
        self.lan_updated = -float("inf")
        self.lan_lock = asyncio.Lock()
        self.config_lock = asyncio.Lock()

    def status(self) -> dict:
        return {
            "engines": self.engines.snapshot(), "connected_clients": len(self.peers),
            "vulkan_queue_depth": self.engines.vulkan_queue_depth,
            "engine_mode": self.engines.config.engine_mode, "tts_provider": self.engines.config.tts_provider,
        }

    def publish_status(self) -> None:
        if not self.peers:
            return
        message = {"type": "server_status", **self.status()}
        for peer in self.peers:
            if peer.updates.full():
                peer.updates.get_nowait()
            peer.updates.put_nowait(message)

    async def addresses(self) -> list[str]:
        async with self.lan_lock:
            if monotonic() - self.lan_updated >= 30:
                self.lan_addresses = await asyncio.to_thread(find_lan_ips)
                self.lan_updated = monotonic()
        return self.lan_addresses

    async def status_stream(self, peer: Peer) -> None:
        while True:
            try:
                message = await asyncio.wait_for(peer.updates.get(), timeout=3)
            except TimeoutError:
                message = {"type": "server_status", **self.status()}
            await peer.send(message)

    async def receive(self, peer: Peer) -> None:
        while True:
            raw = await peer.socket.receive()
            if raw["type"] == "websocket.disconnect":
                return
            try:
                msg = json.loads(raw["text"])
            except (KeyError, ValueError, TypeError):
                await peer.close(1003, "Expected a JSON text message")
                return
            if isinstance(msg, dict) and msg.get("type") == "ping":
                await peer.send({"type": "pong", "ts": msg.get("ts"), "server_ts": time_ns() // 1_000_000})
                continue
            if not await self.submit(peer, msg):
                await peer.close(1008, "Expected req_id, channel and a supported message")
                return

    async def submit(self, peer: Peer, raw: Any) -> bool:
        if not isinstance(raw, dict):
            return False
        req_id, channel = raw.get("req_id"), raw.get("channel")
        kind = raw.get("type")
        if not isinstance(req_id, str) or not 1 <= len(req_id) <= 128 or not isinstance(kind, str):
            return False
        if kind in STREAM_CONTROLS:
            upload = peer.streams.get(req_id)
            if channel is None and upload is not None:
                channel = upload.channel
            if channel not in ("speak", "listen"):
                return False
            await self.control_stream(peer, req_id, channel, raw, upload)
            return True
        if channel not in ("speak", "listen"):
            return False
        stage = "asr" if kind != "text_speak" else "translate" if raw.get("translate_enabled", True) else "tts"
        session = None
        try:
            if kind not in SPEECH_MESSAGES:
                raise ValueError("Unsupported message type")
            message = SPEECH_MESSAGES[kind].model_validate(raw)
            if req_id in peer.jobs:
                raise ValueError("req_id already in progress")
            if len(peer.jobs) + len(peer.retired) >= 8:
                raise OverflowError("This client has eight requests in progress")
            if isinstance(message, AsrStreamStart):
                if not self.engines.cloud_mode:
                    raise ValueError("Streaming ASR requires cloud mode; send speech_segment in local offline mode")
                session = bailian.FunAsrRealtimeSession(self.engines.config)
                peer.streams[req_id] = AsrUpload(session, channel)
        except (ValueError, OverflowError) as exc:
            details = str(exc)
            if isinstance(exc, ValidationError):
                details = ", ".join(f"{'.'.join(map(str, e['loc']))}: {e['msg']}" for e in exc.errors())
            await peer.send({
                "type": "stage_error", "req_id": req_id, "channel": channel,
                "stage": stage, "message": details, "recoverable": isinstance(exc, OverflowError),
            })
            return True

        async def run() -> None:
            try:
                await self.pipeline.handle(message, peer.send, session, conversation=peer.copilot)
            except (WebSocketDisconnect, OSError):
                pass
            except Exception:
                log.exception("Unexpected error processing request %r", req_id)
                try:
                    await peer.send({
                        "type": "stage_error", "req_id": req_id, "channel": channel,
                        "stage": stage, "message": "Unexpected pipeline error",
                        "recoverable": True,
                    })
                except (WebSocketDisconnect, OSError, RuntimeError):
                    pass

        def finished(task: asyncio.Task) -> None:
            peer.retired.discard(task)
            if peer.jobs.get(req_id) is task:
                peer.jobs.pop(req_id, None)
                peer.streams.pop(req_id, None)

        task = asyncio.create_task(run())
        peer.jobs[req_id] = task
        task.add_done_callback(finished)
        return True

    @staticmethod
    def cancel_stream(peer: Peer, req_id: str) -> None:
        task = peer.jobs.pop(req_id)
        peer.streams.pop(req_id)
        peer.retired.add(task)
        task.cancel()

    async def control_stream(
        self, peer: Peer, req_id: str, channel: str, raw: dict, upload: AsrUpload | None,
    ) -> None:
        request = {"req_id": req_id, "channel": channel}
        try:
            message = STREAM_CONTROLS[raw["type"]].model_validate(raw)
            if upload is None or channel != upload.channel:
                if isinstance(message, AsrStreamCancel) and upload is None:
                    return
                raise EngineError("ASR stream is not active on this channel", 409)
            if isinstance(message, AsrStreamCancel):
                self.cancel_stream(peer, req_id)
            elif isinstance(message, AsrStreamEnd):
                if upload.received_bytes:
                    upload.session.end_input()
                else:
                    self.cancel_stream(peer, req_id)
                    await peer.send({"type": "stage_skipped", **request, "reason": "empty_or_hallucination"})
            else:
                pcm = decode_audio(message.pcm_s16le_base64)
                if upload.received_bytes + len(pcm) > MAX_STREAM_PCM:
                    self.cancel_stream(peer, req_id)
                    raise EngineError("ASR stream exceeded the audio size limit", 422)
                await upload.session.send_pcm(pcm)
                upload.received_bytes += len(pcm)
        except (EngineError, ValidationError) as exc:
            detail = str(exc) if isinstance(exc, EngineError) else "Invalid ASR stream message"
            await peer.send({"type": "stage_error", **request, "stage": "asr", "message": detail,
                             "recoverable": False})

    async def connected(self, peer: Peer) -> None:
        self.peers.add(peer)
        self.publish_status()
        tasks = [
            asyncio.create_task(self.receive(peer)),
            asyncio.create_task(self.status_stream(peer)),
            asyncio.create_task(peer.revoked.wait()),
        ]
        try:
            done, _ = await asyncio.wait(tasks, return_when=asyncio.FIRST_COMPLETED)
            for task in done:
                task.result()
            if peer.revoked.is_set():
                await peer.close(1008, "Token rotated")
        except (WebSocketDisconnect, OSError, asyncio.CancelledError):
            pass
        finally:
            pending = [*tasks, *peer.jobs.values(), *peer.copilot.tasks]
            for task in pending:
                task.cancel()
            self.peers.discard(peer)
            self.publish_status()
            with suppress(asyncio.CancelledError):
                await asyncio.gather(*pending, *peer.retired, return_exceptions=True)


def _token(request: Request) -> str | None:
    authorization = request.headers.get("authorization", "")
    scheme, _, value = authorization.partition(" ")
    if scheme.lower() == "bearer":
        return value.strip()
    return request.query_params.get("token")


def _direct_loopback(request: Request) -> bool:
    return bool(
        request.client and request.client.host == "127.0.0.1"
        and request.url.hostname in {"127.0.0.1", "localhost"}
        and not any(
            name == "forwarded" or name.startswith("x-forwarded-") or name in {"cf-connecting-ip", "x-real-ip"}
            for name in request.headers
        )
    )


def create_app(
    config_path: Path = ROOT / "config.json", *, store: ConfigStore | None = None,
    transport: httpx.AsyncBaseTransport | None = None, supervise: bool = True,
) -> FastAPI:
    @asynccontextmanager
    async def lifespan(app: FastAPI):
        async with httpx.AsyncClient(trust_env=False, transport=transport) as http:
            settings = store or ConfigStore(config_path)
            memory = await asyncio.to_thread(
                MemoryStore, settings.path.parent / "data" / "memory.db",
                legacy_path=settings.value.wingman_db_path, translation_terms=settings.value.translation_terms,
            )
            bridge = Bridge(settings, memory, http, supervise)
            app.state.bridge = bridge
            bridge.engines.start()
            try:
                yield
            finally:
                await bridge.engines.close()

    app = FastAPI(
        title="VoiceBridge", version=VERSION, lifespan=lifespan,
        docs_url=None, redoc_url=None, openapi_url=None,
    )

    def get_bridge(request: Request) -> Bridge:
        return request.app.state.bridge

    def check_auth(request: Request) -> Bridge:
        bridge = get_bridge(request)
        if not bridge.store.matches(_token(request)):
            raise HTTPException(401, "Invalid or missing token", headers={"WWW-Authenticate": "Bearer"})
        return bridge

    async def require_auth(request: Request) -> Bridge:
        return check_auth(request)

    @app.get("/api/v1/android/version")
    async def android_version(bridge: Bridge = Depends(require_auth)):
        defaults = {"version_code": 1, "version_name": "1.0.0", "changelog": "初始版本"}
        try:
            metadata = json.loads(ANDROID_VERSION.read_text(encoding="utf-8"))
            if isinstance(metadata, dict):
                defaults.update(metadata)
        except FileNotFoundError:
            pass
        available = ANDROID_APK.is_file()
        size_bytes = ANDROID_APK.stat().st_size if available else 0
        sha256 = ""
        if available:
            import hashlib
            digest = hashlib.sha256()
            with ANDROID_APK.open("rb") as apk:
                for chunk in iter(lambda: apk.read(1024 * 1024), b""):
                    digest.update(chunk)
            sha256 = digest.hexdigest()
        return {
            "ok": True, "available": available,
            "version_code": defaults["version_code"], "version_name": defaults["version_name"],
            "changelog": defaults["changelog"], "size_bytes": size_bytes, "sha256": sha256,
        }

    @app.get("/api/v1/android/apk")
    async def android_apk(bridge: Bridge = Depends(require_auth)):
        if not ANDROID_APK.is_file():
            raise HTTPException(404, "APK not found")
        return FileResponse(ANDROID_APK, media_type="application/vnd.android.package-archive", filename="VoiceBridgeSync.apk")

    @app.exception_handler(EngineError)
    async def engine_error(_: Request, exc: EngineError):
        return JSONResponse({"detail": str(exc)}, status_code=exc.status)

    @app.exception_handler(RequestValidationError)
    async def request_validation(request: Request, exc: RequestValidationError):
        path = request.url.path
        if path.startswith("/api/v1/memory/") or path in {
            "/api/v1/cloud-config", "/api/v1/cloud-config/test", "/api/v1/voices/clone",
            "/api/v1/copilot/ingest-image", "/api/v1/copilot/ingest-messages",
            "/api/v1/copilot/localize", "/api/v1/copilot/analyze", "/api/v1/copilot/brainwave",
        }:
            details = [{key: error[key] for key in ("type", "loc", "msg")} for error in exc.errors()]
            return JSONResponse({"detail": details}, status_code=422)
        return await request_validation_exception_handler(request, exc)

    @app.get("/api/v1/ping")
    async def ping():
        return {"ok": True, "service": "voice-bridge"}

    @app.get("/api/v1/health")
    async def health(bridge: Bridge = Depends(require_auth)):
        return {
            "ok": True, "uptime_sec": int(monotonic() - bridge.started),
            "server_version": VERSION, **bridge.status(),
        }

    @app.get("/api/v1/voices")
    async def voices(bridge: Bridge = Depends(require_auth)):
        config = bridge.store.value
        if config.engine_mode == "local_offline":
            return {"voices": kokoro_voices()}
        presets = [
            {"id": voice, "name": name, "lang": "bi", "provider": "bailian", "model": bailian.PRESET_MODEL}
            for voice, name in bailian.PRESET_VOICES.items()
        ]
        result = {"voices": [*reversed(config.cloned_voices), *presets]}
        if config.minimax_api_key:
            result["minimax_note"] = "MiniMax is configured. Clone a voice to add it to this list."
        return result

    @app.post("/api/v1/voices/clone")
    async def clone_voice(body: VoiceCloneRequest, bridge: Bridge = Depends(require_auth)):
        config = bridge.store.value
        provider = body.provider or config.tts_provider
        if provider == "local":
            raise EngineError("Select Bailian or MiniMax for voice cloning", 422)
        audio = decode_audio(body.audio_b64)
        if len(audio) > MAX_CLONE_AUDIO_BYTES:
            raise EngineError("Reference audio exceeds 15 MiB", 413)
        args = (bridge.engines.http, config, audio, body.audio_format, body.name, body.owner)
        if provider == "minimax":
            voice_id = await minimax.enroll_minimax_voice(*args)
            model = minimax.MODEL
        else:
            voice_id = await bailian.enroll_bailian_voice(*args, body.language_hint.strip())
            model = bailian.CLONE_MODEL
        voice = {"id": voice_id, "name": body.name, "provider": provider, "model": model,
                 "owner": body.owner, "lang": "bi", "created_at": datetime.now(UTC).isoformat()}
        async with bridge.config_lock:
            config = bridge.store.value
            existing = [item for item in config.cloned_voices if item.get("id") != voice_id]
            updated = config.model_copy(update={"cloned_voices": [*existing, voice]})
            bridge.store.save(updated)
            await bridge.engines.configure(updated)
        return {"ok": True, "voice_id": voice_id, "voice": voice}

    @app.delete("/api/v1/voices/{voice_id}")
    async def delete_voice(voice_id: str, bridge: Bridge = Depends(require_auth)):
        async with bridge.config_lock:
            config = bridge.store.value
            remaining = [voice for voice in config.cloned_voices if voice.get("id") != voice_id]
            if len(remaining) == len(config.cloned_voices):
                raise HTTPException(404, "Cloned voice not found")
            updated = config.model_copy(update={"cloned_voices": remaining})
            bridge.store.save(updated)
            await bridge.engines.configure(updated)
        return {"ok": True, "voice_id": voice_id}

    @app.get("/api/v1/cloud-config")
    async def cloud_config(bridge: Bridge = Depends(require_auth)):
        return JSONResponse(masked_cloud_config(bridge.store.value), headers={"Cache-Control": "no-store"})

    @app.put("/api/v1/cloud-config")
    async def update_cloud_config(body: CloudConfigUpdate, bridge: Bridge = Depends(require_auth)):
        async with bridge.config_lock:
            try:
                bridge.store.update_cloud(body)
            except ValidationError as exc:
                raise HTTPException(422, exc.errors(include_context=False, include_input=False)) from exc
            config = bridge.store.value
            await bridge.engines.configure(config)
        return JSONResponse({"ok": True, **masked_cloud_config(config)}, headers={"Cache-Control": "no-store"})

    @app.post("/api/v1/cloud-config/test")
    async def cloud_config_test(body: CloudConfigUpdate | None = None, bridge: Bridge = Depends(require_auth)):
        config = bridge.store.value
        if body is not None:
            try:
                config = body.apply(config)
            except ValidationError as exc:
                raise HTTPException(422, exc.errors(include_context=False, include_input=False)) from exc
        terms = await bridge.pipeline.effective_terms(config)
        return await test_cloud_config(bridge.engines.http, config, terms)

    async def memory_call(operation, *args, **kwargs):
        try:
            return await asyncio.to_thread(operation, *args, **kwargs)
        except MemoryNotFound as exc:
            raise HTTPException(404, str(exc)) from None
        except sqlite3.Error:
            log.exception("VoiceBridge memory operation failed")
            raise HTTPException(503, "VoiceBridge memory database is unavailable") from None

    async def copilot_call(operation, *args, **kwargs):
        try:
            return await operation(*args, **kwargs)
        except copilot.CopilotError as exc:
            status = 404 if "contact not found" in str(exc).casefold() else 502
            raise HTTPException(status, str(exc)) from None

    def memory_response(data: dict, status_code: int = 200):
        return JSONResponse(data, status_code=status_code, headers={"Cache-Control": "no-store"})

    @app.get("/web")
    async def web_ui():
        page = ROOT.parent / "ui" / "web.html"
        if not page.is_file():
            return JSONResponse({"detail": "Web UI not found"}, status_code=404)
        return FileResponse(page, media_type="text/html; charset=utf-8")

    @app.get("/api/v1/memory/persona")
    async def get_memory_persona(bridge: Bridge = Depends(require_auth)):
        return memory_response(await memory_call(bridge.memory.get_persona))

    @app.put("/api/v1/memory/persona")
    async def update_memory_persona(body: PersonaUpdate, bridge: Bridge = Depends(require_auth)):
        return memory_response(await memory_call(bridge.memory.update_persona, body.model_dump()))

    @app.get("/api/v1/memory/contacts")
    async def memory_contacts(bridge: Bridge = Depends(require_auth)):
        return memory_response({"contacts": await memory_call(bridge.memory.list_contacts)})

    @app.post("/api/v1/copilot/localize")
    async def copilot_localize(body: LocalizeDraftRequest, bridge: Bridge = Depends(require_auth)):
        if await memory_call(bridge.memory.get_contact_detail, body.contact_id) is None:
            raise HTTPException(404, "Memory contact not found")
        result = await copilot_call(
            copilot.localize_draft, bridge.engines.http, bridge.store.value, bridge.memory,
            body.contact_id, body.draft_zh, body.context_hint,
        )
        return memory_response(result)

    @app.post("/api/v1/copilot/analyze")
    async def copilot_analyze(body: AnalyzeIncomingRequest, bridge: Bridge = Depends(require_auth)):
        if await memory_call(bridge.memory.get_contact_detail, body.contact_id) is None:
            raise HTTPException(404, "Memory contact not found")
        result = await copilot_call(
            copilot.analyze_incoming, bridge.engines.http, bridge.store.value, bridge.memory,
            body.contact_id, body.incoming_text,
        )
        return memory_response(result)

    @app.post("/api/v1/copilot/brainwave")
    async def copilot_brainwave(body: BrainwaveChatRequest, bridge: Bridge = Depends(require_auth)):
        if body.contact_id is not None and await memory_call(bridge.memory.get_contact_detail, body.contact_id) is None:
            raise HTTPException(404, "Memory contact not found")
        result = await copilot_call(
            copilot.brainwave_chat, bridge.engines.http, bridge.store.value, bridge.memory,
            body.contact_id, [turn.model_dump() for turn in body.history], body.message,
            body.draft_or_result, body.inspect_mode,
        )
        return memory_response(result)

    @app.post("/api/v1/memory/contacts", status_code=201)
    async def create_memory_contact(body: MemoryContactCreate, bridge: Bridge = Depends(require_auth)):
        contact = await memory_call(bridge.memory.create_contact, **body.model_dump(exclude_none=True))
        return memory_response(contact, 201)

    @app.put("/api/v1/memory/contacts/{contact_id}")
    async def update_memory_contact(
        contact_id: int, body: MemoryContactUpdate, bridge: Bridge = Depends(require_auth),
    ):
        contact = await memory_call(bridge.memory.update_contact, contact_id, **body.model_dump(exclude_none=True))
        if contact is None:
            raise HTTPException(404, "Memory contact not found")
        return memory_response(contact)

    @app.delete("/api/v1/memory/contacts/{contact_id}")
    async def delete_memory_contact(contact_id: int, bridge: Bridge = Depends(require_auth)):
        if not await memory_call(bridge.memory.delete_contact, contact_id):
            raise HTTPException(404, "Memory contact not found")
        return memory_response({"ok": True, "contact_id": contact_id})

    @app.post("/api/v1/memory/contacts/{contact_id}/loops", status_code=201)
    async def create_memory_loop(contact_id: int, body: MemoryLoopCreate, bridge: Bridge = Depends(require_auth)):
        loop = await memory_call(bridge.memory.add_open_loop, contact_id, **body.model_dump())
        return memory_response(loop, 201)

    @app.patch("/api/v1/memory/loops/{loop_id}")
    async def update_memory_loop(
        loop_id: int, body: MemoryLoopUpdate | None = None, bridge: Bridge = Depends(require_auth),
    ):
        loop = await memory_call(bridge.memory.set_open_loop_status, loop_id, body.status if body else None)
        if loop is None:
            raise HTTPException(404, "Memory loop not found")
        return memory_response(loop)

    @app.delete("/api/v1/memory/loops/{loop_id}")
    async def delete_memory_loop(loop_id: int, bridge: Bridge = Depends(require_auth)):
        if not await memory_call(bridge.memory.delete_open_loop, loop_id):
            raise HTTPException(404, "Memory loop not found")
        return memory_response({"ok": True, "loop_id": loop_id})

    @app.get("/api/v1/memory/glossary")
    async def memory_glossary(contact_id: int | None = None, bridge: Bridge = Depends(require_auth)):
        return memory_response({"glossary": await memory_call(bridge.memory.list_glossary, contact_id)})

    @app.post("/api/v1/memory/glossary", status_code=201)
    async def create_glossary_term(body: MemoryGlossaryCreate, bridge: Bridge = Depends(require_auth)):
        if (body.scope == "contact") != (body.contact_id is not None):
            raise HTTPException(422, "Only contact glossary entries require a contact ID")
        term = await memory_call(bridge.memory.add_glossary_term, **body.model_dump())
        return memory_response(term, 201)

    @app.delete("/api/v1/memory/glossary/{term_id}")
    async def delete_glossary_term(term_id: int, bridge: Bridge = Depends(require_auth)):
        if not await memory_call(bridge.memory.delete_glossary_term, term_id):
            raise HTTPException(404, "Glossary term not found")
        return memory_response({"ok": True, "term_id": term_id})

    @app.post("/api/v1/copilot/ingest-messages")
    async def copilot_ingest_messages(body: ChatMessagesIngest, bridge: Bridge = Depends(require_auth)):
        if body.contact_id is None and not body.contact_name:
            raise HTTPException(422, "A contact ID or name is required")
        contact_id, inserted = await memory_call(
            bridge.memory.ingest_messages, body.contact_id, body.contact_name,
            [message.model_dump() for message in body.messages], body.source,
        )
        return memory_response({"ok": True, "contact_id": contact_id, "inserted": inserted})

    @app.get("/api/v1/copilot/status")
    async def copilot_status(bridge: Bridge = Depends(require_auth)):
        config = bridge.store.value
        auth = await asyncio.to_thread(copilot.load_codex_auth)
        try:
            contacts = await asyncio.to_thread(bridge.memory.list_contacts)
            detail = await asyncio.to_thread(bridge.memory.get_contact_detail, config.copilot_contact_id)
            if detail is None:
                detail = {"contact": None, "open_loops": [], "messages": [],
                          "glossary": await asyncio.to_thread(bridge.memory.list_glossary)}
            db_ready = True
        except sqlite3.Error:
            contacts, db_ready = [], False
            detail = {"contact": None, "open_loops": [], "messages": [], "glossary": []}
        return memory_response({
            "oauth_ready": auth.ready, "email": auth.email, "model": config.copilot_model,
            "guard_mode": config.copilot_guard_mode, "contact_id": config.copilot_contact_id,
            "wingman_db_ready": db_ready, "memory_db_ready": db_ready, "contacts": contacts,
            "enabled": config.copilot_enabled, **detail,
        })

    @app.get("/api/v1/copilot/contacts/{contact_id}")
    async def copilot_contact(contact_id: int, bridge: Bridge = Depends(require_auth)):
        detail = await memory_call(bridge.memory.get_contact_detail, contact_id)
        if detail is None:
            raise HTTPException(404, "Memory contact not found")
        return memory_response(detail)

    @app.post("/api/v1/copilot/test")
    async def copilot_test(bridge: Bridge = Depends(require_auth)):
        started = monotonic()
        try:
            async with asyncio.timeout(20):
                detail = await copilot.codex_respond(
                    bridge.engines.http, bridge.store.value.copilot_model, "Reply with exactly OK.", "Reply OK",
                )
            result = {"ok": True, "detail": detail} if detail == "OK" else {
                "ok": False, "error": "ChatGPT Codex returned an unexpected test response.",
            }
        except (copilot.CopilotError, TimeoutError) as exc:
            result = {"ok": False, "error": str(exc) or "ChatGPT Codex timed out."}
        auth = await asyncio.to_thread(copilot.load_codex_auth)
        return JSONResponse({**result, "elapsed_ms": round((monotonic() - started) * 1000), "email": auth.email},
                            headers={"Cache-Control": "no-store"})

    @app.post("/api/v1/copilot/ingest-image")
    async def copilot_ingest_image(body: ChatImageIngest, bridge: Bridge = Depends(require_auth)):
        config = bridge.store.value
        if not config.copilot_enabled:
            raise HTTPException(409, "Copilot is disabled")
        encoded = body.image_b64.removeprefix(PNG_DATA_PREFIX)
        try:
            png = base64.b64decode(encoded, validate=True)
        except (ValueError, binascii.Error):
            raise HTTPException(422, "Invalid base64 PNG") from None
        if len(png) > MAX_CHAT_PNG_BYTES:
            raise HTTPException(413, "Chat screenshot exceeds 10 MiB")
        if not png.startswith(b"\x89PNG\r\n\x1a\n\x00\x00\x00\x0dIHDR") or len(png) < 33:
            raise HTTPException(422, "Invalid PNG screenshot")

        if await memory_call(bridge.memory.get_contact_detail, body.contact_id) is None:
            raise HTTPException(404, "Memory contact not found")
        try:
            result = await copilot.extract_chat_from_image(bridge.engines.http, config, body.app, encoded)
            messages = result["messages"]
        except copilot.CopilotError as exc:
            raise HTTPException(502, str(exc)) from None
        inserted = await memory_call(bridge.memory.append_messages, body.contact_id, messages, "desktop")
        return memory_response({
            "ok": True, "app": body.app, "extracted": len(messages), "inserted": inserted, "messages": messages,
        })

    @app.post("/api/v1/tts/test")
    async def tts_test(body: TTSTest, bridge: Bridge = Depends(require_auth)):
        wav = await bridge.pipeline.synthesize(body.text, body.voice, body.speed)
        return Response(wav, media_type="audio/wav")

    @app.get("/api/v1/connect-info")
    async def connection_info(request: Request):
        bridge = get_bridge(request)
        if not _direct_loopback(request):
            check_auth(request)
        config = bridge.store.value
        result = connect_info(config, await bridge.addresses())
        return JSONResponse(result, headers={"Cache-Control": "no-store"})

    @app.put("/api/v1/config")
    async def configure(body: ConfigUpdate, bridge: Bridge = Depends(require_auth)):
        try:
            bridge.store.update(body)
        except ValidationError as exc:
            raise HTTPException(422, exc.errors(include_context=False, include_input=False)) from exc
        if body.regenerate_token:
            for peer in bridge.peers:
                peer.revoked.set()
        config = bridge.store.value
        addresses = await bridge.addresses()
        return JSONResponse({"ok": True, **connect_info(config, addresses)},
                            headers={"Cache-Control": "no-store"})

    @app.post("/api/v1/engines/restart")
    async def restart(body: RestartRequest, bridge: Bridge = Depends(require_auth)):
        if body.engine != "all":
            await bridge.engines.restart(body.engine)
            return {"ok": True, **bridge.status()}
        names = list(bridge.engines.specs)
        results = await asyncio.gather(*(bridge.engines.restart(name) for name in names), return_exceptions=True)
        errors = {name: str(exc) for name, exc in zip(names, results) if isinstance(exc, Exception)}
        return {"ok": not errors, "errors": errors, **bridge.status()}

    @app.websocket("/ws/bridge")
    async def websocket_endpoint(socket: WebSocket):
        bridge: Bridge = socket.app.state.bridge
        token = socket.query_params.get("token")
        if not bridge.store.matches(token):
            await socket.close(code=1008, reason="Invalid or missing token")
            return
        await socket.accept()
        if not bridge.store.matches(token):
            await socket.close(code=1008, reason="Token rotated")
            return
        await bridge.connected(Peer(
            socket, socket.query_params.get("client_id", ""), socket.query_params.get("client_name", ""),
        ))

    return app


app = create_app()
