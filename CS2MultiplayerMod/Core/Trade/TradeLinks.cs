using System.Collections.Generic;
using CS2MultiplayerMod.Core.Protocol.Messages;

namespace CS2MultiplayerMod.Core.Trade
{
    /// <summary>What one city delivered to another in a settlement, as estimated by <see cref="TradeLinks.Split"/>.</summary>
    public struct TradeLink
    {
        public int Seller;
        public int Buyer;
        public int Resource;

        /// <summary>Raw units, like the settlement's amounts.</summary>
        public double Amount;

        /// <summary>The seller's share of the regional price advantage for this amount.</summary>
        public double SellerMoney;

        /// <summary>The buyer's share of the regional price advantage for this amount.</summary>
        public double BuyerMoney;
    }

    /// <summary>
    /// The market pools every resource, so a settlement only says how much each city sold and bought. For
    /// showing who traded with whom, each seller's amount is split over the buyers in proportion to what
    /// they bought: the same pro-rata rule the market uses. Display only; nothing is booked from it.
    /// </summary>
    public static class TradeLinks
    {
        public static List<TradeLink> Split(TradeSettlementMessage settlement)
        {
            var links = new List<TradeLink>();
            if (settlement == null) return links;
            List<TradeSettlementEntry> entries = settlement.Entries;
            for (int r = 0; r < TradeResources.Count; r++)
            {
                long bought = 0;
                for (int j = 0; j < entries.Count; j++) bought += Get(entries[j].Bought, r);
                if (bought <= 0) continue;

                TradePrice price = settlement.Prices != null && r < settlement.Prices.Length
                    ? settlement.Prices[r]
                    : default;
                for (int i = 0; i < entries.Count; i++)
                {
                    long sold = Get(entries[i].Sold, r);
                    if (sold <= 0) continue;
                    for (int j = 0; j < entries.Count; j++)
                    {
                        long share = Get(entries[j].Bought, r);
                        if (share <= 0 || i == j) continue;
                        double amount = sold * (double)share / bought;
                        links.Add(new TradeLink
                        {
                            Seller = entries[i].PlayerId,
                            Buyer = entries[j].PlayerId,
                            Resource = r,
                            Amount = amount,
                            SellerMoney = amount * (price.Regional - price.VanillaExport),
                            BuyerMoney = amount * (price.VanillaImport - price.Regional),
                        });
                    }
                }
            }
            return links;
        }

        private static long Get(long[] amounts, int r) => amounts != null && r < amounts.Length ? amounts[r] : 0;
    }
}
