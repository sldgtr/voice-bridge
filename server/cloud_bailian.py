import asyncio
import base64
import json
import re
from collections.abc import Awaitable, Callable
from uuid import uuid4

import httpx

from cloud_audio import AudioChunk, audio_socket, bearer, next_frame, normalize_audio, pcm_to_wav, post_json, read_pcm_wav
from config import ServerConfig
from engines import EngineError
from memory_store import glossary_instructions, merge_terms

ASR_MODEL = "fun-asr-realtime-2026-02-28"
ASR_RATE = 16000
TTS_RATE = 24000
COSY_RATE = 22050
PRESET_MODEL = "qwen-audio-3.1-tts-flash"
COSY_PRESET_MODEL = "cosyvoice-v3-flash"
COSY_CLONE_MODEL = "cosyvoice-v3.5-flash"
CLONE_MODEL = "qwen-audio-3.1-tts-flash"
DEFAULT_VOICE = "longanhuan_v3.1"
PRESET_VOICES = {
    DEFAULT_VOICE: "安欢 3.1 (ZH/EN 女)",
    "xunanchuan_v3.1": "南川 3.1 (ZH/EN 男)",
    "longanlingxin_v3.1": "灵心 3.1 (ZH/EN 女)",
    "longanfengyue_v3.1": "风月 3.1 (ZH/EN 女)",
}
MT_LANGUAGES = {
    "zh": "Chinese", "zh-Hant": "Traditional Chinese", "en": "English", "ja": "Japanese",
    "ko": "Korean", "fr": "French", "de": "German", "es": "Spanish", "ru": "Russian",
    "pt": "Portuguese", "it": "Italian", "auto": "auto",
}
CASUAL_TTS_INSTRUCTION = "Use a relaxed, natural everyday conversational tone with natural pacing."


def bailian_endpoints(config: ServerConfig) -> tuple[str, str]:
    if config.dashscope_workspace:
        host = f"{config.dashscope_workspace}.{config.dashscope_region}.maas.aliyuncs.com"
    else:
        host = "dashscope.aliyuncs.com" if config.dashscope_region == "cn-beijing" else "dashscope-intl.aliyuncs.com"
    return f"https://{host}", f"wss://{host}/api-ws/v1/inference"


async def send_task(ws, task_id: str, action: str, payload: dict) -> None:
    await ws.send(json.dumps({
        "header": {"action": action, "task_id": task_id, "streaming": "duplex"},
        "payload": payload,
    }))


def task_event(frame: dict, task_id: str, *, allow_empty_audio: bool = False) -> str | None:
    header = frame.get("header", {})
    if not isinstance(header, dict):
        raise EngineError("DashScope returned an invalid event header")
    if header.get("task_id", task_id) != task_id:
        return None
    event = header.get("event")
    if event == "task-failed":
        code = header.get("error_code", "unknown error")
        if allow_empty_audio and code == "EmptyAudio":
            return "task-finished"
        raise EngineError(f"DashScope task failed ({code})")
    return event


async def wait_for_start(ws, task_id: str) -> None:
    async with asyncio.timeout(10):
        while True:
            frame = await next_frame(ws)
            if isinstance(frame, dict) and task_event(frame, task_id) == "task-started":
                return


def join_sentences(sentences: list[str]) -> str:
    combined = ""
    for sentence in sentences:
        if combined and (combined[-1].isascii() or sentence[0].isascii()):
            combined += " "
        combined += sentence
    return combined


