namespace CS2MultiplayerMod.Core.Protocol.Messages
{
    /// <summary>What happened in a city; see <see cref="RegionEventMessage"/>.</summary>
    public enum RegionEventKind : byte
    {
        /// <summary>The player placed a building; <see cref="RegionEventMessage.Subject"/> is its prefab.</summary>
        Built = 1,

        /// <summary>A building caught fire; <see cref="RegionEventMessage.Subject"/> is its prefab.</summary>
        Fire = 2,
    }

    /// <summary>
    /// Trade-region sessions only: something worth a line in the other players' live ticker. Client -> host:
    /// an event of the sender's own city. Host -> everyone else: the same, stamped with the sender's
    /// identity. Nothing is stored; a player who joins later never sees old events.
    /// </summary>
    public sealed class RegionEventMessage : INetMessage
    {
        public const int MaxPayloadBytes = 1024;

        /// <summary>Longest prefab name carried; game prefab names are far shorter.</summary>
        public const int MaxSubjectLength = 128;

        /// <summary>Most items one event may count (several buildings of one kind at once).</summary>
        public const int MaxCount = 10_000;

        /// <summary>Assigned by the host on receipt; whatever the client sends here is overwritten.</summary>
        public int PlayerId;

        /// <summary>Assigned by the host on receipt, like <see cref="PlayerId"/>.</summary>
        public string PlayerName = "Player";

        public RegionEventKind Kind;

        public string CityName = "";

        /// <summary>The prefab name; every player translates it into their own language.</summary>
        public string Subject = "";

        /// <summary>How many of <see cref="Subject"/>, at least 1.</summary>
        public int Count = 1;

        public MessageType Type => MessageType.RegionEvent;

        public void Write(NetworkWriter writer)
        {
            writer.WriteInt(PlayerId);
            writer.WriteString(WireGuard.SanitizePlayerName(PlayerName));
            writer.WriteByte((byte)Kind);
            writer.WriteString(WireGuard.SanitizeText(CityName, WireGuard.MaxNameLength));
            writer.WriteString(WireGuard.SanitizeText(Subject, MaxSubjectLength));
            writer.WriteInt(Count);
        }

        public void Read(NetworkReader reader)
        {
            PlayerId = reader.ReadInt();
            PlayerName = WireGuard.ReadName(reader);
            Kind = (RegionEventKind)reader.ReadByte();
            CityName = WireGuard.SanitizeText(reader.ReadString(), WireGuard.MaxNameLength);
            Subject = WireGuard.SanitizeText(reader.ReadString(), MaxSubjectLength);
            Count = reader.ReadInt();
            if (Kind != RegionEventKind.Built && Kind != RegionEventKind.Fire)
                throw new ProtocolException("Unknown region event kind " + (byte)Kind + ".");
            if (PlayerId < 0) throw new ProtocolException("Region event player id must not be negative.");
            if (Count < 1 || Count > MaxCount)
                throw new ProtocolException("Region event count " + Count + " is out of range.");
            if (string.IsNullOrEmpty(Subject)) throw new ProtocolException("Region event without a subject.");
        }
    }
}
