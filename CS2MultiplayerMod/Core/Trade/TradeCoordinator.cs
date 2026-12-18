using System.Collections.Generic;
using CS2MultiplayerMod.Core.Protocol.Messages;

namespace CS2MultiplayerMod.Core.Trade
{
    /// <summary>
    /// Host side of a trade region: collects the reports of the current trade window and settles it.
    /// The host's own city reports here directly; clients' reports arrive through the session. Game
    /// thread only.
    /// </summary>
    public sealed class TradeCoordinator
    {
        private sealed class Pending
        {
            public string PlayerName;
            public string CityName;
            public long LastSequence;
            public readonly TradeFlow[] Flows = new TradeFlow[TradeResources.Count];
            public bool HasFlows;
        }

        // Keyed by player id; insertion order is not relied on, the settlement is sorted by id.
        private readonly Dictionary<int, Pending> _pending = new Dictionary<int, Pending>();
        private long _period;

        /// <summary>The last settled period (0 before the first settlement).</summary>
        public long Period => _period;

        /// <summary>What each city reported for the most recent settlement, for diagnostics.</summary>
        public IList<RegionalMarket.Participant> LastParticipants { get; private set; } =
            new List<RegionalMarket.Participant>();

        /// <summary>Cities with something to settle in the current window.</summary>
        public int PendingCount
        {
            get
            {
                int count = 0;
                foreach (var pair in _pending) if (pair.Value.HasFlows) count++;
                return count;
            }
        }

        /// <summary>
        /// Folds a report into the current window. False when it is stale (a sequence this player already
        /// reported) and was ignored.
        /// </summary>
        public bool Submit(TradeReportMessage report)
        {
            if (report == null || report.Sequence <= 0) return false;
            if (!_pending.TryGetValue(report.PlayerId, out Pending pending))
            {
                pending = new Pending();
                _pending[report.PlayerId] = pending;
            }

            if (report.Sequence <= pending.LastSequence) return false;
            pending.LastSequence = report.Sequence;
            pending.PlayerName = report.PlayerName;
            pending.CityName = report.CityName;

            for (int r = 0; r < TradeResources.Count; r++)
            {
                TradeFlow add = report.Flows != null && r < report.Flows.Length ? report.Flows[r] : default;
                pending.Flows[r].Export = Clamp(pending.Flows[r].Export + add.Export);
                pending.Flows[r].Import = Clamp(pending.Flows[r].Import + add.Import);
                if (add.Export != 0 || add.Import != 0) pending.HasFlows = true;
            }
            return true;
        }

        /// <summary>A player left: whatever they reported in this window is not settled.</summary>
        public void Forget(int playerId) => _pending.Remove(playerId);

        /// <summary>Drops everything, for a new session.</summary>
        public void Reset()
        {
            _pending.Clear();
            _period = 0;
        }

        /// <summary>
        /// Settles the current window and opens the next. Null when no city moved anything (no period is
        /// used up). Sequence numbers are kept, so a late replay of an old report is still refused.
        /// </summary>
        public TradeSettlementMessage Settle(TradePrice[] prices)
        {
            var ids = new List<int>();
            foreach (var pair in _pending) if (pair.Value.HasFlows) ids.Add(pair.Key);
            if (ids.Count == 0) return null;
            ids.Sort();
            if (ids.Count > TradeSettlementMessage.MaxEntries)
                ids.RemoveRange(TradeSettlementMessage.MaxEntries, ids.Count - TradeSettlementMessage.MaxEntries);

            var participants = new List<RegionalMarket.Participant>(ids.Count);
            foreach (int id in ids)
            {
                Pending pending = _pending[id];
                participants.Add(new RegionalMarket.Participant
                {
                    PlayerId = id,
                    PlayerName = pending.PlayerName,
                    CityName = pending.CityName,
                    Flows = (TradeFlow[])pending.Flows.Clone(),
                });
            }

            TradeSettlementMessage settlement = RegionalMarket.Settle(_period + 1, participants, prices);
            LastParticipants = participants;
            _period++;
            foreach (var pair in _pending)
            {
                for (int r = 0; r < TradeResources.Count; r++) pair.Value.Flows[r] = default;
                pair.Value.HasFlows = false;
            }
            return settlement;
        }

        private static long Clamp(long value) =>
            value < 0 ? 0 : value > TradeResources.MaxAmount ? TradeResources.MaxAmount : value;
    }
}
