using System;
using CS2MultiplayerMod.Core.Diagnostics;
using CS2MultiplayerMod.Core.Protocol.Messages;
using CS2MultiplayerMod.Core.Session;
using CS2MultiplayerMod.Game.Diagnostics;
using Game;
using Game.City;
using Game.SceneFlow;
using Game.Simulation;
using Game.UI;
using Game.UI.Menu;
using Unity.Entities;
using UnityEngine;

namespace CS2MultiplayerMod.Game.Trade
{
    /// <summary>
    /// This player's city card in a trade region, pumped every UI frame: every <see cref="CardIntervalMs"/>
    /// it sends population, treasury, milestone and happiness, and a small camera picture of the city
    /// (first after <see cref="FirstPreviewDelayMs"/> in a city, then every <see cref="PreviewIntervalMs"/> or
    /// on request). While visiting another city the last figures of the own city are repeated. Idle outside
    /// a trade region.
    /// </summary>
    public sealed partial class TradeCitySystem : GameSystemBase
    {
        public const long CardIntervalMs = 15_000;
        public const long FirstPreviewDelayMs = 8_000;
        public const long PreviewIntervalMs = 5 * 60_000;

        private const int PreviewWidth = 400;
        private const int PreviewHeight = 225;

        /// <summary>A forced card (visit started, setting changed) still keeps the host's cooldown.</summary>
        private const long MinForcedGapMs = MultiplayerSession.MinCityInfoIntervalMs + 500;

        private CitySystem _citySystem;
        private CityConfigurationSystem _cityConfig;

        private bool _active;
        private long _lastCardMs;
        private bool _cardDue;
        private bool _wasOwnCity;
        private long _ownCitySinceMs;
        private long _lastPreviewMs;
        private bool _previewRequested;
        private byte[] _preview;
        private int _previewVersion;
        private int _sentPreviewVersion;
        private bool _lastAcceptsVisits;
        private int _lastVisiting;

        // The own city's last figures, repeated while it is not the open world.
        private string _cityName = "";
        private int _population;
        private long _money;
        private int _milestone;
        private int _happiness;
        private bool _haveFigures;

        protected override void OnCreate()
        {
            base.OnCreate();
            _citySystem = World.GetOrCreateSystemManaged<CitySystem>();
            _cityConfig = World.GetOrCreateSystemManaged<CityConfigurationSystem>();
        }

        /// <summary>UI: take a new picture of the city now.</summary>
        public void RequestPreview() => _previewRequested = true;

