# MCP-Server für ClaudeBridge

Macht die Endpunkte des Mods als Werkzeuge für Claude verfügbar.

## Starten
Voraussetzung: [uv](https://docs.astral.sh/uv/) ist installiert. Dann in Claude Code auf dem PC:

    claude mcp add thrive -- uv run <Pfad>\mcp\claude_bridge_mcp.py

## Werkzeuge
- `ping`: Läuft Thrive mit dem Mod?
- `get_state`: Spielzustand, Spezies, eigene Zelle, Patch
- `scan_surroundings`: Zellen, Brocken und Stoffwolken in der Nähe
