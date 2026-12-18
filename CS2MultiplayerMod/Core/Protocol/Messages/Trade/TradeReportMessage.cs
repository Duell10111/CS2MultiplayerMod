using CS2MultiplayerMod.Core.Trade;

namespace CS2MultiplayerMod.Core.Protocol.Messages
{
    /// <summary>
    /// Client -> host (trade-region sessions only): what this city moved through its outside connections
    /// since its previous report. The host stamps the sender's identity and folds the report into the
    /// current trade window.
    /// </summary>
    public sealed class TradeReportMessage : INetMessage
    {
        /// <summary>Upper bound on the wire; a report is a few dozen bytes.</summary>
        public const int MaxPayloadBytes = 1024;

        /// <summary>Assigned by the host on receipt; whatever the client sends here is overwritten.</summary>
        public int PlayerId;

        /// <summary>Assigned by the host on receipt, like <see cref="PlayerId"/>.</summary>
        public string PlayerName = "Player";

        /// <summary>Strictly increasing per session, so a report replayed or reordered is counted once.</summary>
        public long Sequence;

        /// <summary>The reporting city's name, shown to the other players.</summary>
        public string CityName = "";

        /// <summary>One entry per <see cref="TradeResource"/>, indexed by its value.</summary>
        public TradeFlow[] Flows = new TradeFlow[TradeResources.Count];

        public MessageType Type => MessageType.TradeReport;

        public void Write(NetworkWriter writer)
        {
            writer.WriteInt(PlayerId);
            writer.WriteString(WireGuard.SanitizePlayerName(PlayerName));
            writer.WriteLong(Sequence);
            writer.WriteString(WireGuard.SanitizeText(CityName, WireGuard.MaxNameLength));
            TradeWire.WriteFlows(writer, Flows);
        }

        public void Read(NetworkReader reader)
        {
            PlayerId = reader.ReadInt();
            PlayerName = WireGuard.ReadName(reader);
            Sequence = reader.ReadLong();
            if (Sequence <= 0) throw new ProtocolException("Trade report sequence must be positive.");
            CityName = WireGuard.SanitizeText(reader.ReadString(), WireGuard.MaxNameLength);
            Flows = TradeWire.ReadFlows(reader);
        }
    }
}
