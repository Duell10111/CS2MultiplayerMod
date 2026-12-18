using System.Collections.Generic;
using CS2MultiplayerMod.Core.Trade;

namespace CS2MultiplayerMod.Core.Protocol.Messages
{
    /// <summary>
    /// Host -> everyone (trade-region sessions only): the outcome of one trade window. Each city applies
    /// its own <see cref="TradeSettlementEntry.MoneyDelta"/>; the rest is shown in the trade panel.
    /// </summary>
    public sealed class TradeSettlementMessage : INetMessage
    {
        /// <summary>Most cities one settlement may list; matches the largest session the host allows.</summary>
        public const int MaxEntries = 32;

        /// <summary>Upper bound on the wire for <see cref="MaxEntries"/> entries with long names.</summary>
        public const int MaxPayloadBytes = 64 * 1024;

        /// <summary>Increases by one per settled window; a client ignores a period it has already applied.</summary>
        public long Period;

        /// <summary>The prices this window was settled at, one per <see cref="TradeResource"/>.</summary>
        public TradePrice[] Prices = new TradePrice[TradeResources.Count];

        public List<TradeSettlementEntry> Entries = new List<TradeSettlementEntry>();

        public MessageType Type => MessageType.TradeSettlement;

        /// <summary>The entry for <paramref name="playerId"/>, or null when that city took no part.</summary>
        public TradeSettlementEntry Find(int playerId)
        {
            for (int i = 0; i < Entries.Count; i++)
                if (Entries[i].PlayerId == playerId) return Entries[i];
            return null;
        }

        public void Write(NetworkWriter writer)
        {
            if (Entries.Count > MaxEntries)
                throw new ProtocolException("Trade settlement lists " + Entries.Count + " cities; the cap is " +
                                            MaxEntries + ".");
            writer.WriteLong(Period);
            for (int r = 0; r < TradeResources.Count; r++)
            {
                TradePrice price = Prices != null && r < Prices.Length ? Prices[r] : default;
                writer.WriteFloat(price.VanillaExport);
                writer.WriteFloat(price.VanillaImport);
                writer.WriteFloat(price.Regional);
            }

            writer.WriteShort((short)Entries.Count);
            for (int i = 0; i < Entries.Count; i++)
            {
                TradeSettlementEntry entry = Entries[i];
                writer.WriteInt(entry.PlayerId);
                writer.WriteString(WireGuard.SanitizePlayerName(entry.PlayerName));
                writer.WriteString(WireGuard.SanitizeText(entry.CityName, WireGuard.MaxNameLength));
                TradeWire.WriteAmounts(writer, entry.Sold);
                TradeWire.WriteAmounts(writer, entry.Bought);
                writer.WriteLong(entry.MoneyDelta);
            }
        }

        public void Read(NetworkReader reader)
        {
            Period = reader.ReadLong();
            if (Period <= 0) throw new ProtocolException("Trade settlement period must be positive.");
            Prices = new TradePrice[TradeResources.Count];
            for (int r = 0; r < TradeResources.Count; r++)
                Prices[r] = new TradePrice(WireGuard.ReadFinite(reader), WireGuard.ReadFinite(reader),
                    WireGuard.ReadFinite(reader));

            // Smallest entry: id, two empty-ish strings, two amount arrays, the delta.
            const int minEntryBytes = 4 + 4 + 4 + 2 * TradeResources.Count * 8 + 8;
            int count = WireGuard.ReadCount(reader, minEntryBytes, MaxEntries);
            Entries = new List<TradeSettlementEntry>(count);
            for (int i = 0; i < count; i++)
            {
                var entry = new TradeSettlementEntry
                {
                    PlayerId = reader.ReadInt(),
                    PlayerName = WireGuard.ReadName(reader),
                    CityName = WireGuard.SanitizeText(reader.ReadString(), WireGuard.MaxNameLength),
                    Sold = TradeWire.ReadAmounts(reader),
                    Bought = TradeWire.ReadAmounts(reader),
                    MoneyDelta = reader.ReadLong(),
                };
                if (Find(entry.PlayerId) != null)
                    throw new ProtocolException("Trade settlement lists player #" + entry.PlayerId + " twice.");
                Entries.Add(entry);
            }
        }
    }

    /// <summary>One city's share of a settled trade window.</summary>
    public sealed class TradeSettlementEntry
    {
        public int PlayerId;
        public string PlayerName = "Player";
        public string CityName = "";

        /// <summary>Units this city sold to other players, per <see cref="TradeResource"/>.</summary>
        public long[] Sold = new long[TradeResources.Count];

        /// <summary>Units this city bought from other players, per <see cref="TradeResource"/>.</summary>
        public long[] Bought = new long[TradeResources.Count];

        /// <summary>
        /// Money to add to this city's treasury (negative: to take). It is the difference between the
        /// regional price and what the game already charged or paid at the outside connection.
        /// </summary>
        public long MoneyDelta;
    }

    /// <summary>Shared wire helpers for the per-resource arrays of the trade messages.</summary>
    internal static class TradeWire
    {
        public static void WriteFlows(NetworkWriter writer, TradeFlow[] flows)
        {
            for (int r = 0; r < TradeResources.Count; r++)
            {
                TradeFlow flow = flows != null && r < flows.Length ? flows[r] : default;
                writer.WriteLong(flow.Export);
                writer.WriteLong(flow.Import);
            }
        }

        public static TradeFlow[] ReadFlows(NetworkReader reader)
        {
            var flows = new TradeFlow[TradeResources.Count];
            for (int r = 0; r < TradeResources.Count; r++)
                flows[r] = new TradeFlow(ReadAmount(reader), ReadAmount(reader));
            return flows;
        }

        public static void WriteAmounts(NetworkWriter writer, long[] amounts)
        {
            for (int r = 0; r < TradeResources.Count; r++)
                writer.WriteLong(amounts != null && r < amounts.Length ? amounts[r] : 0);
        }

        public static long[] ReadAmounts(NetworkReader reader)
        {
            var amounts = new long[TradeResources.Count];
            for (int r = 0; r < TradeResources.Count; r++) amounts[r] = ReadAmount(reader);
            return amounts;
        }

        private static long ReadAmount(NetworkReader reader)
        {
            long value = reader.ReadLong();
            if (value < 0 || value > TradeResources.MaxAmount)
                throw new ProtocolException("Trade amount " + value + " is out of range.");
            return value;
        }
    }
}
