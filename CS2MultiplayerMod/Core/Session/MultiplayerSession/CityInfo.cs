using System;
using System.Collections.Generic;
using CS2MultiplayerMod.Core.Diagnostics;
using CS2MultiplayerMod.Core.Networking;
using CS2MultiplayerMod.Core.Protocol.Messages;

namespace CS2MultiplayerMod.Core.Session
{
    /// <summary>
    /// Trade-region city cards. Every player sends their own card; the host stamps the sender, relays it to
    /// everyone else, keeps the latest card per player (preview included) for players who join later, and
    /// announces a leave with an absent card. The local player's own card is reported to the local
    /// observers too.
    /// </summary>
    public sealed partial class MultiplayerSession
    {
        /// <summary>Shortest gap the host accepts between two cards of one client.</summary>
        public const long MinCityInfoIntervalMs = 2000;

        // Host only: the latest card per player, preview merged in, replayed to every join.
        private readonly Dictionary<int, CityInfoMessage> _cityInfos = new Dictionary<int, CityInfoMessage>();

        /// <summary>Publishes this player's city card. False when not connected to a trade region.</summary>
        public bool SendCityInfo(CityInfoMessage info)
        {
            if (info == null || Status != SessionStatus.Connected || !IsTradeRegion) return false;
            info.PlayerId = LocalPlayerId;
            info.PlayerName = LocalPlayerName;
            info.Present = true;
            if (Role == SessionRole.Host)
            {
                RememberCityInfo(info);
                BroadcastToAll(info, ConnectionId.None);
            }
            else
                SendTo(ConnectionId.Server, info);
            NotifyCityInfo(info);
            return true;
        }

        private void HandleCityInfo(ConnectionId from, Peer peer, CityInfoMessage info, long nowMs)
        {
            if (!IsTradeRegion)
            {
                Punt(from, peer, "sent a city card to a shared-city session", info.Type.ToString());
                return;
            }

            if (Role == SessionRole.Client)
            {
                if (from != ConnectionId.Server) return;
                NotifyCityInfo(info);
                return;
            }

            if (peer.LastCityInfoMs.HasValue && nowMs - peer.LastCityInfoMs.Value < MinCityInfoIntervalMs)
            {
                _log.Detail(LogTopic.Session, "Dropping a city card from " + peer + ": sent within " +
                    MinCityInfoIntervalMs + " ms of the previous one.");
                return;
            }

            peer.LastCityInfoMs = nowMs;
            // Never trust the claimed identity; only the host announces a leave.
            info.PlayerId = peer.PlayerId;
            info.PlayerName = peer.Name;
            info.Present = true;
            RememberCityInfo(info);
            BroadcastToAll(info, from);
            NotifyCityInfo(info);
        }

        /// <summary>Host: keeps the card, carrying the previous preview over when this one only repeats its version.</summary>
        private void RememberCityInfo(CityInfoMessage info)
        {
            var stored = new CityInfoMessage
            {
                PlayerId = info.PlayerId,
                PlayerName = info.PlayerName,
                Present = true,
                InCity = info.InCity,
                CityName = info.CityName,
                Population = info.Population,
                Money = info.Money,
                Milestone = info.Milestone,
                Happiness = info.Happiness,
                AcceptsVisits = info.AcceptsVisits,
                VisitingPlayerId = info.VisitingPlayerId,
                PreviewVersion = info.PreviewVersion,
                Preview = info.Preview ?? Array.Empty<byte>(),
            };
            if (stored.Preview.Length == 0 &&
                _cityInfos.TryGetValue(info.PlayerId, out CityInfoMessage previous) &&
                previous.PreviewVersion == info.PreviewVersion)
                stored.Preview = previous.Preview;
            _cityInfos[info.PlayerId] = stored;
        }

        /// <summary>Host: a newly joined player gets every card the host knows, previews included.</summary>
        private void ReplayCityInfos(ConnectionId target)
        {
            if (Role != SessionRole.Host || !IsTradeRegion) return;
            foreach (CityInfoMessage info in _cityInfos.Values) SendTo(target, info);
        }

        /// <summary>Host: drops a leaving player's card and tells everyone.</summary>
        private void ForgetCityInfo(Peer peer)
        {
            if (Role != SessionRole.Host || !IsTradeRegion) return;
            if (!_cityInfos.Remove(peer.PlayerId)) return;
            var gone = new CityInfoMessage { PlayerId = peer.PlayerId, PlayerName = peer.Name ?? "Player", Present = false };
            BroadcastToAll(gone, ConnectionId.None);
            NotifyCityInfo(gone);
        }

        private void NotifyCityInfo(CityInfoMessage info)
        {
            for (int i = 0; i < _observers.Count; i++)
                try { _observers[i].OnCityInfoReceived(info); }
                catch (Exception ex) { LogObserverError("OnCityInfoReceived", ex); }
        }
    }
}
