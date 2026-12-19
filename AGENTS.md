# Agent guide: Trade Region mode

This file gives an AI agent (or a new contributor) the context of the **Trade Region** work on this
fork without needing the original conversation.

> **Keep this file up to date.** Whenever you change the design, add or move files, finish or start a
> task, learn something non-obvious about the game or the toolchain, or change how to build or test,
> update the matching section here in the same commit. The next agent has nothing else to go on. The rest of the repository is the upstream
[CS2 Multiplayer Mod](https://github.com/Rollocraft/CS2MultiplayerMod); read its `README.md` for the
mod in general.

## Goal

Upstream lets several players build **one shared city** (the host streams its world, every action is
replicated). This branch adds a second session mode, **Trade Region**:

- every player plays **their own city** (their own save, nothing is streamed or replicated);
- the cities **trade with each other**: electricity, fresh water, sewage and goods;
- the host is the authority that settles the trade and broadcasts the result.

The work is meant to become a **pull request to upstream**. Keep the diff reviewable, follow the
existing code style, and do not refactor unrelated upstream code.

- Fork: https://github.com/Duell10111/CS2MultiplayerMod, branch `feature/trade-mode` (git remote
  `origin`). Commit author for this repo is set locally to `Duell10111` with the GitHub noreply
  address; do not replace it with a personal e-mail.
- Upstream: https://github.com/Rollocraft/CS2MultiplayerMod (git remote `upstream`). A feature
  request issue was opened there; no answer yet. Rebase on `upstream/master` before opening the PR.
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

**Goods** (`Game/Trade/GoodsTrade.cs`): 32 tradable resources are appended to `TradeResource`
(indices 3..34, `TradeResources.FirstGoods`), named exactly like `Game.Economy.Resource` and mapped
by name (left out: money, mail, garbage, meals, lodging, entertainment, recreation). The same market,
coordinator and messages carry them; nothing goods-specific is on the wire.
- Flow source: `CityProductionStatisticSystem.GetCityResourceUsages(Consumer.ImportExport, resource)`,
  a smoothed per-day rate (the vanilla production statistics). Assumed sign: **positive = export**
  (`GoodsTrade.ExportSign`). Sampled per 128-frame tick like the utilities, so `raw / 2048` is an
  amount of goods.
- Price: vanilla goods trade money goes to **companies**, never to the treasury. Per unit the host
  takes `EconomyUtils.GetMarketPrice` and the trade costs from
  `TradeSystem.GetBestTradePriceAmongTypes(resource, All, import?, cityModifiers)`: vanilla export =
  market - export cost, vanilla import = market + import cost, each cost capped at the market price.
  Matched goods thus split the saved transport costs between seller and buyer, **booked into both
  treasuries** (a design choice: new money for the region, like a trade agreement).
- If the price lookup throws, goods settle at price 0 (matched, no money) and one warning is logged.
- Neither the sign, the per-day unit, nor the meaning of `GetBestTradePriceAmongTypes` (cost only vs.
  full price) could be confirmed from code (see pitfalls); verify them in game first.

## Session gating

In a trade region (`MultiplayerSession.IsTradeRegion`):

- the handshake carries `SessionMode` (`HandshakeResponse.Mode`, protocol version bumped to 85,
  86 with goods, 87 with city cards and visits, 88 with the live ticker);
- no world is streamed (`BeginWorldSync` and resync requests are refused, `WorldResyncSystem` idles);
- nothing is replicated (`GameplaySyncReady` and `SimulationSyncEnabled` are false);
- autosave stays on;
- the session **survives world changes**: a client may join from the main menu and then load its
  own city (`GameExit.HandleWorldTransition` / `PumpGameExit` skip the leave logic);
- a shared-city host disconnects a peer that sends trade, city-card, visit or ticker messages.

## City cards and visits

Every player sees the other cities of the region and can visit a look-only copy of one.

