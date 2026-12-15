import asyncio
import logging
import os
import subprocess
from collections.abc import Awaitable, Callable
from contextlib import asynccontextmanager
from dataclasses import asdict, dataclass
from pathlib import Path
from time import monotonic
from typing import Any, TypeVar

import httpx

from config import HY_ROOT, ROOT, ServerConfig

log = logging.getLogger(__name__)
AUDIO_APP = Path(os.getenv("VOICEBRIDGE_AUDIO_APP") or ROOT / "tools" / "audio").resolve()
AUDIO_RUNTIME = AUDIO_APP / ".cache" / "audio.cpp" / "runtime"
ESPEAK = AUDIO_APP / "audioWhisper" / "_internal" / "espeakng_loader"
T = TypeVar("T")


class EngineError(Exception):
    def __init__(self, message: str, status: int = 502, device_failure: bool = False):
        super().__init__(message)
        self.status = status
        self.device_failure = device_failure


@dataclass(frozen=True)
class EngineSpec:
    port: int
    backend: str
    model_id: str
    argv: tuple[str, ...]
    files: tuple[Path, ...]

    @property
    def url(self) -> str:
        return f"http://127.0.0.1:{self.port}"


@dataclass
class EngineState:
    status: str
    backend: str
    latency_ms: int | None = None
    error: str | None = None


def engine_specs(config: ServerConfig) -> dict[str, EngineSpec]:
    llama = HY_ROOT / "bin" / "llama-server.exe"
    specs = {
        "hy_mt": EngineSpec(
            18089, "vulkan", "HY-MT1.5-1.8B",
            (
                str(llama), "-m", str(config.hy_mt_model), "--device", "Vulkan0",
                "-ngl", "99", "-c", "512", "-np", "1", "-ctk", "q8_0", "-ctv", "q8_0",
                "-fa", "on", "--host", "127.0.0.1",
                "--port", "18089", "--alias", "HY-MT1.5-1.8B",
            ),
            (llama, config.hy_mt_model),
        ),
    }
    for name, port, backend, model in (
        ("stt_qwen3", 18101, "vulkan", "qwen3-asr"),
        ("stt_moonshine", 18102, "cpu", "moonshine-en"),
        ("tts_kokoro", 18103, "vulkan", "kokoro-tts"),
    ):
        executable = AUDIO_RUNTIME / f"v0.8.1-windows-x86_64-{backend}" / "audiocpp_server.exe"
        config_file = ROOT / "runtime" / f"{name}.json"
        specs[name] = EngineSpec(
            port, backend, model, (str(executable), "--config", str(config_file), "--no-ui"),
            (executable, config_file),
        )
    return specs