class FunAsrRealtimeSession:
    def __init__(
        self, config: ServerConfig, on_partial: Callable[[str], Awaitable[None]] | None = None,
    ):
        self.config = config
        self.on_partial = on_partial
        self.task_id = uuid4().hex
        self.frames: asyncio.Queue[bytes | None] = asyncio.Queue()
        self.task: asyncio.Task[str] | None = None
        self.ended = False
        self.ended_at: float | None = None

    async def __aenter__(self):
        self.task = asyncio.create_task(self._run())
        return self

    async def __aexit__(self, *_):
        if self.task is not None:
            self.task.cancel()
            await asyncio.gather(self.task, return_exceptions=True)

    async def send_pcm(self, pcm: bytes) -> None:
        if self.ended:
            raise EngineError("ASR stream has already ended", 409)
        if not pcm or len(pcm) % 2:
            raise EngineError("Expected a non-empty PCM16 frame", 422)
        self.frames.put_nowait(pcm)

    def end_input(self) -> None:
        if not self.ended:
            self.ended = True
            from time import monotonic
            self.ended_at = monotonic()
            self.frames.put_nowait(None)

    async def wait(self) -> str:
        if self.task is None:
            raise RuntimeError("Enter the ASR session before waiting for a transcript")
        return await self.task

    async def finish(self) -> str:
        self.end_input()
        return await self.wait()

    async def _run(self) -> str:
        _, url = bailian_endpoints(self.config)
        async with audio_socket(url, self.config.dashscope_api_key, "DashScope ASR") as ws:
            await send_task(ws, self.task_id, "run-task", {
                "task_group": "audio", "task": "asr", "function": "recognition", "model": ASR_MODEL,
                "parameters": {"format": "pcm", "sample_rate": ASR_RATE}, "input": {},
            })
            await wait_for_start(ws, self.task_id)
            writer = asyncio.create_task(self._write(ws))
            reader = asyncio.create_task(self._read(ws))
            try:
                _, transcript = await asyncio.gather(writer, reader)
                return transcript
            finally:
                writer.cancel()
                reader.cancel()
                await asyncio.gather(writer, reader, return_exceptions=True)

    async def _write(self, ws) -> None:
        while (pcm := await self.frames.get()) is not None:
            for offset in range(0, len(pcm), 3200):
                await ws.send(pcm[offset:offset + 3200])
                await asyncio.sleep(0)
        await send_task(ws, self.task_id, "finish-task", {"input": {}})

    async def _read(self, ws) -> str:
        finalized: list[str] = []
        while True:
            frame = await next_frame(ws)
            if isinstance(frame, bytes):
                continue
            event = task_event(frame, self.task_id, allow_empty_audio=True)
            if event == "task-finished":
                if not self.ended:
                    raise EngineError("DashScope ASR closed the task before end of audio")
                return join_sentences(finalized)
            if event != "result-generated":
                continue
            try:
                sentence = frame["payload"]["output"]["sentence"]
                text = sentence["text"].strip()
            except (KeyError, TypeError, AttributeError):
                continue
            if text and not sentence.get("heartbeat"):
                if sentence.get("sentence_end") is True:
                    finalized.append(text)
                elif self.on_partial is not None:
                    await self.on_partial(join_sentences([*finalized, text]))


async def transcribe_wav(config: ServerConfig, wav_bytes: bytes) -> str:
    pcm, _ = read_pcm_wav(wav_bytes, ASR_RATE)
    if not pcm:
        return ""
    async with FunAsrRealtimeSession(config) as session:
        await session.send_pcm(pcm)
        return await session.finish()


async def translate_qwen_mt(
    http: httpx.AsyncClient, config: ServerConfig, text: str, source_lang: str, target_lang: str,
    terms: list[dict[str, str]] | None = None,
) -> str:
    base, _ = bailian_endpoints(config)
    options = {"source_lang": MT_LANGUAGES.get(source_lang, source_lang),
               "target_lang": MT_LANGUAGES.get(target_lang, target_lang)}
    terms = merge_terms(config.translation_terms) if terms is None else terms
    if terms:
        options["terms"] = [{"source": term["source"], "target": term["target"]} for term in terms]
    data = await post_json(http, f"{base}/compatible-mode/v1/chat/completions", config.dashscope_api_key,
                           "DashScope MT", timeout=15, json={
                               "model": "qwen-mt-flash", "messages": [{"role": "user", "content": text}],
                               "translation_options": options,
                           })
    try:
        translated = data["choices"][0]["message"]["content"].strip()
        if translated:
            return translated
    except (AttributeError, IndexError, KeyError, TypeError):
        pass
    raise EngineError("DashScope MT returned an empty or invalid translation")


async def translate_colloquial(
    http: httpx.AsyncClient, config: ServerConfig, text: str, source_lang: str, target_lang: str,
    terms: list[dict[str, str]] | None = None,
) -> str:
    base, _ = bailian_endpoints(config)
    target = MT_LANGUAGES.get(target_lang, target_lang)
    terms_note = glossary_instructions(merge_terms(config.translation_terms) if terms is None else terms)
    system_prompt = (
        f"You are a real-time casual voice translator for close friends/partners. "
        f"Translate the user's utterance from {MT_LANGUAGES.get(source_lang, source_lang)} into natural, "
        f"everyday spoken {target}. Use natural spoken phrasing and contractions (like I'm, it's, don't); "
        f"avoid stiff formal connectors like Moreover, Furthermore, In fact, or Therefore. "
        "Preserve the speaker's emotion and brevity. Output ONLY the translation." + terms_note
    )
    data = await post_json(http, f"{base}/compatible-mode/v1/chat/completions", config.dashscope_api_key,
                           "DashScope MT", timeout=15, json={
                               "model": "qwen-flash",
                               "enable_thinking": False,
                               "temperature": 0.25,
                               "max_tokens": 192,
                               "messages": [
                                   {"role": "system", "content": system_prompt},
                                   {"role": "user", "content": text},
                               ],
                           })
    try:
        translated = data["choices"][0]["message"]["content"].strip()
        if translated:
            return translated
    except (AttributeError, IndexError, KeyError, TypeError):
        pass
    raise EngineError("DashScope casual MT returned an empty or invalid translation")


