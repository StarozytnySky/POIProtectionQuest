# POI Protection Quest (PPQ)

**Release:** 0.1.0-alpha07

**ModInfo version:** 0.1.0.7 (numeric format required by 7 Days to Die)
**Target:** 7 Days to Die 3.5.0
**Runtime:** C# / ModAPI / HarmonyX
**Deployment:** dedicated server; optional XML-only client HUD modlet

PPQ reserves the concrete POI assigned to an active quest. The owner, members of the owner's party, recognized allies, and permitted administrators may interact with the protected POI. Other players may enter the area but are denied supported loot, block-damage, and block-activation operations.


## Alpha05 server-role initialization fix

- `InitMod` no longer treats an early `ConnectionManager.IsServer == false` value as proof that the assembly is running on a client. `InitMod` executes before the game session has started, so that value can be premature.
- PPQ captures `ModEvents.GameStarting` (`AsServer`) and waits for `ModEvents.GameStartDone` before starting the server runtime.
- If the server session has started but `ConnectionManager.IsServer` is not ready yet, startup is retried at a throttled one-second interval from `GameUpdate`.
- Harmony patches, quest tracking, chat commands and player-disconnect handlers are installed only after server authority is confirmed. The runtime becomes globally available only after Harmony installation completes, so a failed patch bootstrap cannot leave a falsely initialized partial runtime.
- A real client session leaves the server runtime inactive and is logged as such after `GameStartDone`.


## Alpha07 access-state HUD and public Buffs API

- Replaced the shared protected/locked status symbols with two distinct player-facing states: `ppq_access_granted` and `ppq_access_denied`.
- Granted access uses a green hammer symbol; denied access uses a red skull symbol. Both use native game UI symbols and require no custom image files on clients.
- Status text now states explicitly whether the player may loot, damage, and interact with the protected POI.
- The notification manager removes both current status buffs before switching state and also clears legacy alpha06 buff identifiers, preventing stale icons after an upgrade.
- Buff application and removal now call the public `EntityPlayer.Buffs` API directly. Reflection is no longer used for `AddBuff`/`RemoveBuff`.
- The remaining reflection-based game integration has not been removed blindly: exact public member signatures for world player enumeration, quest internals, prefab resolution, party/alliance relationships, and admin permissions must be compiled against the target 3.5.0 dedicated-server assemblies before replacing those compatibility probes.

## Alpha06 quest detection and HUD lease refresh

- Automatic activation now listens to the dedicated server's vanilla `QuestEventManager.QuestLockPOI` call. This is emitted when the player activates the rally marker at the selected POI and the game starts its POI lock/reset sequence; PPQ resolves the actual `PrefabInstance` through `DynamicPrefabDecorator.GetPrefabFromWorldPos` and creates the lease immediately. Merely accepting the quest at the trader is not the POI-lock event.
- `QuestEventManager.QuestUnlockPOI` is observed after vanilla removes a quester. PPQ starts the 10-second grace period only after the vanilla `QuestLockInstance` has no remaining questers, so a shared party quest does not lose protection when only one member finishes. If the prefab lookup temporarily fails during reset, PPQ checks the captured prefab instance only when that owner has one unambiguous active quest source.
- Event-created leases are refreshed every 2 seconds and remain memory-only. The server quest-journal scan remains as a compatibility fallback and reads `Quest.PositionData` (`POIPosition` / `POISize`) when it can resolve a quest target independently.
- Stable POI keys are based on exact world bounds, so manual and quest-created leases identify the same location and two buildings with the same prefab name remain independent.
- Quest tracking checks the game's `CurrentState`. `InProgress` renews a fallback journal lease; `ReadyForTurnIn` means the POI objective is complete, so renewal stops and the configured 10-second completion grace period begins.
- Quest scans log a summary every 30 seconds, including online players, journals, quest entries, in-progress quests, resolved POI targets and active POIs. Unresolved quest targets log the inspected journal and quest members once for diagnosis.
- HUD buffs use `stack_type=replace` with a 10-second duration. The server refreshes the buff when about 7 seconds remain (with the 2-second scan cadence, normally at roughly 6 seconds remaining), so the icon does not expire and disappear between refreshes.
- Existing configuration files using the previous 5-second buff default are migrated in memory to the 10-second duration when the new refresh-threshold attribute is absent.

