using CS2MultiplayerMod.Core.Networking;
using CS2MultiplayerMod.Core.Protocol.Messages;

namespace CS2MultiplayerMod.Core.Session
{
    /// <summary>
    /// Session events, all on the game thread (<see cref="MultiplayerSession.Update"/>). Derive from
    /// <see cref="SessionObserver"/> to override only what is needed.
    /// </summary>
    public interface ISessionObserver
    {
        void OnStatusChanged(SessionStatus status, string detail);
        void OnPeerJoined(Peer peer);
        void OnPeerLeft(Peer peer, string reason);
        void OnChatReceived(string senderName, string text);
        void OnCommandReceived(SimulationCommandMessage command);

        /// <summary>A replicated state snapshot arrived (clients only). Apply it to the world.</summary>
        void OnStateReceived(StateSnapshotMessage snapshot);

        /// <summary>Host only: apply the edit; the next snapshot confirms it.</summary>
        void OnStateEditReceived(StateEditMessage edit);

        /// <summary>Another player's position update arrived.</summary>
        void OnPlayerStateReceived(PlayerStateMessage state);
        void OnMapPingReceived(MapPingMessage ping);

        /// <summary>A complete blob (all chunks reassembled) arrived on a named channel.</summary>
        void OnBlobReceived(string channel, byte[] data);

        /// <summary>A complete epoch-tagged blob; the base forwards to the two-argument overload.</summary>
        void OnBlobReceived(string channel, long transferId, byte[] data);

        /// <summary>An atomic world-sync control stage arrived.</summary>
        void OnWorldSyncControl(WorldSyncStage stage, long epoch, float resumeSpeed,
            ConnectionId connection);

        /// <summary>
        /// Host only: stream the world to <paramref name="connection"/>, or everyone for
        /// <see cref="ConnectionId.None"/>.
        /// </summary>
        void OnResyncRequested(int playerId, ConnectionId connection);
        void OnStateResyncRequested(ConnectionId connection, long requestId, StateDigest[] digests);
        void OnStateRepairReceived(StateRepairMessage message);

        /// <summary>Host only, trade region: a city's report, identity already stamped by the host.</summary>
        void OnTradeReportReceived(TradeReportMessage report);

        /// <summary>Trade region: a settled trade window (on the host too, for its own city).</summary>
        void OnTradeSettlementReceived(TradeSettlementMessage settlement);

        /// <summary>Trade region: a player's city card (also this player's own). <see cref="CityInfoMessage.Present"/> false: they left.</summary>
        void OnCityInfoReceived(CityInfoMessage info);

        /// <summary>Trade region, visited player: someone asks to visit this city. Answer with Accept/RefuseVisit.</summary>
        void OnVisitRequested(long transferId, int requesterId, string requesterName);

        /// <summary>Trade region, visited player: the visitor gave up; stop preparing the copy.</summary>
        void OnVisitCanceled(long transferId);

        /// <summary>Trade region, visitor: the visited player accepted or refused.</summary>
        void OnVisitAnswered(VisitControlMessage answer);

        /// <summary>Trade region, visitor: the complete copy of the visited city.</summary>
        void OnVisitReceived(int sourcePlayerId, long transferId, byte[] data);

        /// <summary>Trade region: something happened in another player's city (never this player's own).</summary>
        void OnRegionEvent(RegionEventMessage regionEvent);

        void OnError(string message);
    }

    /// <summary>No-op base so observers can override selectively.</summary>
    public abstract class SessionObserver : ISessionObserver
    {
        public virtual void OnStatusChanged(SessionStatus status, string detail) { }
        public virtual void OnPeerJoined(Peer peer) { }
        public virtual void OnPeerLeft(Peer peer, string reason) { }
        public virtual void OnChatReceived(string senderName, string text) { }
        public virtual void OnCommandReceived(SimulationCommandMessage command) { }
        public virtual void OnStateReceived(StateSnapshotMessage snapshot) { }
        public virtual void OnStateEditReceived(StateEditMessage edit) { }
        public virtual void OnPlayerStateReceived(PlayerStateMessage state) { }
        public virtual void OnMapPingReceived(MapPingMessage ping) { }
        public virtual void OnBlobReceived(string channel, byte[] data) { }
        public virtual void OnBlobReceived(string channel, long transferId, byte[] data) =>
            OnBlobReceived(channel, data);
        public virtual void OnWorldSyncControl(WorldSyncStage stage, long epoch, float resumeSpeed,
            ConnectionId connection) { }
        public virtual void OnResyncRequested(int playerId, ConnectionId connection) { }
        public virtual void OnStateResyncRequested(ConnectionId connection, long requestId, StateDigest[] digests) { }
        public virtual void OnStateRepairReceived(StateRepairMessage message) { }
        public virtual void OnTradeReportReceived(TradeReportMessage report) { }
        public virtual void OnTradeSettlementReceived(TradeSettlementMessage settlement) { }
        public virtual void OnCityInfoReceived(CityInfoMessage info) { }
        public virtual void OnVisitRequested(long transferId, int requesterId, string requesterName) { }
        public virtual void OnVisitCanceled(long transferId) { }
        public virtual void OnVisitAnswered(VisitControlMessage answer) { }
        public virtual void OnVisitReceived(int sourcePlayerId, long transferId, byte[] data) { }
        public virtual void OnRegionEvent(RegionEventMessage regionEvent) { }
        public virtual void OnError(string message) { }
    }
}
