import asyncio
import base64
import binascii
import io
import logging
import re
import sqlite3
import subprocess
import unicodedata
import wave
from collections import deque
from collections.abc import Awaitable, Callable
from datetime import UTC, datetime
from time import monotonic

import cloud_bailian as bailian
import cloud_minimax as minimax
import copilot
from cloud_audio import FFMPEG, read_pcm_wav
from config import ServerConfig
from engines import EngineError, EngineManager
from memory_store import MemoryNotFound, MemoryStore, glossary_instructions, merge_terms
from messages import AsrStreamStart, SpeechSegment, TextSpeak

log = logging.getLogger(__name__)
Send = Callable[[dict], Awaitable[None]]
LANGUAGES = {
    "zh": "Simplified Chinese", "zh-Hant": "Traditional Chinese", "en": "English",
    "ja": "Japanese", "ko": "Korean", "fr": "French", "de": "German",
    "es": "Spanish", "ru": "Russian", "pt": "Portuguese", "it": "Italian",
}
SILENCE_HALLUCINATIONS = {
    "嗯", "啊", "呃", "额", "哦", "唔", "uh", "um", "hmm", "嗯嗯", "啊啊",
    "谢谢观看", "謝謝觀看", "谢谢收看", "謝謝收看", "感谢观看", "感謝觀看",
    "请订阅", "請訂閱", "thanksforwatching", "thankyouforwatching",
    "subtitlesbytheamaraorgcommunity", "amaraorg社区提供的字幕", "amaraorg社區提供的字幕",
    "silence", "nospeech", "音楽", "音乐", "音樂",
}
THINK = re.compile(r"<think>.*?</think>", re.IGNORECASE | re.DOTALL)
SILENCE_MARKER = re.compile(
    r"[\[(<]\s*(?:music|applause|silence|blank_audio|no speech)\s*[\])>]", re.IGNORECASE
)
QUOTES = {('"', '"'), ("'", "'"), ("“", "”"), ("‘", "’"), ("「", "」"), ("『", "』")}


def is_hallucination(text: str) -> bool:
    canonical = "".join(c for c in text.casefold() if c.isalnum())
    return not canonical or canonical in SILENCE_HALLUCINATIONS or bool(SILENCE_MARKER.fullmatch(text.strip()))


def detect_language(text: str, default: str) -> str:
    names = [unicodedata.name(char, "") for char in text if char.isalpha()]
    han = sum(name.startswith(("CJK UNIFIED IDEOGRAPH", "CJK COMPATIBILITY IDEOGRAPH")) for name in names)
    latin = sum(name.startswith("LATIN ") for name in names)
    if han == latin:
        return default
    return "zh" if han > latin else "en"


def translation_prompt(text: str, target: str, terms: list[dict[str, str]] | None = None) -> str:
    if target == "zh":
        instruction = "将以下文本翻译为简体中文，注意只需要输出翻译后的结果，不要额外解释："
    elif target == "zh-Hant":
        instruction = "將以下文本翻譯為繁體中文，注意只需要輸出翻譯後的結果，不要額外解釋："
    else:
        instruction = f"Translate the following segment into {LANGUAGES.get(target, target)}, without additional explanation."
    return f"{instruction}{glossary_instructions(terms or [])}\n\n{text}"


def clean_translation(text: str) -> str:
    text = THINK.sub("", text).strip()
    while len(text) >= 2 and (text[0], text[-1]) in QUOTES:
        text = text[1:-1].strip()
    return text


def read_segment(message: SpeechSegment) -> bytes:
    try:
        data = base64.b64decode(message.audio_b64, validate=True)
    except (ValueError, binascii.Error) as exc:
        raise EngineError("Invalid base64 PCM16 WAV", 422) from exc
    read_pcm_wav(data, message.sample_rate)
    return data


def elapsed_ms(start: float) -> int:
    return round((monotonic() - start) * 1000)


def adjust_speech_speed(wav: bytes, speed: float) -> bytes:
    # The bundled Kokoro server ignores speed; apply pitch-preserving tempo to its PCM.
    first = max(0.5, min(speed, 2))
    tempo = f"atempo={first:.8g}"
    if first != speed:
        tempo += f",atempo={speed / first:.8g}"
    try:
        with wave.open(io.BytesIO(wav), "rb") as source:
            rate, channels = source.getframerate(), source.getnchannels()
        result = subprocess.run(
            [str(FFMPEG), "-hide_banner", "-loglevel", "error", "-f", "wav", "-i", "pipe:0",
             "-af", tempo, "-f", "s16le", "pipe:1"],
            input=wav, capture_output=True, check=True, timeout=30,
            creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
        )
        if not result.stdout:
            raise EngineError("FFmpeg tempo filter returned no speech samples")
        output = io.BytesIO()
        with wave.open(output, "wb") as target:
            target.setnchannels(channels)
            target.setsampwidth(2)
            target.setframerate(rate)
            target.writeframes(result.stdout)
        return output.getvalue()
    except (OSError, subprocess.SubprocessError, EOFError, wave.Error) as exc:
        raise EngineError(f"Could not adjust Kokoro playback speed: {type(exc).__name__}") from exc


