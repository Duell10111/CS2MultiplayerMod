using System;
using CS2MultiplayerMod.Core.Diagnostics;
using CS2MultiplayerMod.Core.Networking;
using CS2MultiplayerMod.Core.Protocol.Messages;

namespace CS2MultiplayerMod.Core.Session
{
    /// <summary>
    /// Trade-region live ticker events. Every player sends what happens in their own city; the host stamps
    /// the sender, relays it to everyone else and keeps nothing. A token bucket per client keeps a busy
    /// builder from flooding the others.
    /// </summary>
    public sealed partial class MultiplayerSession
    {
        /// <summary>Events a client may send in a burst.</summary>
        public const int RegionEventBurst = 6;

        /// <summary>One event comes back into a client's bucket every this many milliseconds.</summary>
        public const long RegionEventRefillIntervalMs = 2000;

        /// <summary>Publishes an event of this player's city to the others. False when not connected to a trade region.</summary>
        public bool SendRegionEvent(RegionEventMessage regionEvent)
        {
            if (regionEvent == null || Status != SessionStatus.Connected || !IsTradeRegion) return false;
            regionEvent.PlayerId = LocalPlayerId;
            regionEvent.PlayerName = LocalPlayerName;
            if (Role == SessionRole.Host) BroadcastToAll(regionEvent, ConnectionId.None);
            else SendTo(ConnectionId.Server, regionEvent);
            return true;
        }

        private void HandleRegionEvent(ConnectionId from, Peer peer, RegionEventMessage regionEvent, long nowMs)
        {
            if (!IsTradeRegion)
            {
                Punt(from, peer, "sent a region event to a shared-city session", regionEvent.Type.ToString());
                return;
            }

            if (Role == SessionRole.Client)
            {
                if (from != ConnectionId.Server) return;
                NotifyRegionEvent(regionEvent);
                return;
            }

            if (!TakeRegionEventToken(peer, nowMs))
            {
                _log.Detail(LogTopic.Session, "Dropping a region event from " + peer + ": too many in a row.");
                return;
            }

            // Never trust the claimed identity.
            regionEvent.PlayerId = peer.PlayerId;
            regionEvent.PlayerName = peer.Name;
            BroadcastToAll(regionEvent, from);
            NotifyRegionEvent(regionEvent);
        }

        private static bool TakeRegionEventToken(Peer peer, long nowMs)
        {
            if (peer.RegionEventTokens < 0)
            {
                peer.RegionEventTokens = RegionEventBurst;
                peer.RegionEventRefillMs = nowMs;
            }
            else if (nowMs > peer.RegionEventRefillMs)
            {
                peer.RegionEventTokens = Math.Min(RegionEventBurst, peer.RegionEventTokens +
                    (nowMs - peer.RegionEventRefillMs) / (double)RegionEventRefillIntervalMs);
                peer.RegionEventRefillMs = nowMs;
            }

            if (peer.RegionEventTokens < 1) return false;
            peer.RegionEventTokens -= 1;
            return true;
        }

        private void NotifyRegionEvent(RegionEventMessage regionEvent)
        {
            for (int i = 0; i < _observers.Count; i++)
                try { _observers[i].OnRegionEvent(regionEvent); }
                catch (Exception ex) { LogObserverError("OnRegionEvent", ex); }
        }
    }
}
