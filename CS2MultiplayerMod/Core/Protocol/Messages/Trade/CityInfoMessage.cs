namespace CS2MultiplayerMod.Core.Protocol.Messages
{
    /// <summary>
    /// Trade-region sessions only: one player's city at a glance, for the other players' city cards.
    /// Client -> host: this city's current figures. Host -> everyone: the same, stamped with the sender's
    /// identity, and on a join every card the host knows. <see cref="Present"/> false (host only) says the
    /// player left.
    /// </summary>
    public sealed class CityInfoMessage : INetMessage
    {
        /// <summary>Largest preview image (a small JPEG) one message may carry.</summary>
        public const int MaxPreviewBytes = 160 * 1024;

        /// <summary>The preview plus two names and a few numbers.</summary>
        public const int MaxPayloadBytes = MaxPreviewBytes + 2048;

        /// <summary>Highest milestone the game knows is 20; anything far above is a corrupt value.</summary>
        public const int MaxMilestone = 100;

        /// <summary>Assigned by the host on receipt; whatever the client sends here is overwritten.</summary>
        public int PlayerId;

        /// <summary>Assigned by the host on receipt, like <see cref="PlayerId"/>.</summary>
        public string PlayerName = "Player";

        /// <summary>False only from the host, when the player left: their card is removed.</summary>
        public bool Present = true;

        /// <summary>False while the player has no city of their own open (main menu, loading).</summary>
        public bool InCity;

        public string CityName = "";
        public int Population;
        public long Money;
        public int Milestone;

        /// <summary>Average citizen happiness, 0 to 100.</summary>
        public int Happiness;

        /// <summary>Whether this player lets others visit a copy of their city.</summary>
        public bool AcceptsVisits;

        /// <summary>The player whose city this player is visiting right now; 0 for none.</summary>
        public int VisitingPlayerId;

        /// <summary>Increases with every new preview; 0 means no preview yet.</summary>
        public int PreviewVersion;

        /// <summary>
        /// A JPEG, only when <see cref="PreviewVersion"/> changed; empty means "keep the image of this
        /// version you already have".
        /// </summary>
        public byte[] Preview = System.Array.Empty<byte>();

        public MessageType Type => MessageType.CityInfo;

        public void Write(NetworkWriter writer)
        {
            byte[] preview = Preview ?? System.Array.Empty<byte>();
            if (preview.Length > MaxPreviewBytes)
                throw new ProtocolException("City preview of " + preview.Length + " bytes exceeds the cap of " +
                                            MaxPreviewBytes + ".");
            writer.WriteInt(PlayerId);
            writer.WriteString(WireGuard.SanitizePlayerName(PlayerName));
            writer.WriteBool(Present);
            writer.WriteBool(InCity);
            writer.WriteString(WireGuard.SanitizeText(CityName, WireGuard.MaxNameLength));
            writer.WriteInt(Population);
            writer.WriteLong(Money);
            writer.WriteInt(Milestone);
            writer.WriteInt(Happiness);
            writer.WriteBool(AcceptsVisits);
            writer.WriteInt(VisitingPlayerId);
            writer.WriteInt(PreviewVersion);
            writer.WriteInt(preview.Length);
            if (preview.Length > 0) writer.WriteBytes(preview, 0, preview.Length);
        }

        public void Read(NetworkReader reader)
        {
            PlayerId = reader.ReadInt();
            PlayerName = WireGuard.ReadName(reader);
            Present = WireGuard.ReadStrictBool(reader, "city info presence");
            InCity = WireGuard.ReadStrictBool(reader, "city info in-city flag");
            CityName = WireGuard.SanitizeText(reader.ReadString(), WireGuard.MaxNameLength);
            Population = reader.ReadInt();
            Money = reader.ReadLong();
            Milestone = reader.ReadInt();
            Happiness = reader.ReadInt();
            AcceptsVisits = WireGuard.ReadStrictBool(reader, "city info visit flag");
            VisitingPlayerId = reader.ReadInt();
            PreviewVersion = reader.ReadInt();
            if (Population < 0) throw new ProtocolException("City population must not be negative.");
            if (Milestone < 0 || Milestone > MaxMilestone)
                throw new ProtocolException("City milestone " + Milestone + " is out of range.");
            if (Happiness < 0 || Happiness > 100)
                throw new ProtocolException("City happiness " + Happiness + " is out of range.");
            if (VisitingPlayerId < 0 || PreviewVersion < 0)
                throw new ProtocolException("City info ids must not be negative.");

            int length = reader.ReadInt();
            if (length < 0 || length > MaxPreviewBytes)
                throw new ProtocolException("City preview length " + length + " is out of range.");
            Preview = length > 0 ? reader.ReadBytes(length) : System.Array.Empty<byte>();
            // Only JPEGs: the image is written to disk and shown by the UI.
            if (length > 0 && (length < 4 || Preview[0] != 0xFF || Preview[1] != 0xD8 || Preview[2] != 0xFF))
                throw new ProtocolException("City preview is not a JPEG image.");
            if (length > 0 && PreviewVersion == 0)
                throw new ProtocolException("City preview without a version.");
        }
    }
}
