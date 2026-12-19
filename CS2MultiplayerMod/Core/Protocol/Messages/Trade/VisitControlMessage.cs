namespace CS2MultiplayerMod.Core.Protocol.Messages
{
    /// <summary>One step of a city visit; see <see cref="VisitControlMessage"/>.</summary>
    public enum VisitStage : byte
    {
        /// <summary>
        /// Visitor -> host: <see cref="VisitControlMessage.PlayerId"/> is the city to visit. Host -> visited
        /// player: <see cref="VisitControlMessage.PlayerId"/> is the visitor, with a new transfer id.
        /// </summary>
        Request = 1,

        /// <summary>Visited player -> host -> visitor: a copy of the city is being saved and will follow.</summary>
        Accepted = 2,

        /// <summary>Visited player or host -> visitor: no visit, see <see cref="VisitControlMessage.Reason"/>.</summary>
        Refused = 3,

        /// <summary>Visitor -> host -> visited player: stop sending the copy.</summary>
        Cancel = 4,
    }

    /// <summary>Why a visit did not happen. Sent as a code, so every player reads it in their own language.</summary>
    public enum VisitRefusal : byte
    {
        None = 0,

        /// <summary>The visited player does not allow visits.</summary>
        NotAllowed = 1,

        /// <summary>The visited player has no city open (main menu, loading, or visiting someone else).</summary>
        NoCity = 2,

        /// <summary>The visited player is already sending a copy to someone else.</summary>
        Busy = 3,

        /// <summary>Saving or sending the copy failed.</summary>
        Failed = 4,

        /// <summary>The visited player left the session.</summary>
        Gone = 5,

        /// <summary>The visit was asked for too soon after the previous one.</summary>
        TooSoon = 6,
    }

    /// <summary>
    /// Trade-region sessions only: asks for, answers and cancels a visit to another player's city. The
    /// host relays every step (clients never talk to each other) and stamps identities; the city copy
    /// itself travels in <see cref="VisitChunkMessage"/>.
    /// </summary>
    public sealed class VisitControlMessage : INetMessage
    {
        public const int MaxPayloadBytes = 1024;

        public VisitStage Stage;

        /// <summary>Chosen by the host per visit; 0 only in the visitor's first <see cref="VisitStage.Request"/>.</summary>
        public long TransferId;

        /// <summary>The other side of the visit: the visited city or the visitor, see <see cref="VisitStage"/>.</summary>
        public int PlayerId;

        /// <summary>That player's name, filled in by the host; empty from clients.</summary>
        public string PlayerName = "";

        public VisitRefusal Reason;

        public VisitControlMessage() { }

        public VisitControlMessage(VisitStage stage, long transferId, int playerId, string playerName = "",
            VisitRefusal reason = VisitRefusal.None)
        {
            Stage = stage;
            TransferId = transferId;
            PlayerId = playerId;
            PlayerName = playerName ?? "";
            Reason = reason;
        }

        public MessageType Type => MessageType.VisitControl;

        public void Write(NetworkWriter writer)
        {
            writer.WriteByte((byte)Stage);
            writer.WriteLong(TransferId);
            writer.WriteInt(PlayerId);
            writer.WriteString(WireGuard.SanitizeText(PlayerName, WireGuard.MaxNameLength));
            writer.WriteByte((byte)Reason);
        }

        public void Read(NetworkReader reader)
        {
            byte stage = reader.ReadByte();
            if (stage < (byte)VisitStage.Request || stage > (byte)VisitStage.Cancel)
                throw new ProtocolException("Unknown visit stage " + stage + ".");
            Stage = (VisitStage)stage;
            TransferId = reader.ReadLong();
            PlayerId = reader.ReadInt();
            PlayerName = WireGuard.SanitizeText(reader.ReadString(), WireGuard.MaxNameLength);
            byte reason = reader.ReadByte();
            if (reason > (byte)VisitRefusal.TooSoon)
                throw new ProtocolException("Unknown visit refusal " + reason + ".");
            Reason = (VisitRefusal)reason;
            if (TransferId < 0 || PlayerId < 0) throw new ProtocolException("Visit ids must not be negative.");
            if ((Stage == VisitStage.Accepted || Stage == VisitStage.Cancel) && TransferId == 0)
                throw new ProtocolException("Visit stage " + Stage + " without a transfer id.");
        }
    }
}