def resolve_voice(config: ServerConfig, voice: str) -> tuple[str, str]:
    if config.engine_mode == "local_offline":
        return "local", voice
    if config.tts_provider == "local":
        raise EngineError("Select local offline mode to use Kokoro", 409)
    for clone in config.cloned_voices:
        if clone.get("id") == voice and clone.get("provider") in {"bailian", "minimax"}:
            return clone["provider"], voice
    if voice in bailian.PRESET_VOICES or voice.startswith(("cosyvoice-v3.5", "qwen-audio-3.1")) or voice.endswith("_v3.1"):
        return "bailian", voice
    if re.match(r"^[abefhijpz][fm]_", voice):
        voice = minimax.DEFAULT_VOICE if config.tts_provider == "minimax" else (
            "xunanchuan_v3.1" if voice[1] == "m" else bailian.DEFAULT_VOICE
        )
    return config.tts_provider, voice


class CopilotConversation:
    def __init__(self) -> None:
        self.recent_turns: deque[dict] = deque(maxlen=10)
        self.tasks: set[asyncio.Task] = set()
        self.contact: int | None = None

    def history(self, config: ServerConfig) -> list[dict]:
        contact = config.copilot_contact_id
        if self.contact != contact or not config.copilot_enabled:
            self.recent_turns.clear()
            self.contact = contact
        return list(self.recent_turns)

    def start(self, work: Awaitable[None]) -> None:
        task = asyncio.create_task(work)
        self.tasks.add(task)
        task.add_done_callback(self.tasks.discard)


