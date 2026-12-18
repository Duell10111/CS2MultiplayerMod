using System;
using System.Collections.Generic;
using System.Text;
using CS2MultiplayerMod.Core.Diagnostics;
using CS2MultiplayerMod.Core.Protocol.Messages;
using CS2MultiplayerMod.Core.Session;
using CS2MultiplayerMod.Core.Trade;
using CS2MultiplayerMod.Game.Diagnostics;
using CS2MultiplayerMod.Localization;
using Game;
using Game.City;
using Game.Prefabs;
using Unity.Entities;

namespace CS2MultiplayerMod.Game.Trade
{
    /// <summary>
    /// The trade region on this machine, pumped every UI frame (so it keeps working while the game is
    /// paused):
    /// <list type="bullet">
    /// <item>every <see cref="ReportIntervalMs"/> it reports what <see cref="TradeSamplerSystem"/> measured;</item>
    /// <item>on the host it collects every city's reports and settles them every
    /// <see cref="SettleIntervalMs"/> at prices taken from the host's outside trade parameters;</item>
    /// <item>it books this city's share of each settlement into its treasury;</item>
    /// <item>it publishes a snapshot for the trade panel (<see cref="MultiplayerService.TradeJson"/>).</item>
    /// </list>
    /// Idle outside a trade region.
    /// </summary>
    public sealed partial class TradeRegionSystem : GameSystemBase
    {
        public const long ReportIntervalMs = 10_000;
        public const long SettleIntervalMs = 30_000;

        /// <summary>
        /// Where between the vanilla export price (0) and import price (1) the regional price sits. Halfway
        /// shares the advantage of trading with a player evenly between seller and buyer.
        /// </summary>
        public const float SellerShare = 0.5f;

        private const long PanelRefreshMs = 1000;

        private static readonly string[] ResourceKeys = { "electricity", "water", "sewage" };

        private readonly TradeCoordinator _coordinator = new TradeCoordinator();
        private readonly List<TradeReportMessage> _reports = new List<TradeReportMessage>();
        private readonly List<TradeSettlementMessage> _settlements = new List<TradeSettlementMessage>();
        private readonly List<int> _departures = new List<int>();
        private Observer _observer;
        private TradeSamplerSystem _sampler;
        private CityConfigurationSystem _city;
        private EntityQuery _moneyQuery;
        private EntityQuery _tradeParameterQuery;

        private bool _active;
        private long _sequence;
        private long _lastReportMs;
        private long _lastSettleMs;
        private long _lastAppliedPeriod;
        private long _lastPanelMs = long.MinValue;
        private long _sessionMoney;

        // What this city reported since the last settlement it received: the panel's "this period".
        private readonly TradeFlow[] _periodFlows = new TradeFlow[TradeResources.Count];

        /// <summary>The most recent settlement this machine received, for the trade panel.</summary>
        public TradeSettlementMessage LastSettlement { get; private set; }

        protected override void OnCreate()
        {
            base.OnCreate();
            _sampler = World.GetOrCreateSystemManaged<TradeSamplerSystem>();
            _city = World.GetOrCreateSystemManaged<CityConfigurationSystem>();
            _moneyQuery = GetEntityQuery(ComponentType.ReadWrite<PlayerMoney>());
            _tradeParameterQuery = GetEntityQuery(ComponentType.ReadOnly<OutsideTradeParameterData>());
        }

        protected override void OnDestroy()
        {
            Detach();
            base.OnDestroy();
        }

