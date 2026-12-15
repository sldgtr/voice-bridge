import asyncio
import base64
import json
import subprocess
from contextlib import asynccontextmanager
from threading import Event

import httpx
import pytest
from fastapi.testclient import TestClient

from cloud_audio import FFMPEG, normalize_audio, pcm_to_wav, read_pcm_wav
from cloud_bailian import bailian_endpoints, bailian_tts_model
from cloud_minimax import minimax_endpoints
from config import ConfigStore, ServerConfig
from engines import EngineError, EngineManager
from main import create_app
from test_bridge import AUTH, WS, parse_upload, receive_stage, speech


PCM = b"\x01\x00" * 1600
BAILIAN_AUDIO = b"\x02\x00" * 4500
MINIMAX_AUDIO = b"\x03\x00" * 256


class CloudSocket:
    def __init__(self, minimax, service):
        self.minimax = minimax
        self.service = service
        self.responses = asyncio.Queue()
        self.sent = []
        self.pcm = bytearray()
        self.closed = Event()
        self.task = None
        if minimax:
            self.event("connected_success")

    def event(self, name, **data):
        if self.minimax:
            frame = {"event": name, "base_resp": {"status_code": 0}, **data}
        else:
            frame = {"header": {"event": name, "task_id": self.task_id}, **data}
        self.responses.put_nowait(json.dumps(frame))

    def sentence(self, text, final):
        self.event("result-generated", payload={"output": {"sentence": {"text": text, "sentence_end": final}}})

    async def send(self, wire):
        if isinstance(wire, bytes):
            assert self.task == "asr" and self.acknowledged
            if not self.pcm:
                self.sentence("Good", False)
            self.pcm.extend(wire)
            return
        msg = json.loads(wire)
        self.sent.append(msg)
        if self.minimax:
            if msg["event"] == "task_start":
                self.event("task_started")
            elif msg["event"] == "task_finish":
                self.event("task_continued", data={"audio": MINIMAX_AUDIO.hex()}, is_final=True)
                self.event("task_finished")
            return
        self.task_id = msg["header"]["task_id"]
        action = msg["header"]["action"]
        if action == "run-task":
            self.task = msg["payload"]["task"]
            if self.task == "asr":
                self.service.pending_asr.append(self)
                if len(self.service.pending_asr) == self.service.parallel_asr:
                    for connection in self.service.pending_asr:
                        connection.event("task-started")
                    self.service.pending_asr.clear()
            else:
                self.event("task-started")
        elif action == "finish-task":
            assert msg["payload"] == {"input": {}}
            if self.task == "asr":
                assert self.pcm
                self.sentence("Good morning.", True)
                self.sentence("How are you", False)
                self.sentence("How are you?", True)
            else:
                for chunk in (BAILIAN_AUDIO[:4400], BAILIAN_AUDIO[4400:8820], BAILIAN_AUDIO[8820:]):
                    self.responses.put_nowait(chunk)
            self.event("task-finished")

    async def recv(self):
        frame = await self.responses.get()
        if isinstance(frame, str) and json.loads(frame).get("header", {}).get("event") == "task-started":
            self.acknowledged = True
        return frame


@pytest.fixture
def cloud(tmp_path, monkeypatch):
    class Upstream:
        def __init__(self):
            self.connections = []
            self.calls = []
            self.pending_asr = []
            self.parallel_asr = 1

        @asynccontextmanager
        async def connect(self, url, *, additional_headers, **_):
            is_minimax = "minimax" in url
            assert additional_headers["Authorization"] == f"Bearer {'minimax-test' if is_minimax else 'dashscope-test'}"
            socket = CloudSocket(is_minimax, self)
            self.connections.append(socket)
            try:
                yield socket
            finally:
                socket.closed.set()

        def http(self, request):
            path = request.url.path
            payload = parse_upload(request) if path == "/v1/files/upload" else json.loads(request.content)
            self.calls.append((str(request.url), request.headers["authorization"], payload))
            if path == "/compatible-mode/v1/chat/completions":
                return httpx.Response(200, json={"choices": [{"message": {"content": "早上好。"}}]})
            if path == "/api/v1/services/audio/tts/customization":
                return httpx.Response(200, json={"output": {"voice_id": "my-bailian-voice"}})
            if path == "/v1/files/upload":
                return httpx.Response(200, json={"file": {"file_id": 42}, "base_resp": {"status_code": 0}})
            assert path == "/v1/voice_clone"
            return httpx.Response(200, json={"base_resp": {"status_code": 0}})

    upstream = Upstream()
    monkeypatch.setattr("cloud_audio.connect", upstream.connect)
    file = tmp_path / "config.json"
    file.write_text(json.dumps({"auth_token": "integration-token", "dashscope_api_key": "dashscope-test",
                                "minimax_api_key": "minimax-test",
                                "wingman_db_path": str(tmp_path / "absent.db")}), encoding="utf-8")
    app = create_app(file, transport=httpx.MockTransport(upstream.http), supervise=False)
    return app, upstream, file


