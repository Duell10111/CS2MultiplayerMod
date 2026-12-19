using System;
using System.Collections.Generic;
using System.Globalization;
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
using Game.SceneFlow;
using Game.Simulation;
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

        /// <summary>Most goods named in one session-feed line; the rest are counted.</summary>
        private const int MaxGoodsInFeed = 4;

        private static readonly string[] UtilityKeys = { "electricity", "water", "sewage" };

        private readonly TradeCoordinator _coordinator = new TradeCoordinator();
        private readonly List<TradeReportMessage> _reports = new List<TradeReportMessage>();
        private readonly List<TradeSettlementMessage> _settlements = new List<TradeSettlementMessage>();
        private readonly List<int> _departures = new List<int>();
        private Observer _observer;
        private TradeSamplerSystem _sampler;
        private CityConfigurationSystem _city;
        private CitySystem _citySystem;
        private ResourceSystem _resourceSystem;
        private TradeSystem _tradeSystem;
        private bool _goodsPriceFailed;
        private EntityQuery _moneyQuery;
        private EntityQuery _tradeParameterQuery;

        private bool _active;
        private long _sequence;
        private long _lastReportMs;
        private long _lastSettleMs;
        private long _lastAppliedPeriod;
        private long _lastPanelMs;
        private bool _panelDirty = true;
        private long _sessionMoney;

        // Money settled while this player visits another city: booked once the own city is open again.
        private long _deferredMoney;

        // What this city reported since the last settlement it received: the panel's "this period".
        private readonly TradeFlow[] _periodFlows = new TradeFlow[TradeResources.Count];
        private int _periodTicks;

        /// <summary>Most trade partners named in the ticker after one settlement.</summary>
        private const int MaxTickerPartners = 2;

        /// <summary>Most resources named per partner in one ticker line.</summary>
        private const int MaxTickerParts = 4;

        // Who delivered what to whom in the last settlement (estimated, for display).
        private List<TradeLink> _links = new List<TradeLink>();

        /// <summary>The most recent settlement this machine received, for the trade panel.</summary>
        public TradeSettlementMessage LastSettlement { get; private set; }

        protected override void OnCreate()
        {
            base.OnCreate();
            _sampler = World.GetOrCreateSystemManaged<TradeSamplerSystem>();
            _city = World.GetOrCreateSystemManaged<CityConfigurationSystem>();
            _citySystem = World.GetOrCreateSystemManaged<CitySystem>();
            _resourceSystem = World.GetOrCreateSystemManaged<ResourceSystem>();
            _tradeSystem = World.GetOrCreateSystemManaged<TradeSystem>();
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
            // Booked even after the session ended: the money was earned while visiting another city.
            if (_deferredMoney != 0 && service != null && !service.TradeVisitAway && OwnCityOpen() &&
                BookMoney(_deferredMoney))
            {
                SyncLog.Event(LogTopic.Session, "Trade region: booked " + _deferredMoney +
                    " settled while visiting another city.");
                _deferredMoney = 0;
            }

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
                // Nothing to report while visiting: the open world is another player's city.
                if (!service.TradeVisitAway) SendReport(session);
            }

            if (session.Role == SessionRole.Host && now - _lastSettleMs >= SettleIntervalMs)
            {
                _lastSettleMs = now;
                Settle(session);
            }

            // Settling above may have queued the host's own copy; it is applied in this same frame.
            for (int i = 0; i < _settlements.Count; i++) Apply(service, session, _settlements[i]);
            _settlements.Clear();

            if (_panelDirty || now - _lastPanelMs >= PanelRefreshMs)
            {
                _lastPanelMs = now;
                _panelDirty = false;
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
            _links = new List<TradeLink>();
            ClearPeriodFlows();
            service.SetTradeStatus(null);
            _lastReportMs = service.NowMs;
            _lastSettleMs = service.NowMs;
            _panelDirty = true;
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
            TradeFlow[] flows = _sampler.TakeSamples(out int ticks);
            _periodTicks += ticks;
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
            SyncLog.Detail(LogTopic.Session, "Trade report #" + report.Sequence + " (" + ticks + " ticks): " +
                FlowsText(flows) + ".");
        }

        private void Settle(MultiplayerSession session)
        {
            if (_coordinator.PendingCount == 0) return;
            TradePrice[] prices = CurrentPrices();
            TradeSettlementMessage settlement = _coordinator.Settle(prices);
            if (settlement == null) return;
            session.BroadcastTradeSettlement(settlement);
            var cities = new StringBuilder();
            foreach (RegionalMarket.Participant p in _coordinator.LastParticipants)
                cities.Append(" | ").Append(string.IsNullOrEmpty(p.CityName) ? p.PlayerName : p.CityName)
                      .Append(": ").Append(FlowsText(p.Flows));
            SyncLog.Event(LogTopic.Session, "Trade period " + settlement.Period + " settled for " +
                settlement.Entries.Count + " cit" + (settlement.Entries.Count == 1 ? "y" : "ies") + cities + ".");

            // Goods prices are new and derived from several game values; log the ones that moved money.
            var goods = new StringBuilder();
            for (int r = TradeResources.FirstGoods; r < TradeResources.Count; r++)
            {
                long matched = 0;
                foreach (TradeSettlementEntry e in settlement.Entries) matched += e.Sold[r];
                if (matched == 0) continue;
                TradePrice p = prices[r];
                float k = TradeSamplerSystem.RawPerUnit;
                goods.Append(" | ").Append((TradeResource)r).Append(": ").Append(Amount(r, matched))
                     .Append(" at export ").Append(Num(p.VanillaExport * k)).Append(", regional ")
                     .Append(Num(p.Regional * k)).Append(", import ").Append(Num(p.VanillaImport * k));
            }
            if (goods.Length > 0)
                SyncLog.Event(LogTopic.Session, "Trade period " + settlement.Period + " goods (price per unit)" +
                    goods + ".");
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

            try
            {
                GoodsTrade.FillPrices(EntityManager, _citySystem, _resourceSystem, _tradeSystem, prices, SellerShare);
            }
            catch (Exception e)
            {
                // Goods then settle at a zero price (matched, nobody paid) instead of stopping the utilities.
                for (int r = TradeResources.FirstGoods; r < TradeResources.Count; r++) prices[r] = default;
                if (!_goodsPriceFailed)
                    SyncLog.Warn(LogTopic.Session, "Trade region: goods prices unavailable (" + e.Message +
                        "); goods are matched without money.");
                _goodsPriceFailed = true;
            }
            return prices;
        }

        private void Apply(MultiplayerService service, MultiplayerSession session, TradeSettlementMessage settlement)
        {
            if (settlement.Period <= _lastAppliedPeriod) return;
            _lastAppliedPeriod = settlement.Period;
            LastSettlement = settlement;
            ClearPeriodFlows();
            _panelDirty = true; // refresh the panel now
            _links = TradeLinks.Split(settlement);

            TradeSettlementEntry mine = settlement.Find(session.LocalPlayerId);
            if (mine == null)
            {
                // Other cities traded, this one moved nothing over its outside connections.
                service.SetTradeStatus(L10n.F("CS2MP.Trade.StatusIdle", settlement.Period));
                return;
            }

            // While visiting, the open treasury is the visited copy's; keep the money for the own city.
            if (mine.MoneyDelta != 0)
            {
                if (service.TradeVisitAway) _deferredMoney += mine.MoneyDelta;
                else BookMoney(mine.MoneyDelta);
            }
            _sessionMoney += mine.MoneyDelta;

            string summary = Describe(mine);
            if (summary != null) service.AppendTradeActivity(summary);
            TickerTrade(service, session.LocalPlayerId, settlement, _links);
            service.SetTradeStatus(summary != null
                ? L10n.F("CS2MP.Trade.StatusLast", settlement.Period, summary)
                : L10n.F("CS2MP.Trade.StatusNoMatch", settlement.Period));
            SyncLog.Event(LogTopic.Session, "Trade period " + settlement.Period + ": " +
                (summary ?? "nothing matched with other players") + " (money " + mine.MoneyDelta + ").");
        }

        /// <summary>Adds <paramref name="delta"/> to the open city's treasury; false when no city is open.</summary>
        private bool BookMoney(long delta)
        {
            if (_moneyQuery.IsEmptyIgnoreFilter) return false;
            Entity entity = _moneyQuery.GetSingletonEntity();
            PlayerMoney money = EntityManager.GetComponentData<PlayerMoney>(entity);
            money.Add((int)Math.Max(int.MinValue, Math.Min(int.MaxValue, delta)));
            EntityManager.SetComponentData(entity, money);
            return true;
        }

        private static bool OwnCityOpen()
        {
            try
            {
                GameManager manager = GameManager.instance;
                return manager != null && manager.gameMode.IsGame() && !manager.isGameLoading;
            }
            catch { return false; }
        }

        private void ClearPeriodFlows()
        {
            for (int r = 0; r < _periodFlows.Length; r++) _periodFlows[r] = default;
            _periodTicks = 0;
        }

        /// <summary>
        /// A raw amount in display units: kWh for electricity, m³ for water and sewage, game units for
        /// goods (whose rate is per day, so raw / <see cref="TradeSamplerSystem.RawPerUnit"/>).
        /// </summary>
        private static double DisplayAmount(int resource, long raw) => TradeResources.IsGoods(resource)
            ? raw / (double)TradeSamplerSystem.RawPerUnit
            : raw * TradeSamplerSystem.HoursPerSample;

        /// <summary>An amount over time: kWh/MWh for electricity, m³ for water and sewage, units of goods.</summary>
        private static string Amount(int resource, long raw)
        {
            double value = DisplayAmount(resource, raw);
            if (TradeResources.IsGoods(resource)) return value.ToString(value < 10 ? "N1" : "N0");
            if (resource != (int)TradeResource.Electricity)
                return value.ToString(value < 10 ? "N1" : "N0") + " m³";
            return value >= 1000
                ? (value / 1000).ToString(value < 10_000 ? "N2" : "N1") + " MWh"
                : value.ToString(value < 10 ? "N2" : value < 100 ? "N1" : "N0") + " kWh";
        }

        private static string FlowsText(TradeFlow[] f)
        {
            var sb = new StringBuilder();
            sb.Append("power out ").Append(Amount(0, f[0].Export)).Append(" in ").Append(Amount(0, f[0].Import))
              .Append(", water out ").Append(Amount(1, f[1].Export)).Append(" in ").Append(Amount(1, f[1].Import))
              .Append(", sewage spare ").Append(Amount(2, f[2].Export)).Append(" sent ").Append(Amount(2, f[2].Import));
            for (int r = TradeResources.FirstGoods; r < f.Length && r < TradeResources.Count; r++)
            {
                if (f[r].Export == 0 && f[r].Import == 0) continue;
                sb.Append(", ").Append((TradeResource)r).Append(" out ").Append(Amount(r, f[r].Export))
                  .Append(" in ").Append(Amount(r, f[r].Import));
            }
            return sb.ToString();
        }

        private static string Num(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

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

            // Goods: the largest trades by name, the rest counted, so one line stays readable.
            var goods = new List<KeyValuePair<long, string>>();
            for (int r = TradeResources.FirstGoods; r < TradeResources.Count; r++)
            {
                if (entry.Sold[r] > 0)
                    goods.Add(new KeyValuePair<long, string>(entry.Sold[r],
                        L10n.F("CS2MP.Trade.Sold", GoodsTrade.Name(r), Amount(r, entry.Sold[r]))));
                if (entry.Bought[r] > 0)
                    goods.Add(new KeyValuePair<long, string>(entry.Bought[r],
                        L10n.F("CS2MP.Trade.Bought", GoodsTrade.Name(r), Amount(r, entry.Bought[r]))));
            }
            goods.Sort((a, b) => b.Key.CompareTo(a.Key));
            for (int i = 0; i < goods.Count && i < MaxGoodsInFeed; i++) parts.Add(goods[i].Value);
            if (goods.Count > MaxGoodsInFeed)
                parts.Add(L10n.F("CS2MP.Trade.MoreGoods", goods.Count - MaxGoodsInFeed));

            if (parts.Count == 0) return null;
            string money = (entry.MoneyDelta >= 0 ? "+" : "") + entry.MoneyDelta.ToString("N0");
            return L10n.F("CS2MP.Trade.Settled", string.Join(", ", parts), money);
        }

        private sealed class Partner
        {
            public string Label;
            public double Money;
            public readonly List<KeyValuePair<double, string>> Parts = new List<KeyValuePair<double, string>>();
        }

        /// <summary>
        /// Ticker lines for this city's trade partners in a settlement: what went to and came from each, with
        /// this city's estimated money from that partner. The largest partners first.
        /// </summary>
        private static void TickerTrade(MultiplayerService service, int local, TradeSettlementMessage settlement,
            List<TradeLink> links)
        {
            var partners = new Dictionary<int, Partner>();
            foreach (TradeLink link in links)
            {
                bool selling = link.Seller == local;
                if (!selling && link.Buyer != local) continue;
                long raw = (long)Math.Round(link.Amount);
                if (raw <= 0) continue;
                int other = selling ? link.Buyer : link.Seller;
                if (!partners.TryGetValue(other, out Partner partner))
                {
                    TradeSettlementEntry entry = settlement.Find(other);
                    partner = new Partner
                    {
                        Label = MultiplayerService.CityLabel(entry?.CityName, entry?.PlayerName ?? "?"),
                    };
                    partners[other] = partner;
                }
                partner.Money += selling ? link.SellerMoney : link.BuyerMoney;

                int r = link.Resource;
                bool sewage = r == (int)TradeResource.Sewage;
                string key = selling
                    ? (sewage ? "CS2MP.Trade.SewageTaken" : "CS2MP.Trade.Sold")
                    : (sewage ? "CS2MP.Trade.SewageHanded" : "CS2MP.Trade.Bought");
                // Utilities first, then goods by size.
                double order = TradeResources.IsGoods(r) ? DisplayAmount(r, raw) : double.MaxValue - r;
                partner.Parts.Add(new KeyValuePair<double, string>(order,
                    L10n.F(key, ResourceTitle(r), Amount(r, raw))));
            }
            if (partners.Count == 0) return;

            var ordered = new List<Partner>(partners.Values);
            ordered.Sort((a, b) => Math.Abs(b.Money).CompareTo(Math.Abs(a.Money)));
            for (int i = 0; i < ordered.Count && i < MaxTickerPartners; i++)
            {
                Partner p = ordered[i];
                p.Parts.Sort((a, b) => b.Key.CompareTo(a.Key));
                var parts = new List<string>();
                for (int k = 0; k < p.Parts.Count && k < MaxTickerParts; k++) parts.Add(p.Parts[k].Value);
                if (p.Parts.Count > MaxTickerParts)
                    parts.Add(L10n.F("CS2MP.Trade.MoreGoods", p.Parts.Count - MaxTickerParts));
                long money = (long)Math.Round(p.Money);
                service.PushTicker("trade", L10n.F("CS2MP.Ticker.Trade", p.Label, string.Join(", ", parts),
                    (money >= 0 ? "+" : "") + money.ToString("N0")), feed: false);
            }
            if (ordered.Count > MaxTickerPartners)
                service.PushTicker("trade", L10n.F("CS2MP.Ticker.TradeMore", ordered.Count - MaxTickerPartners),
                    feed: false);
        }

        private static string ResourceTitle(int r)
        {
            switch ((TradeResource)r)
            {
                case TradeResource.Electricity: return L10n.T("CS2MP.Trade.Electricity");
                case TradeResource.FreshWater: return L10n.T("CS2MP.Trade.Water");
                case TradeResource.Sewage: return L10n.T("CS2MP.Trade.Sewage");
                default: return GoodsTrade.Name(r);
            }
        }

        private static void AddPart(List<string> parts, TradeSettlementEntry entry, TradeResource resource,
            string soldKey, string boughtKey, string nameKey)
        {
            int r = (int)resource;
            if (entry.Sold[r] > 0) parts.Add(L10n.F(soldKey, L10n.T(nameKey), Amount(r, entry.Sold[r])));
            if (entry.Bought[r] > 0) parts.Add(L10n.F(boughtKey, L10n.T(nameKey), Amount(r, entry.Bought[r])));
        }

        /// <summary>
        /// The trade panel's snapshot:
        /// <c>{isHost, period, nextSettle, sessionMoney, lastMoney, resources:[id], names:[name],
        /// own:[{out,in}], cities:[{id, name, player, local, sold:[], bought:[], money}], links:[{from, to, r,
        /// amount, value}]}</c>, every per-resource array one
        /// entry per <see cref="TradeResource"/>. <c>resources</c> holds "electricity", "water", "sewage" and
        /// then the game's resource ids (for icons); <c>names</c> the goods' localized names (empty for the
        /// utilities, which the UI names itself). <c>own</c> holds this period's average rates (kW, as the
        /// info views show them; goods per day), <c>sold</c>/<c>bought</c> amounts (kWh, m³, goods units).
        /// <c>links</c> splits the last settlement into seller -> buyer deliveries (<see cref="TradeLinks"/>), with
        /// the amount in display units and the regional price advantage it moved as its weight.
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
            for (int r = 0; r < TradeResources.Count; r++)
            {
                if (r > 0) sb.Append(',');
                sb.Append('"').Append(r < UtilityKeys.Length ? UtilityKeys[r] : ((TradeResource)r).ToString())
                  .Append('"');
            }
            sb.Append("],\"names\":[");
            for (int r = 0; r < TradeResources.Count; r++)
            {
                if (r > 0) sb.Append(',');
                SessionFeed.AppendJsonString(sb, TradeResources.IsGoods(r) ? GoodsTrade.Name(r) : "");
            }
            sb.Append("],\"own\":[");
            for (int r = 0; r < _periodFlows.Length; r++)
            {
                if (r > 0) sb.Append(',');
                double ticks = Math.Max(1, _periodTicks);
                sb.Append("{\"out\":").Append(Num(_periodFlows[r].Export / ticks))
                  .Append(",\"in\":").Append(Num(_periodFlows[r].Import / ticks)).Append('}');
            }
            sb.Append("],\"cities\":[");
            if (LastSettlement != null)
            {
                for (int i = 0; i < LastSettlement.Entries.Count; i++)
                {
                    TradeSettlementEntry e = LastSettlement.Entries[i];
                    if (i > 0) sb.Append(',');
                    sb.Append("{\"id\":").Append(e.PlayerId).Append(",\"name\":");
                    SessionFeed.AppendJsonString(sb, string.IsNullOrEmpty(e.CityName) ? e.PlayerName : e.CityName);
                    sb.Append(",\"player\":");
                    SessionFeed.AppendJsonString(sb, e.PlayerName ?? "");
                    sb.Append(",\"local\":").Append(e.PlayerId == session.LocalPlayerId ? "true" : "false")
                      .Append(",\"sold\":[");
                    for (int r = 0; r < TradeResources.Count; r++)
                        sb.Append(r > 0 ? "," : "").Append(Num(DisplayAmount(r, e.Sold[r])));
                    sb.Append("],\"bought\":[");
                    for (int r = 0; r < TradeResources.Count; r++)
                        sb.Append(r > 0 ? "," : "").Append(Num(DisplayAmount(r, e.Bought[r])));
                    sb.Append("],\"money\":").Append(e.MoneyDelta).Append('}');
                }
            }
            sb.Append("],\"links\":[");
            for (int i = 0; i < _links.Count; i++)
            {
                TradeLink link = _links[i];
                if (i > 0) sb.Append(',');
                sb.Append("{\"from\":").Append(link.Seller).Append(",\"to\":").Append(link.Buyer)
                  .Append(",\"r\":").Append(link.Resource)
                  .Append(",\"amount\":").Append(Num(DisplayAmount(link.Resource, (long)Math.Round(link.Amount))))
                  .Append(",\"value\":").Append(Num(Math.Abs(link.SellerMoney) + Math.Abs(link.BuyerMoney))).Append('}');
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
