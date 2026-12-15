from typing import Literal

from pydantic import AliasChoices, BaseModel, Field, field_validator

from config import CloudConfigUpdate as CloudConfigUpdate

Channel = Literal["speak", "listen"]
EngineName = Literal["hy_mt", "stt_qwen3", "stt_moonshine", "tts_kokoro"]
MAX_SEGMENT_BASE64 = 3 * 1024 * 1024
MAX_CLONE_AUDIO_BYTES = 15 * 1024 * 1024
MAX_AUDIO_BASE64 = 4 * ((MAX_CLONE_AUDIO_BYTES + 2) // 3)
MAX_CHAT_PNG_BYTES = 10 * 1024 * 1024
PNG_DATA_PREFIX = "data:image/png;base64,"


class SpeakOptions(BaseModel):
    req_id: str = Field(min_length=1, max_length=128)
    channel: Channel
    src_lang: str = Field(min_length=1, max_length=32)
    trg_lang: str = Field(min_length=1, max_length=32)
    translate_enabled: bool = True
    tts_enabled: bool = True
    tts_voice: str = Field(default="af_alloy", min_length=1, max_length=128)
    tts_speed: float = Field(default=1.0, ge=0.25, le=4.0)
    stream_tts: bool = False


class SpeechOptions(SpeakOptions):
    mode: Literal["fixed", "auto_bi"] = "fixed"
    auto_pair: tuple[Literal["zh", "en"], Literal["zh", "en"]] = ("zh", "en")
    asr_model: Literal["auto", "qwen3", "moonshine"] = "auto"
    tts_voice_alt: str = Field(default="zf_xiaoxiao", min_length=1, max_length=128)
    sample_rate: Literal[16000] = 16000

    @field_validator("auto_pair")
    @classmethod
    def distinct_languages(cls, pair: tuple[str, str]) -> tuple[str, str]:
        if pair[0] == pair[1]:
            raise ValueError("auto_pair must contain zh and en")
        return pair


class SpeechSegment(SpeechOptions):
    type: Literal["speech_segment"]
    audio_format: Literal["wav_base64"] = "wav_base64"
    audio_b64: str = Field(min_length=1, max_length=MAX_SEGMENT_BASE64)


class AsrStreamStart(SpeechOptions):
    type: Literal["asr_stream_start"]
    audio_format: Literal["pcm_s16le", "pcm_s16le_base64", "pcm16", "pcm_base64", "pcm"] = "pcm_s16le"
    channels: Literal[1] = 1


class AsrStreamControl(BaseModel):
    req_id: str = Field(min_length=1, max_length=128)
    channel: Channel | None = None


class AsrStreamChunk(AsrStreamControl):
    type: Literal["asr_stream_chunk"]
    pcm_s16le_base64: str = Field(
        min_length=1, max_length=MAX_SEGMENT_BASE64,
        validation_alias=AliasChoices("pcm_s16le_base64", "audio_b64", "pcm_b64"),
    )
    seq: int | None = Field(default=None, ge=0)


class AsrStreamEnd(AsrStreamControl):
    type: Literal["asr_stream_end"]


class AsrStreamCancel(AsrStreamControl):
    type: Literal["asr_stream_cancel"]


class VoiceCloneRequest(BaseModel):
    name: str = Field(min_length=1, max_length=128)
    owner: Literal["me", "her", "custom"] = "custom"
    provider: Literal["bailian", "minimax"] | None = None
    language_hint: str = Field(default="", max_length=32)
    audio_format: str = Field(default="wav", min_length=1, max_length=32)
    audio_b64: str = Field(min_length=1, max_length=MAX_AUDIO_BASE64)

    @field_validator("name", mode="before")
    @classmethod
    def strip_name(cls, value):
        return value.strip() if isinstance(value, str) else value


class TextSpeak(SpeakOptions):
    type: Literal["text_speak"]
    text: str = Field(max_length=10000)
    skip_copilot_guard: bool = False


class ChatImageIngest(BaseModel):
    contact_id: int = Field(default=1, gt=0)
    app: str = Field(default="Weixin", min_length=1, max_length=32)
    image_b64: str = Field(min_length=1, max_length=4 * ((MAX_CHAT_PNG_BYTES + 2) // 3) + len(PNG_DATA_PREFIX))


class MemoryContactUpdate(BaseModel):
    name: str | None = Field(default=None, min_length=1, max_length=128)
    aliases: list[str] | None = Field(default=None, max_length=64)
    tier: int | None = Field(default=None, ge=1, le=3)
    native_language: str | None = Field(default=None, min_length=1, max_length=32)
    target_language: str | None = Field(default=None, min_length=1, max_length=32)
    profile_json: dict | None = Field(default=None, validation_alias=AliasChoices("profile_json", "profile"))
    notes: str | None = Field(default=None, max_length=20000)

    @field_validator("name", "native_language", "target_language", mode="before")
    @classmethod
    def strip_fields(cls, value):
        return value.strip() if isinstance(value, str) else value

    @field_validator("aliases")
    @classmethod
    def clean_aliases(cls, aliases: list[str] | None) -> list[str] | None:
        if aliases is None:
            return None
        cleaned = {}
        for alias in aliases:
            alias = alias.strip()
            if len(alias) > 128:
                raise ValueError("Contact aliases may contain at most 128 characters")
            if alias:
                cleaned.setdefault(alias.casefold(), alias)
        return list(cleaned.values())


class MemoryContactCreate(MemoryContactUpdate):
    name: str = Field(min_length=1, max_length=128)


class MemoryLoopCreate(BaseModel):
    title: str = Field(min_length=1, max_length=500)
    detail: str = Field(default="", max_length=20000)

    @field_validator("title", mode="before")
    @classmethod
    def strip_title(cls, value):
        return value.strip() if isinstance(value, str) else value


class MemoryLoopUpdate(BaseModel):
    status: Literal["open", "done"] | None = None


class MemoryGlossaryCreate(BaseModel):
    scope: Literal["global", "contact"] = "global"
    contact_id: int | None = Field(default=None, gt=0)
    source_term: str = Field(min_length=1, max_length=500)
    target_term: str = Field(min_length=1, max_length=500)
    avoid_term: str = Field(default="", max_length=500)
    notes: str = Field(default="", max_length=2000)

    @field_validator("source_term", "target_term", "avoid_term", mode="before")
    @classmethod
    def strip_term(cls, value):
        return value.strip() if isinstance(value, str) else value


class ChatMessage(BaseModel):
    direction: Literal["incoming", "outgoing"]
    text: str = Field(min_length=1, max_length=10000)
    sent_at: str = Field(default="", max_length=128)

    @field_validator("text")
    @classmethod
    def reject_blank(cls, value: str) -> str:
        if not value.strip():
            raise ValueError("Message is blank")
        return value


class ChatMessagesIngest(BaseModel):
    contact_id: int | None = Field(default=None, gt=0)
    contact_name: str = Field(default="", max_length=128)
    source: str = Field(default="android", min_length=1, max_length=32)
    messages: list[ChatMessage] = Field(max_length=500)

    @field_validator("contact_name", "source", mode="before")
    @classmethod
    def strip_fields(cls, value):
        return value.strip() if isinstance(value, str) else value


class TTSTest(BaseModel):
    text: str = Field(min_length=1, max_length=10000)
    voice: str = Field(min_length=1, max_length=128)
    speed: float = Field(default=1.0, ge=0.25, le=4.0)


class RestartRequest(BaseModel):
    engine: EngineName | Literal["all"]
