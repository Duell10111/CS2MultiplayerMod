using System;
using CS2MultiplayerMod.Core.Trade;
using CS2MultiplayerMod.Localization;
using Game.City;
using Game.Economy;
using Game.Prefabs;
using Game.Simulation;
using Unity.Entities;
using Consumer = Game.Simulation.CityProductionStatisticSystem.CityResourceUsage.Consumer;

namespace CS2MultiplayerMod.Game.Trade
{
    /// <summary>
    /// The goods side of a trade region: maps the goods of <see cref="TradeResource"/> to the game's
    /// <see cref="Resource"/>, reads what the city imports and exports, and prices it.
    ///
    /// Goods are traded by companies, not by the city: an importing company pays the market price plus
    /// the cost of bringing the goods across the map edge, an exporting one gets the market price minus
    /// that cost. The treasury never sees that money. In a trade region the part of it another player's
    /// city covered is settled like the utilities: the regional price lies between the vanilla export and
    /// import price, so the transport costs the region saved are split between seller and buyer and booked
    /// into their treasuries.
    /// </summary>
    internal static class GoodsTrade
    {
        /// <summary>
        /// Sign of <see cref="Consumer.ImportExport"/>: the game books goods leaving the city (exports) as a
        /// positive "usage" and goods coming in (imports) as a negative one.
        /// </summary>
        private const int ExportSign = 1;

        // The game resource for each TradeResource; NoResource for the utilities and for any name this
        // game version does not know.
        private static readonly Resource[] GameResources = BuildMap();

        /// <summary>The game resource of <paramref name="resource"/>, or <see cref="Resource.NoResource"/>.</summary>
        public static Resource ToGame(int resource) =>
            resource >= 0 && resource < GameResources.Length ? GameResources[resource] : Resource.NoResource;

        /// <summary>The goods' localized name (the game's own resource title), or its id.</summary>
        public static string Name(int resource)
        {
            string id = ((TradeResource)resource).ToString();
            string key = "Resources.TITLE[" + id + "]";
            string name = L10n.T(key);
            return string.IsNullOrEmpty(name) || name == key ? id : name;
        }

        /// <summary>
        /// Adds this city's current import/export rate (units per in-game day, smoothed by the game) for
        /// every goods resource to <paramref name="pending"/>, export and import separately.
        /// </summary>
        public static void Sample(CityProductionStatisticSystem production, TradeFlow[] pending)
        {
            for (int r = TradeResources.FirstGoods; r < TradeResources.Count; r++)
            {
                Resource resource = GameResources[r];
                if (resource == Resource.NoResource) continue;
                long rate = (long)ExportSign * production.GetCityResourceUsages(Consumer.ImportExport, resource);
                if (rate > 0) pending[r].Export = Clamp(pending[r].Export + rate);
                else if (rate < 0) pending[r].Import = Clamp(pending[r].Import - rate);
            }
        }

        /// <summary>
        /// Fills the goods entries of <paramref name="prices"/>, per raw sample: the vanilla export price is
        /// the market price minus the export trade cost, the import price the market price plus the import
        /// trade cost (both with the host's city modifiers). Each trade cost is capped at the market price,
        /// so a surprising value cannot pay out more than the goods are worth. Without a loaded city the
        /// goods keep a zero price: they are still matched, nobody is paid.
        /// </summary>
        public static void FillPrices(EntityManager entityManager, CitySystem city, ResourceSystem resourceSystem,
            TradeSystem tradeSystem, TradePrice[] prices, float sellerShare)
        {
            if (city.City == Entity.Null || !entityManager.HasBuffer<CityModifier>(city.City)) return;
            DynamicBuffer<CityModifier> modifiers = entityManager.GetBuffer<CityModifier>(city.City, true);
            ResourcePrefabs prefabs = resourceSystem.GetPrefabs();
            float k = 1f / TradeSamplerSystem.RawPerUnit;

            for (int r = TradeResources.FirstGoods; r < TradeResources.Count; r++)
            {
                Resource resource = GameResources[r];
                if (resource == Resource.NoResource) continue;
                float market = EconomyUtils.GetMarketPrice(resource, prefabs, entityManager);
                if (!(market > 0f)) continue;
                float importCost = Cap(tradeSystem.GetBestTradePriceAmongTypes(resource,
                    OutsideConnectionTransferType.All, true, modifiers), market);
                float exportCost = Cap(tradeSystem.GetBestTradePriceAmongTypes(resource,
                    OutsideConnectionTransferType.All, false, modifiers), market);
                prices[r] = TradePrice.Between((market - exportCost) * k, (market + importCost) * k, sellerShare);
            }
        }

        private static Resource[] BuildMap()
        {
            var map = new Resource[TradeResources.Count];
            for (int r = 0; r < map.Length; r++)
            {
                map[r] = Resource.NoResource;
                if (!TradeResources.IsGoods(r)) continue;
                if (Enum.TryParse(((TradeResource)r).ToString(), out Resource resource)) map[r] = resource;
            }
            return map;
        }

        private static float Cap(float cost, float market) =>
            float.IsNaN(cost) || cost < 0f ? 0f : cost > market ? market : cost;

        private static long Clamp(long value) =>
            value > TradeResources.MaxAmount ? TradeResources.MaxAmount : value;
    }
}
