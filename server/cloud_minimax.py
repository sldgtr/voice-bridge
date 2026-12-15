import asyncio
import json
from uuid import uuid4

import httpx
from websockets.exceptions import ConnectionClosedOK

from cloud_audio import AudioChunk, audio_socket, bearer, next_frame, normalize_audio, pcm_to_wav, post_json
from config import ServerConfig
from engines import EngineError

MODEL = "speech-2.8-turbo"
TTS_RATE = 24000
DEFAULT_VOICE = "English_expressive_narrator"


def minimax_endpoints(config: ServerConfig) -> tuple[str, str]:
    host = "api-bj.minimaxi.com" if config.minimax_region == "cn" else "api.minimax.io"
    return f"https://{host}", f"wss://{host}/ws/v1/t2a_v2"


def check_status(data: dict, operation: str) -> None:
    response = data.get("base_resp", {})
    code = response.get("status_code", 0) if isinstance(response, dict) else "invalid response"
    if code != 0 or data.get("event") == "task_failed":
        raise EngineError(f"MiniMax {operation} failed ({code})", 429 if code == 1002 else 502)


async def enroll_minimax_voice(
    http: httpx.AsyncClient, config: ServerConfig, audio_bytes: bytes, audio_format: str,
    name: str, owner: str,
) -> str:
    bearer(config.minimax_api_key, "MiniMax voice enrollment")
    wav = await normalize_audio(audio_bytes, audio_format, TTS_RATE, 10, 300)
    base, _ = minimax_endpoints(config)
    upload = await post_json(http, f"{base}/v1/files/upload", config.minimax_api_key, "MiniMax file upload",
                             timeout=60, data={"purpose": "voice_clone"},
                             files={"file": ("reference.wav", wav, "audio/wav")})
    check_status(upload, "file upload")
    file = upload.get("file")
    file_id = file.get("file_id") if isinstance(file, dict) else upload.get("file_id")
    if not file_id:
        raise EngineError("MiniMax file upload returned no file ID")
    voice_id = f"vb_{uuid4().hex}"
    clone = await post_json(http, f"{base}/v1/voice_clone", config.minimax_api_key, "MiniMax voice enrollment",
                            timeout=60, json={"file_id": file_id, "voice_id": voice_id, "model": MODEL,
                                              "need_noise_reduction": True})
    check_status(clone, "voice enrollment")
    return voice_id


async def wait_for_event(ws, expected: str) -> None:
    async with asyncio.timeout(10):
        while True:
            frame = await next_frame(ws)
            if isinstance(frame, dict):
                check_status(frame, "TTS")
                if frame.get("event") == expected:
                    return


async def synthesize_minimax_stream(
    config: ServerConfig, text: str, voice_id: str, speed: float, on_chunk: AudioChunk,
) -> None:
    _, url = minimax_endpoints(config)
    async with audio_socket(url, config.minimax_api_key, "MiniMax TTS") as ws:
        await wait_for_event(ws, "connected_success")
        await ws.send(json.dumps({
            "event": "task_start", "model": MODEL,
            "voice_setting": {"voice_id": voice_id, "speed": speed, "vol": 1.0, "pitch": 0},
            "audio_setting": {"format": "pcm", "sample_rate": TTS_RATE, "channel": 1},
        }))
        await wait_for_event(ws, "task_started")
        await ws.send(json.dumps({"event": "task_continue", "text": text}))
        await ws.send(json.dumps({"event": "task_finish"}))
        received = final = False
        try:
            while True:
                frame = await next_frame(ws)
                if not isinstance(frame, dict):
                    raise EngineError("MiniMax TTS returned an unexpected binary frame")
                check_status(frame, "TTS")
                data = frame.get("data")
                if isinstance(data, dict) and (audio := data.get("audio")):
                    try:
                        pcm = bytes.fromhex(audio)
                    except (TypeError, ValueError) as exc:
                        raise EngineError("MiniMax TTS returned invalid hex audio") from exc
                    if not pcm or len(pcm) % 2:
                        raise EngineError("MiniMax TTS returned invalid PCM16 audio")
                    await on_chunk(pcm)
                    received = True
                final |= frame.get("is_final") is True
                if frame.get("event") == "task_finished":
                    break
        except ConnectionClosedOK:
            if not final:
                raise
        if not received:
            raise EngineError("MiniMax TTS returned no audio")


async def synthesize_minimax_wav(config: ServerConfig, text: str, voice_id: str, speed: float) -> bytes:
    pcm = bytearray()

    async def collect(chunk: bytes) -> None:
        pcm.extend(chunk)

    await synthesize_minimax_stream(config, text, voice_id, speed, collect)
    return pcm_to_wav(pcm, TTS_RATE)
