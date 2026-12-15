import base64
import ipaddress
import json
import os
import re
import secrets
import socket
import subprocess
from pathlib import Path
from typing import Any, Literal
from urllib.parse import urlsplit, urlunsplit

from pydantic import BaseModel, Field, field_validator

ROOT = Path(__file__).resolve().parent
HY_ROOT = Path(os.getenv("VOICEBRIDGE_HY_ROOT") or ROOT / "tools" / "hy-mt-vulkan").resolve()
EngineMode = Literal["cloud_bailian", "local_offline"]
TTSProvider = Literal["bailian", "minimax", "local"]
TranslationStyle = Literal["casual", "accurate"]
DashScopeRegion = Literal["cn-beijing", "ap-southeast-1"]
MiniMaxRegion = Literal["cn", "intl"]
KEY_FIELDS = ("dashscope_api_key", "minimax_api_key")
GuardMode = Literal["bypass", "intercept"]
DEFAULT_WINGMAN_DB = str(ROOT / "data" / "wingman.db")


def default_hy_mt_model() -> Path:
    models_dir = HY_ROOT / "models"
    preferred = models_dir / "HY-MT1.5-1.8B-Q4_K_M.gguf"
    if preferred.is_file():
        return preferred
    if models_dir.is_dir():
        found = sorted(models_dir.glob("*.gguf"))
        if found:
            return found[0]
    return preferred


class ServerConfig(BaseModel):
    host: str = "127.0.0.1"
    port: int = Field(default=18100, ge=1, le=65535)
    auth_token: str = Field(default_factory=lambda: secrets.token_urlsafe(32), min_length=1)
    public_ws: str = ""
    name: str = "VoiceBridge"
    hy_mt_model: Path = Field(default_factory=default_hy_mt_model)
    engine_mode: EngineMode = "cloud_bailian"
    tts_provider: TTSProvider = "bailian"
    dashscope_api_key: str = Field(default="", repr=False)
    dashscope_region: DashScopeRegion = "cn-beijing"
    dashscope_workspace: str = ""
    minimax_api_key: str = Field(default="", repr=False)
    minimax_region: MiniMaxRegion = "cn"
    translation_style: TranslationStyle = "casual"
    translation_terms: list[dict[str, str]] = Field(default_factory=list)
    cloned_voices: list[dict[str, Any]] = Field(default_factory=list)
    copilot_enabled: bool = False
    copilot_guard_mode: GuardMode = "bypass"
    copilot_model: str = Field(default="gpt-6-luna", min_length=1)
    copilot_contact_id: int = Field(default=1, gt=0)
    copilot_auto_save_voice: bool = False
    wingman_db_path: str = Field(default=DEFAULT_WINGMAN_DB, min_length=1)

    @field_validator(*KEY_FIELDS)
    @classmethod
    def validate_api_key(cls, value: str) -> str:
        value = value.strip()
        if value and not re.fullmatch(r"[!-~]+", value):
            raise ValueError("Use a valid API key without spaces or control characters")
        return value

    @field_validator("dashscope_workspace")
    @classmethod
    def validate_workspace(cls, value: str) -> str:
        value = value.strip()
        if value and not re.fullmatch(r"[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?", value):
            raise ValueError("Use a DashScope workspace ID")
        return value

    @field_validator("public_ws")
    @classmethod
    def validate_public_ws(cls, value: str) -> str:
        value = value.strip()
        if not value:
            return ""
        url = urlsplit(value)
        if (
            url.scheme not in {"ws", "wss"} or not url.hostname
            or url.username is not None or url.password is not None
            or url.query or url.fragment or url.path not in {"", "/", "/ws/bridge"}
            or any(ch.isspace() for ch in value)
        ):
            raise ValueError("Use a ws:// or wss:// URL ending in /ws/bridge")
        _ = url.port  # Validate any explicitly specified port.
        return urlunsplit((url.scheme, url.netloc, "/ws/bridge", "", ""))


class ConfigUpdate(BaseModel):
    public_ws: str | None = None
    regenerate_token: bool = False


class CloudConfigUpdate(BaseModel):
    engine_mode: EngineMode | None = None
    tts_provider: TTSProvider | None = None
    dashscope_api_key: str | None = Field(default=None, repr=False)
    dashscope_region: DashScopeRegion | None = None
    dashscope_workspace: str | None = None
    minimax_api_key: str | None = Field(default=None, repr=False)
    minimax_region: MiniMaxRegion | None = None
    translation_style: TranslationStyle | None = None
    translation_terms: list[dict[str, str]] | None = None
    copilot_enabled: bool | None = None
    copilot_guard_mode: GuardMode | None = None
    copilot_model: str | None = Field(default=None, min_length=1)
    copilot_contact_id: int | None = Field(default=None, gt=0)
    copilot_auto_save_voice: bool | None = None
    wingman_db_path: str | None = Field(default=None, min_length=1)
    clear_dashscope_key: bool = False
    clear_minimax_key: bool = False

    def apply(self, config: ServerConfig) -> ServerConfig:
        changes = self.model_dump(exclude_none=True)
        for provider, field in zip(("dashscope", "minimax"), KEY_FIELDS):
            clear = changes.pop(f"clear_{provider}_key")
            key = changes.pop(field, "").strip()
            if clear or (key and "*" not in key):
                changes[field] = "" if clear else key
        return ServerConfig.model_validate({**config.model_dump(), **changes})


