# A-19J — Jet-Powered Brawler

The A-19 Brawler trades its propellers for twin conventional jets while keeping its familiar cockpit, armour and weapons. A-19J is a separate aircraft; the original A-19 stays available.

**Development prerelease · v0.3.0 · Nuclear Option 0.35 / Unity 6 · Single-player and multiplayer**

[Download A19J.dll](https://github.com/markus21alpha-dot/A19J/releases/download/v0.3.0/A19J.dll) · [Release and full package](https://github.com/markus21alpha-dot/A19J/releases/tag/v0.3.0) · [Project page](https://markus21alpha-dot.github.io/A19J/) · [Report an issue](https://github.com/markus21alpha-dot/A19J/issues)

![A-19J model preview](A19J-rear.png)

*Model render. In-game appearance and lighting vary.*

## AI Disclaimer

AI assistance was used to write the mod code, create the custom procedural exhaust geometry, repair compatibility, and help assemble, compile, test and document the mod. The original aircraft, cockpit and reused game assets belong to Shockfront Studios and are loaded from the user's game. Extracted game assets and dependency binaries are not distributed.

## Update for Nuclear Option 0.35

Version 0.3.0 adapts A-19J to the Unity 6 game update. It fixes the moved aircraft LOD group, replaces the old engine audio hookup with separate spool/intake sources, and adds the new directional aircraft airflow/exhaust mix with native cockpit/exterior sound switching. The developer checks now use the updated network loader and factory production API.

Thrust, weapons, fuel, balance and the procedural exhaust geometry are unchanged. Use the older releases only with their documented 0.34 game branch.

## Install and play with a friend

1. Close Nuclear Option. Install **BepInEx 5 Mono x64** and [Blueprinter 2.2.1](https://github.com/nikkorap/NOBlueprinter-Releases/releases/tag/2.2.1) or later compatible version.
2. Update A19J in NOMM when its catalog offers **0.3.0 for Nuclear Option 0.35**, or download [A19J.dll](https://github.com/markus21alpha-dot/A19J/releases/download/v0.3.0/A19J.dll) directly.
3. Put the DLL in `Nuclear Option/BepInEx/plugins/A19J/`. Keep one A19J DLL and one Blueprinter DLL. Back up/remove old duplicate copies from enabled or disabled plugin folders before managing the installation through NOMM. The full ZIP contains the plugin folder, matching source, documentation and checks; dependencies are separate downloads.
4. Restart the game and mission. A-19J appears where A-19 is available, subject to faction stock, restrictions, airbase and rank rules.

**The host and every joining player need A19J 0.3.0, compatible Blueprinter, and matching aircraft/weapon mods.** The mod uses native aircraft replication and checks the A19J version and ordered aircraft catalog before mission transfer. The game's Steam, build, password and ban checks remain in place. Mods are not downloaded automatically onto joining players' PCs.

The [NOMM catalog](https://kopterbuzz.github.io/NOMNOM/) discovers release assets automatically. Its game compatibility and descriptive metadata are maintained separately. Check the version and game version actually shown by the manager; use the GitHub release if its catalog has not refreshed yet.

## Faction stock

Existing missions without an explicit A19J supply entry offer A-19J as a conversion of the faction's A-19 airframes. Both show the same real stock count. Requesting either consumes one shared airframe; native factories replenish the pool, including queued A-19J requests. An authored A19J entry, including zero, remains independent. Stock changes are server-owned and replicated through the native supply dictionary; shared stock inherits A-19 restrictions.

## Aircraft

- Two conventional 48 kN jets with native spool, fuel, sound and infrared behaviour.
- Complete exhaust housings, metal lips and recessed interiors at close and distant LODs.
- Original A-19 cockpit, weapons, armour and fuel layout.
- No afterburners or thrust vectoring.

Native thrust falls off above 235 m/s and reaches zero at 282 m/s. The displayed 920 km/h maximum is a design target; handling and combat balance remain under development.

## Validation and limits

The exact 0.3.0 DLL passed native offline spawning, inventory/consumption, factory production, queued replacements, explicit stock/zero, restrictions and a restrained two-engine run-up. Local audio references and native cockpit/exterior clip switching passed. Separate native host/client processes in Free Flight - Heartland verified late joining, matching aircraft identity, two remote jets, stock and RPM replication, and despawning. A mismatched protocol and an absent compatibility offer were rejected before remote mission/player spawn.

These are two-process loopback UDP tests on one PC. Separate two-PC Steam play, extended flight handling, combat balance and other mod combinations remain untested. Headless checks verify mesh/LOD/audio wiring, not rendered appearance or the audible mix. See [test-report.json](test-report.json), [validation-evidence.txt](validation-evidence.txt) and [code-audit.json](code-audit.json).

## Source and credits

Matching source: [A19JPlugin.cs](A19JPlugin.cs), [A19JNetworking.cs](A19JNetworking.cs), [A19JMultiplayerValidation.cs](A19JMultiplayerValidation.cs). [BUILDING.md](BUILDING.md) explains compilation, the limited static audit, and explicit developer test switches. The source rebuilds to the tested DLL.

Original mod code and procedural exhaust geometry: **markus21alpha-dot**, developed with AI assistance. [MIT licence](LICENSE) covers original mod content only. Nuclear Option and its assets belong to Shockfront Studios; see [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md). This is an unofficial community mod.
