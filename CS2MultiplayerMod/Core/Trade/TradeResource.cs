namespace CS2MultiplayerMod.Core.Trade
{
    /// <summary>
    /// Something cities can trade through their outside connections: the three utilities first, then the
    /// goods companies import and export. Stable on the wire: append, never renumber, and keep
    /// <see cref="TradeResources.Count"/> in step.
    ///
    /// The goods are named exactly like the game's <c>Game.Economy.Resource</c> values, so the game side
    /// maps them by name while this assembly stays free of game references. Resources nothing trades over
    /// the map edge (money, mail, garbage, meals, lodging, entertainment, recreation) are left out.
    /// </summary>
    public enum TradeResource : byte
    {
        Electricity = 0,
        FreshWater = 1,
        Sewage = 2,

        Grain = 3,
        ConvenienceFood = 4,
        Food = 5,
        Vegetables = 6,
        Wood = 7,
        Timber = 8,
        Paper = 9,
        Furniture = 10,
        Vehicles = 11,
        Oil = 12,
        Petrochemicals = 13,
        Ore = 14,
        Plastics = 15,
        Metals = 16,
        Electronics = 17,
        Software = 18,
        Coal = 19,
        Stone = 20,
        Livestock = 21,
        Cotton = 22,
        Steel = 23,
        Minerals = 24,
        Concrete = 25,
        Machinery = 26,
        Chemicals = 27,
        Pharmaceuticals = 28,
        Beverages = 29,
        Textiles = 30,
        Telecom = 31,
        Financial = 32,
        Media = 33,
        Fish = 34,
    }

    public static class TradeResources
    {
        /// <summary>Number of <see cref="TradeResource"/> values; every per-resource array has this length.</summary>
        public const int Count = 35;

        /// <summary>The first goods resource; everything before it is a utility.</summary>
        public const int FirstGoods = (int)TradeResource.Grain;

        /// <summary>True for goods (traded by companies), false for the utilities.</summary>
        public static bool IsGoods(int resource) => resource >= FirstGoods && resource < Count;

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
