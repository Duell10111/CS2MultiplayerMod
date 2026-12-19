using CS2MultiplayerMod.Core.Session;
using CS2MultiplayerMod.Core.Trade;
using Game;
using Game.Simulation;

namespace CS2MultiplayerMod.Game.Trade
{
    /// <summary>
    /// Samples what this city moves through its outside connections, once per vanilla trade tick.
    ///
    /// <see cref="ElectricityTradeSystem"/> and <see cref="WaterTradeSystem"/> run every 128 simulation
    /// frames and expose the flow over the trade node as a rate; each tick they bill
    /// <c>rate / 2048 * price</c>. Running on the same interval, just after both, reads every tick exactly
    /// once. The samples are kept raw (sum of rates); <see cref="RawPerUnit"/> converts them to the units
    /// the game bills. Nothing is sampled outside a trade region, and a paused game samples nothing.
    ///
    /// Sewage is the odd one: a city can only send sewage out (and pays for it), never take any in. In a
    /// trade region a city's spare treatment capacity is offered instead, as the "export" side: a city
    /// with room in its plants takes over, on paper, sewage another city pays to send out.
    ///
    /// Goods come from <see cref="CityProductionStatisticSystem"/>, which keeps each resource's
    /// import/export rate per in-game day (see <see cref="GoodsTrade"/>). Summed per tick like the
    /// utilities, a raw goods sample divided by <see cref="RawPerUnit"/> is an amount of goods.
    /// </summary>
    public sealed partial class TradeSamplerSystem : GameSystemBase
    {
        /// <summary>The vanilla trade systems divide each tick's rate by this before pricing it.</summary>
        public const float RawPerUnit = 2048f;

        private ElectricityTradeSystem _electricity;
        private WaterTradeSystem _water;
        private WaterStatisticsSystem _waterStatistics;
        private CityProductionStatisticSystem _production;

        // Raw samples since the last TakeSamples, per TradeResource.
        private readonly TradeFlow[] _pending = new TradeFlow[TradeResources.Count];
        private int _ticks;

        /// <summary>
        /// Game hours per raw sample: a 128-frame tick is 1/2048 of an in-game day, so a rate summed
        /// over ticks times 24/2048 is an amount over hours (kWh for electricity).
        /// </summary>
        public const double HoursPerSample = 24.0 / RawPerUnit;

        protected override void OnCreate()
        {
            base.OnCreate();
            _electricity = World.GetOrCreateSystemManaged<ElectricityTradeSystem>();
            _water = World.GetOrCreateSystemManaged<WaterTradeSystem>();
            _waterStatistics = World.GetOrCreateSystemManaged<WaterStatisticsSystem>();
            _production = World.GetOrCreateSystemManaged<CityProductionStatisticSystem>();
        }

        /// <summary>The vanilla trade systems' own interval.</summary>
        public override int GetUpdateInterval(SystemUpdatePhase phase) =>
            phase == SystemUpdatePhase.GameSimulation ? 128 : 1;

        /// <summary>After both trade systems (offsets 62 and 126) within each 128-frame cycle.</summary>
        public override int GetUpdateOffset(SystemUpdatePhase phase) =>
            phase == SystemUpdatePhase.GameSimulation ? 127 : -1;

        protected override void OnUpdate()
        {
            MultiplayerService service = Mod.Service;
            // While visiting another player's city the open world is not this player's: nothing to report.
            if (service == null || service.Session.Status != SessionStatus.Connected ||
                !service.Session.IsTradeRegion || service.TradeVisitAway)
            {
                Clear();
                return;
            }

            _ticks++;
            Add(TradeResource.Electricity, _electricity.export, _electricity.import);
            Add(TradeResource.FreshWater, _water.freshExport, _water.freshImport);
            int spareTreatment = _waterStatistics.sewageCapacity - _waterStatistics.sewageConsumption;
            Add(TradeResource.Sewage, spareTreatment, _water.sewageExport);
            GoodsTrade.Sample(_production, _pending);
        }

        /// <summary>Hands over everything sampled since the previous call and starts afresh.</summary>
        public TradeFlow[] TakeSamples() => TakeSamples(out _);

        /// <summary>As <see cref="TakeSamples()"/>, also giving how many vanilla ticks were summed.</summary>
        public TradeFlow[] TakeSamples(out int ticks)
        {
            var taken = (TradeFlow[])_pending.Clone();
            ticks = _ticks;
            Clear();
            return taken;
        }

        private void Add(TradeResource resource, int export, int import)
        {
            int r = (int)resource;
            if (export > 0) _pending[r].Export = Clamp(_pending[r].Export + export);
            if (import > 0) _pending[r].Import = Clamp(_pending[r].Import + import);
        }

        private void Clear()
        {
            for (int r = 0; r < _pending.Length; r++) _pending[r] = default;
            _ticks = 0;
        }

        private static long Clamp(long value) =>
            value > TradeResources.MaxAmount ? TradeResources.MaxAmount : value;
    }
}