def text_request(**options):
    return {"type": "text_speak", "req_id": "say", "channel": "speak", "text": "Hello",
            "src_lang": "en", "trg_lang": "zh", "translate_enabled": False, **options}


def test_endpoint_and_model_selection():
    config = ServerConfig()
    assert bailian_endpoints(config) == ("https://dashscope.aliyuncs.com", "wss://dashscope.aliyuncs.com/api-ws/v1/inference")
    config.dashscope_region = "ap-southeast-1"
    assert bailian_endpoints(config)[0] == "https://dashscope-intl.aliyuncs.com"
    config.dashscope_workspace = "llm-workspace"
    assert bailian_endpoints(config)[1] == "wss://llm-workspace.ap-southeast-1.maas.aliyuncs.com/api-ws/v1/inference"
    assert minimax_endpoints(config) == ("https://api-bj.minimaxi.com", "wss://api-bj.minimaxi.com/ws/v1/t2a_v2")
    config.minimax_region = "intl"
    assert minimax_endpoints(config)[0] == "https://api.minimax.io"
    assert bailian_tts_model(config, "longhuhu_v3") == "cosyvoice-v3-flash"
    assert bailian_tts_model(config, "cosyvoice-v3.5-clone") == "cosyvoice-v3.5-flash"
    assert bailian_tts_model(config, "longanhuan_v3.1") == "qwen-audio-3.1-tts-flash"
    assert bailian_tts_model(config, "qwen-audio-3.1-tts-flash-me-123") == "qwen-audio-3.1-tts-flash"


def test_cloud_config_masking_probe_and_mode_switch(cloud):
    app, upstream, file = cloud
    with TestClient(app) as client:
        endpoint = "/api/v1/cloud-config"
        assert client.get(endpoint).status_code == 401
        view = client.get(endpoint, headers=AUTH)
        assert view.headers["cache-control"] == "no-store"
        assert view.json()["dashscope_api_key"] == view.json()["minimax_api_key"] == "****"
        assert view.json()["engine_mode"] == "cloud_bailian"
        assert client.put(endpoint, headers=AUTH, json={"dashscope_workspace": "evil.example/"}).status_code == 422
        invalid = client.put(endpoint, headers=AUTH, json={"dashscope_api_key": ["hidden-invalid-key"]})
        assert invalid.status_code == 422 and "hidden-invalid-key" not in invalid.text
        check = client.post(endpoint + "/test", headers=AUTH).json()
        assert check["ok"] and set(check["checks"]) == {"cloud_asr", "cloud_mt", "bailian_tts", "minimax_tts"}
        assert len(upstream.connections) == 3
        update = client.put(endpoint, headers=AUTH, json={"dashscope_api_key": "sk-****test", "minimax_api_key": "",
                                                          "engine_mode": "local_offline"})
        assert update.json()["engine_mode"] == "local_offline"
        saved = ConfigStore(file).value
        assert (saved.dashscope_api_key, saved.minimax_api_key) == ("dashscope-test", "minimax-test")
        engines = client.get("/api/v1/health", headers=AUTH).json()["engines"]
        assert engines["cloud_asr"]["status"] == "disabled" and engines["tts_kokoro"]["status"] == "ready"
        client.put(endpoint, headers=AUTH, json={"engine_mode": "cloud_bailian", "clear_dashscope_key": True,
                                                "dashscope_api_key": "****", "clear_minimax_key": True})
        engines = client.get("/api/v1/health", headers=AUTH).json()["engines"]
        assert engines["cloud_asr"]["status"] == "unconfigured" and engines["tts_kokoro"]["status"] == "disabled"
        assert ConfigStore(file).value.dashscope_api_key == ConfigStore(file).value.minimax_api_key == ""