## Alpha02 compile fixes

- ModAPI lifecycle callbacks now use the required `ref` event-data parameters.
- Harmony protection prefixes are resolved explicitly as `MethodInfo` instances before patch registration.
- The `/ppq unlock all` loop uses a distinct local variable to avoid a C# scope collision.
- Nullable player-data values are checked before party/team identifier comparison.

## Protection lease lifecycle

The default values implement the agreed timing:

| Setting | Default | Behavior |
|---|---:|---|
| `DurationSeconds` | 10 | Current protection lease lifetime |
| `RefreshIntervalSeconds` | 2 | How often active quest leases are renewed |
| `CompletionGraceSeconds` | 10 | Extra protection after a quest completes or is abandoned |
| `CleanupIntervalSeconds` | 1 | How often expired leases are removed |
| `BuffDurationSeconds` | 10 | HUD buff duration |
| `BuffRefreshRemainingSeconds` | 7 | Reapply the buff when this many seconds remain |

Leases exist **only in memory**. PPQ does not serialize them to disk and never restores them after a server restart. If the quest owner disconnects, their quest leases are removed immediately, as requested, rather than entering the completion grace period. Quest completion/abandonment stops renewal and leaves the POI protected for the configured grace period.

## Project layout

```text
POIProtectionQuest/
├── ModInfo.xml
├── Config/
│   ├── ppq.xml
│   └── buffs.xml
├── ClientHUD/
│   ├── ModInfo.xml
│   └── Config/buffs.xml
├── src/
│   ├── PPQ.Core/             # Runtime-independent lease engine
│   └── PPQ.Game/             # ModAPI, Harmony, game integration
└── tests/PPQ.Core.SmokeTests/
```

The game project links the core source files into one `POIProtectionQuest.dll`, so the server mod does not need a second PPQ helper DLL.

## Build

Install a .NET SDK and build against the managed assemblies from the exact game installation used by the server. PPQ does not bundle game assemblies or Harmony.

PowerShell:

```powershell
.\build.ps1 -GameDir "D:\Steam\steamapps\common\7 Days To Die Dedicated Server"
```

Or directly:

```powershell
dotnet build .\src\PPQ.Game\PPQ.Game.csproj -c Release -p:GameDir="D:\Steam\steamapps\common\7 Days To Die Dedicated Server"
```

The project expects these files:

```text
<GameDir>\7DaysToDieServer_Data\Managed\Assembly-CSharp.dll
<GameDir>\7DaysToDieServer_Data\Managed\LogLibrary.dll
<GameDir>\7DaysToDieServer_Data\Managed\UnityEngine.CoreModule.dll
<GameDir>\7DaysToDieServer_Data\Managed\netstandard.dll
<GameDir>\Mods\0_TFP_Harmony\0Harmony.dll
```

The build output is written to `dist/Mods/POIProtectionQuest/`. Copy that folder into the dedicated server's `Mods` directory. Keep the server's `0_TFP_Harmony` mod installed.

Run the pure lease-engine smoke tests with:

```powershell
.\run-core-tests.ps1
```

## Client HUD notifications

The server DLL and protection logic are server-side. The optional `ClientHUD` directory is an **XML-only** modlet containing the two custom buff definitions used for the left-side HUD indicator. Copy `ClientHUD` into each player's `Mods` directory and rename it to `POIProtectionQuest-HUD` (or keep its folder name). Players do not install the PPQ C# DLL.

If the client HUD modlet is not installed, the server whisper/chat fallback remains enabled and still informs the player when they enter a protected POI or attempt a denied action. The icon rendering must be verified with a clean client in an actual multiplayer session.

## Configuration

Edit `Config/ppq.xml` on the server and use `/ppq reload` to apply changes.

