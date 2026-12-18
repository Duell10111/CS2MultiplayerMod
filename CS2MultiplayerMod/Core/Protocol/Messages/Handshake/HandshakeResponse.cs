namespace CS2MultiplayerMod.Core.Protocol.Messages
{
    /// <summary>Accepted: player id and simulation-sync choice. Rejected: a readable reason.</summary>
    public sealed class HandshakeResponse : INetMessage
    {
        public bool Accepted;
        public int AssignedPlayerId;
        public string Reason;

        /// <summary>
        /// The session's simulation-sync choice; a client follows it over its own setting or would wait
        /// forever for host decisions.
        /// </summary>
        public bool SimulationSync = true;

        /// <summary>The session's mode; a client follows it over its own setting.</summary>
        public Session.SessionMode Mode = Session.SessionMode.SharedCity;

        public HandshakeResponse() { }

        public static HandshakeResponse Accept(int playerId, bool simulationSync = true,
            Session.SessionMode mode = Session.SessionMode.SharedCity) =>
            new HandshakeResponse
            {
                Accepted = true,
                AssignedPlayerId = playerId,
                Reason = null,
                SimulationSync = simulationSync,
                Mode = mode,
            };

        public static HandshakeResponse Reject(string reason) =>
            new HandshakeResponse { Accepted = false, AssignedPlayerId = 0, Reason = reason };

        public MessageType Type => MessageType.HandshakeResponse;

        public void Write(NetworkWriter writer)
        {
            writer.WriteBool(Accepted);
            writer.WriteInt(AssignedPlayerId);
            writer.WriteString(Reason);
            writer.WriteBool(SimulationSync);
            writer.WriteByte((byte)Mode);
        }

        public void Read(NetworkReader reader)
        {
            Accepted = reader.ReadBool();
            AssignedPlayerId = reader.ReadInt();
            Reason = reader.ReadString();
            SimulationSync = reader.ReadBool();
            byte mode = reader.ReadByte();
            if (mode > (byte)Session.SessionMode.TradeRegion)
                throw new ProtocolException("Unknown session mode " + mode + ".");
            Mode = (Session.SessionMode)mode;
        }
    }
}
