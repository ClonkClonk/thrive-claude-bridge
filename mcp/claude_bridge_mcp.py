# /// script
# requires-python = ">=3.10"
# dependencies = ["mcp>=2,<3"]
# ///
"""MCP server that exposes the ClaudeBridge mod (running inside Thrive) as tools.

Start with:  uv run claude_bridge_mcp.py
The mod must be enabled in Thrive; it listens on http://localhost:47811/.
"""

import json
import os
import urllib.error
import urllib.parse
import urllib.request

from mcp.server.mcpserver import MCPServer

BASE_URL = os.environ.get("CLAUDE_BRIDGE_URL", "http://localhost:47811")
TIMEOUT_SECONDS = 10

mcp = MCPServer("thrive")


def _get(path: str, **params) -> str:
    query = urllib.parse.urlencode({k: v for k, v in params.items() if v is not None})
    url = f"{BASE_URL}{path}" + (f"?{query}" if query else "")
    try:
        with urllib.request.urlopen(url, timeout=TIMEOUT_SECONDS) as response:
            data = json.loads(response.read().decode("utf-8"))
    except urllib.error.HTTPError as e:
        try:
            data = json.loads(e.read().decode("utf-8"))
        except Exception:
            data = {"ok": False, "error": f"HTTP {e.code}"}
    except (urllib.error.URLError, TimeoutError, ConnectionError) as e:
        data = {
            "ok": False,
            "error": "Thrive is not reachable. Is the game running with the ClaudeBridge mod enabled?",
            "detail": str(e),
        }
    return json.dumps(data, ensure_ascii=False, indent=1)


@mcp.tool()
def ping() -> str:
    """Check that Thrive is running with the ClaudeBridge mod and show the current scene."""
    return _get("/ping")


@mcp.tool()
def get_state() -> str:
    """Read the game state: scene, pause, my species, my cell (health, compounds, reproduction
    progress, colony size) and the current patch with its species populations."""
    return _get("/state")


@mcp.tool()
def scan_surroundings(radius: float = 80) -> str:
    """List nearby cells (species, distance, size relative to me, health), engulfable chunks and
    compound clouds around my cell, including the strongest direction for each compound.
    dx/dz are world offsets from my cell; -z is north. radius is clamped to 5..300."""
    return _get("/surroundings", radius=radius)


if __name__ == "__main__":
    mcp.run()
