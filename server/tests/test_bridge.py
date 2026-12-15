import base64
import io
import json
import logging
import wave
from email import policy
from email.parser import BytesParser
from urllib.parse import urlsplit

import httpx
import pytest
from fastapi.testclient import TestClient
from starlette.websockets import WebSocketDisconnect

from config import ConfigStore
from main import create_app
from pipeline import is_hallucination
from serve import RedactQueryToken

AUTH = {"Authorization": "Bearer integration-token"}
WS = "/ws/bridge?token=integration-token&client_id=unit&client_name=VoiceBridge%20test"


def wav_bytes():
    file = io.BytesIO()
    with wave.open(file, "wb") as wav:
        wav.setparams((1, 2, 16000, 0, "NONE", "not compressed"))
        wav.writeframes(b"\x00\x00" * 160)
    return file.getvalue()


WAV = wav_bytes()


def speech(**updates):
    return {
        "type": "speech_segment", "req_id": "r1", "channel": "listen",
        "mode": "fixed", "src_lang": "en", "trg_lang": "zh", "auto_pair": ["zh", "en"],
        "asr_model": "auto", "translate_enabled": True, "tts_enabled": True,
        "tts_voice": "af_alloy", "tts_voice_alt": "zf_xiaoxiao", "tts_speed": 1.1,
        "sample_rate": 16000, "audio_format": "wav_base64", "audio_b64": base64.b64encode(WAV).decode(),
        **updates,
    }


def receive_stage(socket):
    while True:
        event = socket.receive_json()
        if event["type"] != "server_status":
            return event


def unpack(code):
    tail = code.removeprefix("vb1://")
    return json.loads(base64.urlsafe_b64decode(tail + "=" * (-len(tail) % 4)))


def parse_upload(request):
    envelope = BytesParser(policy=policy.default).parsebytes(
        f"Content-Type: {request.headers['content-type']}\r\n\r\n".encode() + request.content
    )
    return {
        part.get_param("name", header="content-disposition"): part.get_payload(decode=True)
        for part in envelope.iter_parts()
    }


@pytest.fixture
def bridge(tmp_path, monkeypatch):
    path = tmp_path / "config.json"
    path.write_text(json.dumps({"auth_token": "integration-token", "engine_mode": "local_offline",
                                "wingman_db_path": str(tmp_path / "absent.db")}), encoding="utf-8")
    monkeypatch.setattr("main.find_lan_ips", lambda: ["192.168.7.12", "10.0.0.5"])

    class Upstream:
        transcript = "Hello there."
        calls = []
        speeds = []

        def __call__(self, request):
            path = request.url.path
            if path == "/v1/audio/transcriptions":
                payload = parse_upload(request)
                assert payload["file"] == WAV
                assert payload["stream"] == b"false"
                self.calls.append((request.url.port, payload))
                return httpx.Response(200, json={"text": self.transcript})
            payload = json.loads(request.content)
            self.calls.append((request.url.port, payload))
            if path == "/v1/chat/completions":
                return httpx.Response(200, json={
                    "choices": [{"message": {"content": ' <think>ignore</think>“译文” '}}]
                })
            assert path == "/v1/audio/speech"
            return httpx.Response(200, headers={"content-type": "audio/wav"}, content=WAV)

    fake = Upstream()

    def adjust(wav, speed):
        fake.speeds.append(speed)
        return wav

    monkeypatch.setattr("pipeline.adjust_speech_speed", adjust)
    app = create_app(path, supervise=False, transport=httpx.MockTransport(fake))
    return app, path, fake


