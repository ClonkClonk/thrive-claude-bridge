# ClaudeBridge

Mod-Schnittstelle, mit der Claude Thrive spielt. Gebaut gegen Thrive 2.0.0.0 (Steam, .NET 10, Commit 4595d2a).

## Stand: Etappe 1 (Hallo Welt)
- Zeigt oben links "ClaudeBridge aktiv (localhost:47811)" im Spiel.
- Antwortet auf `http://localhost:47811/ping` mit JSON (Szene, Laufzeit).

## Bauen
Referenz-DLLs aus `<Thrive>/data_Thrive_windows_x86_64/` (Thrive, GodotSharp, Arch, Arch.LowLevel) nach `refs/` legen, dann:

    dotnet build src/ClaudeBridge -c Release -p:ThriveRefs=<refs>

## Installieren
`ClaudeBridge.dll` und `thrive_mod.json` nach `%APPDATA%\Thrive\mods\ClaudeBridge\`, Thrive neu starten, unter Extras > Modifikationen aktivieren.
