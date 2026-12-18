namespace CS2MultiplayerMod.Core.Trade
{
    /// <summary>
    /// A utility cities can trade through their outside connections. Stable on the wire: append, never
    /// renumber, and keep <see cref="TradeResources.Count"/> in step.
    /// </summary>
    public enum TradeResource : byte
    {
        Electricity = 0,
        FreshWater = 1,
        Sewage = 2,
    }

    public static class TradeResources
    {
        /// <summary>Number of <see cref="TradeResource"/> values; every per-resource array has this length.</summary>
        public const int Count = 3;

        /// <summary>
        /// Largest amount one report may claim for one resource and direction. A sanity bound against a
        /// corrupt or hostile report, far above anything a city moves in one trade window.
        /// </summary>
        public const long MaxAmount = 1_000_000_000_000L;
    }

    /// <summary>What one city moved through its outside connections for one resource in one trade window.</summary>
    public struct TradeFlow
    {
        /// <summary>Amount the city sent out (sold to the outside).</summary>
        public long Export;

        /// <summary>Amount the city took in (bought from the outside).</summary>
        public long Import;

        public TradeFlow(long export, long import)
        {
            Export = export;
            Import = import;
        }

        /// <summary>Positive: the city had a surplus to sell. Negative: it needed to buy.</summary>
        public long Net => Export - Import;
    }

    /// <summary>
    /// Money per unit for one resource. The vanilla prices are what the game already charged or paid at
    /// its outside connections; the regional price is what players pay each other instead.
    /// </summary>
    public struct TradePrice
    {
        /// <summary>What the game pays a city per exported unit (the anonymous outside world buying).</summary>
        public float VanillaExport;

        /// <summary>What the game charges a city per imported unit (the anonymous outside world selling).</summary>
        public float VanillaImport;

        /// <summary>What one player pays another per unit traded between them.</summary>
        public float Regional;

        public TradePrice(float vanillaExport, float vanillaImport, float regional)
        {
            VanillaExport = vanillaExport;
            VanillaImport = vanillaImport;
            Regional = regional;
        }

        /// <summary>
        /// A regional price <paramref name="sellerShare"/> of the way from the vanilla export price to the
        /// vanilla import price (0.5 = halfway), so both sides do better than trading with the outside.
        /// </summary>
        public static TradePrice Between(float vanillaExport, float vanillaImport, float sellerShare = 0.5f)
        {
            if (sellerShare < 0f) sellerShare = 0f;
            if (sellerShare > 1f) sellerShare = 1f;
            return new TradePrice(vanillaExport, vanillaImport,
                vanillaExport + (vanillaImport - vanillaExport) * sellerShare);
        }
    }
}
