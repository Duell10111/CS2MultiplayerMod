using System.Collections.Generic;
using System.Text;
using CS2MultiplayerMod.Core.Protocol.Messages;
using CS2MultiplayerMod.Localization;

namespace CS2MultiplayerMod.Game
{
    /// <summary>
    /// The trade region's live ticker: short lines about what happens in the other cities (buildings,
    /// fires, milestones, population marks, a city opened, a visit) and about this city's trade partners
    /// after each settlement. Lines disappear after <see cref="TickerLifetimeMs"/>; the lasting ones are
    /// written to the session feed as well.
    /// </summary>
    public sealed partial class MultiplayerService
    {
        public const long TickerLifetimeMs = 15_000;
        private const int MaxTickerLines = 5;

        private static readonly int[] PopulationMarks =
            { 1_000, 2_500, 5_000, 10_000, 25_000, 50_000, 100_000, 250_000, 500_000, 1_000_000 };

        private sealed class TickerLine
        {
            public long Id;
            public string Kind;
            public string Text;
            public long AtMs;
        }

        private readonly List<TickerLine> _ticker = new List<TickerLine>();
        private long _nextTickerId = 1;
        private string _tickerJson = "";
        private bool _tickerDirty;

        /// <summary>
        /// The ticker's current lines, oldest first: <c>[{id, kind, text}]</c>; empty when there are none
        /// or the player switched the ticker off.
        /// </summary>
        public string RegionTickerJson
        {
            get
            {
                long now = NowMs;
                for (int i = _ticker.Count - 1; i >= 0; i--)
                {
                    if (now - _ticker[i].AtMs < TickerLifetimeMs) continue;
                    _ticker.RemoveAt(i);
                    _tickerDirty = true;
                }
                if (_tickerDirty)
                {
                    _tickerDirty = false;
                    _tickerJson = BuildTickerJson();
                }
                return Mod.Setting == null || Mod.Setting.TradeShowTicker ? _tickerJson : "";
            }
        }

        /// <summary>Adds a ticker line; <paramref name="feed"/> also writes it to the session feed.</summary>
        internal void PushTicker(string kind, string text, bool feed)
        {
            if (string.IsNullOrEmpty(text)) return;
            _ticker.Add(new TickerLine { Id = _nextTickerId++, Kind = kind, Text = text, AtMs = NowMs });
            while (_ticker.Count > MaxTickerLines) _ticker.RemoveAt(0);
            _tickerDirty = true;
            if (feed) AppendSessionActivity(text);
        }

        private void ClearTicker()
        {
            _ticker.Clear();
            _tickerDirty = true;
        }

        /// <summary>Another player's building or fire, from <see cref="RegionEventMessage"/>.</summary>
        private void RecordRegionEvent(RegionEventMessage e)
        {
            string where = CityLabel(e.CityName, e.PlayerName);
            string what = PrefabTitle(e.Subject);
            if (e.Count > 1) what = e.Count + "× " + what;
            switch (e.Kind)
            {
                case RegionEventKind.Built:
                    PushTicker("build", L10n.F("CS2MP.Ticker.Built", where, what, e.PlayerName), feed: true);
                    break;
                case RegionEventKind.Fire:
                    PushTicker("fire", L10n.F("CS2MP.Ticker.Fire", where, what), feed: true);
                    break;
            }
        }

        /// <summary>
        /// Compares another player's new card with the previous one: milestones, population marks, a newly
        /// opened city and a visit become ticker lines. The first card of a player (a join, or the cards
        /// replayed to this player) says nothing.
        /// </summary>
        private void TickerFromCard(TradeCityCard previous, CityInfoMessage next)
        {
            if (next.PlayerId == _session.LocalPlayerId || !next.Present) return;
            string where = CityLabel(next.CityName, next.PlayerName);
            bool sameCity = previous.InCity && next.InCity && previous.CityName == (next.CityName ?? "");

            if (sameCity && next.Milestone > previous.Milestone)
                PushTicker("milestone", L10n.F("CS2MP.Ticker.Milestone", where, next.Milestone), feed: true);

            if (sameCity)
            {
                int mark = 0;
                foreach (int m in PopulationMarks)
                    if (previous.Population < m && next.Population >= m) mark = m;
                if (mark > 0)
                    PushTicker("population", L10n.F("CS2MP.Ticker.Population", where, mark.ToString("N0")),
                        feed: true);
            }

            if (next.InCity && !sameCity && next.VisitingPlayerId == 0)
                PushTicker("city", L10n.F("CS2MP.Ticker.CityOpened", next.PlayerName,
                    string.IsNullOrEmpty(next.CityName) ? L10n.T("CS2MP.UI.Cities.Unnamed") : next.CityName),
                    feed: true);

            if (next.VisitingPlayerId != 0 && next.VisitingPlayerId != previous.VisitingPlayerId)
            {
                if (next.VisitingPlayerId == _session.LocalPlayerId)
                    PushTicker("visit", L10n.F("CS2MP.Ticker.VisitingYou", next.PlayerName), feed: false);
                else
                {
                    TradeCityCard visited = FindTradeCity(next.VisitingPlayerId);
                    if (visited != null)
                        PushTicker("visit", L10n.F("CS2MP.Ticker.Visiting", next.PlayerName,
                            CityLabel(visited.CityName, visited.PlayerName)), feed: false);
                }
            }
        }

        /// <summary>"City (Player)", or the player alone when the city has no name.</summary>
        internal static string CityLabel(string city, string player) =>
            string.IsNullOrEmpty(city) ? player ?? "" : city + " (" + player + ")";

        /// <summary>The prefab's name in this player's language, or the prefab id when the game has none.</summary>
        private static string PrefabTitle(string prefab)
        {
            string key = "Assets.NAME[" + prefab + "]";
            string title = L10n.T(key);
            return string.IsNullOrEmpty(title) || title == key ? prefab : title;
        }

        private string BuildTickerJson()
        {
            if (_ticker.Count == 0) return "";
            var sb = new StringBuilder(128 * _ticker.Count);
            sb.Append('[');
            for (int i = 0; i < _ticker.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append("{\"id\":").Append(_ticker[i].Id).Append(",\"kind\":");
                SessionFeed.AppendJsonString(sb, _ticker[i].Kind);
                sb.Append(",\"text\":");
                SessionFeed.AppendJsonString(sb, _ticker[i].Text);
                sb.Append('}');
            }
            sb.Append(']');
            return sb.ToString();
        }
    }
}
