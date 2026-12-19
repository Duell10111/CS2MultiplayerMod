using System;
using System.Collections.Generic;
using CS2MultiplayerMod.Core.Diagnostics;
using CS2MultiplayerMod.Core.Networking;
using CS2MultiplayerMod.Core.Protocol;
using CS2MultiplayerMod.Core.Protocol.Messages;

namespace CS2MultiplayerMod.Core.Session
{
    /// <summary>
    /// Trade-region city visits: a player asks for a copy of another player's city to look around in.
    /// The host routes every step and forwards the copy slice by slice; clients never talk to each other.
    /// This layer only moves bytes; saving, loading and returning to one's own city are the game's part.
    /// <list type="bullet">
    /// <item>visitor -> host: Request (the city to visit);</item>
    /// <item>host -> visited player: Request (the visitor, a new transfer id);</item>
    /// <item>visited player -> host -> visitor: Accepted or Refused, then the copy in <see cref="VisitChunkMessage"/>s;</item>
    /// <item>visitor -> host -> visited player: Cancel.</item>
    /// </list>
    /// </summary>
    public sealed partial class MultiplayerSession
    {
        /// <summary>Shortest gap the host accepts between two visit requests of one player.</summary>
        public const long MinVisitRequestIntervalMs = 5000;

        /// <summary>A route with no step and no slice for this long is dropped (saving a big city takes a while).</summary>
        public const long VisitRouteTimeoutMs = 180_000;

        /// <summary>
        /// How fast a client uploads a copy: well under the host's per-client byte budget
        /// (<see cref="PeerRateLimiter.MaxBytesPerSecond"/>), so a visit never trips it.
        /// </summary>
        public const int VisitUploadBytesPerSecond = 2 * 1024 * 1024;

        /// <summary>Largest city copy a visit carries.</summary>
        public const int MaxVisitBytes = (int)BlobSource.MaxBytes;

        private sealed class VisitRoute
        {
            public long Id;
            public int RequesterId;
            public int TargetId;
            public long LastActivityMs;
        }

        private sealed class VisitUpload
        {
            public long Id;
            public int RequesterId;
            public BlobSource Data;
            public int Offset;
        }

        // Host only: open visits by transfer id.
        private readonly Dictionary<long, VisitRoute> _visitRoutes = new Dictionary<long, VisitRoute>();
        private long _nextVisitTransferId = 1;
        private long _lastLocalVisitRequestMs = long.MinValue;
        private long _lastVisitSweepMs;
        // The caller's clock at the last Update, for steps that start outside a message.
        private long _visitNowMs;

        // Visitor side: the city asked for, and the copy being reassembled.
        private int _pendingVisitTarget;
        private long _incomingVisitId;
        private BlobReassembler _incomingVisit;

        // Visited side: the copy being sent, one at a time.
        private VisitUpload _visitUpload;
        private long _visitUploadClockMs = -1;
        private double _visitUploadAllowance;

        /// <summary>The player whose city this machine asked to visit; 0 when none is pending.</summary>
        public int PendingVisitTarget => _pendingVisitTarget;

        /// <summary>Bytes of the incoming city copy so far, and its size (0 before the first slice).</summary>
        public int VisitDownloadReceived => _incomingVisit != null ? _incomingVisit.ReceivedBytes : 0;
        public int VisitDownloadTotal => _incomingVisit != null ? _incomingVisit.ExpectedBytes : 0;

        /// <summary>True while this machine sends a copy of its city to a visitor.</summary>
        public bool VisitUploadActive => _visitUpload != null;

