using CS2MultiplayerMod.Core.Session;
using CS2MultiplayerMod.Localization;

namespace CS2MultiplayerMod.Game
{
    public sealed partial class MultiplayerService
    {
        private string _tradeStatusLine;
        private string _tradeJson = "";

        /// <summary>The trade panel's snapshot, or empty outside a trade region.</summary>
        public string TradeJson => _tradeJson;

        internal void SetTradeJson(string json) => _tradeJson = json ?? "";

        /// <summary>A trade-region line for the session feed (see <see cref="Trade.TradeRegionSystem"/>).</summary>
        internal void AppendTradeActivity(string text) => AppendSessionActivity(text);

        /// <summary>The latest trade outcome for the status line; null clears it (a new session).</summary>
        internal void SetTradeStatus(string line) => _tradeStatusLine = line;

        /// <summary>Connected to a trade region, but no city of this player's own is open.</summary>
        private bool TradeRegionWithoutCity =>
            _session.IsTradeRegion && _session.Status == SessionStatus.Connected && !_inCityWorld;

        /// <summary>Status headline in a trade region, or null outside one.</summary>
        private string TradeRegionTitle()
        {
            if (!_session.IsTradeRegion || _session.Status != SessionStatus.Connected) return null;
            return L10n.T(TradeRegionWithoutCity ? "CS2MP.Trade.TitleNoCity" : "CS2MP.Trade.Title");
        }

        /// <summary>Status detail in a trade region, or null outside one.</summary>
        private string TradeRegionDetail()
        {
            if (!_session.IsTradeRegion || _session.Status != SessionStatus.Connected) return null;
            if (TradeRegionWithoutCity) return L10n.T("CS2MP.Trade.DetailNoCity");

            int players = PlayerCount;
            string count = players == 1
                ? L10n.T(L10n.Key.DetailPlayersOne)
                : L10n.F(L10n.Key.DetailPlayersMany, players);
            return count + " | " + (_tradeStatusLine ?? L10n.T("CS2MP.Trade.DetailWaiting"));
        }
    }
}
