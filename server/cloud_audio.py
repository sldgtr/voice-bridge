import asyncio
import io
import json
import os
import shutil
import subprocess
import wave
from collections.abc import Awaitable, Callable
from contextlib import ExitStack, asynccontextmanager
from pathlib import Path
from tempfile import TemporaryDirectory

import httpx
from websockets.asyncio.client import connect
from websockets.exceptions import WebSocketException

from engines import AUDIO_APP, EngineError

FFMPEG = Path(os.getenv("VOICEBRIDGE_FFMPEG") or shutil.which("ffmpeg")
              or AUDIO_APP / "toolchain" / "ffmpeg" / "bin" / "ffmpeg.exe")
AudioChunk = Callable[[bytes], Awaitable[None]]


def read_pcm_wav(wav_bytes: bytes, sample_rate: int | None = None) -> tuple[bytes, int]:
    try:
        with wave.open(io.BytesIO(wav_bytes), "rb") as wav:
            if wav.getnchannels() != 1 or wav.getsampwidth() != 2:
                raise EngineError("Expected mono PCM16 WAV", 422)
            rate, frames = wav.getframerate(), wav.getnframes()
            if sample_rate is not None and sample_rate != rate:
                raise EngineError(f"Expected {sample_rate} Hz WAV", 422)
            pcm = wav.readframes(frames)
            if len(pcm) != 2 * frames:
                raise EngineError("Truncated WAV", 422)
    except (ValueError, EOFError, wave.Error) as exc:
        raise EngineError("Invalid PCM16 WAV", 422) from exc
    return pcm, rate


def pcm_to_wav(pcm: bytes, sample_rate: int) -> bytes:
    output = io.BytesIO()
    with wave.open(output, "wb") as wav:
        wav.setparams((1, 2, sample_rate, 0, "NONE", "not compressed"))
        wav.writeframes(pcm)
    return output.getvalue()


def transcode_reference(audio: bytes, demuxer: str, rate: int, maximum: int) -> bytes:
    with ExitStack() as resources:
        inputs = ["-protocol_whitelist", "pipe", "-f", demuxer, "-i", "pipe:0"]
        if demuxer == "mov":
            # M4A recordings can store the index after the media and require seekable input.
            path = Path(resources.enter_context(TemporaryDirectory(prefix="voicebridge-"))) / "reference.m4a"
            path.write_bytes(audio)
            audio = None
            inputs = ["-protocol_whitelist", "file,pipe", "-f", "mov", "-enable_drefs", "0", "-i", str(path)]
        result = subprocess.run(
            [str(FFMPEG), "-hide_banner", "-loglevel", "error", *inputs, "-map", "0:a:0",
             "-ac", "1", "-ar", str(rate), "-t", str(maximum + 0.1), "-c:a", "pcm_s16le", "-f", "s16le", "pipe:1"],
            input=audio, capture_output=True, timeout=30,
            creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
        )
    if result.returncode:
        raise EngineError("Could not decode reference audio", 422)
    return result.stdout


async def normalize_audio(
    audio: bytes, audio_format: str, rate: int, minimum: int, maximum: int,
) -> bytes:
    fmt = audio_format.strip().lower().removeprefix("audio/").removeprefix(".").removesuffix("_base64")
    fmt = {"mpeg": "mp3", "mp4": "m4a", "x-wav": "wav", "wave": "wav"}.get(fmt, fmt)
    demuxer = {"wav": "wav", "mp3": "mp3", "m4a": "mov", "ogg": "ogg", "opus": "ogg",
               "flac": "flac", "webm": "matroska", "aac": "aac"}.get(fmt)
    if not demuxer:
        raise EngineError("Unsupported reference audio format", 422)
    try:
        pcm = await asyncio.to_thread(transcode_reference, audio, demuxer, rate, maximum)
    except OSError as exc:
        raise EngineError("FFmpeg could not start", 503) from exc
    except subprocess.TimeoutExpired as exc:
        raise EngineError("FFmpeg timed out decoding reference audio", 422) from exc
    if not minimum * rate * 2 <= len(pcm) <= maximum * rate * 2:
        raise EngineError(f"Reference audio must be {minimum} to {maximum} seconds", 422)
    return pcm_to_wav(pcm, rate)


def bearer(key: str, provider: str) -> dict[str, str]:
    if not key.strip():
        raise EngineError(f"{provider} API key is unconfigured", 503)
    return {"Authorization": f"Bearer {key}"}


async def post_json(http: httpx.AsyncClient, url: str, key: str, provider: str, **kwargs) -> dict:
    try:
        result = await http.post(url, headers=bearer(key, provider), **kwargs)
    except httpx.TimeoutException as exc:
        raise EngineError(f"{provider} HTTP request timed out", 504) from exc
    except httpx.RequestError as exc:
        raise EngineError(f"{provider} HTTP request failed") from exc
    if not result.is_success:
        status = result.status_code
        raise EngineError(f"{provider} returned HTTP {status}", 429 if status == 429 else 502)
    try:
        data = result.json()
        if isinstance(data, dict):
            return data
    except ValueError:
        pass
    raise EngineError(f"{provider} returned invalid JSON")


@asynccontextmanager
async def audio_socket(url: str, key: str, provider: str):
    try:
        async with connect(url, additional_headers=bearer(key, provider), open_timeout=10, close_timeout=2) as ws:
            yield ws
    except TimeoutError as exc:
        raise EngineError(f"{provider} WebSocket timed out", 504) from exc
    except (OSError, WebSocketException) as exc:
        raise EngineError(f"{provider} WebSocket failed: {type(exc).__name__}") from exc


async def next_frame(ws, timeout: float = 30) -> bytes | dict:
    frame = await asyncio.wait_for(ws.recv(), timeout)
    if isinstance(frame, bytes):
        return frame
    try:
        event = json.loads(frame)
        if isinstance(event, dict):
            return event
    except ValueError:
        pass
    raise EngineError("Cloud audio service returned an invalid WebSocket event")