async def translate_cloud(
    http: httpx.AsyncClient, config: ServerConfig, text: str, source_lang: str, target_lang: str,
    terms: list[dict[str, str]] | None = None,
) -> str:
    if config.translation_style == "accurate":
        return await translate_qwen_mt(http, config, text, source_lang, target_lang, terms)
    return await translate_colloquial(http, config, text, source_lang, target_lang, terms)


async def enroll_bailian_voice(
    http: httpx.AsyncClient, config: ServerConfig, audio_bytes: bytes, audio_format: str,
    name: str, owner: str, language_hint: str,
) -> str:
    bearer(config.dashscope_api_key, "DashScope voice enrollment")
    audio = await normalize_audio(audio_bytes, audio_format, TTS_RATE, 3, 60)
    prefix = re.sub(r"[^a-zA-Z0-9]", "", name)[:10] or owner
    input_data = {
        "action": "create_voice", "target_model": CLONE_MODEL, "prefix": prefix,
        "audio": f"data:audio/wav;base64,{base64.b64encode(audio).decode('ascii')}",
    }
    if language_hint:
        input_data["language_hints"] = [language_hint]
    base, _ = bailian_endpoints(config)
    data = await post_json(http, f"{base}/api/v1/services/audio/tts/customization", config.dashscope_api_key,
                           "DashScope voice enrollment", timeout=60, json={
                               "model": "voice-enrollment", "input": input_data,
                               "parameters": {"enable_preprocess": True},
                           })
    output = data.get("output")
    voice_id = output.get("voice_id") if isinstance(output, dict) else None
    if not isinstance(voice_id, str) or not voice_id:
        raise EngineError("DashScope voice enrollment returned no voice ID")
    return voice_id


def bailian_tts_model(config: ServerConfig, voice_id: str) -> str:
    for voice in config.cloned_voices:
        if voice.get("id") == voice_id and voice.get("provider") == "bailian" and voice.get("model"):
            return voice["model"]
    if voice_id.startswith("qwen-audio-3.1") or voice_id.endswith("_v3.1"):
        return CLONE_MODEL
    if voice_id.startswith("cosyvoice-v3.5"):
        return COSY_CLONE_MODEL
    return COSY_PRESET_MODEL


def bailian_sample_rate(config: ServerConfig, voice_id: str) -> int:
    return TTS_RATE if bailian_tts_model(config, voice_id) == CLONE_MODEL else COSY_RATE


async def synthesize_bailian_stream(
    config: ServerConfig, text: str, voice_id: str, speed: float, on_chunk: AudioChunk,
) -> None:
    _, url = bailian_endpoints(config)
    task_id = uuid4().hex
    model = bailian_tts_model(config, voice_id)
    sample_rate = TTS_RATE if model == CLONE_MODEL else COSY_RATE
    parameters = {
        "text_type": "PlainText", "voice": voice_id, "format": "pcm",
        "sample_rate": sample_rate, "volume": 50, "rate": round(speed, 2), "pitch": 1.0,
    }
    if model == CLONE_MODEL:
        parameters["instruction"] = CASUAL_TTS_INSTRUCTION
    async with audio_socket(url, config.dashscope_api_key, "DashScope TTS") as ws:
        await send_task(ws, task_id, "run-task", {
            "task_group": "audio", "task": "tts", "function": "SpeechSynthesizer",
            "model": model, "input": {}, "parameters": parameters,
        })
        await wait_for_start(ws, task_id)
        await send_task(ws, task_id, "continue-task", {"input": {"text": text}})
        await send_task(ws, task_id, "finish-task", {"input": {}})
        buffered = bytearray()
        received = False
        while True:
            frame = await next_frame(ws)
            if isinstance(frame, bytes):
                buffered.extend(frame)
                if len(buffered) >= 8820:
                    count = len(buffered) & ~1
                    await on_chunk(bytes(buffered[:count]))
                    del buffered[:count]
                    received = True
            elif task_event(frame, task_id) == "task-finished":
                if len(buffered) % 2 or (not buffered and not received):
                    raise EngineError("DashScope TTS returned invalid PCM16 audio")
                if buffered:
                    await on_chunk(bytes(buffered))
                return


async def synthesize_bailian_wav(config: ServerConfig, text: str, voice_id: str, speed: float) -> bytes:
    pcm = bytearray()

    async def collect(chunk: bytes) -> None:
        pcm.extend(chunk)

    await synthesize_bailian_stream(config, text, voice_id, speed, collect)
    return pcm_to_wav(pcm, bailian_sample_rate(config, voice_id))