        /// <summary>
        /// Asks to visit <paramref name="targetPlayerId"/>'s city. The answer arrives as
        /// <see cref="ISessionObserver.OnVisitAnswered"/>, the copy as <see cref="ISessionObserver.OnVisitReceived"/>.
        /// False when not connected to a trade region or when the target is this player.
        /// </summary>
        public bool RequestVisit(int targetPlayerId)
        {
            if (Status != SessionStatus.Connected || !IsTradeRegion || targetPlayerId <= 0 ||
                targetPlayerId == LocalPlayerId)
                return false;
            ClearIncomingVisit();
            _pendingVisitTarget = targetPlayerId;
            if (Role == SessionRole.Host)
            {
                if (_lastLocalVisitRequestMs != long.MinValue && _visitNowMs - _lastLocalVisitRequestMs < MinVisitRequestIntervalMs)
                {
                    DeliverToRequester(HostPlayerId, new VisitControlMessage(VisitStage.Refused, 0, targetPlayerId,
                        "", VisitRefusal.TooSoon));
                    return true;
                }
                _lastLocalVisitRequestMs = _visitNowMs;
                OpenVisitRoute(HostPlayerId, LocalPlayerName, targetPlayerId, _visitNowMs);
            }
            else
                SendTo(ConnectionId.Server, new VisitControlMessage(VisitStage.Request, 0, targetPlayerId));
            return true;
        }

        /// <summary>Visitor: gives up on the pending visit and tells the visited player to stop.</summary>
        public void CancelVisit()
        {
            long id = _incomingVisitId;
            int target = _pendingVisitTarget;
            ClearIncomingVisit();
            _pendingVisitTarget = 0;
            if (target == 0 || Status != SessionStatus.Connected) return;
            if (Role == SessionRole.Host)
            {
                foreach (VisitRoute route in new List<VisitRoute>(_visitRoutes.Values))
                    if (route.RequesterId == HostPlayerId) CloseVisitRoute(route, cancelTarget: true);
            }
            else if (id > 0)
                SendTo(ConnectionId.Server, new VisitControlMessage(VisitStage.Cancel, id, target));
        }

        /// <summary>Visited player: a copy is on its way (shown to the visitor while the city saves).</summary>
        public void AcceptVisit(long transferId) => AnswerVisit(transferId, VisitStage.Accepted, VisitRefusal.None);

        /// <summary>Visited player: no visit this time.</summary>
        public void RefuseVisit(long transferId, VisitRefusal reason) => AnswerVisit(transferId, VisitStage.Refused, reason);

        /// <summary>
        /// Visited player: sends <paramref name="data"/> (a city copy) to the visitor of
        /// <paramref name="transferId"/>, paced in <see cref="Update"/>. The session keeps its own lease on
        /// the data. False when another copy is still being sent or the visit is gone.
        /// </summary>
        public bool StartVisitUpload(long transferId, int requesterId, BlobSource data)
        {
            if (data == null || data.Length <= 0 || data.Length > MaxVisitBytes || transferId <= 0 ||
                Status != SessionStatus.Connected || !IsTradeRegion || _visitUpload != null)
                return false;
            if (Role == SessionRole.Host &&
                (!_visitRoutes.TryGetValue(transferId, out VisitRoute route) || route.TargetId != HostPlayerId))
                return false;
            data.Retain();
            _visitUpload = new VisitUpload { Id = transferId, RequesterId = requesterId, Data = data };
            _visitUploadClockMs = -1;
            _visitUploadAllowance = 0;
            _log.Event(LogTopic.WorldTransfer, "Sending a copy of this city (" + (data.Length / 1024) +
                " KB) for visit " + transferId + ".");
            return true;
        }

        private void AnswerVisit(long transferId, VisitStage stage, VisitRefusal reason)
        {
            if (transferId <= 0 || Status != SessionStatus.Connected || !IsTradeRegion) return;
            if (stage == VisitStage.Refused && _visitUpload != null && _visitUpload.Id == transferId) StopVisitUpload();
            if (Role == SessionRole.Host)
            {
                if (!_visitRoutes.TryGetValue(transferId, out VisitRoute route) || route.TargetId != HostPlayerId) return;
                route.LastActivityMs = _visitNowMs;
                DeliverToRequester(route.RequesterId,
                    new VisitControlMessage(stage, transferId, HostPlayerId, LocalPlayerName, reason));
                if (stage == VisitStage.Refused) _visitRoutes.Remove(transferId);
            }
            else
                SendTo(ConnectionId.Server, new VisitControlMessage(stage, transferId, 0, "", reason));
        }