        protected override void OnUpdate()
        {
            MultiplayerService service = Mod.Service;
            MultiplayerSession session = service?.Session;
            if (session == null || session.Status != SessionStatus.Connected || !session.IsTradeRegion)
            {
                if (_active) Deactivate(service);
                return;
            }

            if (!_active) Activate(service);
            long now = service.NowMs;

            for (int i = 0; i < _departures.Count; i++) _coordinator.Forget(_departures[i]);
            _departures.Clear();
            if (session.Role == SessionRole.Host)
                for (int i = 0; i < _reports.Count; i++) _coordinator.Submit(_reports[i]);
            _reports.Clear();

            if (now - _lastReportMs >= ReportIntervalMs)
            {
                _lastReportMs = now;
                SendReport(session);
            }

            if (session.Role == SessionRole.Host && now - _lastSettleMs >= SettleIntervalMs)
            {
                _lastSettleMs = now;
                Settle(session);
            }

            // Settling above may have queued the host's own copy; it is applied in this same frame.
            for (int i = 0; i < _settlements.Count; i++) Apply(service, session, _settlements[i]);
            _settlements.Clear();

            if (now - _lastPanelMs >= PanelRefreshMs)
            {
                _lastPanelMs = now;
                service.SetTradeJson(BuildPanelJson(session, now));
            }
        }

        private void Activate(MultiplayerService service)
        {
            _active = true;
            _coordinator.Reset();
            _lastAppliedPeriod = 0;
            _sessionMoney = 0;
            LastSettlement = null;
            ClearPeriodFlows();
            service.SetTradeStatus(null);
            _lastReportMs = service.NowMs;
            _lastSettleMs = service.NowMs;
            _lastPanelMs = long.MinValue;
            _sampler.TakeSamples(); // nothing traded before the session counts
            if (_observer == null)
            {
                _observer = new Observer(this);
                service.Session.AddObserver(_observer);
            }
            SyncLog.Event(LogTopic.Session, "Trade region active: reporting every " + ReportIntervalMs / 1000 +
                " s" + (service.Session.Role == SessionRole.Host
                    ? ", settling every " + SettleIntervalMs / 1000 + " s."
                    : "."));
        }

        private void Deactivate(MultiplayerService service)
        {
            _active = false;
            _coordinator.Reset();
            _reports.Clear();
            _settlements.Clear();
            _departures.Clear();
            service?.SetTradeJson("");
            Detach();
        }

        private void Detach()
        {
            if (_observer == null) return;
            Mod.Service?.Session.RemoveObserver(_observer);
            _observer = null;
        }

        private void SendReport(MultiplayerSession session)
        {
            TradeFlow[] flows = _sampler.TakeSamples();
            bool any = false;
            for (int r = 0; r < flows.Length; r++) any |= flows[r].Export != 0 || flows[r].Import != 0;
            if (!any) return;

            var report = new TradeReportMessage
            {
                Sequence = ++_sequence,
                CityName = _city.cityName ?? "",
                Flows = flows,
            };
            if (!session.SendTradeReport(report)) return;

            for (int r = 0; r < flows.Length; r++)
            {
                _periodFlows[r].Export += flows[r].Export;
                _periodFlows[r].Import += flows[r].Import;
            }
            SyncLog.Detail(LogTopic.Session, "Trade report #" + report.Sequence + ": electricity out " +
                Units(flows[0].Export) + " in " + Units(flows[0].Import) + ", water out " +
                Units(flows[1].Export) + " in " + Units(flows[1].Import) + ", sewage capacity " +
                Units(flows[2].Export) + " sent out " + Units(flows[2].Import) + ".");
        }

        private void Settle(MultiplayerSession session)
        {
            if (_coordinator.PendingCount == 0) return;
            TradeSettlementMessage settlement = _coordinator.Settle(CurrentPrices());
            if (settlement == null) return;
            session.BroadcastTradeSettlement(settlement);
            SyncLog.Event(LogTopic.Session, "Trade period " + settlement.Period + " settled for " +
                settlement.Entries.Count + " cit" + (settlement.Entries.Count == 1 ? "y" : "ies") + ".");
        }

