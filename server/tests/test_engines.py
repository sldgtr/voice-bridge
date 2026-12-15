import asyncio

import httpx
import pytest

from config import ServerConfig
from engines import EngineError, EngineManager


def test_global_vulkan_lock_queue_and_cpu_concurrency():
    async def scenario():
        entered = asyncio.Event()
        release = asyncio.Event()
        statuses = []
        calls = []

        async def handle(request):
            port = request.url.port
            calls.append(port)
            if port == 18101:
                entered.set()
                await release.wait()
            return httpx.Response(200)

        async with httpx.AsyncClient(transport=httpx.MockTransport(handle)) as client:
            manager = EngineManager(client, ServerConfig(engine_mode="local_offline"),
                                    lambda: statuses.append(manager.vulkan_queue_depth), supervise=False)
            asr = asyncio.create_task(manager.infer("stt_qwen3", "/asr"))
            await entered.wait()
            mt = asyncio.create_task(manager.infer("hy_mt", "/translate"))
            await asyncio.sleep(0.01)
            assert calls == [18101]
            assert manager.vulkan_queue_depth == 1

            asr.cancel()
            with pytest.raises(asyncio.CancelledError):
                await asr
            await manager.infer("stt_moonshine", "/asr")
            assert calls == [18101, 18102]  # CPU engine runs concurrently while Vulkan gate is held.
            release.set()
            await mt
            assert calls == [18101, 18102, 18089]
            assert statuses == [1, 0]
            await manager.close()

    asyncio.run(scenario())


@pytest.mark.parametrize("failure", ["ErrorDeviceLost", "failed to allocate", "disconnect", "plain 500"])
def test_qwen_recovery_holds_gate_and_retries(failure, monkeypatch):
    async def scenario():
        statuses = []
        calls = []
        details = {"model": "qwen3-asr", "language": "zh"}
        ready = asyncio.Event()
        restarting = asyncio.Event()

        async def handle(request):
            calls.append(request.url.port)
            if request.url.port == 18101 and calls.count(18101) == 1:
                if failure == "disconnect":
                    raise httpx.RemoteProtocolError("dropped connection", request=request)
                return httpx.Response(500, json={"error": {"message": failure}})
            return httpx.Response(200, json={"text": "测试"})

        async with httpx.AsyncClient(transport=httpx.MockTransport(handle)) as client:
            manager = EngineManager(
                client, ServerConfig(engine_mode="local_offline"),
                lambda: statuses.append(manager.snapshot()["stt_qwen3"]["status"]),
                supervise=False,
            )

            async def stop(name):
                assert name == "stt_qwen3"
                assert manager.vulkan_lock.locked()
                restarting.set()

            async def ensure(name):
                assert name == "stt_qwen3"
                assert manager.vulkan_lock.locked()
                await ready.wait()
                manager._set(name, "ready")

            monkeypatch.setattr(manager, "_stop", stop)
            monkeypatch.setattr(manager, "_ensure_ready", ensure)
            task = asyncio.create_task(manager.infer("stt_qwen3", "/asr", json=details))
            await restarting.wait()
            mt = asyncio.create_task(manager.infer("hy_mt", "/translate"))
            await asyncio.sleep(0.01)
            assert calls == [18101]
            assert manager.snapshot()["stt_qwen3"]["status"] == "restarting"
            ready.set()
            assert (await task).json()["text"] == "测试"
            await mt
            assert calls == [18101, 18101, 18089]
            assert "restarting" in statuses and statuses[-1] == "ready"

    asyncio.run(scenario())


def test_qwen_failed_retry_does_not_loop(monkeypatch):
    async def scenario():
        stops = []

        def handle(request):
            return httpx.Response(500, text="ErrorDeviceLost")

        async with httpx.AsyncClient(transport=httpx.MockTransport(handle)) as client:
            manager = EngineManager(client, ServerConfig(engine_mode="local_offline"), lambda: None, supervise=False)

            async def stop(name):
                stops.append(name)

            async def ensure(name):
                manager._set(name, "ready")

            monkeypatch.setattr(manager, "_stop", stop)
            monkeypatch.setattr(manager, "_ensure_ready", ensure)
            with pytest.raises(EngineError, match="ErrorDeviceLost"):
                await manager.infer("stt_qwen3", "/asr")
            assert stops == ["stt_qwen3", "stt_qwen3"]
            assert manager.snapshot()["stt_qwen3"]["status"] == "degraded"
            assert not manager.vulkan_lock.locked()

    asyncio.run(scenario())