def test_auth_connect_info_and_rotation(bridge):
    app, path, _ = bridge
    with TestClient(app, client=("192.168.7.8", 40111)) as client:
        assert client.get("/api/v1/ping").json() == {"ok": True, "service": "voice-bridge"}
        for endpoint in ("health", "voices", "connect-info"):
            assert client.get(f"/api/v1/{endpoint}").status_code == 401
        assert client.put("/api/v1/config", json={"regenerate_token": True}).status_code == 401
        assert client.post("/api/v1/tts/test", json={"text": "test", "voice": "af_alloy"}).status_code == 401
        assert client.post("/api/v1/engines/restart", json={"engine": "all"}).status_code == 401
        assert client.get("/api/v1/health?token=integration-token").json()["server_version"] == "1.0.0"
        assert client.get("/api/v1/health", headers={"Authorization": "Bearer wrong"}).status_code == 401
        info = client.get("/api/v1/connect-info", headers=AUTH)
        assert info.headers["cache-control"] == "no-store"
        lan = unpack(info.json()["share_code"])
        assert lan == {"ws": "ws://192.168.7.12:18100/ws/bridge", "token": "integration-token", "name": "VoiceBridge"}
        with pytest.raises(WebSocketDisconnect):
            with client.websocket_connect("/ws/bridge?token=wrong"):
                pass
        with client.websocket_connect(WS) as socket:
            assert socket.receive_json()["connected_clients"] == 1
            update = client.put("/api/v1/config", headers=AUTH, json={
                "public_ws": "wss://bridge.example.org", "regenerate_token": True,
            })
            assert update.status_code == 200
            assert update.headers["cache-control"] == "no-store"
            with pytest.raises(WebSocketDisconnect) as exc:
                socket.receive_json()
            assert exc.value.code == 1008
        data = update.json()
        assert data["share_code"] == data["public_share_code"]
        assert unpack(data["share_code"])["ws"] == "wss://bridge.example.org/ws/bridge"
        assert urlsplit(unpack(data["lan_share_code"])["ws"]).hostname == "192.168.7.12"
        assert data["token"] != "integration-token"
        assert ConfigStore(path).matches(data["token"])
        assert client.get("/api/v1/health", headers=AUTH).status_code == 401
        new_auth = {"Authorization": f"Bearer {data['token']}"}
        assert client.get("/api/v1/health", headers=new_auth).status_code == 200
        assert client.put("/api/v1/config", headers=new_auth, json={"public_ws": "https://abc"}).status_code == 422


def test_local_connect_info_and_voice_test(bridge):
    app, _, fake = bridge
    with TestClient(app, base_url="http://127.0.0.1", client=("127.0.0.1", 40111)) as client:
        assert client.get("/api/v1/connect-info").status_code == 200
        assert client.get("/api/v1/connect-info", headers={"Host": "public.example"}).status_code == 401
        assert client.get("/api/v1/connect-info", headers={"X-Forwarded-For": "192.168.7.8"}).status_code == 401
        voices = client.get("/api/v1/voices", headers=AUTH).json()["voices"]
        assert {"af_alloy", "zf_xiaoxiao", "zm_yunxi", "zf_xiaoyi"} <= {v["id"] for v in voices}
        result = client.post("/api/v1/tts/test", headers=AUTH, json={
            "text": "hello", "voice": "af_alloy", "speed": 1.2,
        })
        assert (result.status_code, result.headers["content-type"], result.content) == (200, "audio/wav", WAV)
        assert fake.calls == [(18103, {
            "model": "kokoro-tts", "input": "hello", "voice": "af_alloy", "speed": 1.0, "response_format": "wav",
        })]
        assert fake.speeds == [1.2]


def test_websocket_log_redacts_auth_token():
    record = logging.LogRecord(
        "uvicorn.error", logging.INFO, "protocol.py", 20,
        'WebSocket %s [accepted]', ("/ws/bridge?token=secret&client_id=tester",), None,
    )
    assert RedactQueryToken().filter(record)
    assert record.getMessage() == "WebSocket /ws/bridge?token=[redacted]&client_id=tester [accepted]"


