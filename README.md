# NPMC Launcher

> An unofficial third-party launcher for **Minecraft: Java Edition**.

**Project status: early development.** The launcher is licensed under AGPL-3.0.
See [third-party notices](THIRD-PARTY-NOTICES.md) for bundled components.

---

## What NPMC Launcher is

NPMC Launcher is a personal, non-commercial desktop launcher for Minecraft: Java Edition on
Windows, written in C# (.NET 8) with an Avalonia UI.

Current features include:

- **Version installation** — installing and updating Minecraft: Java Edition directly from
  Mojang's official metadata and file endpoints, with an optional user-selectable acceleration
  mirror for users on slow international connections.
- **Instance management** — multiple isolated game directories, so mods, resource packs and
  shader packs never mix between versions.
- **Launch configuration** — custom window size, JVM heap limits, per-instance Java selection
  and additional JVM arguments.
- **Mod, resource pack, shader and data pack discovery** — searching and installing from the
  Modrinth public API (CurseForge with a user-supplied API key), with dependency resolution for
  mods. Data packs are installed into the selected world's `datapacks/` folder, since they only
  apply per world.
- **Microsoft account sign-in** — standard OAuth 2.0 device authorization flow, described below.

## Repository layout

- `src/NPMC.Launcher.App` — Avalonia desktop UI (the launcher window and its view models)
- `src/NPMC.Launcher.Core` — version metadata, rule evaluation, path layout, launch arguments
- `src/NPMC.Launcher.Infrastructure` — downloads, Modrinth / CurseForge, accounts, storage, modpacks
- `src/NPMC.Launcher.Cli` — command-line entry points (probe / install / runtime / launch)
- `tests/` — Core and App tests
- `tools/` — build, publish and signing helpers
- `docs/` — architecture notes and session verification records (repository only)

### Build on Windows

Install the .NET 8 SDK and run these commands from the repository root.
The global.json file selects an installed 8.0 SDK even when .NET 11 is available.

    dotnet --version
    dotnet build NPMC.Launcher.sln -c Release -m:1
    dotnet test NPMC.Launcher.sln -c Release --no-build -m:1

The repository workflow `.github/workflows/windows.yml` runs these checks on Windows
for pushes, pull requests and manual runs. It needs no game account or signing key.
It does not publish or upload artifacts.

### Optional unsigned packaging

Use a fresh output directory. The script packages the current working sources,
including local edits. Review the archive before distributing it.

    .\tools\publish.ps1 -NoSign -OutDir dist/verification

Use PowerShell 7 for publishing. Distribute the complete output directory, including
LICENSE, licenses/, THIRD-PARTY-NOTICES.md, SOURCE.txt and SOURCE.zip. The archive
contains the corresponding working sources, including Java files and build scripts.
The public build excludes the paused P2P module.

The normal .NET build embeds the four supplied skin agent JARs. To rebuild those JARs
first, set JAVA_HOME to a JDK 17 installation. Under .data/libraries use the Maven
directory layout for org.ow2.asm:asm:9.11, com.google.guava:guava:17.0 and 33.3.1-jre
(Maven Central), and com.mojang:authlib:1.5.21 and 7.0.63 (libraries.minecraft.net).
Run .\tools\skin-agent\build.ps1 before building the solution. The two implementation
JARs embed ASM. Authlib and Guava are compile-time inputs only.

### Download performance

The default ceiling is 32 parallel requests, configurable from 1 to 64. The same value caps
HTTP connections per server. Existing explicit settings are preserved. Changes apply
to the next installation. Proxy and timeout changes still require a restart.

The client, libraries, log configuration and asset index can download concurrently.
Assets wait for their index. All branches share one request limit. SHA1 is checked
while writing a temporary file, before replacing the destination. Game file requests
allow 30 seconds for response headers, 15 seconds of idle time per read, and up to
three attempts across permitted sources. Cancellation stops retries.

Under 下载源, the optional 智能选择 mode probes the official host and the configured
third-party HTTPS mirror on the first missing, hash-verified file per host. It requests
up to 32 KiB from each. Actual verified file transfers then guide routing per host.
After warm-up, a 20% lower estimated transfer cost switches the preferred source.
One in 64 files samples the alternate. Three consecutive failures, a bad hash or
HTTP 429/503 suspend primary use for 30 seconds, followed by a trial request.
Fallback remains available if the preferred source fails. Smart stage logs show
bytes and failures by source. Rates divide bytes by summed attempt durations,
so concurrent per-source rates do not add up to the overall download speed.
Probes share a four-second deadline. Metadata stays on the official source.
With 复用游戏文件, choose an existing game root containing assets, libraries or
versions. A matching SHA1 is required for each local copy. 清除 forgets the path.
The CLI equivalents are `npmc install 26.4 --source smart --reuse-from "D:\Games\.minecraft"`.
Both options are off by default.

