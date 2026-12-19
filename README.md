# ClaudeBridge

Mod-Schnittstelle, mit der Claude Thrive spielt. Gebaut gegen Thrive 2.0.0.0 (Steam, .NET 10, Commit 4595d2a).

## Stand: Etappe 2 (Zustand lesen)
Der Mod zeigt oben links "ClaudeBridge aktiv (localhost:47811, Etappe 2)" und bietet diese Endpunkte (nur lesend):

| Endpunkt | Inhalt |
| --- | --- |
| `/ping` | Läuft der Mod, aktuelle Szene |
| `/state` | Pause, Spezies, eigene Zelle (Gesundheit, Stoffe, Fortpflanzung, Kolonie), aktueller Patch |
| `/surroundings?radius=80` | Zellen, Brocken und Stoffwolken in der Nähe |

Der MCP-Server in `mcp/` macht daraus Werkzeuge für Claude.

## Bauen
Referenz-DLLs aus `<Thrive>/data_Thrive_windows_x86_64/` (Thrive, GodotSharp, Arch, Arch.LowLevel) nach `refs/` legen, dann:

    dotnet build src/ClaudeBridge -c Release -p:ThriveRefs=<refs>

## Installieren
`ClaudeBridge.dll` und `thrive_mod.json` nach `%APPDATA%\Thrive\mods\ClaudeBridge\`, Thrive neu starten, unter Extras > Modifikationen aktivieren.