        /// <summary>
        /// The host's outside trade prices, per raw sample (see <see cref="TradeSamplerSystem.RawPerUnit"/>),
        /// so the market can price raw amounts directly.
        /// </summary>
        private TradePrice[] CurrentPrices()
        {
            var prices = new TradePrice[TradeResources.Count];
            if (_tradeParameterQuery.IsEmptyIgnoreFilter) return prices;
            OutsideTradeParameterData p = _tradeParameterQuery.GetSingleton<OutsideTradeParameterData>();
            float k = 1f / TradeSamplerSystem.RawPerUnit;
            prices[(int)TradeResource.Electricity] = TradePrice.Between(
                p.m_ElectricityExportPrice * k, p.m_ElectricityImportPrice * k, SellerShare);
            prices[(int)TradeResource.FreshWater] = TradePrice.Between(
                p.m_WaterExportPrice * k, p.m_WaterImportPrice * k, SellerShare);
            // Spare treatment capacity earns nothing in vanilla; sending sewage out costs the sewage price.
            prices[(int)TradeResource.Sewage] = TradePrice.Between(
                0f, p.m_SewageExportPrice * k, SellerShare);
            return prices;
        }

        private void Apply(MultiplayerService service, MultiplayerSession session, TradeSettlementMessage settlement)
        {
            if (settlement.Period <= _lastAppliedPeriod) return;
            _lastAppliedPeriod = settlement.Period;
            LastSettlement = settlement;
            ClearPeriodFlows();
            _lastPanelMs = long.MinValue; // refresh the panel now

            TradeSettlementEntry mine = settlement.Find(session.LocalPlayerId);
            if (mine == null)
            {
                // Other cities traded, this one moved nothing over its outside connections.
                service.SetTradeStatus(L10n.F("CS2MP.Trade.StatusIdle", settlement.Period));
                return;
            }

            if (mine.MoneyDelta != 0 && !_moneyQuery.IsEmptyIgnoreFilter)
            {
                Entity entity = _moneyQuery.GetSingletonEntity();
                PlayerMoney money = EntityManager.GetComponentData<PlayerMoney>(entity);
                money.Add((int)Math.Max(int.MinValue, Math.Min(int.MaxValue, mine.MoneyDelta)));
                EntityManager.SetComponentData(entity, money);
            }
            _sessionMoney += mine.MoneyDelta;

            string summary = Describe(mine);
            if (summary != null) service.AppendTradeActivity(summary);
            service.SetTradeStatus(summary != null
                ? L10n.F("CS2MP.Trade.StatusLast", settlement.Period, summary)
                : L10n.F("CS2MP.Trade.StatusNoMatch", settlement.Period));
            SyncLog.Event(LogTopic.Session, "Trade period " + settlement.Period + ": " +
                (summary ?? "nothing matched with other players") + " (money " + mine.MoneyDelta + ").");
        }

        private void ClearPeriodFlows()
        {
            for (int r = 0; r < _periodFlows.Length; r++) _periodFlows[r] = default;
        }

        private static string Units(long raw) => ((long)(raw / TradeSamplerSystem.RawPerUnit)).ToString("N0");

        private static long UnitsOf(long raw) => (long)(raw / TradeSamplerSystem.RawPerUnit);

        /// <summary>One line for the session feed, or null when this city traded nothing with players.</summary>
        private static string Describe(TradeSettlementEntry entry)
        {
            var parts = new List<string>();
            AddPart(parts, entry, TradeResource.Electricity, "CS2MP.Trade.Sold", "CS2MP.Trade.Bought",
                "CS2MP.Trade.Electricity");
            AddPart(parts, entry, TradeResource.FreshWater, "CS2MP.Trade.Sold", "CS2MP.Trade.Bought",
                "CS2MP.Trade.Water");
            AddPart(parts, entry, TradeResource.Sewage, "CS2MP.Trade.SewageTaken", "CS2MP.Trade.SewageHanded",
                "CS2MP.Trade.Sewage");
            if (parts.Count == 0) return null;
            string money = (entry.MoneyDelta >= 0 ? "+" : "") + entry.MoneyDelta.ToString("N0");
            return L10n.F("CS2MP.Trade.Settled", string.Join(", ", parts), money);
        }