- `General.Enabled`: master switch.
- `Protection.ProtectBlockDamage`: block damage and block mutation hooks.
- `Protection.ProtectLootContainers`: loot-container hooks.
- `Protection.ProtectBlockActivation`: block activation hooks.
- `Protection.DenyUnresolvedPlayerRequests`: optional fail-closed mode when the target POI is known but the responsible player cannot be extracted from a game method. Leave `false` unless the server has been tested with the exact game build; fail-closed mode may block non-player/system writes if an integration signature is not recognized.
- `Access.AllowOwner`, `AllowParty`, `AllowAllies`, `AllowAdmins`: access policy.
- `Access.AdminPermissionLevel`: maximum numeric permission level that is treated as administrator (7DTD level `0` is the highest privilege).
- Party and ally checks use reflective player/party/persistent-player-data adapters. Their exact member layout must be confirmed against the dedicated server's `Assembly-CSharp.dll` before production use.
- `ProtectionLease`: lease and grace-period timing.
- `Notifications`: buff and chat fallback settings. `BuffDurationSeconds` and `BuffRefreshRemainingSeconds` control the seamless status indicator. The buff XML uses `stack_type=replace`, which resets the existing timer rather than discarding refresh attempts.
- `Administration.ManualLockDurationSeconds`: default duration for `/ppq lock`.

## Administrator chat commands

Commands are consumed by the server and are not broadcast:

| Command | Description |
|---|---|
| `/ppq status` | Runtime and active lease summary |
| `/ppq list` | List protected POIs and expiry times |
| `/ppq inspect` | Inspect the POI at the administrator's position |
| `/ppq lock` | Manually reserve the POI at the administrator's position |
| `/ppq unlock` | Release the POI at the administrator's position |
| `/ppq unlock all` | Release all active POI reservations |
| `/ppq reload` | Reload `Config/ppq.xml` |
| `/ppq help` | Show command help |

Manual locks are also memory-only and expire automatically.

## Current integration boundaries

This alpha06 source update is not a verified binary release. The 7DTD game assemblies and a .NET compiler are not available in the authoring environment, so this project has **not** been compiled or run against a live server here. The source and XML received static checks only.

Several integration points are intentionally resolved reflectively and logged at startup/runtime:

1. Automatic quest activation uses `QuestEventManager.QuestLockPOI` / `QuestUnlockPOI`, and resolves POI bounds through `DynamicPrefabDecorator.GetPrefabFromWorldPos`. The `QuestJournal.quests` / `Quest.PositionData` path remains a fallback and is reported in scan diagnostics.
2. Party/alliance relationship members exposed by the current game build.
3. Block/loot hook argument layouts used to identify both the world position and the player responsible for the request.

If a quest target cannot be resolved, PPQ logs the quest members it inspected and does not guess from the owner's current position. If a Harmony operation does not expose a recognized position/actor pair, it follows `DenyUnresolvedPlayerRequests` (fail-open by default). This prevents the first build from indiscriminately blocking server-generated world changes, but means the hook coverage must be validated on the exact server build before relying on PPQ as an anti-griefing boundary.

The project targets 7DTD 3.5.0 and uses its ModAPI/Harmony integration shape. Rebuild and re-check targets after game updates.

## Validation checklist for a live server

- Start a dedicated server and confirm `[PPQ] GameStarting received; AsServer=True`, `[PPQ] GameStartDone received`, `[PPQ] Initialized`, and `[PPQ] Server runtime started` in `output_log` / server log.
- Activate a trader quest at its rally marker and confirm `[PPQ] Quest POI lease started from QuestEventManager` and the right prefab bounds in `/ppq list`.
- Confirm the left HUD status counts from 10 seconds down and refreshes around 6–8 seconds remaining without disappearing.
- Confirm another player cannot loot containers, damage blocks, or activate protected blocks.
- Confirm owner, party members, allies, and administrators can interact.
- Complete or abandon the quest and confirm the lease remains for 10 seconds, then expires.
- Disconnect the owner during an active quest and confirm immediate release.
- Restart the server and confirm no leases are restored.
- Test the optional HUD modlet on a clean client and test chat fallback without it.
- Test two identical prefab names at different coordinates to confirm they remain independent leases.
