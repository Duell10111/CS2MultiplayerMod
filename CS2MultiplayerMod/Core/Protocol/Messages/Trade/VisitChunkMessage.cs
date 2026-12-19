namespace CS2MultiplayerMod.Core.Protocol.Messages
{
    /// <summary>
    /// Trade-region sessions only: one slice of a city copy for a visit. Visited player -> host -> visitor
    /// (or straight from the host when its own city is visited). The host forwards each slice as it
    /// arrives and keeps nothing.
    /// </summary>
    public sealed class VisitChunkMessage : INetMessage
    {
        public const int MaxPayloadBytes = ProtocolConstants.BlobChunkBytes + 1024;

        public long TransferId;

        /// <summary>To the visitor: the visited player, set by the host. From the visited player: ignored.</summary>
        public int PlayerId;

        public int TotalBytes;
        public bool Last;
        public byte[] Data = System.Array.Empty<byte>();
        private int _dataCount = -1;

        public VisitChunkMessage() { }

        public VisitChunkMessage(long transferId, int playerId, int totalBytes, bool last, byte[] data, int count)
        {
            if (data == null || count < 0 || count > data.Length)
                throw new System.ArgumentOutOfRangeException(nameof(count));
            TransferId = transferId;
            PlayerId = playerId;
            TotalBytes = totalBytes;
            Last = last;
            Data = data;
            _dataCount = count;
        }

        /// <summary>The same slice addressed to someone else: the host's relay, without copying the bytes.</summary>
        public VisitChunkMessage Readdressed(int playerId) =>
            new VisitChunkMessage(TransferId, playerId, TotalBytes, Last, Data, Count);

        public int Count => _dataCount >= 0 ? _dataCount : (Data != null ? Data.Length : 0);

        public MessageType Type => MessageType.VisitChunk;

        public void Write(NetworkWriter writer)
        {
            writer.WriteLong(TransferId);
            writer.WriteInt(PlayerId);
            writer.WriteInt(TotalBytes);
            writer.WriteBool(Last);
            int count = Count;
            writer.WriteInt(count);
            if (count > 0) writer.WriteBytes(Data, 0, count);
        }

        public void Read(NetworkReader reader)
        {
            TransferId = reader.ReadLong();
            PlayerId = reader.ReadInt();
            TotalBytes = reader.ReadInt();
            Last = WireGuard.ReadStrictBool(reader, "visit chunk end flag");
            _dataCount = -1;
            int length = reader.ReadInt();
            if (TransferId <= 0) throw new ProtocolException("Visit chunk without a transfer id.");
            if (TotalBytes <= 0) throw new ProtocolException("Visit chunk announces no data.");
            if (length < 0 || length > ProtocolConstants.BlobChunkBytes || length > TotalBytes)
                throw new ProtocolException("Invalid visit chunk length.");
            Data = length > 0 ? reader.ReadBytes(length) : System.Array.Empty<byte>();
        }
    }
}