        private void HandleVisitControl(ConnectionId from, Peer peer, VisitControlMessage control, long nowMs)
        {
            if (!IsTradeRegion)
            {
                Punt(from, peer, "sent a visit message to a shared-city session", control.Type.ToString());
                return;
            }

            if (Role == SessionRole.Client)
            {
                if (from != ConnectionId.Server) return;
                HandleVisitControlFromHost(control);
                return;
            }

            switch (control.Stage)
            {
                case VisitStage.Request:
                    if (peer.LastVisitRequestMs.HasValue && nowMs - peer.LastVisitRequestMs.Value < MinVisitRequestIntervalMs)
                    {
                        SendTo(from, new VisitControlMessage(VisitStage.Refused, 0, control.PlayerId, "",
                            VisitRefusal.TooSoon));
                        return;
                    }
                    peer.LastVisitRequestMs = nowMs;
                    if (control.PlayerId == peer.PlayerId)
                    {
                        SendTo(from, new VisitControlMessage(VisitStage.Refused, 0, control.PlayerId, "",
                            VisitRefusal.NoCity));
                        return;
                    }
                    OpenVisitRoute(peer.PlayerId, peer.Name, control.PlayerId, nowMs);
                    return;

                case VisitStage.Accepted:
                case VisitStage.Refused:
                {
                    // Only the visited player answers, and only for its own route.
                    if (!_visitRoutes.TryGetValue(control.TransferId, out VisitRoute route) ||
                        route.TargetId != peer.PlayerId)
                        return;
                    route.LastActivityMs = nowMs;
                    DeliverToRequester(route.RequesterId, new VisitControlMessage(control.Stage, route.Id,
                        peer.PlayerId, peer.Name, control.Stage == VisitStage.Refused ? control.Reason : VisitRefusal.None));
                    if (control.Stage == VisitStage.Refused) _visitRoutes.Remove(route.Id);
                    return;
                }

                case VisitStage.Cancel:
                {
                    if (!_visitRoutes.TryGetValue(control.TransferId, out VisitRoute route)) return;
                    if (route.RequesterId == peer.PlayerId) CloseVisitRoute(route, cancelTarget: true);
                    return;
                }
            }
        }

        private void HandleVisitControlFromHost(VisitControlMessage control)
        {
            switch (control.Stage)
            {
                case VisitStage.Request:
                    NotifyVisitRequested(control.TransferId, control.PlayerId, control.PlayerName);
                    return;
                case VisitStage.Accepted:
                case VisitStage.Refused:
                    DeliverVisitAnswer(control);
                    return;
                case VisitStage.Cancel:
                    if (_visitUpload != null && _visitUpload.Id == control.TransferId)
                    {
                        _log.Event(LogTopic.WorldTransfer, "The visitor canceled visit " + control.TransferId + ".");
                        StopVisitUpload();
                    }
                    NotifyVisitCanceled(control.TransferId);
                    return;
            }
        }

        /// <summary>Host: opens a route and asks the visited player, or refuses right away.</summary>
        private void OpenVisitRoute(int requesterId, string requesterName, int targetId, long nowMs)
        {
            // One open visit per visitor: a new request replaces the old one.
            foreach (VisitRoute old in new List<VisitRoute>(_visitRoutes.Values))
                if (old.RequesterId == requesterId) CloseVisitRoute(old, cancelTarget: true);

            Peer target = targetId == HostPlayerId ? null : FindHandshakedPeer(targetId);
            if (targetId != HostPlayerId && target == null)
            {
                DeliverToRequester(requesterId, new VisitControlMessage(VisitStage.Refused, 0, targetId, "",
                    VisitRefusal.Gone));
                return;
            }

            var route = new VisitRoute
            {
                Id = _nextVisitTransferId++,
                RequesterId = requesterId,
                TargetId = targetId,
                LastActivityMs = nowMs,
            };
            _visitRoutes[route.Id] = route;
            _log.Event(LogTopic.Session, "Visit " + route.Id + ": player #" + requesterId + " asks to visit player #" +
                targetId + ".");
            if (target == null)
                NotifyVisitRequested(route.Id, requesterId, requesterName);
            else
                SendTo(target.Connection, new VisitControlMessage(VisitStage.Request, route.Id, requesterId,
                    requesterName));
        }