@pytest.mark.parametrize(("request_fields", "asr_port", "language", "transcript", "detected", "target", "voice"), [
    ({}, 18102, b"en", "Good morning.", "en", "zh", "af_alloy"),
    ({"src_lang": "en", "asr_model": "qwen3"}, 18101, b"en", "Good morning.", "en", "zh", "af_alloy"),
    ({"src_lang": "zh", "trg_lang": "en", "asr_model": "moonshine"}, 18101, b"zh", "早上好。", "zh", "en", "af_alloy"),
    ({"mode": "auto_bi", "asr_model": "moonshine"}, 18101, None, "现在能听到我说话吗？", "zh", "en", "af_alloy"),
    ({"mode": "auto_bi"}, 18101, None, "Voice Bridge (你好)", "en", "zh", "zf_xiaoxiao"),
    ({"mode": "auto_bi", "auto_pair": ["en", "zh"]}, 18101, None, "现在能听到我说话吗？", "zh", "en", "zf_xiaoxiao"),
])
def test_full_ws_stages(bridge, request_fields, asr_port, language, transcript, detected, target, voice):
    app, _, fake = bridge
    fake.transcript = transcript
    with TestClient(app) as client, client.websocket_connect(WS) as socket:
        initial = socket.receive_json()
        assert initial["type"] == "server_status"
        assert initial["connected_clients"] == 1
        socket.send_json({"type": "ping", "ts": 100})
        pong = receive_stage(socket)
        assert pong["type"] == "pong" and pong["ts"] == 100 and pong["server_ts"] > 100
        socket.send_json(speech(**request_fields))
        asr, translation, tts = (receive_stage(socket) for _ in range(3))
        assert [asr["type"], translation["type"], tts["type"]] == ["stage_asr", "stage_translate", "stage_tts"]
        assert all(event["req_id"] == "r1" and event["channel"] == "listen" for event in (asr, translation, tts))
        assert all(event["elapsed_ms"] >= 0 for event in (asr, translation, tts))
        assert asr["detected_lang"] == translation["src_lang"] == detected
        assert asr["text"] == translation["src_text"] == transcript
        assert translation["trg_lang"] == target and translation["trg_text"] == "译文"
        assert tts["voice"] == voice and base64.b64decode(tts["audio_b64"]) == WAV
        assert [port for port, _ in fake.calls] == [asr_port, 18089, 18103]
        assert fake.calls[0][1].get("language") == language
        assert fake.calls[0][1]["model"] == asr["asr_engine"].encode()
        assert fake.calls[2][1]["input"] == "译文"
        assert fake.speeds == [1.1]


@pytest.mark.parametrize(("text", "filtered"), [
    ("", True), ("！？…", True), ("嗯……", True), ("谢谢收看！", True),
    ("Um.", True), ("Thank you.", False), ("好。", False), ("I.", False),
    ("[Music]", True), ("Music", False), ("[BLANK_AUDIO]", True),
])
def test_hallucinations(text, filtered):
    assert is_hallucination(text) == filtered


def test_skip_error_and_text_speak(bridge):
    app, _, fake = bridge
    fake.transcript = "谢谢观看。"
    with TestClient(app) as client, client.websocket_connect(WS) as socket:
        socket.receive_json()
        socket.send_json(speech())
        assert receive_stage(socket) == {
            "type": "stage_skipped", "req_id": "r1", "channel": "listen", "reason": "empty_or_hallucination",
        }
        assert len(fake.calls) == 1
        socket.send_json(speech(audio_b64="not a wav"))
        error = receive_stage(socket)
        assert error["type"] == "stage_error" and error["stage"] == "asr" and not error["recoverable"]
        socket.send_json({
            "type": "text_speak", "req_id": "r2", "channel": "speak", "text": "好。",
            "src_lang": "zh", "trg_lang": "en", "translate_enabled": False,
        })
        assert receive_stage(socket)["type"] == "stage_tts"
        assert fake.calls[-1][1]["input"] == "好。"


def test_local_text_speak_can_opt_into_pcm(bridge):
    app, _, _ = bridge
    with TestClient(app) as client, client.websocket_connect(WS) as socket:
        socket.receive_json()
        socket.send_json({
            "type": "text_speak", "req_id": "r1", "channel": "speak", "text": "hello",
            "src_lang": "en", "trg_lang": "en", "translate_enabled": False, "stream_tts": True,
        })
        chunk, final = receive_stage(socket), receive_stage(socket)
        assert chunk["type"] == final["type"] == "stage_tts_chunk"
        assert (chunk["sample_rate"], chunk["channels"], chunk["seq"], chunk["is_final"]) == (16000, 1, 0, False)
        assert base64.b64decode(chunk["pcm_s16le_base64"]) == bytes(320)
        assert final["is_final"] and final["seq"] == 1
