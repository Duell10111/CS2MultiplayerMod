# Agent guide: Trade Region mode

This file gives an AI agent (or a new contributor) the context of the **Trade Region** work on this
fork without needing the original conversation. The rest of the repository is the upstream
[CS2 Multiplayer Mod](https://github.com/Rollocraft/CS2MultiplayerMod); read its `README.md` for the
mod in general.

## Goal

Upstream lets several players build **one shared city** (the host streams its world, every action is
replicated). This branch adds a second session mode, **Trade Region**:

- every player plays **their own city** (their own save, nothing is streamed or replicated);
- the cities **trade with each other**: electricity, fresh water and sewage today, goods later;
- the host is the authority that settles the trade and broadcasts the result.

The work is meant to become a **pull request to upstream**. Keep the diff reviewable, follow the
existing code style, and do not refactor unrelated upstream code.

- Fork: https://github.com/Duell10111/CS2MultiplayerMod, branch `feature/trade-mode`.
- Upstream: https://github.com/Rollocraft/CS2MultiplayerMod. A feature request issue was opened there.
- **License:** upstream's custom non-commercial license forbids redistributing the mod without
  permission. Never publish builds (Paradox Mods, releases, uploads); contributing via PR is allowed.

## How trade works (design)

Vanilla outside trade keeps running unchanged: each city still exports/imports over its map-edge
connections and pays/earns vanilla prices. The mod only **re-prices** the part that another player's
city could have covered:

1. `TradeSamplerSystem` (GameSimulation, interval 128, offset 127, right after the vanilla
   `ElectricityTradeSystem` (offset 126) and `WaterTradeSystem` (offset 62)) adds each tick's flow
   rates into a buffer while connected to a trade region.
2. `TradeRegionSystem` (UIUpdate, runs while paused) sends a `TradeReportMessage` every **10 s** and,
   on the host, settles every **30 s** through `TradeCoordinator` -> `RegionalMarket.Settle`.
3. Per resource, each city's flow is netted (export minus import). The region's total surplus is
   matched **pro rata** against its total shortfall (rounding down).
4. Matched units are re-priced at a regional price between the vanilla export and import price
   (`SellerShare = 0.5`, the midpoint):
   - seller gets `sold * (regional - vanillaExport)` on top of what vanilla paid it;
   - buyer gets `bought * (vanillaImport - regional)` back.
   This is money-neutral across the region.
5. The host broadcasts a `TradeSettlementMessage`; every machine books its own `MoneyDelta` into the
   `PlayerMoney` singleton, writes a session-feed line, and updates the trade panel.

Prices come from the host's `OutsideTradeParameterData` and are converted per raw sample by
`1 / 2048` (`TradeSamplerSystem.RawPerUnit`; vanilla bills `rate / 2048 * price` per tick).

**Sewage:** a vanilla city can only send sewage out (and pays `m_SewageExportPrice`), never take
any in. So sewage is traded on paper: the export side is a city's **spare treatment capacity**
(`WaterStatisticsSystem.sewageCapacity - sewageConsumption`), the import side is its `sewageExport`.
Its vanilla export price is 0. The helper city's plants do not actually treat more water.

## Session gating

In a trade region (`MultiplayerSession.IsTradeRegion`):

- the handshake carries `SessionMode` (`HandshakeResponse.Mode`, protocol version bumped to 85);
- no world is streamed (`BeginWorldSync` and resync requests are refused, `WorldResyncSystem` idles);
- nothing is replicated (`GameplaySyncReady` and `SimulationSyncEnabled` are false);
- autosave stays on;
- the session **survives world changes**: a client may join from the main menu and then load its
  own city (`GameExit.HandleWorldTransition` / `PumpGameExit` skip the leave logic);
- a shared-city host disconnects a peer that sends trade messages.

## Where the code is

| Area | Files |
|---|---|
| Mode | `Core/Session/Contract/SessionMode.cs`, `MultiplayerConfig.Mode`, `Setting.TradeRegion` |
| Protocol | `Core/Protocol/Messages/Trade/*`, `MessageType` 17/18, `MessageCodec`, `ProtocolConstants` |
| Market (game-free) | `Core/Trade/TradeResource.cs`, `RegionalMarket.cs`, `TradeCoordinator.cs` |
| Session plumbing | `Core/Session/MultiplayerSession/Trade.cs`, `Transport.cs`, `ISessionObserver.cs` |
| Game systems | `Game/Trade/TradeSamplerSystem.cs`, `Game/Trade/TradeRegionSystem.cs`, registered in `Mod.cs` |
| Status and UI | `Game/MultiplayerService/Trade.cs`, `Ui/Status.cs`, `MultiplayerUISystem.cs` (`tradeState`, `tradeRegion`, `setTradeRegion`) |
| Front end | `UI/src/mods/trade-panel.tsx` (panel below the player list), toggle in `mp-hub.tsx` |
| Strings | `Localization/locales/en.properties`, `de.properties` (`CS2MP.Trade.*`, `CS2MP.UI.Trade.*`) |
| Tests | `tests/CS2MultiplayerMod.NetworkTests/TradeChecks.cs` |

Rules from upstream that apply: `MessageType` is append-only; every new message needs a size cap in
`MessageCodec`; bump `ProtocolVersion` on any wire change; `Core` must stay free of game references
so it can be tested on .NET 9.

## Build and test (local machine)

- Toolchain: the CS2 modding toolchain (env vars `CSII_*`), Node 22, .NET SDK. `build-local.ps1`
  (local only, git-excluded) loads the env vars, sets `DOTNET_ROLL_FORWARD=Major` (ModPostProcessor
  targets .NET 6), runs `npm ci` if needed and builds. `-Test` runs NetworkTests, which need a .NET 9
  SDK.
- `Directory.Build.targets` (local only, git-excluded) swaps the net48 reference `mscorlib` for the
  game's one (`MSCORLIBPath`). Without it `ReadOnlySpan<T>` fails to compile. A side effect is that
  `Queue<T>` becomes ambiguous, so the trade code uses `List<T>`.
- `UI/tools/css-presence.js` must exist (copied from the toolchain template; upstream's `.gitignore`
  ignores `tools/`).
- **Never build while `Cities2.exe` is running.** The deploy step wipes the Mods folder
  (`%LOCALAPPDATA%Low\Colossal Order\Cities Skylines II\Mods\CS2MultiplayerMod`) and fails halfway.
  Check `tasklist` first. While the game runs, only compile (`dotnet msbuild -t:Compile`) and
  type-check the UI (`npx tsc --noEmit` and `node check-cohtml-styles.cjs` in `UI/`).
- Unit checks: `dotnet run --project tests/CS2MultiplayerMod.NetworkTests -c Release` (loopback,
  no game needed).

## Manual test setup

The Steam and the Microsoft Store/Xbox editions run side by side on one PC: one hosts, the other joins
via `127.0.0.1:25001` (Direct connection; the Xbox edition has no Steam relay). Both must be on the
same game version and the same DLC set (the handshake enforces it). Both share one save folder and
one log folder (`...\Cities Skylines II\Logs`), so **load different cities** in each, and read
`CS2MultiplayerMod.log` / `CS2MP-flight.log` with both roles mixed. Trade lines start with
`Trade region`, `Trade report`, `Trade period`.

For trade to happen, one city must export and another import the same resource over the map edge
(a power line or pipe to an outside connection).

## Status and open work

Done: mode and handshake, gating, market, coordinator, protocol, sampler, settlement, treasury
booking, status line, trade panel, host toggle, de/en strings, codec, market and session tests.

Not yet verified in game: an actual settlement between two cities, and the panel layout.

Ideas / next steps:
- goods trade (companies' outside trade; much larger scope);
- a strict cap so a city cannot "sell" more than it physically exports (currently re-pricing only);
- show trade partners and prices in the panel; a history chart;
- a button that opens Load Game when connected without a city;
- report upstream's `tools/` `.gitignore` bug separately.

## Working agreements

- The maintainer of this fork communicates in **German**; code, comments and commit messages are
  English.
- Do not commit or push without being asked. Never push to `origin` (upstream).
- Keep local-only files (`Directory.Build.targets`, `build-local.ps1`, `UI/tools/`) out of commits.
