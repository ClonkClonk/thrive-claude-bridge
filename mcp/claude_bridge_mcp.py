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
TOKEN_FILE = os.environ.get(
    "CLAUDE_BRIDGE_TOKEN_FILE",
    os.path.join(os.environ.get("APPDATA", ""), "Thrive", "mods", "ClaudeBridge", "bridge_token.txt"),
)


def _token() -> str:
    # The mod writes a fresh token each time Thrive starts, so read it on every call
    try:
        with open(TOKEN_FILE, encoding="utf-8") as f:
            return f.read().strip()
    except OSError:
        return ""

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


def _control(path: str, **params) -> str:
    return _get(path, token=_token(), **params)


@mcp.tool()
def autopilot_status() -> str:
    """Show whether Claude is in control, the current goal and activity, and the auto-pause settings."""
    return _get("/autopilot")


@mcp.tool()
def get_events(clear: bool = False) -> str:
    """Recent game events seen by the bridge (death, editor ready, threat, auto pauses, goals).
    Set clear=true to empty the list after reading."""
    return _get("/events", clear="true" if clear else None)


@mcp.tool()
def take_control() -> str:
    """Take control of the player cell. The keyboard is ignored until release_control."""
    return _control("/control/take")


@mcp.tool()
def release_control() -> str:
    """Give control of the cell back to the human player."""
    return _control("/control/release")


@mcp.tool()
def pause() -> str:
    """Pause the game so there is time to think."""
    return _control("/pause")


@mcp.tool()
def resume() -> str:
    """Resume the game after a pause made by Claude or an auto pause."""
    return _control("/resume")


@mcp.tool()
def set_goal(mode: str, compounds: str | None = None, x: float | None = None, z: float | None = None) -> str:
    """Give the autopilot a goal. It steers in real time and always flees from cells big enough to
    engulf me. Modes:
    - idle: stay still
    - gather: collect compounds, e.g. compounds="Ammonia,Phosphates" (follows clouds, goes for chunks)
    - hunt: chase and engulf cells of other species small enough to engulf
    - wander: swim around randomly
    - move_to: swim to world position x, z (-z is north)"""
    return _control("/goal", mode=mode, compounds=compounds, x=x, z=z)


@mcp.tool()
def do_action(name: str) -> str:
    """Use a cell ability like the matching key: toggle_engulf, toxin, siderophore, toggle_mucocyst,
    eject_engulfed, toggle_binding, unbind_all."""
    return _control("/action", name=name)


@mcp.tool()
def configure_autopilot(
    pause_on_threat: bool | None = None,
    pause_on_editor_ready: bool | None = None,
    pause_on_death: bool | None = None,
    checkpoint_seconds: float | None = None,
) -> str:
    """Choose when the game pauses automatically for a decision. checkpoint_seconds pauses after that
    many seconds of play (0 = off)."""

    def b(value):
        return None if value is None else ("true" if value else "false")

    return _control(
        "/settings",
        pauseOnThreat=b(pause_on_threat),
        pauseOnEditorReady=b(pause_on_editor_ready),
        pauseOnDeath=b(pause_on_death),
        checkpointSeconds=checkpoint_seconds,
    )


@mcp.tool()
def enter_editor() -> str:
    """Enter the editor once reproduction is complete (editor_ready event)."""
    return _control("/editor/enter")


@mcp.tool()
def get_editor_state() -> str:
    """In the editor: mutation points, membrane, placed organelles with hex positions (axial q, r),
    unlocked organelles with MP costs, membranes, speed, hitpoints, ATP warning and the auto-evo report."""
    return _get("/editor/state")


@mcp.tool()
def find_valid_positions(organelle: str, limit: int = 20) -> str:
    """List valid hex positions and rotations for an organelle (internal name, e.g. "flagellum"),
    closest to the cell centre first."""
    return _get("/editor/positions", organelle=organelle, limit=limit)


@mcp.tool()
def place_organelle(organelle: str, q: int, r: int, rotation: int = 0) -> str:
    """Place an organelle at hex (q, r) with rotation 0-5. Costs MP like a normal placement."""
    return _control("/editor/place", organelle=organelle, q=q, r=r, rotation=rotation)


@mcp.tool()
def remove_organelle(q: int, r: int) -> str:
    """Remove the organelle covering hex (q, r)."""
    return _control("/editor/remove", q=q, r=r)


@mcp.tool()
def set_membrane(membrane: str) -> str:
    """Change the membrane (internal name from get_editor_state)."""
    return _control("/editor/membrane", membrane=membrane)


@mcp.tool()
def list_patches() -> str:
    """In the editor: the current patch and every patch I can migrate to, each with its compounds
    (light, gases, clouds), depth and species populations."""
    return _get("/editor/patches")


@mcp.tool()
def migrate_to_patch(patch_id: int) -> str:
    """In the editor: move my species to another reachable patch (id from list_patches)."""
    return _control("/editor/migrate", patch=patch_id)


@mcp.tool()
def undo_edit(redo: bool = False) -> str:
    """Undo the last editor action (or redo with redo=true)."""
    return _control("/editor/redo" if redo else "/editor/undo")


@mcp.tool()
def finish_editing(allow_negative_atp: bool = False) -> str:
    """Leave the editor and return to the game. Set allow_negative_atp only after deliberately
    accepting an ATP deficit."""
    return _control("/editor/finish", allowNegativeAtp="true" if allow_negative_atp else None)


@mcp.tool()
def get_tolerances() -> str:
    """Environmental tolerances: current values, patch optimum, scores per category, slider limits and MP."""
    return _get("/editor/tolerances")


@mcp.tool()
def set_tolerance(parameter: str, value: float) -> str:
    """Move one tolerance slider like a player. parameter: temperature, temperatureRange, pressure,
    pressureRange, oxygen or uv. The game clamps the value to what the remaining MP allow."""
    return _control("/editor/tolerance", parameter=parameter, value=str(value))


@mcp.tool()
def optimize_tolerances(order: str = "temperature,pressure,oxygen,uv") -> str:
    """Move the listed sliders towards the patch optimum in this order until MP run out."""
    return _control("/editor/tolerances/optimize", order=order)


@mcp.tool()
def become_multicellular() -> str:
    """Press the game's 'become multicellular' button. Needs a colony of at least 5 cells
    (build one with set_goal(mode="colony"))."""
    return _control("/multicellular/become")


if __name__ == "__main__":
    mcp.run()