An installation temporarily halves its request ceiling after HTTP 429/503 or a burst
of three network errors in five seconds. Successful transfers gradually restore it.
Fabric and Quilt resolve duplicate library paths once and fetch dependencies in parallel.

Game clients, libraries, assets and Java runtime files with a known SHA1 and size
from 8 MiB to 16 GiB can use 2 MiB HTTP ranges. Each file borrows up to four slots
from the same budget. Completed parts survive interruption in cache/tmp/ranges
under the launcher data directory. Retry the installation to resume. Startup cache
cleanup can discard old checkpoints. The assembled file must match the expected
size and SHA1 before it replaces the destination. Unsupported ranges fall back to
a full transfer. During assembly, allow space for both parts and the complete file.

During a game installation the launcher samples transfer speed every 500 ms.
Stage summaries in data/logs/launcher.log (portable mode) report elapsed time,
average speed and extra file requests, including retries on the same source and
switches to another source. Transfer volume counts response body bytes read by the
file downloader, including failed attempts. Cache hits, source probes, metadata API requests and
downloads performed inside external installers do not add to the byte counter.

### Data directories

On a fresh portable desktop launch, `data/` holds settings, account records, caches
and logs. `minecraft/` holds instances, runtimes and shared game files. Existing
single-root installations keep their layout. The desktop app also remembers explicitly
selected roots. Use `--root <directory> --no-remember` for an isolated desktop test.
The desktop main window with an explicit root and the CLI with `--root` both use
a single directory for configuration and game files.

## Authentication

NPMC Launcher uses a **public client** (native application) Entra application with the
**device authorization grant**. No client secret is used.

The flow is the standard Minecraft authentication chain:

| Step | Endpoint |
| --- | --- |
| 1 | `login.microsoftonline.com/consumers/oauth2/v2.0/devicecode` — scope `XboxLive.signin offline_access` |
| 2 | `POST https://user.auth.xboxlive.com/user/authenticate` |
| 3 | `POST https://xsts.auth.xboxlive.com/xsts/authorize` — RelyingParty `rp://api.minecraftservices.com/` |
| 4 | `POST https://api.minecraftservices.com/authentication/login_with_xbox` |
| 5 | `GET https://api.minecraftservices.com/entitlements/mcstore` — verify game ownership |
| 6 | `GET https://api.minecraftservices.com/minecraft/profile` |

The Microsoft refresh token is stored only on the local machine, encrypted with Windows DPAPI
(`DataProtectionScope.CurrentUser`). The CurseForge API key can be supplied via CURSEFORGE_API_KEY
or saved to %APPDATA%\NPMC-Launcher\curseforge.key using Windows user DPAPI.
When read, a legacy plaintext key is migrated in place. An environment override takes
precedence and leaves the file untouched.

## Offline profiles and network services

An offline profile or the default Player identity can start the game without Microsoft
sign-in. Offline launches without a saved Microsoft game profile show a reminder
and a link to the [official store](https://www.minecraft.net/zh-hans/store/minecraft-java-bedrock-edition-pc).
Select “下次不再提示” and continue offline to hide this reminder for both the app and CLI
when both use the same data directory. Cancelling or closing the window saves no preference.
A saved profile suppresses the reminder and does not certify current ownership.
Use a valid game license. Servers enforcing online authentication require an authenticated
session. A server's configuration does not grant a game license.

This repository does not distribute the game client or assets. New configurations use
Mojang download endpoints by default. Selecting BMCLAPI, smart mode or enabling fallback may send
download requests to a third party. Existing explicit fallback settings are preserved.
Mirror diagnostics can contact both sources. Modrinth, CurseForge, loader repositories
and skin services receive requests as their features are used. Remote services may see
the IP address and requested identifiers or queries. The configured CurseForge key is
used for CurseForge API requests.

## Trademarks and affiliation

NPMC Launcher is an independent, unofficial project. It is **not affiliated with, endorsed by,
sponsored by or otherwise connected to Mojang Studios or Microsoft**.

"Minecraft" is a trademark of Mojang Synergies AB. Mojang Studios and Microsoft are not
responsible for this software or for any damage it may cause.

## Tech stack

- C# / .NET 8 (LTS)
- Avalonia 11 (MVVM)
- System.Text.Json and System.Net.Http

## License

The launcher's own source code in `src/` is licensed under the
[GNU Affero General Public License v3.0](LICENSE). If you distribute a modified version, or run
one as a network service, the AGPL requires you to make the corresponding source available.