        /// <summary>Host: ends a route; with <paramref name="cancelTarget"/> the visited player stops sending.</summary>
        private void CloseVisitRoute(VisitRoute route, bool cancelTarget)
        {
            _visitRoutes.Remove(route.Id);
            if (!cancelTarget) return;
            if (route.TargetId == HostPlayerId)
            {
                if (_visitUpload != null && _visitUpload.Id == route.Id) StopVisitUpload();
                NotifyVisitCanceled(route.Id);
                return;
            }
            Peer target = FindHandshakedPeer(route.TargetId);
            if (target != null)
                SendTo(target.Connection, new VisitControlMessage(VisitStage.Cancel, route.Id, route.RequesterId));
        }

        /// <summary>Host: a control step for the visitor, local when the host itself is visiting.</summary>
        private void DeliverToRequester(int requesterId, VisitControlMessage control)
        {
            if (requesterId == HostPlayerId)
            {
                DeliverVisitAnswer(control);
                return;
            }
            Peer requester = FindHandshakedPeer(requesterId);
            if (requester != null) SendTo(requester.Connection, control);
        }

        /// <summary>Visitor: an answer to the pending request, dropped when it is about another city.</summary>
        private void DeliverVisitAnswer(VisitControlMessage control)
        {
            if (_pendingVisitTarget == 0 || control.PlayerId != _pendingVisitTarget) return;
            if (control.TransferId > 0) _incomingVisitId = control.TransferId;
            if (control.Stage == VisitStage.Refused)
            {
                ClearIncomingVisit();
                _pendingVisitTarget = 0;
            }
            NotifyVisitAnswered(control);
        }

        private void HandleVisitChunk(ConnectionId from, Peer peer, VisitChunkMessage chunk, long nowMs)
        {
            if (!IsTradeRegion)
            {
                Punt(from, peer, "sent a visit chunk to a shared-city session", chunk.Type.ToString());
                return;
            }

            if (Role == SessionRole.Client)
            {
                if (from == ConnectionId.Server) DeliverVisitChunk(chunk, nowMs);
                return;
            }

            // In-flight slices of a canceled visit still arrive; they are dropped quietly.
            if (!_visitRoutes.TryGetValue(chunk.TransferId, out VisitRoute route) || route.TargetId != peer.PlayerId)
                return;
            route.LastActivityMs = nowMs;
            VisitChunkMessage forward = chunk.Readdressed(peer.PlayerId);
            if (chunk.Last) _visitRoutes.Remove(route.Id);
            if (route.RequesterId == HostPlayerId)
            {
                DeliverVisitChunk(forward, nowMs);
                return;
            }
            Peer requester = FindHandshakedPeer(route.RequesterId);
            if (requester != null)
                SendTo(requester.Connection, forward);
            else
                CloseVisitRoute(route, cancelTarget: true);
        }