def test_cloud_streams_are_concurrent_and_emit_partial_and_pcm(cloud):
    app, upstream, _ = cloud
    upstream.parallel_asr = 2
    with TestClient(app) as client, client.websocket_connect(WS) as socket:
        assert socket.receive_json()["vulkan_queue_depth"] == 0
        client.put("/api/v1/cloud-config", headers=AUTH, json={"translation_terms": [{"source": "Good", "target": "好"}]})
        for req_id, channel in (("first", "speak"), ("second", "listen")):
            socket.send_json({"type": "asr_stream_start", "channel": channel, "req_id": req_id,
                              "src_lang": "en", "trg_lang": "zh"})
            socket.send_json({"type": "asr_stream_chunk", "req_id": req_id, "seq": 0,
                              "pcm_s16le_base64": base64.b64encode(PCM).decode()})
        partials = [receive_stage(socket), receive_stage(socket)]
        assert {event["req_id"] for event in partials} == {"first", "second"}
        assert all(event["type"] == "stage_asr_partial" and event["text"] == "Good" for event in partials)
        for req_id in ("first", "second"):
            socket.send_json({"type": "asr_stream_end", "req_id": req_id})
        events = {"first": [], "second": []}
        while not all(any(item.get("is_final") for item in items) for items in events.values()):
            item = receive_stage(socket)
            assert item["type"] != "stage_error"
            events[item["req_id"]].append(item)
        for items in events.values():
            assert items[1]["type"] == "stage_asr" and items[1]["text"] == "Good morning. How are you?"
            assert items[2]["type"] == "stage_translate" and items[2]["trg_text"] == "早上好。"
            chunks = items[3:]
            assert [item["seq"] for item in chunks] == [0, 1, 2]
            assert all(item["type"] == "stage_tts_chunk" and item["sample_rate"] == 24000 and item["channels"] == 1 for item in chunks)
            assert len(base64.b64decode(chunks[0]["pcm_s16le_base64"])) == 8820
            assert b"".join(base64.b64decode(item["pcm_s16le_base64"]) for item in chunks) == BAILIAN_AUDIO
        assert [conn.pcm for conn in upstream.connections if conn.task == "asr"] == [PCM, PCM]
        for _, auth, body in upstream.calls:
            assert auth == "Bearer dashscope-test"
            assert body["model"] == "qwen-flash"
            assert body["enable_thinking"] is False
            terms = json.loads(body["messages"][0]["content"].splitlines()[-1])
            assert terms == [{"source": "Good", "target": "好", "avoid": "", "notes": ""}]
        # Verify switching translation_style to accurate routes to qwen-mt-flash
        client.put("/api/v1/cloud-config", headers=AUTH, json={"translation_style": "accurate"})
        upstream.calls.clear()
        socket.send_json({"type": "text_speak", "req_id": "acc", "channel": "speak", "text": "Good",
                          "src_lang": "en", "trg_lang": "zh", "tts_enabled": False})
        assert receive_stage(socket)["trg_text"] == "早上好。"
        assert upstream.calls[0][2]["model"] == "qwen-mt-flash"
        assert upstream.calls[0][2]["translation_options"] == {"source_lang": "English", "target_lang": "Chinese",
                                                              "terms": [{"source": "Good", "target": "好"}]}


def test_cloud_stream_cancel_closes_upstream(cloud):
    app, upstream, _ = cloud
    with TestClient(app) as client, client.websocket_connect(WS) as socket:
        socket.send_json({"type": "asr_stream_start", "req_id": "cancel", "channel": "speak", "src_lang": "en", "trg_lang": "zh"})
        socket.send_json({"type": "asr_stream_chunk", "req_id": "cancel", "audio_b64": base64.b64encode(PCM).decode()})
        assert receive_stage(socket)["type"] == "stage_asr_partial"
        socket.send_json({"type": "asr_stream_cancel", "req_id": "cancel", "channel": "speak"})
        assert upstream.connections[0].closed.wait(2)
        assert [message["header"]["action"] for message in upstream.connections[0].sent] == ["run-task"]


def test_legacy_cloud_wav_and_opt_in_streaming(cloud):
    app, _, _ = cloud
    with TestClient(app) as client, client.websocket_connect(WS) as socket:
        socket.send_json(speech())
        assert [receive_stage(socket)["type"] for _ in range(2)] == ["stage_asr", "stage_translate"]
        result = receive_stage(socket)
        assert result["type"] == "stage_tts"
        assert read_pcm_wav(base64.b64decode(result["audio_b64"])) == (BAILIAN_AUDIO, 24000)
        socket.send_json(text_request())
        assert receive_stage(socket)["type"] == "stage_tts"
        socket.send_json(text_request(req_id="stream-say", stream_tts=True))
        assert receive_stage(socket)["type"] == "stage_tts_chunk"


