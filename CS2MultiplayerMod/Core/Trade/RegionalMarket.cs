using System;
using System.Collections.Generic;
using CS2MultiplayerMod.Core.Protocol.Messages;

namespace CS2MultiplayerMod.Core.Trade
{
    /// <summary>
    /// Matches the cities of a trade region against each other for one trade window. Pure and
    /// deterministic, so the host's result can be checked by anyone holding the same reports.
    ///
    /// The game keeps simulating its own outside connections: a city with a surplus still exports it and
    /// is paid the vanilla export price, a city short of supply still imports and pays the vanilla import
    /// price. The market only re-prices the part of that trade that another player covered: for each
    /// resource, the region's surplus is matched against the region's shortfall, and every matched unit is
    /// settled at the regional price instead. Because the regional price lies between the two vanilla
    /// prices, the seller earns more and the buyer pays less than with the anonymous outside world.
    /// Whatever cannot be matched stays plain vanilla trade.
    /// </summary>
    public static class RegionalMarket
    {
        /// <summary>One city's input to a settlement: its identity and its flows for the window.</summary>
        public struct Participant
        {
            public int PlayerId;
            public string PlayerName;
            public string CityName;
            public TradeFlow[] Flows;
        }

        /// <summary>
        /// Settles one window. Each city is netted per resource first (a city both exporting and importing
        /// the same resource trades only the difference), then the region's surplus and shortfall are
        /// matched pro rata. Rounding always goes down, so the region never sells more than it produced.
        /// </summary>
        public static TradeSettlementMessage Settle(long period, IList<Participant> participants,
            TradePrice[] prices)
        {
            if (period <= 0) throw new ArgumentOutOfRangeException(nameof(period));
            if (participants == null) throw new ArgumentNullException(nameof(participants));
            if (participants.Count > TradeSettlementMessage.MaxEntries)
                throw new ArgumentException("A settlement holds at most " + TradeSettlementMessage.MaxEntries +
                                            " cities.", nameof(participants));
            if (prices == null || prices.Length != TradeResources.Count)
                throw new ArgumentException("One price per trade resource is required.", nameof(prices));

            var settlement = new TradeSettlementMessage { Period = period, Prices = (TradePrice[])prices.Clone() };
            var money = new decimal[participants.Count];
            for (int i = 0; i < participants.Count; i++)
            {
                Participant p = participants[i];
                settlement.Entries.Add(new TradeSettlementEntry
                {
                    PlayerId = p.PlayerId,
                    PlayerName = string.IsNullOrEmpty(p.PlayerName) ? "Player" : p.PlayerName,
                    CityName = p.CityName ?? "",
                });
            }

            for (int r = 0; r < TradeResources.Count; r++)
            {
                long supply = 0, demand = 0;
                for (int i = 0; i < participants.Count; i++)
                {
                    long net = NetOf(participants[i], r);
                    if (net > 0) supply += net;
                    else demand -= net;
                }

                long matched = Math.Min(supply, demand);
                if (matched == 0) continue;

                TradePrice price = prices[r];
                decimal sellerGain = (decimal)price.Regional - (decimal)price.VanillaExport;
                decimal buyerGain = (decimal)price.VanillaImport - (decimal)price.Regional;

                for (int i = 0; i < participants.Count; i++)
                {
                    long net = NetOf(participants[i], r);
                    TradeSettlementEntry entry = settlement.Entries[i];
                    if (net > 0)
                    {
                        long sold = Share(net, matched, supply);
                        entry.Sold[r] = sold;
                        money[i] += sold * sellerGain;
                    }
                    else if (net < 0)
                    {
                        long bought = Share(-net, matched, demand);
                        entry.Bought[r] = bought;
                        money[i] += bought * buyerGain;
                    }
                }
            }

            for (int i = 0; i < money.Length; i++)
                settlement.Entries[i].MoneyDelta = (long)Math.Round(money[i], MidpointRounding.AwayFromZero);
            return settlement;
        }

        private static long NetOf(Participant participant, int resource)
        {
            TradeFlow[] flows = participant.Flows;
            if (flows == null || resource >= flows.Length) return 0;
            return flows[resource].Net;
        }

        /// <summary><paramref name="amount"/> * <paramref name="matched"/> / <paramref name="total"/>, rounded down, without overflow.</summary>
        private static long Share(long amount, long matched, long total) =>
            total <= 0 ? 0 : (long)decimal.Floor((decimal)amount * matched / total);
    }
}