def masked_cloud_config(config: ServerConfig) -> dict:
    fields = CloudConfigUpdate.model_fields.keys() - {"clear_dashscope_key", "clear_minimax_key"}
    data = config.model_dump(mode="json", include=fields | {"cloned_voices"})
    for field in KEY_FIELDS:
        data[field] = "****" if data[field] else ""
    return data


def write_json(path: Path, data: dict) -> None:
    temporary = path.with_suffix(".tmp")
    temporary.write_text(json.dumps(data, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    os.replace(temporary, path)


class ConfigStore:
    def __init__(self, path: Path):
        self.path = path
        if path.exists():
            saved = json.loads(path.read_text(encoding="utf-8-sig"))
            if saved.get("auth_token") == "":
                del saved["auth_token"]
            self.value = ServerConfig.model_validate(saved)
            if "auth_token" not in saved:
                self.save(self.value)
        else:
            self.save(ServerConfig())

    def save(self, value: ServerConfig) -> None:
        write_json(self.path, value.model_dump(mode="json"))
        self.value = value

    def update(self, changes: ConfigUpdate) -> None:
        data = self.value.model_dump()
        if changes.public_ws is not None:
            data["public_ws"] = changes.public_ws
        if changes.regenerate_token:
            data["auth_token"] = secrets.token_urlsafe(32)
        self.save(ServerConfig.model_validate(data))

    def update_cloud(self, changes: CloudConfigUpdate) -> None:
        self.save(changes.apply(self.value))

    def matches(self, token: str | None) -> bool:
        return bool(token) and secrets.compare_digest(
            token.encode("utf-8"), self.value.auth_token.encode("utf-8")
        )


def _lan_ipv4(value: str) -> bool:
    try:
        addr = ipaddress.IPv4Address(value)
    except ipaddress.AddressValueError:
        return False
    return not (
        addr.is_loopback or addr.is_link_local or addr.is_unspecified
        or addr.is_multicast or addr.is_reserved or addr in ipaddress.IPv4Network("198.18.0.0/15")
    )


def find_lan_ips() -> list[str]:
    primary = ""
    try:
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as sock:
            sock.connect(("192.0.2.1", 9))  # Select a local route without sending a packet.
            primary = sock.getsockname()[0]
    except OSError:
        pass

    addresses = []
    physical_addresses = set()
    if os.name == "nt":
        command = (
            "$active = (Get-NetIPInterface -AddressFamily IPv4 -ConnectionState Connected).InterfaceIndex; "
            "$physical = (Get-NetAdapter -Physical | Where-Object Status -eq 'Up').InterfaceIndex; "
            "Get-NetIPAddress -AddressFamily IPv4 -AddressState Preferred | "
            "Where-Object { $_.InterfaceIndex -in $active } | ForEach-Object { "
            "'{0}|{1}' -f ($_.InterfaceIndex -in $physical), $_.IPAddress }"
        )
        try:
            result = subprocess.run(
                ["powershell.exe", "-NoProfile", "-NonInteractive", "-Command", command],
                capture_output=True, text=True, timeout=8, check=True,
                creationflags=subprocess.CREATE_NO_WINDOW,
            )
            for line in result.stdout.splitlines():
                physical, _, ip = line.partition("|")
                if ip:
                    addresses.append(ip)
                    if physical == "True":
                        physical_addresses.add(ip)
        except (OSError, subprocess.SubprocessError):
            pass
    if not addresses:
        try:
            addresses = socket.gethostbyname_ex(socket.gethostname())[2]
        except OSError:
            pass
    available = {ip for ip in [*addresses, primary] if _lan_ipv4(ip)}
    return sorted(available, key=lambda ip: (ip not in physical_addresses, ip != primary, ipaddress.IPv4Address(ip)))


def connect_info(config: ServerConfig, lan_ips: list[str]) -> dict:
    local_ws = f"ws://127.0.0.1:{config.port}/ws/bridge"
    lan_ws = f"ws://{lan_ips[0]}:{config.port}/ws/bridge" if lan_ips else local_ws

    def encode(ws: str) -> str:
        payload = json.dumps(
            {"ws": ws, "token": config.auth_token, "name": config.name},
            ensure_ascii=False, separators=(",", ":"),
        )
        return "vb1://" + base64.urlsafe_b64encode(payload.encode()).decode().rstrip("=")

    lan_code = encode(lan_ws)
    public_code = encode(config.public_ws) if config.public_ws else ""
    return {
        "local_ws": local_ws,
        "lan_ips": lan_ips,
        "port": config.port,
        "public_ws": config.public_ws,
        "token": config.auth_token,
        "share_code": public_code or lan_code,
        "lan_share_code": lan_code,
        "public_share_code": public_code,
    }
