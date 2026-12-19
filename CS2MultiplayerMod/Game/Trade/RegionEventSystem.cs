using System.Collections.Generic;
using CS2MultiplayerMod.Core.Diagnostics;
using CS2MultiplayerMod.Core.Protocol.Messages;
using CS2MultiplayerMod.Core.Session;
using CS2MultiplayerMod.Game.Diagnostics;
using CS2MultiplayerMod.Game.Sync.Infrastructure;
using Game;
using Game.Buildings;
using Game.City;
using Game.Common;
using Game.Events;
using Game.Prefabs;
using Game.SceneFlow;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;

namespace CS2MultiplayerMod.Game.Trade
{
    /// <summary>
    /// Watches this player's own city for what the other players' live ticker shows: buildings the player
    /// placed (zone-grown ones are left out) and buildings that catch fire. Runs at ModificationEnd, the
    /// last point a new building still carries <see cref="Created"/>. Buildings of one kind placed within
    /// <see cref="CoalesceMs"/> become one event, and events leave at most every <see cref="SendGapMs"/>,
    /// below the host's limit. Idle outside a trade region, while visiting and right after a city opened
    /// (a loaded city's buildings are not news).
    /// </summary>
    public sealed partial class RegionEventSystem : GameSystemBase
    {
        public const long QuietAfterOpenMs = 10_000;
        public const long CoalesceMs = 4_000;
        public const long SendGapMs = 2_500;
        private const long FireScanMs = 1_000;
        private const int MaxPending = 8;

        /// <summary>More new buildings than this in one frame is a load or a paste, not news.</summary>
        private const int MaxCreatedPerFrame = 40;

        private sealed class Pending
        {
            public RegionEventKind Kind;
            public string Subject;
            public int Count;
            public long FirstMs;
        }

        private PrefabSystem _prefabSystem;
        private CityConfigurationSystem _cityConfig;
        private EntityQuery _created;
        private EntityQuery _burning;

        private readonly List<Pending> _pending = new List<Pending>();
        private readonly HashSet<Entity> _onFire = new HashSet<Entity>();
        private readonly HashSet<Entity> _scan = new HashSet<Entity>();
        private bool _open;
        private long _openSinceMs;
        private string _cityName;
        private long _lastSendMs;
        private long _lastFireScanMs;

        protected override void OnCreate()
        {
            base.OnCreate();
            _prefabSystem = World.GetOrCreateSystemManaged<PrefabSystem>();
            _cityConfig = World.GetOrCreateSystemManaged<CityConfigurationSystem>();
            _created = GetEntityQuery(new EntityQueryDesc
            {
                All = new[]
                {
                    ComponentType.ReadOnly<Created>(), ComponentType.ReadOnly<Building>(),
                    ComponentType.ReadOnly<PrefabRef>(),
                },
                None = new[]
                {
                    ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Deleted>(),
                    ComponentType.ReadOnly<Owner>(),
                },
            });
            _burning = GetEntityQuery(new EntityQueryDesc
            {
                All = new[]
                {
                    ComponentType.ReadOnly<OnFire>(), ComponentType.ReadOnly<Building>(),
                    ComponentType.ReadOnly<PrefabRef>(),
                },
                None = new[] { ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Deleted>() },
            });
        }

        protected override void OnUpdate()
        {
            MultiplayerService service = Mod.Service;
            MultiplayerSession session = service?.Session;
            if (session == null || session.Status != SessionStatus.Connected || !session.IsTradeRegion ||
                service.TradeVisitAway || !InSettledCity())
            {
                Reset();
                return;
            }

            long now = service.NowMs;
            string name = _cityConfig.cityName ?? "";
            if (!_open || name != _cityName)
            {
                Reset();
                _open = true;
                _openSinceMs = now;
                _cityName = name;
            }

            bool quiet = now - _openSinceMs < QuietAfterOpenMs;
            if (!quiet) CollectBuilt(now);
            if (now - _lastFireScanMs >= FireScanMs)
            {
                _lastFireScanMs = now;
                ScanFires(now, report: !quiet);
            }
            Flush(session, now);
        }

        private void Reset()
        {
            _open = false;
            _pending.Clear();
            _onFire.Clear();
        }

        private void CollectBuilt(long now)
        {
            if (_created.IsEmptyIgnoreFilter) return;
            NativeArray<Entity> entities = _created.ToEntityArray(Allocator.Temp);
            try
            {
                if (entities.Length > MaxCreatedPerFrame) return;
                for (int i = 0; i < entities.Length; i++)
                {
                    Entity prefab = EntityManager.GetComponentData<PrefabRef>(entities[i]).m_Prefab;
                    if (prefab == Entity.Null || Game17Types.IsZoneGrown(EntityManager, prefab)) continue;
                    Add(RegionEventKind.Built, _prefabSystem.GetPrefabName(prefab), now);
                }
            }
            finally { entities.Dispose(); }
        }

        /// <summary>Remembers what burns; buildings that started burning since the last scan become events.</summary>
        private void ScanFires(long now, bool report)
        {
            _scan.Clear();
            if (!_burning.IsEmptyIgnoreFilter)
            {
                NativeArray<Entity> entities = _burning.ToEntityArray(Allocator.Temp);
                try
                {
                    for (int i = 0; i < entities.Length; i++)
                    {
                        Entity building = entities[i];
                        _scan.Add(building);
                        if (!report || _onFire.Contains(building)) continue;
                        Entity prefab = EntityManager.GetComponentData<PrefabRef>(building).m_Prefab;
                        if (prefab != Entity.Null) Add(RegionEventKind.Fire, _prefabSystem.GetPrefabName(prefab), now);
                    }
                }
                finally { entities.Dispose(); }
            }
            _onFire.Clear();
            _onFire.UnionWith(_scan);
        }

        private void Add(RegionEventKind kind, string subject, long now)
        {
            if (string.IsNullOrEmpty(subject)) return;
            for (int i = 0; i < _pending.Count; i++)
            {
                Pending p = _pending[i];
                if (p.Kind != kind || p.Subject != subject) continue;
                if (p.Count < RegionEventMessage.MaxCount) p.Count++;
                return;
            }
            // A flood (a whole district at once) keeps the first kinds; the ticker has room for few anyway.
            if (_pending.Count >= MaxPending) return;
            _pending.Add(new Pending { Kind = kind, Subject = subject, Count = 1, FirstMs = now });
        }

        /// <summary>Sends the oldest event whose coalescing window has passed, keeping the send gap.</summary>
        private void Flush(MultiplayerSession session, long now)
        {
            if (_pending.Count == 0 || now - _lastSendMs < SendGapMs) return;
            Pending p = _pending[0];
            // Fires go out at once; buildings wait in case more of the same kind follow.
            if (p.Kind == RegionEventKind.Built && now - p.FirstMs < CoalesceMs) return;
            _pending.RemoveAt(0);
            _lastSendMs = now;
            var message = new RegionEventMessage
            {
                Kind = p.Kind,
                CityName = _cityName ?? "",
                Subject = p.Subject,
                Count = p.Count,
            };
            if (session.SendRegionEvent(message))
                SyncLog.Detail(LogTopic.Session, "Region event sent: " + p.Kind + " " + p.Subject +
                    (p.Count > 1 ? " x" + p.Count : "") + ".");
        }

        private static bool InSettledCity()
        {
            try
            {
                GameManager manager = GameManager.instance;
                return manager != null && manager.gameMode.IsGame() && !manager.isGameLoading;
            }
            catch { return false; }
        }
    }
}