class EngineManager:
    """Owns child processes and serializes inference through the shared Vulkan gate."""

    def __init__(
        self, http: httpx.AsyncClient, config: ServerConfig,
        notify: Callable[[], None], *, supervise: bool = True,
    ):
        self.http = http
        self.config = config
        self.specs = engine_specs(config)
        self.notify = notify
        self.supervise = supervise
        initial = self.local_initial_status()
        self.states = {
            name: EngineState(initial, spec.backend) for name, spec in self.specs.items()
        }
        self.vulkan_lock = asyncio.Lock()
        self.vulkan_queue_depth = 0
        self.cpu_locks = {
            name: asyncio.Lock() for name, spec in self.specs.items() if spec.backend == "cpu"
        }
        self.processes: dict[str, subprocess.Popen] = {}
        self.watchers: list[asyncio.Task] = []
        self.jobs: set[asyncio.Task] = set()

    def snapshot(self) -> dict:
        states = {name: asdict(state) for name, state in self.states.items()}
        dashscope_ready = bool(self.config.dashscope_api_key.strip())
        provider = self.config.tts_provider
        tts_ready = {"bailian": dashscope_ready, "minimax": bool(self.config.minimax_api_key.strip())}
        for name, backend, configured in (
            ("cloud_asr", "bailian", dashscope_ready), ("cloud_mt", "bailian", dashscope_ready),
            ("cloud_tts", provider, tts_ready.get(provider, False)),
        ):
            status = "disabled" if not self.cloud_mode else "ready" if configured else "unconfigured"
            states[name] = asdict(EngineState(status, backend))
        return states

    @property
    def cloud_mode(self) -> bool:
        return self.config.engine_mode == "cloud_bailian"

    def local_initial_status(self) -> str:
        if self.cloud_mode:
            return "disabled"
        return "starting" if self.supervise else "ready"

    def require_local(self) -> None:
        if self.cloud_mode:
            raise EngineError("Local engines are disabled in cloud mode", 409)

    def ready(self, name: str) -> bool:
        return self.states[name].status == "ready"

    def _set(self, name: str, status: str, error: str | None = None) -> None:
        state = self.states[name]
        if (status, error) != (state.status, state.error):
            state.status, state.error = status, error
            self.notify()

    @asynccontextmanager
    async def _gate(self, name: str, count_waiters: bool = False):
        vulkan = self.specs[name].backend == "vulkan"
        lock = self.vulkan_lock if vulkan else self.cpu_locks[name]
        queued = vulkan and count_waiters and lock.locked()
        if queued:
            self.vulkan_queue_depth += 1
            self.notify()
        try:
            await lock.acquire()
        finally:
            if queued:
                self.vulkan_queue_depth -= 1
                self.notify()
        try:
            yield
        finally:
            lock.release()

    async def _protected(self, work: Awaitable[T], started: asyncio.Event | None = None) -> T:
        # An HTTP/WS disconnect must not release the Vulkan lock while the GPU is busy.
        task = asyncio.create_task(work)
        self.jobs.add(task)

        def finished(done: asyncio.Task) -> None:
            self.jobs.discard(done)
            if not done.cancelled():
                done.exception()  # Consume errors if the requesting client has disconnected.

        task.add_done_callback(finished)
        try:
            return await asyncio.shield(task)
        except asyncio.CancelledError:
            if started is not None and not started.is_set():
                task.cancel()
            raise

    def start(self) -> None:
        if self.supervise and not self.cloud_mode:
            self.watchers = [asyncio.create_task(self._watch(name)) for name in self.specs]

    async def configure(self, config: ServerConfig) -> None:
        changed_mode = config.engine_mode != self.config.engine_mode
        self.config = config
        if changed_mode:
            for name, spec in self.specs.items():
                self.states[name] = EngineState(self.local_initial_status(), spec.backend)
            if self.cloud_mode:
                await self.close()
            else:
                self.start()
        self.notify()

    async def close(self) -> None:
        background = [*self.watchers, *self.jobs]
        for task in background:
            task.cancel()
        await asyncio.gather(*background, return_exceptions=True)
        self.watchers.clear()
        await asyncio.gather(*(self._stop(name) for name in list(self.processes)))

    async def _probe(self, name: str) -> tuple[bool, bool, int]:
        """Return (healthy, port_answered, latency_ms) without invoking the model."""
        before = monotonic()
        spec = self.specs[name]
        try:
            response = await self.http.get(spec.url + "/health", timeout=1.5)
        except httpx.RequestError as exc:
            return False, not isinstance(exc, (httpx.ConnectError, httpx.ConnectTimeout)), 0
        try:
            payload = response.json()
            healthy = (
                response.is_success and payload.get("status") == "ok"
                and payload.get("backend", spec.backend) == spec.backend
            )
        except (ValueError, AttributeError):
            healthy = False
        return healthy, True, round((monotonic() - before) * 1000)

    async def _watch(self, name: str) -> None:
        while not self.cloud_mode:
            try:
                healthy, _, _ = await self._probe(name)
                if not healthy or self.states[name].status not in {"ready", "degraded"}:
                    async with self._gate(name):
                        await self._ensure_ready(name)
                await asyncio.sleep(3)
            except EngineError as exc:
                log.warning("%s unavailable: %s", name, exc)
                await asyncio.sleep(10)

    async def _ensure_ready(self, name: str) -> None:
        """Called with the inference gate held."""
        self.require_local()
        state = self.states[name]
        process = self.processes.get(name)
        owned = process is not None and process.poll() is None
        healthy, answered, latency = await self._probe(name)
        if healthy and (owned or name == "hy_mt"):
            if state.latency_ms is None:
                state.latency_ms = latency
            self._set(name, "ready")
            return

        try:
            if not owned:
                if answered and name != "hy_mt":
                    raise EngineError("Port is occupied by a process VoiceBridge does not manage", 409)
                if answered:
                    await self._wait_for_health(name)
                    return
                if state.status != "restarting":
                    self._set(name, "starting")
                self._start(name)
            await self._wait_for_health(name)
        except EngineError as exc:
            self._set(name, "error", str(exc))
            raise

    def _start(self, name: str) -> None:
        self.require_local()
        spec = self.specs[name]
        for path in spec.files:
            if not path.is_file():
                raise EngineError(f"Missing engine file: {path}", 503)

        env = os.environ.copy()
        if name == "tts_kokoro":
            env.setdefault("AUDIOCPP_ESPEAK_LIBRARY", str(ESPEAK / "espeak-ng.dll"))
            env.setdefault("AUDIOCPP_ESPEAK_DATA", str(ESPEAK / "espeak-ng-data"))
        try:
            logs = ROOT / "logs"
            logs.mkdir(exist_ok=True)
            with (logs / f"{name}.log").open("ab") as engine_log:
                process = subprocess.Popen(
                    spec.argv, cwd=ROOT / "runtime", env=env,
                    stdout=engine_log, stderr=subprocess.STDOUT, stdin=subprocess.DEVNULL,
                    creationflags=subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0,
                )
        except OSError as exc:
            raise EngineError(f"Unable to start engine: {exc}", 503) from exc
        self.processes[name] = process
        log.info("Started %s (PID %s)", name, process.pid)

    async def _wait_for_health(self, name: str) -> None:
        deadline = monotonic() + 45
        while monotonic() < deadline:
            process = self.processes.get(name)
            if process is not None and process.poll() is not None:
                raise EngineError(f"Engine exited ({process.returncode}); see logs/{name}.log", 503)
            healthy, _, latency = await self._probe(name)
            if healthy:
                self.states[name].latency_ms = latency
                self._set(name, "ready")
                return
            await asyncio.sleep(0.3)
        if self.processes.get(name) is not None:
            await self._stop(name)
        raise EngineError(f"Engine health check timed out; see logs/{name}.log", 503)

    async def _stop(self, name: str) -> None:
        process = self.processes.get(name)
        if process is None:
            return
        if process.poll() is None:
            process.kill()
            try:
                await asyncio.to_thread(process.wait, 10)
            except subprocess.TimeoutExpired as exc:
                raise EngineError(f"Engine PID {process.pid} did not exit", 503) from exc
        self.processes.pop(name, None)

    def _kill_external_hy_mt(self) -> bool:
        if os.name != "nt":
            return False
        cmd = (
            "Get-CimInstance Win32_Process -Filter \"Name='llama-server.exe'\" | "
            "Where-Object { $_.CommandLine -like '*18089*' } | "
            "ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue; $_.ProcessId }"
        )
        try:
            res = subprocess.run(
                ["powershell.exe", "-NoProfile", "-NonInteractive", "-Command", cmd],
                capture_output=True, text=True, timeout=8,
                creationflags=subprocess.CREATE_NO_WINDOW,
            )
            return bool(res.stdout.strip())
        except (OSError, subprocess.SubprocessError):
            return False

    async def _restart_locked(self, name: str, error: str | None = None) -> None:
        if name == "hy_mt" and name not in self.processes:
            _, answered, _ = await self._probe(name)
            if answered:
                killed = await asyncio.to_thread(self._kill_external_hy_mt)
                if not killed:
                    raise EngineError("HY-MT is a reused external process; restart it from its launcher", 409)
                await asyncio.sleep(0.5)
        self._set(name, "restarting", error)
        log.info("Restarting %s", name)
        try:
            await self._stop(name)
            await self._ensure_ready(name)
        except EngineError as exc:
            self._set(name, "error", str(exc))
            raise

    async def restart(self, name: str) -> None:
        self.require_local()

        async def restart_with_lock() -> None:
            async with self._gate(name):
                self.require_local()
                await self._restart_locked(name)

        await self._protected(restart_with_lock())

    async def _post(self, name: str, path: str, **kwargs: Any) -> httpx.Response:
        spec = self.specs[name]
        try:
            # Do not abandon a potentially active GPU computation due to a client-side read timeout.
            timeout = httpx.Timeout(10, read=None if spec.backend == "vulkan" else 120)
            response = await self.http.post(spec.url + path, timeout=timeout, **kwargs)
        except httpx.RequestError as exc:
            raise EngineError(
                f"{name} request failed: {type(exc).__name__}",
                device_failure=isinstance(exc, (httpx.NetworkError, httpx.RemoteProtocolError)),
            ) from exc
        if not response.is_success:
            try:
                details = response.json()["error"]["message"]
            except (ValueError, KeyError, TypeError):
                details = response.text
            details = str(details)[:450]
            lower = details.lower()
            raise EngineError(
                f"{name} HTTP {response.status_code}: {details}",
                response.status_code if response.status_code < 500 else 502,
                response.status_code == 500 or "errordevicelost" in lower or "failed to allocate" in lower,
            )
        return response

    async def infer(self, name: str, path: str, **kwargs: Any) -> httpx.Response:
        self.require_local()
        started = asyncio.Event()

        async def infer_with_lock() -> httpx.Response:
            async with self._gate(name, count_waiters=True):
                self.require_local()
                started.set()
                state = self.states[name].status
                if self.supervise and (
                    state not in {"ready", "degraded"}
                    or (state == "degraded" and name != "hy_mt" and name not in self.processes)
                ):
                    await self._ensure_ready(name)
                before = monotonic()
                try:
                    result = await self._post(name, path, **kwargs)
                except EngineError as first:
                    if name not in {"stt_qwen3", "hy_mt", "tts_kokoro"} or not first.device_failure:
                        if first.status >= 500:
                            self._set(name, "degraded", str(first))
                        raise
                    await self._restart_locked(name, str(first))
                    try:
                        result = await self._post(name, path, **kwargs)
                    except EngineError as retry:
                        if retry.device_failure:
                            await self._stop(name)
                        self._set(name, "degraded", str(retry))
                        raise
                self.states[name].latency_ms = round((monotonic() - before) * 1000)
                self._set(name, "ready")
                return result

        return await self._protected(infer_with_lock(), started)
