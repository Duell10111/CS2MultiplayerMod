using System;
using CS2MultiplayerMod.Core.Diagnostics;
using CS2MultiplayerMod.Core.Networking;
using CS2MultiplayerMod.Core.Protocol.Messages;

namespace CS2MultiplayerMod.Core.Session
{
    /// <summary>
    /// Trade-region traffic. Clients send reports to the host; the host settles the window (see
    /// <see cref="Trade.TradeCoordinator"/>) and broadcasts the result. Nothing here touches a world.
    /// </summary>
    public sealed partial class MultiplayerSession
    {
        /// <summary>
        /// Shortest gap the host accepts between two reports of one client. The game layer reports far less
        /// often; this only stops a client from flooding the coordinator.
        /// </summary>
        public const long MinTradeReportIntervalMs = 1000;

        /// <summary>
        /// Reports what this city traded since its last report. On the host the report goes straight to
        /// the local observers; on a client it goes to the host. False when not connected to a trade region.
        /// </summary>
        public bool SendTradeReport(TradeReportMessage report)
        {
            if (report == null || Status != SessionStatus.Connected || !IsTradeRegion) return false;
            report.PlayerId = LocalPlayerId;
            report.PlayerName = LocalPlayerName;
            if (Role == SessionRole.Host)
                NotifyTradeReport(report);
            else
                SendTo(ConnectionId.Server, report);
            return true;
        }

        /// <summary>Host only: sends a settled window to every client and to the local observers.</summary>
        public bool BroadcastTradeSettlement(TradeSettlementMessage settlement)
        {
            if (settlement == null || Role != SessionRole.Host || Status != SessionStatus.Connected ||
                !IsTradeRegion)
                return false;
            BroadcastToAll(settlement, ConnectionId.None);
            NotifyTradeSettlement(settlement);
            return true;
        }

        private void HandleTradeReport(ConnectionId from, Peer peer, TradeReportMessage report, long nowMs)
        {
            if (Role != SessionRole.Host)
            {
                _log.Warn(LogTopic.Session, "Dropping a trade report from the host: only clients report.");
                return;
            }

            if (!IsTradeRegion)
            {
                Punt(from, peer, "sent a trade report to a shared-city session", report.Type.ToString());
                return;
            }

            if (peer.LastTradeReportMs.HasValue && nowMs - peer.LastTradeReportMs.Value < MinTradeReportIntervalMs)
            {
                _log.Detail(LogTopic.Session, "Dropping a trade report from " + peer +
                    ": sent within " + MinTradeReportIntervalMs + " ms of the previous one.");
                return;
            }

            peer.LastTradeReportMs = nowMs;
            // Never trust the claimed identity: the report is booked to the authenticated sender.
            report.PlayerId = peer.PlayerId;
            report.PlayerName = peer.Name;
            NotifyTradeReport(report);
        }

        private void HandleTradeSettlement(ConnectionId from, TradeSettlementMessage settlement)
        {
            // Only the host settles; a client never relays settlements.
            if (Role != SessionRole.Client || from != ConnectionId.Server)
            {
                _log.Warn(LogTopic.Session, "Dropping a trade settlement that did not come from the host.");
                return;
            }

            if (!IsTradeRegion)
            {
                _log.Warn(LogTopic.Session, "Dropping a trade settlement: this session is not a trade region.");
                return;
            }

            NotifyTradeSettlement(settlement);
        }

        private void NotifyTradeReport(TradeReportMessage report)
        {
            for (int i = 0; i < _observers.Count; i++)
                try { _observers[i].OnTradeReportReceived(report); }
                catch (Exception ex) { LogObserverError("OnTradeReportReceived", ex); }
        }

        private void NotifyTradeSettlement(TradeSettlementMessage settlement)
        {
            for (int i = 0; i < _observers.Count; i++)
                try { _observers[i].OnTradeSettlementReceived(settlement); }
                catch (Exception ex) { LogObserverError("OnTradeSettlementReceived", ex); }
        }
    }
}
