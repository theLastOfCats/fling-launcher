import asyncio
import json
import os
import shutil
from typing import Any

import decky


class Plugin:
    """Thin Decky Loader backend delegating all discovery, validation, download and
    launch logic to the FlingLauncher NativeAOT binary (--cli JSON mode)."""

    def _find_binary(self) -> str | None:
        candidates = [
            os.path.join(decky.DECKY_PLUGIN_DIR, "bin", "FlingLauncher"),
            os.path.expanduser("~/Applications/FlingLauncher"),
            shutil.which("FlingLauncher") or "",
        ]
        for path in candidates:
            if path and os.path.isfile(path) and os.access(path, os.X_OK):
                return path
        return None

    async def _call_cli(self, *args: str, timeout: float = 45.0) -> dict[str, Any]:
        binary = self._find_binary()
        if not binary:
            return {
                "ok": False,
                "error": (
                    "FlingLauncher binary not found. Place the NativeAOT binary in "
                    f"{os.path.join(decky.DECKY_PLUGIN_DIR, 'bin', 'FlingLauncher')} "
                    "or ~/Applications/FlingLauncher."
                ),
            }

        env = os.environ.copy()
        bin_dir = os.path.dirname(binary)
        existing_ld = env.get("LD_LIBRARY_PATH", "")
        env["LD_LIBRARY_PATH"] = f"{bin_dir}:{existing_ld}" if existing_ld else bin_dir

        try:
            proc = await asyncio.create_subprocess_exec(
                binary,
                "--cli",
                *args,
                stdout=asyncio.subprocess.PIPE,
                stderr=asyncio.subprocess.PIPE,
                env=env,
            )
            stdout, stderr = await asyncio.wait_for(proc.communicate(), timeout=timeout)
        except asyncio.TimeoutError:
            return {"ok": False, "error": "FlingLauncher CLI timed out."}
        except OSError as exc:
            return {"ok": False, "error": f"Could not execute FlingLauncher: {exc}"}

        text = stdout.decode("utf-8", errors="replace").strip()
        if not text:
            err = stderr.decode("utf-8", errors="replace").strip()
            return {"ok": False, "error": err or f"FlingLauncher exited with code {proc.returncode}."}

        try:
            return json.loads(text)
        except json.JSONDecodeError:
            return {"ok": False, "error": f"Unexpected CLI output: {text[:240]}"}

    async def get_games(self) -> dict[str, Any]:
        return await self._call_cli("games")

    async def get_status(self, appid: int) -> dict[str, Any]:
        return await self._call_cli("status", "--appid", str(int(appid)))

    async def search_fling(self, appid: int, query: str = "") -> dict[str, Any]:
        if query.strip():
            return await self._call_cli("search", "--query", query.strip())
        return await self._call_cli("search", "--appid", str(int(appid)))

    async def get_releases(self, slug: str) -> dict[str, Any]:
        return await self._call_cli("releases", "--slug", slug)

    async def download_trainer(
        self, appid: int, url: str, page: str, label: str
    ) -> dict[str, Any]:
        return await self._call_cli(
            "download",
            "--appid",
            str(int(appid)),
            "--url",
            url,
            "--page",
            page,
            "--label",
            label,
            timeout=90.0,
        )

    async def run_trainer(self, appid: int, trainer_dir: str) -> dict[str, Any]:
        return await self._call_cli(
            "run",
            "--appid",
            str(int(appid)),
            "--dir",
            trainer_dir,
            "--confirm",
        )

    async def delete_trainer(self, appid: int, trainer_dir: str) -> dict[str, Any]:
        return await self._call_cli(
            "delete",
            "--appid",
            str(int(appid)),
            "--dir",
            trainer_dir,
        )