**City cards** (`CityInfoMessage`, `MessageType` 19): `TradeCitySystem` (UIUpdate) sends this city's
card every 15 s: name, population and happiness (`Population` on the city entity), treasury
(`PlayerMoney`), milestone (`MilestoneLevel`), whether visits are allowed (`Setting.TradeAllowVisits`,
toggled in the trade view), whom the player is visiting, and a ~400x225 JPEG of the main camera view
(`ScreenCaptureHelper` -> blit to ARGB32 -> `EncodeToJPG`, needs `UnityEngine.ImageConversionModule`).
The picture is taken 8 s after a city opens, then every 5 min or on the "New picture" button, and is
sent only when its version changes (cap 160 KiB, must start with the JPEG magic). The host stamps the
sender, relays to the others, keeps the latest card per player with its picture and replays all cards
to every join (`FinalizeJoin` -> `ReplayCityInfos`); a leave is broadcast as `Present = false`.
Received pictures are written to `%TEMP%\CS2MP-Cities\<playerId>-<version>.jpg` and shown through a UI
host location (`UIManager.defaultUISystem.AddHostLocation("cs2mp-cities", ...)`, URL
`coui://cs2mp-cities/<file>`); see `Game/MultiplayerService/TradeCities.cs`.

**Visits** (`VisitControlMessage` 20, `VisitChunkMessage` 21, session part in
`Core/Session/MultiplayerSession/Visit.cs`): the visitor asks the host, the host opens a route with a
transfer id and asks the visited player, who answers Accepted/Refused (a reason code, localized on the
visitor's side) and then streams an isolated copy of the open city (`SaveIsolatedSnapshot`, the same
temporary-database save the world sync uses, so the player's saves and Continue Game stay untouched).
The host forwards each 256 KiB slice to the visitor and keeps nothing; clients upload at 2 MiB/s, below
the host's per-client byte budget. One upload per player at a time, one request per 5 s, routes time
out after 180 s. Game part (`Game/MultiplayerService/TradeVisit.cs`), states Requesting -> Downloading
-> SavingOwn -> LoadingVisit -> Visiting -> Returning:
- the own city is saved to the user save `_CS2MP_VisitReturn_<CityName>_` (letters/digits only,
  replaced on every visit, visible in Load Game as the fallback after a crash);
- the copy is staged as `_MP_TradeVisit_<localPlayerId>_` via `JoinMapLoader.StageAndLoad(..., name,
  claimLoad: false)` (the loader is parameterized by name now) and deleted after the return;
- while away: autosave paused (own flags, independent of upstream's), the default tool forced every
  frame (no building), the sampler and trade reports idle, settled money kept in
  `TradeRegionSystem._deferredMoney` and booked once the own city is open again (also after the
  session ended), and the card repeats the own city's last figures with `VisitingPlayerId`;
- the simulation keeps running in the copy (it is never saved);
- our own loads are claimed with `_visitExpectLoad` in `HandleWorldTransition`; any other load or the
  main menu while away ends the visit and tells the player the return save's name;
- the in-game banner (`UI/src/mods/visit-banner.tsx`, registered on `"Game"`) shows progress, the way
  back and errors.

## Live ticker and visible trade

Feedback from the first in-game test: cards and visits work but feel asynchronous. So the region now
shows what happens in the other cities as it happens, and who trades with whom.

**Ticker events** (`RegionEventMessage`, `MessageType` 22, session part `RegionEvents.cs`):
`RegionEventSystem` (ModificationEnd, the last point a new building carries `Created`) reports buildings
the player placed (`Created` + `Building`, no `Owner`/`Temp`/`Deleted`, zone-grown left out via
`Game17Types.IsZoneGrown`) and buildings that start burning (`Game.Events.OnFire`, scanned once a
second). It is quiet for 10 s after a city opens (a loaded city's buildings are no news), ignores more
than 40 new buildings in one frame, merges one kind placed within 4 s into one event with a count, and
sends at most one event per 2.5 s. The subject is the prefab name; each receiver translates it
(`Assets.NAME[<prefab>]`, falling back to the id). The host stamps the sender, relays to everyone else,
keeps nothing, and allows a burst of 6 per client with one more every 2 s (token bucket on `Peer`).

**Ticker lines** (`Game/MultiplayerService/RegionTicker.cs`): besides those events, the city cards are
compared with the previous card of the same player (`TickerFromCard`): milestone up, population passing
1k/2.5k/5k/10k/..., a city opened, a visit started. The first card of a player says nothing (join,
replay). After every settlement this city gets one line per trade partner (the two largest, then
"and N more"). Lines live 15 s, at most 5; buildings, fires, milestones, population and cities also go to
the session feed. `UI/src/mods/region-ticker.tsx` shows them top right in game; a toggle in the trade
view (`Setting.TradeShowTicker`) hides them.

**Who traded with whom** (`Core/Trade/TradeLinks.cs`): the market pools every resource, so a settlement
only lists what each city sold and bought. `TradeLinks.Split` divides each seller's amount over the
buyers in proportion to what they bought (the market's own pro-rata rule), with each side's share of the
price advantage. Display only, nothing is booked from it. The trade panel JSON carries it as `links`,
`trade-map.tsx` draws the cities on an ellipse (own city at the bottom) with a line per seller -> buyer
(thickness = money moved, color = main resource) and dots moving along it, and every city card shows
what this city supplies to and gets from that city.

## Where the code is

| Area | Files |
|---|---|
| Mode | `Core/Session/Contract/SessionMode.cs`, `MultiplayerConfig.Mode`, `Setting.TradeRegion` |
| Protocol | `Core/Protocol/Messages/Trade/*`, `MessageType` 17/18 (trade), 19 (city card), 20/21 (visit), 22 (ticker event), `MessageCodec`, `ProtocolConstants` |
| Market (game-free) | `Core/Trade/TradeResource.cs`, `RegionalMarket.cs`, `TradeCoordinator.cs`, `TradeLinks.cs` (who supplied whom, display only) |
| Session plumbing | `Core/Session/MultiplayerSession/Trade.cs`, `CityInfo.cs`, `Visit.cs`, `RegionEvents.cs`, `Transport.cs`, `ISessionObserver.cs` |
| Game systems | `Game/Trade/TradeSamplerSystem.cs`, `Game/Trade/TradeRegionSystem.cs`, `Game/Trade/TradeCitySystem.cs` (own city card and picture), `Game/Trade/RegionEventSystem.cs` (ticker events of the own city), registered in `Mod.cs`; `Game/Trade/GoodsTrade.cs` (goods mapping, sampling, prices) |
| Status and UI | `Game/MultiplayerService/Trade.cs`, `TradeCities.cs` (cards, pictures), `TradeVisit.cs` (visits), `RegionTicker.cs` (ticker lines), `Ui/Status.cs`, `MultiplayerUISystem.cs` (`regionTicker`, `tradeShowTicker`, `setTradeShowTicker`, `tradeState`, `tradeRegion`, `setTradeRegion`, `tradeCities`, `tradeVisit`, `tradeAllowVisits`, `setTradeAllowVisits`, `visitCity`, `cancelVisit`, `returnFromVisit`, `dismissVisitError`, `refreshCityPreview`) |
| Front end | `UI/src/mods/trade-panel.tsx`, `trade-cities.tsx` (city cards), `trade-map.tsx` (region map with moving trade dots), both rendered above the trade panel, `visit-banner.tsx`, `region-ticker.tsx` (in-game ticker); `mp-hub.tsx` adds the host toggle and a `"trade"` hub view, opened by a money icon in the panel header (shown only while `tradeState` is non-empty) |
| Strings | `Localization/locales/en.properties`, `de.properties` (`CS2MP.Trade.*`, `CS2MP.UI.Trade.*`, `CS2MP.UI.Cities.*`, `CS2MP.UI.Visit.*`, `CS2MP.Visit.*`, `CS2MP.UI.TradeMap.*`, `CS2MP.Ticker.*`) |
| Tests | `tests/CS2MultiplayerMod.NetworkTests/TradeChecks.cs`, `CityVisitChecks.cs` |

Rules from upstream that apply: `MessageType` is append-only; every new message needs a size cap in
`MessageCodec`; bump `ProtocolVersion` on any wire change; `Core` must stay free of game references
so it can be tested on .NET 9.

## Build and test (local machine)

- Toolchain: the CS2 modding toolchain (env vars `CSII_*`), Node 22, .NET SDK. `build-local.ps1`
  (local only, git-excluded) loads the env vars, sets `DOTNET_ROLL_FORWARD=Major` (ModPostProcessor
  targets .NET 6), runs `npm ci` if needed and builds. `-Test` runs NetworkTests, which need a .NET 9 SDK
  (only .NET 8 is installed system-wide; install .NET 9 or run them with a portable SDK via
  `DOTNET_ROOT`). Workaround without .NET 9: a throwaway copy of the test csproj outside the repo with
  `net8.0`, `EnableDefaultCompileItems=false` and absolute `Compile` includes (tests, `Core/**`,
  `SessionFeed.cs`); `dotnet run -c Release` there passes.
- Looking into game code: no decompiler is set up (installing/running ILSpy was refused once; ask
  the maintainer before trying again). Reflection works for signatures, but PowerShell 5.1 (.NET
  Framework) cannot load many `Game.dll` types (default interface methods); use a tiny .NET 8 console
  app with `Assembly.LoadFrom` and an `AssemblyResolve` handler pointing at `CSII_MANAGEDPATH`.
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
- Test builds for friends: `package-test.ps1` (local only, git-excluded) runs `build-local.ps1
  -Release` and packs the deployed mod folder plus a German install guide (`ANLEITUNG.txt`, text
  lives in the script) into `build\CS2MultiplayerMod-<version>-<commit>.zip` (git-ignored). It refuses
  uncommitted changes unless `-AllowDirty`; `-NoBuild` packs the last Release build. `-Publish`
  (never with uncommitted changes) copies the ZIP to `builds/` of the **private** repo
  `..\CS2Multiplayer-Build` (GitHub `Duell10111/CS2Multiplayer-Build`, temporary, to be deleted
  later), unpacks the newest build into `CS2MultiplayerMod/` at that repo's root (testers clone the
  repo into their Mods folder and update with `git pull`; `.gitattributes` `* -text` keeps files
  byte-identical), rewrites its `README.md` (newest build, git/ZIP install, guide, list), commits and pushes; `-NoPush` stops
  after the commit. Only share privately and only once upstream allows it (license).

## Manual test setup

The Steam and the Microsoft Store/Xbox editions run side by side on one PC: one hosts, the other joins
via `127.0.0.1:25001` (Direct connection; the Xbox edition has no Steam relay). Both must be on the
same game version and the same DLC set (the handshake enforces it). Both share one save folder and
one log folder (`...\Cities Skylines II\Logs`), so **load different cities** in each, and read
`CS2MultiplayerMod.log` / `CS2MP-flight.log` with both roles mixed. Trade lines start with
`Trade region`, `Trade report`, `Trade period`.

For trade to happen, one city must export and another import the same resource over the map edge
(a power line or pipe to an outside connection).

## Units and display

- A vanilla trade tick (128 simulation frames) is 1/2048 of an in-game day. Raw samples are rates
  summed over ticks, so `raw * 24 / 2048` (`TradeSamplerSystem.HoursPerSample`) is an amount over
  game hours: **kWh** for electricity, shown as m³ for water and sewage.
- The trade panel's "your city now" shows **average rates** for the current period
  (`raw / ticks`, kW/MW, matching the vanilla info views). Settlements show **amounts** (kWh/MWh, m³).
- Money per settlement is tiny for small flows: about 8 kW of import gives ~13 kWh per 30 s and
  rounds to 0 money. Test with imports of several MW to see real amounts.
- Goods: rates in "your city now" are units per day (top 8 goods by volume, own section); amounts
  are `raw / 2048` units, shown without a unit. Goods icons use `Media/Game/Resources/<id>.svg`
  (unverified path), names the game's `Resources.TITLE[<id>]`. The host logs goods prices for every
  matched good (`Trade period N goods (price per unit) ...`).
- The host logs every city's reported flows with each settlement (`Trade period N settled for ...`),
  which is the first thing to read when trade "does not work".

## Status and open work

Done: mode and handshake, gating, market, coordinator, protocol, sampler, settlement, treasury
booking, status line, trade tab, host toggle, de/en strings, codec, market and session tests.

Verified in game (Steam host + Xbox client, 2026-12-18): joining from the main menu and then loading
a city keeps the session; settlements run every 30 s for both cities; electricity was matched
(about 13 kWh per period from an exporting city to one importing 8 kW); the trade tab shows the data.

Goods trade implemented (2026-12-18, committed 2026-12-19): compiles, UI type-checks, NetworkTests
pass (with new goods/size checks), **not run in game yet**.

City cards and visits implemented (committed 2026-12-19): compiles, builds and deploys, UI
type-checks, NetworkTests pass (new `CityVisitChecks`: codec, relay, replay, cooldowns, visit routes
with host and clients, cancel, leave), **not run in game yet**. Verify first: the picture (colors,
orientation, whether `coui://cs2mp-cities/` serves it), the figures, a full visit both ways (client
visits host, host visits client), the hitch on the visited side while it saves, the return save in
Load Game, deferred money after a visit, and what happens when the copy needs assets the visitor
lacks. The upstream log lines of `JoinMapLoader` still say "host world" during a visit.
First in-game test by the maintainer (2026-12-19): "seems to work", but it felt asynchronous; no details
reported on the single points above.

Live ticker and visible trade implemented (committed 2026-12-19): compiles, builds, UI type-checks,
NetworkTests pass (new `RegionEventChecks`: codec, relay and stamping, rate limit, shared-city punt,
`TradeLinks` split), **not run in game yet**. Verify first: building
events appear for placed service buildings only (not for zone growth, not on load, not for upgrades),
the translated building names, fire events, milestone/population lines, the ticker position against
the game HUD, the map animation (Cohtml re-rendering every 50 ms) and its layout in the hub width.

Not yet verified: a settlement with real money (multi-MW import), water and sewage trade, more than
two players, a client leaving and rejoining mid-period. Goods: the `ImportExport` sign (compare the
trade tab with the vanilla production/outside-connection view of a city that clearly imports e.g.
oil), the per-day unit, the size of the goods prices in the host log, the icon path.

Pitfalls already hit (do not repeat):
- A trade panel placed in the hub's top block (below the player list) is hidden behind the chat;
  use its own view.
- `long.MinValue` as a "refresh now" timestamp overflows `now - last`; use a flag.
- Rounding amounts to whole raw/2048 units hid small trades; keep decimals.

Ideas / next steps:
- goods: a setting to scale or switch off goods money; actually moving goods (feeding the buyer's
  companies) would need game patches;
- a strict cap so a city cannot "sell" more than it physically exports (currently re-pricing only);
- show trade partners and prices in the panel; a history chart;
- visits: start at the visited player's camera position, a cached copy for several visitors in a
  row;
- a button that opens Load Game when connected without a city;
- report upstream's `tools/` `.gitignore` bug separately.

## Working agreements

- The maintainer of this fork communicates in **German**; code, comments and commit messages are
  English.
- Do not commit or push without being asked. Push only to `origin` (the fork), never to `upstream`.
- Never build or deploy while `Cities2.exe` runs; ask the maintainer to close both games first.
- Keep local-only files (`Directory.Build.targets`, `build-local.ps1`, `package-test.ps1`,
  `UI/tools/`) out of commits.