        /// <summary>Visitor: reassembles the copy of the pending visit and hands it over when complete.</summary>
        private void DeliverVisitChunk(VisitChunkMessage chunk, long nowMs)
        {
            if (_pendingVisitTarget == 0 || chunk.PlayerId != _pendingVisitTarget) return;
            if (_incomingVisitId > 0 && chunk.TransferId != _incomingVisitId) return;
            if (chunk.TotalBytes > MaxVisitBytes)
            {
                _log.Warn(LogTopic.WorldTransfer, "Dropping a city copy of " + chunk.TotalBytes + " bytes: too large.");
                FailIncomingVisit(chunk.TransferId);
                return;
            }

            try
            {
                if (_incomingVisit == null)
                {
                    _incomingVisitId = chunk.TransferId;
                    _incomingVisit = new BlobReassembler(chunk.TotalBytes, nowMs);
                }
                byte[] data = chunk.Data;
                if (chunk.Count != data.Length)
                {
                    data = new byte[chunk.Count];
                    Buffer.BlockCopy(chunk.Data, 0, data, 0, chunk.Count);
                }
                _incomingVisit.Append(chunk.TotalBytes, data, nowMs);
                if (!chunk.Last) return;

                byte[] copy = _incomingVisit.Complete();
                int source = _pendingVisitTarget;
                long id = _incomingVisitId;
                ClearIncomingVisit();
                _pendingVisitTarget = 0;
                _log.Event(LogTopic.WorldTransfer, "City copy for visit " + id + " received (" + (copy.Length / 1024) +
                    " KB).");
                NotifyVisitReceived(source, id, copy);
            }
            catch (ProtocolException ex)
            {
                _log.Warn(LogTopic.WorldTransfer, "Dropping the city copy of visit " + chunk.TransferId + ": " + ex.Message);
                FailIncomingVisit(chunk.TransferId);
            }
        }

        /// <summary>Visitor: a broken copy ends the visit like a refusal, and the sender is told to stop.</summary>
        private void FailIncomingVisit(long transferId)
        {
            int target = _pendingVisitTarget;
            CancelVisit();
            NotifyVisitAnswered(new VisitControlMessage(VisitStage.Refused, transferId, target, "", VisitRefusal.Failed));
        }

        /// <summary>Visited side: sends the next slices of the copy, paced and behind the socket's backlog.</summary>
        private void PumpVisitUpload()
        {
            VisitUpload upload = _visitUpload;
            if (upload == null || _transport == null) return;

            ConnectionId target = ConnectionId.Server;
            if (Role == SessionRole.Host)
            {
                Peer requester = FindHandshakedPeer(upload.RequesterId);
                if (requester == null || !_visitRoutes.ContainsKey(upload.Id))
                {
                    StopVisitUpload();
                    return;
                }
                target = requester.Connection;
            }

            // A client paces itself below the host's byte budget; the host only minds the socket.
            long now = MonotonicClock.NowMs;
            if (Role == SessionRole.Client)
            {
                if (_visitUploadClockMs < 0) _visitUploadClockMs = now;
                _visitUploadAllowance = Math.Min(ProtocolConstants.BlobChunkBytes * 2,
                    _visitUploadAllowance + (now - _visitUploadClockMs) * (VisitUploadBytesPerSecond / 1000.0));
                _visitUploadClockMs = now;
            }

            for (int chunks = 0; chunks < 4 && _visitUpload != null &&
                 _transport.PendingSendBytes < BlobSendWindowBytes; chunks++)
            {
                int size = Math.Min(ProtocolConstants.BlobChunkBytes, upload.Data.Length - upload.Offset);
                if (Role == SessionRole.Client)
                {
                    if (_visitUploadAllowance < size) return;
                    _visitUploadAllowance -= size;
                }
                try { upload.Data.Read(upload.Offset, _blobChunkBuffer, size); }
                catch (Exception ex)
                {
                    _log.Warn(LogTopic.WorldTransfer, "Reading the city copy failed: " + ex.Message);
                    long id = upload.Id;
                    StopVisitUpload();
                    RefuseVisit(id, VisitRefusal.Failed);
                    return;
                }
                upload.Offset += size;
                bool last = upload.Offset == upload.Data.Length;
                SendTo(target, new VisitChunkMessage(upload.Id, Role == SessionRole.Host ? HostPlayerId : upload.RequesterId,
                    upload.Data.Length, last, _blobChunkBuffer, size));
                if (!last) continue;

                _log.Event(LogTopic.WorldTransfer, "City copy for visit " + upload.Id + " sent.");
                if (Role == SessionRole.Host) _visitRoutes.Remove(upload.Id);
                StopVisitUpload();
            }
        }

        private void StopVisitUpload()
        {
            if (_visitUpload == null) return;
            _visitUpload.Data.Dispose();
            _visitUpload = null;
        }