class Pipeline:
    def __init__(self, engines: EngineManager, memory: MemoryStore):
        self.engines = engines
        self.memory = memory

    def asr_engine(self, message: SpeechSegment) -> str:
        if (
            message.mode == "fixed" and message.src_lang == "en"
            and message.asr_model in {"auto", "moonshine"}
            and self.engines.ready("stt_moonshine")
        ):
            return "stt_moonshine"
        return "stt_qwen3"

    async def transcribe(self, audio: bytes, engine: str, language: str | None) -> str:
        fields = {"model": self.engines.specs[engine].model_id, "stream": "false"}
        if language is not None:
            fields["language"] = language
        response = await self.engines.infer(
            engine, "/v1/audio/transcriptions", data=fields,
            files={"file": ("segment.wav", audio, "audio/wav")},
        )
        try:
            text = response.json()["text"]
            if isinstance(text, str):
                return text.strip()
        except (ValueError, KeyError, TypeError):
            pass
        raise EngineError("ASR returned an invalid transcription")

    async def effective_terms(self, config: ServerConfig) -> list[dict[str, str]]:
        try:
            return await asyncio.to_thread(
                self.memory.effective_terms, config.copilot_contact_id, config.translation_terms,
            )
        except sqlite3.Error:
            log.warning("Could not load the VoiceBridge glossary")
            return merge_terms(config.translation_terms)

    async def translate(self, text: str, target: str, terms: list[dict[str, str]] | None = None) -> str:
        if terms is None:
            terms = await self.effective_terms(self.engines.config)
        response = await self.engines.infer(
            "hy_mt", "/v1/chat/completions",
            json={
                "model": self.engines.specs["hy_mt"].model_id,
                "messages": [{"role": "user", "content": translation_prompt(text, target, terms)}],
                "temperature": 0.15,
                "max_tokens": 256,
                "stream": False,
            },
        )
        try:
            content = response.json()["choices"][0]["message"]["content"]
            result = clean_translation(content)
            if result:
                return result
        except (ValueError, KeyError, TypeError, IndexError):
            pass
        raise EngineError("HY-MT returned an empty or invalid translation")

    async def synthesize(self, text: str, voice: str, speed: float) -> bytes:
        config = self.engines.config
        provider, voice = resolve_voice(config, voice)
        return await self.synthesize_wav(config, provider, text, voice, speed)

    async def synthesize_wav(
        self, config: ServerConfig, provider: str, text: str, voice: str, speed: float,
    ) -> bytes:
        if provider == "bailian":
            return await bailian.synthesize_bailian_wav(config, text, voice, speed)
        if provider == "minimax":
            return await minimax.synthesize_minimax_wav(config, text, voice, speed)
        response = await self.engines.infer(
            "tts_kokoro", "/v1/audio/speech",
            json={
                "model": self.engines.specs["tts_kokoro"].model_id,
                "input": text, "voice": voice, "speed": 1.0, "response_format": "wav",
            },
        )
        wav = response.content
        if wav[:4] != b"RIFF" or wav[8:12] != b"WAVE":
            raise EngineError("Kokoro returned invalid WAV audio")
        if speed != 1.0:
            return await asyncio.to_thread(adjust_speech_speed, wav, speed)
        return wav

    async def stream_tts(
        self, config: ServerConfig, provider: str, text: str, voice: str, speed: float,
        request: dict, send: Send, started: float,
    ) -> None:
        seq = 0
        rate = (
            bailian.bailian_sample_rate(config, voice)
            if provider == "bailian"
            else (minimax.TTS_RATE if provider == "minimax" else 0)
        )

        async def emit(chunk: bytes, final: bool = False) -> None:
            nonlocal seq
            await send({
                "type": "stage_tts_chunk", **request, "voice": voice,
                "pcm_s16le_base64": base64.b64encode(chunk).decode("ascii"),
                "sample_rate": rate, "channels": 1, "seq": seq, "is_final": final,
                "elapsed_ms": elapsed_ms(started),
            })
            seq += 1

        if provider == "bailian":
            await bailian.synthesize_bailian_stream(config, text, voice, speed, emit)
        elif provider == "minimax":
            await minimax.synthesize_minimax_stream(config, text, voice, speed, emit)
        else:
            wav = await self.synthesize_wav(config, provider, text, voice, speed)
            try:
                pcm, rate = read_pcm_wav(wav)
            except EngineError as exc:
                raise EngineError("Kokoro returned invalid PCM16 WAV") from exc
            frame_size = rate * 2 // 5
            for offset in range(0, len(pcm), frame_size):
                await emit(pcm[offset:offset + frame_size])
        await emit(b"", final=True)

    async def _copilot_background(
        self, config: ServerConfig, history: list[dict],
        turn: dict, request: dict, send: Send, sent_at: str, check_bypass: bool,
    ) -> None:
        try:
            incoming = turn["direction"] == "incoming"
            if config.copilot_auto_save_voice:
                item = {"direction": turn["direction"], "sent_at": sent_at,
                        "text": turn["src"] if incoming else turn["trg"]}
                try:
                    await asyncio.to_thread(self.memory.append_messages, config.copilot_contact_id, [item])
                except (MemoryNotFound, sqlite3.Error) as exc:
                    log.warning("Could not save the VoiceBridge voice turn (%s)", type(exc).__name__)
            if not (incoming or check_bypass) or not (await asyncio.to_thread(copilot.load_codex_auth)).ready:
                return
            http = self.engines.http
            if incoming:
                result = await copilot.suggest_replies(http, config, self.memory, history, turn["src"])
                await send({"type": "copilot_suggestions", **request, "suggestions": result["suggestions"]})
            elif check_bypass:
                result = await copilot.check_speech_risk(http, config, self.memory, history, turn["src"], turn["trg"])
                if result["level"] in {"yellow", "red"}:
                    await send({
                        "type": "copilot_risk", **request, "mode": "bypass",
                        **{key: result[key] for key in ("level", "reason", "rescue_text", "rescue_zh")},
                    })
        except copilot.CopilotError as exc:
            log.warning("Copilot background task failed: %s", exc)
        except Exception as exc:
            log.warning("Copilot background task ended (%s)", type(exc).__name__)

    async def _copilot_turn(
        self, message: SpeechSegment | TextSpeak | AsrStreamStart, conversation: CopilotConversation,
        config: ServerConfig, text: str, output: str, request: dict, send: Send,
    ) -> bool:
        active = self.engines.config
        if config.copilot_contact_id != active.copilot_contact_id:
            return False
        history = conversation.history(active)
        if not config.copilot_enabled or not active.copilot_enabled:
            return False
        incoming = message.channel == "listen"
        skip_guard = getattr(message, "skip_copilot_guard", False)
        sent_at = datetime.now(UTC).isoformat()
        if not incoming and not skip_guard and config.copilot_guard_mode == "intercept":
            try:
                if (await asyncio.to_thread(copilot.load_codex_auth)).ready:
                    result = await copilot.check_speech_risk(self.engines.http, config, self.memory, history, text, output)
                    if result["level"] in {"yellow", "red"}:
                        await send({
                            "type": "copilot_intercept", **request, "original_text": output,
                            **{key: result[key] for key in ("level", "reason", "rewrites")},
                        })
                        return True
            except copilot.CopilotError as exc:
                log.warning("Copilot guard unavailable: %s", exc)

        turn = {"direction": "incoming" if incoming else "outgoing", "src": text, "trg": output}
        if conversation.contact == config.copilot_contact_id:
            conversation.recent_turns.append(turn)
        check_bypass = not incoming and not skip_guard and config.copilot_guard_mode == "bypass"
        if incoming or check_bypass or config.copilot_auto_save_voice:
            conversation.start(self._copilot_background(config, history, turn, request, send, sent_at, check_bypass))
        return False

    async def handle(
        self, message: SpeechSegment | TextSpeak | AsrStreamStart, send: Send,
        asr_session: bailian.FunAsrRealtimeSession | None = None, *,
        conversation: CopilotConversation | None = None,
    ) -> None:
        request = {"req_id": message.req_id, "channel": message.channel}
        source, target, voice = message.src_lang, message.trg_lang, message.tts_voice
        speech = not isinstance(message, TextSpeak)
        config = asr_session.config if asr_session is not None else self.engines.config
        cloud = config.engine_mode == "cloud_bailian"
        stage = "asr" if speech else "translate" if message.translate_enabled else "tts"
        try:
            if speech:
                started = monotonic()
                if message.mode == "fixed" and source.strip().casefold() in {"", "auto"}:
                    raise EngineError("Fixed mode requires an explicit src_lang", 422)
                if asr_session is not None:
                    async def partial(text: str) -> None:
                        await send({"type": "stage_asr_partial", **request, "text": text,
                                    "asr_engine": bailian.ASR_MODEL, "elapsed_ms": elapsed_ms(started)})

                    asr_session.on_partial = partial
                    async with asr_session:
                        text = await asr_session.wait()
                    asr_model = bailian.ASR_MODEL
                elif isinstance(message, SpeechSegment):
                    audio = read_segment(message)
                    if cloud:
                        text = await bailian.transcribe_wav(config, audio)
                        asr_model = bailian.ASR_MODEL
                    else:
                        engine = self.asr_engine(message)
                        language = source if message.mode == "fixed" else None
                        text = await self.transcribe(audio, engine, language)
                        asr_model = self.engines.specs[engine].model_id
                else:
                    raise EngineError("Streaming ASR requires cloud mode", 409)
            else:
                text = message.text.strip()

            if (speech and is_hallucination(text)) or not text:
                await send({"type": "stage_skipped", **request, "reason": "empty_or_hallucination"})
                return

            if speech:
                if message.mode == "auto_bi":
                    first, second = message.auto_pair
                    source = detect_language(text, first)
                    if source == first:
                        target = second
                    else:
                        target = first
                        if not cloud:
                            voice = message.tts_voice_alt
                asr_ref = asr_session.ended_at if asr_session is not None and asr_session.ended_at is not None else started
                await send({
                    "type": "stage_asr", **request, "text": text, "detected_lang": source,
                    "asr_engine": asr_model, "elapsed_ms": elapsed_ms(asr_ref),
                })

            output = text
            if message.translate_enabled:
                stage = "translate"
                started = monotonic()
                if source != target:
                    terms = await self.effective_terms(config)
                    if cloud:
                        output = await bailian.translate_cloud(self.engines.http, config, text, source, target, terms)
                    else:
                        output = await self.translate(text, target, terms)
                await send({
                    "type": "stage_translate", **request, "src_text": text, "trg_text": output,
                    "src_lang": source, "trg_lang": target, "elapsed_ms": elapsed_ms(started),
                })

            if conversation is not None and await self._copilot_turn(
                message, conversation, config, text, output, request, send,
            ):
                return

            if message.tts_enabled:
                stage = "tts"
                started = monotonic()
                provider, voice = resolve_voice(config, voice)
                if message.stream_tts or asr_session is not None:
                    await self.stream_tts(config, provider, output, voice, message.tts_speed, request, send, started)
                else:
                    wav = await self.synthesize_wav(config, provider, output, voice, message.tts_speed)
                    await send({
                        "type": "stage_tts", **request, "voice": voice,
                        "audio_format": "wav_base64", "audio_b64": base64.b64encode(wav).decode(),
                        "elapsed_ms": elapsed_ms(started),
                    })
        except EngineError as exc:
            log.warning("%s stage for %s failed: %s", stage, request["req_id"], exc)
            await send({
                "type": "stage_error", **request, "stage": stage,
                "message": str(exc), "recoverable": exc.status >= 500 or exc.status in {408, 429},
            })