        protected override void OnUpdate()
        {
            MultiplayerService service = Mod.Service;
            MultiplayerSession session = service?.Session;
            if (session == null || session.Status != SessionStatus.Connected || !session.IsTradeRegion)
            {
                _active = false;
                return;
            }

            long now = service.NowMs;
            if (!_active)
            {
                _active = true;
                _cardDue = true;
                _sentPreviewVersion = 0; // a new session has seen no picture yet
                _lastCardMs = now - CardIntervalMs;
            }

            bool away = service.TradeVisitAway;
            bool ownCity = !away && InSettledCity();
            if (ownCity && !_wasOwnCity) _ownCitySinceMs = now;
            _wasOwnCity = ownCity;

            if (ownCity) ReadFigures();

            if (ownCity && now - _ownCitySinceMs >= FirstPreviewDelayMs &&
                (_preview == null || _previewRequested || now - _lastPreviewMs >= PreviewIntervalMs))
            {
                _previewRequested = false;
                _lastPreviewMs = now;
                byte[] picture = CapturePreview();
                if (picture != null)
                {
                    _preview = picture;
                    _previewVersion++;
                    _cardDue = true;
                }
            }

            bool accepts = Mod.Setting == null || Mod.Setting.TradeAllowVisits;
            int visiting = service.TradeVisitAwayPlayerId;
            if (accepts != _lastAcceptsVisits || visiting != _lastVisiting) _cardDue = true;

            if (now - _lastCardMs >= CardIntervalMs || (_cardDue && now - _lastCardMs >= MinForcedGapMs))
            {
                _lastCardMs = now;
                _cardDue = false;
                _lastAcceptsVisits = accepts;
                _lastVisiting = visiting;
                bool showFigures = (ownCity || away) && _haveFigures;
                var info = new CityInfoMessage
                {
                    InCity = showFigures,
                    CityName = showFigures ? _cityName : "",
                    Population = showFigures ? _population : 0,
                    Money = showFigures ? _money : 0,
                    Milestone = showFigures ? _milestone : 0,
                    Happiness = showFigures ? _happiness : 0,
                    AcceptsVisits = accepts,
                    VisitingPlayerId = visiting,
                    PreviewVersion = _preview != null ? _previewVersion : 0,
                    Preview = _preview != null && _previewVersion != _sentPreviewVersion ? _preview : Array.Empty<byte>(),
                };
                if (session.SendCityInfo(info) && _preview != null) _sentPreviewVersion = _previewVersion;
            }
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

        private void ReadFigures()
        {
            try
            {
                string name = _cityConfig.cityName ?? "";
                if (_haveFigures && name != _cityName)
                {
                    // Another city of this player: its picture is not this one.
                    _preview = null;
                    _ownCitySinceMs = Mod.Service.NowMs;
                }
                _cityName = name;

                Entity city = _citySystem.City;
                if (city == Entity.Null || !EntityManager.Exists(city)) return;
                if (EntityManager.HasComponent<Population>(city))
                {
                    Population population = EntityManager.GetComponentData<Population>(city);
                    _population = Math.Max(0, population.m_Population);
                    _happiness = Math.Max(0, Math.Min(100, population.m_AverageHappiness));
                }
                if (EntityManager.HasComponent<PlayerMoney>(city))
                    _money = EntityManager.GetComponentData<PlayerMoney>(city).money;
                if (EntityManager.HasComponent<MilestoneLevel>(city))
                    _milestone = Math.Max(0, Math.Min(CityInfoMessage.MaxMilestone,
                        EntityManager.GetComponentData<MilestoneLevel>(city).m_AchievedMilestone));
                _haveFigures = true;
            }
            catch (Exception ex)
            {
                SyncLog.Detail(LogTopic.Session, "City card figures unavailable this frame: " + ex.Message);
            }
        }

        /// <summary>The main camera's view as a small JPEG, or null.</summary>
        private static byte[] CapturePreview()
        {
            Camera camera = Camera.main;
            if (camera == null) return null;

            RenderTexture target = null;
            RenderTexture readable = null;
            Texture2D pixels = null;
            RenderTexture previous = RenderTexture.active;
            try
            {
                target = ScreenCaptureHelper.CreateRenderTarget("CS2MP-CityPreview", PreviewWidth, PreviewHeight);
                ScreenCaptureHelper.CaptureScreenshot(camera, target, new MenuHelpers.SaveGamePreviewSettings());

                // Into plain 8-bit sRGB, whatever format the capture target uses.
                readable = RenderTexture.GetTemporary(PreviewWidth, PreviewHeight, 0, RenderTextureFormat.ARGB32,
                    RenderTextureReadWrite.sRGB);
                Graphics.Blit(target, readable);
                RenderTexture.active = readable;
                pixels = new Texture2D(PreviewWidth, PreviewHeight, TextureFormat.RGB24, false);
                pixels.ReadPixels(new Rect(0, 0, PreviewWidth, PreviewHeight), 0, 0);
                pixels.Apply(false);

                for (int quality = 75; quality >= 35; quality -= 20)
                {
                    byte[] jpeg = pixels.EncodeToJPG(quality);
                    if (jpeg != null && jpeg.Length > 0 && jpeg.Length <= CityInfoMessage.MaxPreviewBytes) return jpeg;
                }
                return null;
            }
            catch (Exception ex)
            {
                SyncLog.Warn(LogTopic.Session, "Could not take a picture of the city: " + ex.Message);
                return null;
            }
            finally
            {
                RenderTexture.active = previous;
                if (pixels != null) UnityEngine.Object.Destroy(pixels);
                if (readable != null) RenderTexture.ReleaseTemporary(readable);
                if (target != null) UnityEngine.Object.Destroy(target);
            }
        }
    }
}
