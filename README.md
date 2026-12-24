# ClaudeBridge

Mod-Schnittstelle, mit der Claude Thrive spielt. Gebaut gegen Thrive 2.0.0.0 (Steam, .NET 10, Commit 4595d2a).

## Stand: Etappe 4 (Editor)
Der Mod zeigt oben links "ClaudeBridge aktiv (localhost:47811, Etappe 2)" und bietet diese Endpunkte (nur lesend):

| Endpunkt | Inhalt |
| --- | --- |
| `/ping` | Läuft der Mod, aktuelle Szene |
| `/state` | Pause, Spezies, eigene Zelle (Gesundheit, Stoffe, Fortpflanzung, Kolonie), aktueller Patch |
| `/surroundings?radius=80` | Zellen, Brocken und Stoffwolken in der Nähe |

| `/autopilot`, `/events` | Status des Autopiloten, letzte Ereignisse |

Steuernde Endpunkte brauchen den Zugangsschlüssel aus `mods/ClaudeBridge/bridge_token.txt` (wird bei jedem Spielstart neu erzeugt) als `?token=`:

| Endpunkt | Wirkung |
| --- | --- |
| `/control/take`, `/control/release` | Steuerung übernehmen (Tastatur wird ignoriert) oder zurückgeben |
| `/pause`, `/resume` | Spiel pausieren oder fortsetzen |
| `/goal?mode=gather&compounds=Ammonia,Phosphates` | Ziel für den Autopiloten: idle, gather, hunt, wander, move_to (x, z) |
| `/action?name=toxin` | Fähigkeit wie per Taste: toggle_engulf, toxin, siderophore, toggle_mucocyst, eject_engulfed, toggle_binding, unbind_all |
| `/settings?pauseOnThreat=true&checkpointSeconds=60` | Wann automatisch pausiert wird |

Editor (Mikroben):

| Endpunkt | Wirkung |
| --- | --- |
| `/editor/enter` | Editor betreten, sobald die Fortpflanzung fertig ist |
| `/editor/state` | MP, Membran, Organellen (Hex q, r), freigeschaltete Teile, Auto-Evo-Bericht |
| `/editor/positions?organelle=flagellum` | Gültige Plätze für ein Organell |
| `/editor/place?organelle=…&q=…&r=…&rotation=…` | Organell setzen |
| `/editor/remove?q=…&r=…` | Organell entfernen |
| `/editor/membrane?membrane=…` | Membran wechseln |
| `/editor/patches`, `/editor/migrate?patch=ID` | Erreichbare Patches mit Stoffwerten, Umzug |
| `/editor/undo`, `/editor/redo` | Rückgängig, wiederholen |
| `/saves/load?name=DATEI.thrivesave` | Vorhandenen Spielstand laden |
| `/editor/finish` | Editor verlassen (`allowNegativeAtp=true` nur bewusst) |

Der Autopilot flieht immer vor Zellen, die groß genug sind, um mich zu fressen. Der MCP-Server in `mcp/` macht daraus Werkzeuge für Claude.

## Bauen
Referenz-DLLs aus `<Thrive>/data_Thrive_windows_x86_64/` (Thrive, GodotSharp, Arch, Arch.LowLevel) nach `refs/` legen, dann:

    dotnet build src/ClaudeBridge -c Release -p:ThriveRefs=<refs>

## Installieren
`ClaudeBridge.dll` und `thrive_mod.json` nach `%APPDATA%\Thrive\mods\ClaudeBridge\`, Thrive neu starten, unter Extras > Modifikationen aktivieren.
