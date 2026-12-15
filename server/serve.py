import argparse
import asyncio
import json
import logging
import os
import re
import sys
from contextlib import contextmanager, suppress
from copy import deepcopy
from time import monotonic, sleep
from uuid import uuid4

import httpx
import uvicorn

from config import ROOT, ConfigStore, write_json
from main import create_app

RUNTIME = ROOT / "runtime"
LOCK = RUNTIME / "server.lock"
INSTANCE = RUNTIME / "server-instance.json"
LOG_DIR = ROOT / "logs"
QUERY_TOKEN = re.compile(r"([?&]token=)[^&\s\"']+", re.IGNORECASE)


class RedactQueryToken(logging.Filter):
    def filter(self, record: logging.LogRecord) -> bool:
        message = record.getMessage()
        redacted = QUERY_TOKEN.sub(r"\1[redacted]", message)
        if message != redacted:
            record.msg, record.args = redacted, ()
        return True


@contextmanager
def single_instance():
    RUNTIME.mkdir(exist_ok=True)
    with LOCK.open("a+b") as handle:
        try:
            if os.name == "nt":
                import msvcrt

                handle.seek(0)
                msvcrt.locking(handle.fileno(), msvcrt.LK_NBLCK, 1)
            else:
                import fcntl

                fcntl.flock(handle.fileno(), fcntl.LOCK_EX | fcntl.LOCK_NB)
        except OSError:
            yield False
        else:
            # The file handle releases the OS lock on exit, even after a crash.
            yield True


def instance_info() -> dict | None:
    try:
        return json.loads(INSTANCE.read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return None


def status() -> int:
    with single_instance() as acquired:
        if acquired:
            return 1
    info = instance_info()
    if not info:
        return 2
    try:
        response = httpx.get(info["ping_url"], timeout=1, trust_env=False)
        if response.is_success and response.json() == {"ok": True, "service": "voice-bridge"}:
            print(f"VoiceBridge is running (PID {info['pid']}, {info['ping_url']})")
            return 0
    except (httpx.HTTPError, ValueError, KeyError):
        pass
    return 2


def stop() -> int:
    deadline = monotonic() + 30
    while monotonic() < deadline:
        with single_instance() as acquired:
            if acquired:
                print("VoiceBridge is stopped.")
                return 0
        info = instance_info()
        if info:
            (RUNTIME / f"{info['id']}.stop").touch()
            break
        sleep(0.2)
    while monotonic() < deadline:
        with single_instance() as acquired:
            if acquired:
                print("VoiceBridge stopped.")
                return 0
        sleep(0.2)
    print(f"VoiceBridge did not stop within 30 seconds. See {LOG_DIR / 'server.log'}.", file=sys.stderr)
    return 1


async def run_server(server: uvicorn.Server, stop_path) -> None:
    async def monitor_stop():
        while not stop_path.exists():
            await asyncio.sleep(0.2)
        server.should_exit = True

    monitor = asyncio.create_task(monitor_stop())
    try:
        await server.serve()
    finally:
        monitor.cancel()
        with suppress(asyncio.CancelledError):
            await monitor


def launch() -> int:
    with single_instance() as acquired:
        if not acquired:
            print("VoiceBridge is already starting or running.", file=sys.stderr)
            return 1
        store = ConfigStore(ROOT / "config.json")
        config = store.value
        instance_id = uuid4().hex
        stop_path = RUNTIME / f"{instance_id}.stop"
        host = {"0.0.0.0": "127.0.0.1", "::": "[::1]"}.get(config.host, config.host)
        if ":" in host and not host.startswith("["):
            host = f"[{host}]"
        write_json(INSTANCE, {
            "id": instance_id, "pid": os.getpid(),
            "ping_url": f"http://{host}:{config.port}/api/v1/ping",
        })
        log_config = deepcopy(uvicorn.config.LOGGING_CONFIG)
        log_config["filters"] = {"safe_query": {"()": RedactQueryToken}}
        for handler in log_config["handlers"].values():
            handler["filters"] = ["safe_query"]
        server = uvicorn.Server(uvicorn.Config(
            create_app(store=store), host=config.host, port=config.port, workers=1,
            ws="websockets-sansio", ws_max_size=4 * 1024 * 1024,
            access_log=False, proxy_headers=False, timeout_graceful_shutdown=8,
            use_colors=False, log_config=log_config,
        ))
        try:
            asyncio.run(run_server(server, stop_path))
            return 0 if server.started else 1
        finally:
            INSTANCE.unlink(missing_ok=True)
            stop_path.unlink(missing_ok=True)


def main() -> int:
    parser = argparse.ArgumentParser(description="VoiceBridge server lifecycle")
    action = parser.add_mutually_exclusive_group()
    action.add_argument("--status", action="store_true")
    action.add_argument("--stop", action="store_true")
    parser.add_argument("--log-file", action="store_true")
    args = parser.parse_args()
    if args.status:
        return status()
    if args.stop:
        return stop()

    LOG_DIR.mkdir(exist_ok=True)
    if args.log_file:
        sys.stdout = sys.stderr = (LOG_DIR / "server.log").open("a", encoding="utf-8", buffering=1)
    logging.basicConfig(level=logging.INFO, format="%(asctime)s %(levelname)s %(name)s: %(message)s")
    logging.getLogger("httpx").setLevel(logging.WARNING)
    try:
        return launch()
    except (OSError, ValueError):
        logging.exception("VoiceBridge failed to start")
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