        private static void AddPart(List<string> parts, TradeSettlementEntry entry, TradeResource resource,
            string soldKey, string boughtKey, string nameKey)
        {
            int r = (int)resource;
            long sold = UnitsOf(entry.Sold[r]);
            long bought = UnitsOf(entry.Bought[r]);
            if (sold > 0) parts.Add(L10n.F(soldKey, L10n.T(nameKey), sold.ToString("N0")));
            if (bought > 0) parts.Add(L10n.F(boughtKey, L10n.T(nameKey), bought.ToString("N0")));
        }

        /// <summary>
        /// The trade panel's snapshot:
        /// <c>{isHost, period, nextSettle, sessionMoney, lastMoney, own:[{out,in}x3],
        /// cities:[{name, player, local, sold:[x3], bought:[x3], money}]}</c>, amounts in game units.
        /// </summary>
        private string BuildPanelJson(MultiplayerSession session, long now)
        {
            var sb = new StringBuilder(512);
            bool host = session.Role == SessionRole.Host;
            long nextSettle = host ? Math.Max(0, (SettleIntervalMs - (now - _lastSettleMs)) / 1000) : -1;
            TradeSettlementEntry mine = LastSettlement?.Find(session.LocalPlayerId);

            sb.Append("{\"isHost\":").Append(host ? "true" : "false")
              .Append(",\"period\":").Append(LastSettlement != null ? LastSettlement.Period : 0)
              .Append(",\"nextSettle\":").Append(nextSettle)
              .Append(",\"sessionMoney\":").Append(_sessionMoney)
              .Append(",\"lastMoney\":").Append(mine != null ? mine.MoneyDelta : 0)
              .Append(",\"resources\":[");
            for (int r = 0; r < ResourceKeys.Length; r++)
            {
                if (r > 0) sb.Append(',');
                sb.Append('"').Append(ResourceKeys[r]).Append('"');
            }
            sb.Append("],\"own\":[");
            for (int r = 0; r < _periodFlows.Length; r++)
            {
                if (r > 0) sb.Append(',');
                sb.Append("{\"out\":").Append(UnitsOf(_periodFlows[r].Export))
                  .Append(",\"in\":").Append(UnitsOf(_periodFlows[r].Import)).Append('}');
            }
            sb.Append("],\"cities\":[");
            if (LastSettlement != null)
            {
                for (int i = 0; i < LastSettlement.Entries.Count; i++)
                {
                    TradeSettlementEntry e = LastSettlement.Entries[i];
                    if (i > 0) sb.Append(',');
                    sb.Append("{\"name\":");
                    SessionFeed.AppendJsonString(sb, string.IsNullOrEmpty(e.CityName) ? e.PlayerName : e.CityName);
                    sb.Append(",\"player\":");
                    SessionFeed.AppendJsonString(sb, e.PlayerName ?? "");
                    sb.Append(",\"local\":").Append(e.PlayerId == session.LocalPlayerId ? "true" : "false")
                      .Append(",\"sold\":[");
                    for (int r = 0; r < TradeResources.Count; r++)
                        sb.Append(r > 0 ? "," : "").Append(UnitsOf(e.Sold[r]));
                    sb.Append("],\"bought\":[");
                    for (int r = 0; r < TradeResources.Count; r++)
                        sb.Append(r > 0 ? "," : "").Append(UnitsOf(e.Bought[r]));
                    sb.Append("],\"money\":").Append(e.MoneyDelta).Append('}');
                }
            }
            sb.Append("]}");
            return sb.ToString();
        }

        /// <summary>Session callbacks arrive on the game thread from the session pump; they only queue.</summary>
        private sealed class Observer : SessionObserver
        {
            private readonly TradeRegionSystem _system;
            public Observer(TradeRegionSystem system) => _system = system;

            public override void OnTradeReportReceived(TradeReportMessage report) => _system._reports.Add(report);

            public override void OnTradeSettlementReceived(TradeSettlementMessage settlement) =>
                _system._settlements.Add(settlement);

            public override void OnPeerLeft(Peer peer, string reason) => _system._departures.Add(peer.PlayerId);
        }
    }
}