        private void ClearIncomingVisit()
        {
            _incomingVisit = null;
            _incomingVisitId = 0;
        }

        /// <summary>Host: routes and visitors that stopped moving are given up.</summary>
        private void SweepVisits(long nowMs)
        {
            if (nowMs - _lastVisitSweepMs < 5000) return;
            _lastVisitSweepMs = nowMs;

            if (Role == SessionRole.Host && _visitRoutes.Count > 0)
                foreach (VisitRoute route in new List<VisitRoute>(_visitRoutes.Values))
                {
                    if (nowMs - route.LastActivityMs < VisitRouteTimeoutMs) continue;
                    _log.Warn(LogTopic.Session, "Visit " + route.Id + " stalled; giving up.");
                    CloseVisitRoute(route, cancelTarget: true);
                    DeliverToRequester(route.RequesterId, new VisitControlMessage(VisitStage.Refused, route.Id,
                        route.TargetId, "", VisitRefusal.Failed));
                }

            if (_incomingVisit != null && nowMs - _incomingVisit.LastChunkAtMs > BlobStallTimeoutMs)
            {
                _log.Warn(LogTopic.WorldTransfer, "The city copy of visit " + _incomingVisitId + " stalled.");
                FailIncomingVisit(_incomingVisitId);
            }
        }

        /// <summary>Host: a player left; their visits end on both sides.</summary>
        private void ForgetVisitsOf(Peer peer)
        {
            if (Role != SessionRole.Host || _visitRoutes.Count == 0) return;
            foreach (VisitRoute route in new List<VisitRoute>(_visitRoutes.Values))
            {
                if (route.RequesterId == peer.PlayerId)
                    CloseVisitRoute(route, cancelTarget: true);
                else if (route.TargetId == peer.PlayerId)
                {
                    _visitRoutes.Remove(route.Id);
                    DeliverToRequester(route.RequesterId, new VisitControlMessage(VisitStage.Refused, route.Id,
                        route.TargetId, peer.Name ?? "", VisitRefusal.Gone));
                }
            }
        }

        /// <summary>Everything a trade region keeps per player: cards and visits. Called when a peer leaves.</summary>
        private void ForgetTradePeer(Peer peer)
        {
            ForgetCityInfo(peer);
            ForgetVisitsOf(peer);
        }

        private void ResetTradeRegionState()
        {
            _cityInfos.Clear();
            _visitRoutes.Clear();
            _nextVisitTransferId = 1;
            _lastLocalVisitRequestMs = long.MinValue;
            _pendingVisitTarget = 0;
            ClearIncomingVisit();
            StopVisitUpload();
        }

        private Peer FindHandshakedPeer(int playerId)
        {
            foreach (Peer peer in _peers.Values)
                if (peer.Handshaked && peer.PlayerId == playerId) return peer;
            return null;
        }

        private void NotifyVisitRequested(long transferId, int requesterId, string requesterName)
        {
            for (int i = 0; i < _observers.Count; i++)
                try { _observers[i].OnVisitRequested(transferId, requesterId, requesterName); }
                catch (Exception ex) { LogObserverError("OnVisitRequested", ex); }
        }

        private void NotifyVisitCanceled(long transferId)
        {
            for (int i = 0; i < _observers.Count; i++)
                try { _observers[i].OnVisitCanceled(transferId); }
                catch (Exception ex) { LogObserverError("OnVisitCanceled", ex); }
        }

        private void NotifyVisitAnswered(VisitControlMessage control)
        {
            for (int i = 0; i < _observers.Count; i++)
                try { _observers[i].OnVisitAnswered(control); }
                catch (Exception ex) { LogObserverError("OnVisitAnswered", ex); }
        }

        private void NotifyVisitReceived(int sourcePlayerId, long transferId, byte[] data)
        {
            for (int i = 0; i < _observers.Count; i++)
                try { _observers[i].OnVisitReceived(sourcePlayerId, transferId, data); }
                catch (Exception ex) { LogObserverError("OnVisitReceived", ex); }
        }
    }
}
