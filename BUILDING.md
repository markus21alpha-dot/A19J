# Build A19J 0.3.0

Use matching Nuclear Option 0.35 managed assemblies, the game's BepInEx 5 core assemblies, Blueprinter 2.2.1, and Microsoft's Roslyn 4.14 compiler. Game and dependency binaries are not redistributed in this source package.

Download the official Microsoft.Net.Compilers.Toolset 4.14.0 NuGet package, extract it outside the game directory, and supply its `tasks/net472/csc.exe` path:

```powershell
./build.ps1 -GamePath 'C:\path\to\Nuclear Option' -CompilerPath 'C:\tools\roslyn\tasks\net472\csc.exe' -BlueprinterPath 'C:\path\to\Blueprinter_2.2.1.dll'
./audit.ps1 -GamePath 'C:\path\to\Nuclear Option'
```

The deterministic compiler emits `build/A19J.dll`. The static audit reviews direct calls, assembly dependencies and native imports in the plugin; it is not a universal safety guarantee.

The three source files include explicit developer-only checks activated by `A19J_VALIDATE=1`, `A19J_VALIDATE_SPAWN=1`, or `A19J_VALIDATE_MULTIPLAYER` roles. Ordinary gameplay does not enable them. The test hook suppresses dedicated-server auto-start, rejects Steam transport startup, binds managed UDP to IPv6 loopback, and exits its own process. Do not set these variables for ordinary play.

The missing-offer test suppresses the compatibility offer in a test client; it is not a test with the entire A19J DLL physically absent. Multiplayer validation uses two processes on one PC and does not establish two-PC Steam interoperability.