def test_clone_both_providers_and_test_tts(cloud):
    app, upstream, file = cloud
    reference = base64.b64encode(pcm_to_wav(b"\x02\x00" * 80000, 8000)).decode()
    with TestClient(app) as client:
        endpoint = "/api/v1/voices/clone"
        request = {"name": "An Example!", "audio_b64": reference, "owner": "her", "language_hint": "zh"}
        assert client.post(endpoint, json=request).status_code == 401
        bailian = client.post(endpoint, json=request, headers=AUTH).json()["voice"]
        minimax = client.post(endpoint, json={**request, "provider": "minimax"}, headers=AUTH).json()["voice"]
        assert bailian["id"] == "my-bailian-voice" and minimax["id"].startswith("vb_")
        assert ConfigStore(file).value.cloned_voices == [bailian, minimax]
        assert upstream.calls[0][:2] == ("https://dashscope.aliyuncs.com/api/v1/services/audio/tts/customization", "Bearer dashscope-test")
        enroll = upstream.calls[0][2]
        assert enroll["input"]["prefix"] == "AnExample" and enroll["input"]["language_hints"] == ["zh"]
        assert enroll["input"]["target_model"] == "qwen-audio-3.1-tts-flash"
        assert enroll["parameters"]["enable_preprocess"] is True
        assert read_pcm_wav(base64.b64decode(enroll["input"]["audio"].split(",", 1)[1]))[1] == 24000
        assert upstream.calls[1][2]["purpose"] == b"voice_clone"
        assert read_pcm_wav(upstream.calls[1][2]["file"])[1] == 24000
        assert upstream.calls[2][2] == {"file_id": 42, "voice_id": minimax["id"], "model": "speech-2.8-turbo",
                                        "need_noise_reduction": True}
        voices = client.get("/api/v1/voices", headers=AUTH).json()
        assert voices["minimax_note"] and voices["voices"][:2] == [minimax, bailian]
        assert voices["voices"][2]["id"] == "longanhuan_v3.1"
        for voice, pcm, rate in ((bailian, BAILIAN_AUDIO, 24000), (minimax, MINIMAX_AUDIO, 24000)):
            response = client.post("/api/v1/tts/test", headers=AUTH, json={"voice": voice["id"], "text": "Hello"})
            assert read_pcm_wav(response.content) == (pcm, rate)
        assert upstream.connections[-2].sent[0]["payload"]["model"] == "qwen-audio-3.1-tts-flash"
        assert upstream.connections[-1].sent[0]["audio_setting"] == {"format": "pcm", "sample_rate": 24000, "channel": 1}
        assert [message["event"] for message in upstream.connections[-1].sent] == ["task_start", "task_continue", "task_finish"]
        assert client.delete("/api/v1/voices/" + bailian["id"], headers=AUTH).status_code == 200
        assert ConfigStore(file).value.cloned_voices == [minimax]
        assert client.delete("/api/v1/voices/longanhuan_v3.1", headers=AUTH).status_code == 404


@pytest.mark.parametrize("seconds", [2, 61])
def test_reference_audio_duration_rejected(seconds):
    sample = pcm_to_wav(bytes(2 * 8000 * seconds), 8000)
    with pytest.raises(EngineError) as exc:
        asyncio.run(normalize_audio(sample, "wav", 22050, 3, 60))
    assert exc.value.status == 422


def test_normalize_m4a_with_index_after_media(tmp_path):
    path = tmp_path / "capture.m4a"
    subprocess.run(
        [str(FFMPEG), "-loglevel", "error", "-f", "lavfi", "-i", "sine=frequency=440:duration=4",
         "-c:a", "aac", str(path)], check=True, capture_output=True,
    )
    recording = path.read_bytes()
    assert recording.index(b"mdat") < recording.index(b"moov")
    wav = asyncio.run(normalize_audio(recording, "m4a", 22050, 3, 60))
    pcm, rate = read_pcm_wav(wav)
    assert rate == 22050 and abs(len(pcm) / (rate * 2) - 4) < 0.1


def test_supervisor_switch_stops_only_owned_local_engines(monkeypatch):
    async def scenario():
        checked = []
        stop = []
        async with httpx.AsyncClient() as http:
            manager = EngineManager(http, ServerConfig(), lambda: None)

            async def watch(name):
                checked.append(name)
                await asyncio.Future()

            async def stop_owned(name):
                stop.append(name)
                manager.processes.pop(name)

            monkeypatch.setattr(manager, "_watch", watch)
            monkeypatch.setattr(manager, "_stop", stop_owned)
            manager.start()
            assert not manager.watchers
            await manager.configure(ServerConfig(engine_mode="local_offline"))
            await asyncio.sleep(0)
            assert set(checked) == set(manager.specs)
            manager.processes["tts_kokoro"] = object()
            await manager.configure(ServerConfig(dashscope_api_key="configured"))
            assert not manager.watchers and stop == ["tts_kokoro"]
            assert manager.snapshot()["cloud_asr"]["status"] == "ready"
            assert all(manager.snapshot()[name]["status"] == "disabled" for name in manager.specs)
            with pytest.raises(EngineError, match="disabled"):
                await manager.restart("hy_mt")

    asyncio.run(scenario())
