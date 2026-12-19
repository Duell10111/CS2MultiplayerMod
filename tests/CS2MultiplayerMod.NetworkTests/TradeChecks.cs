using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using CS2MultiplayerMod.Core.Networking;
using CS2MultiplayerMod.Core.Protocol;
using CS2MultiplayerMod.Core.Protocol.Messages;
using CS2MultiplayerMod.Core.Session;
using CS2MultiplayerMod.Core.Trade;

/// <summary>Trade region: wire format, market maths, coordinator bookkeeping and the session round trip.</summary>
internal static class TradeChecks
{
    private const int E = (int)TradeResource.Electricity;
    private const int W = (int)TradeResource.FreshWater;
    private const int S = (int)TradeResource.Sewage;

    public static void Run()
    {
        CodecChecks();
        MarketChecks();
        CoordinatorChecks();
        GoodsChecks();
        SessionChecks(SessionMode.TradeRegion);
        SharedCityRefusesTrade();
        Console.WriteLine("Trade region codec, market, coordinator and session checks passed.");
    }

    private static void CodecChecks()
    {
        var codec = MessageCodec.CreateDefault();

        var report = new TradeReportMessage { PlayerId = 3, PlayerName = "Alice", Sequence = 7, CityName = "Aldorf" };
        report.Flows[E] = new TradeFlow(1200, 0);
        report.Flows[S] = new TradeFlow(0, 55);
        byte[] bytes = codec.Encode(report);
        var copy = (TradeReportMessage)codec.Decode(bytes);
        Check(copy.PlayerId == 3 && copy.PlayerName == "Alice" && copy.Sequence == 7 && copy.CityName == "Aldorf",
            "report identity round-trip");
        Check(copy.Flows[E].Export == 1200 && copy.Flows[S].Import == 55 && copy.Flows[W].Net == 0,
            "report flows round-trip");
        for (int i = 0; i < bytes.Length; i++) Reject(() => codec.Decode(bytes.Take(i).ToArray()), "truncated report");

        var negative = new TradeReportMessage { PlayerName = "x", Sequence = 1 };
        negative.Flows[W] = new TradeFlow(-1, 0);
        Reject(() => codec.Decode(codec.Encode(negative)), "negative amount");
        Reject(() => codec.Decode(codec.Encode(new TradeReportMessage { PlayerName = "x", Sequence = 0 })),
            "zero sequence");

        var settlement = new TradeSettlementMessage { Period = 4 };
        settlement.Prices[E] = TradePrice.Between(1f, 3f);
        settlement.Entries.Add(new TradeSettlementEntry { PlayerId = 1, PlayerName = "Host", CityName = "H", MoneyDelta = 500 });
        settlement.Entries.Add(new TradeSettlementEntry { PlayerId = 2, PlayerName = "Bob", CityName = "B", MoneyDelta = -1 });
        settlement.Entries[0].Sold[E] = 250;
        settlement.Entries[1].Bought[E] = 250;
        bytes = codec.Encode(settlement);
        var settled = (TradeSettlementMessage)codec.Decode(bytes);
        Check(settled.Period == 4 && settled.Entries.Count == 2 && settled.Prices[E].Regional == 2f,
            "settlement header round-trip");
        Check(settled.Find(1).Sold[E] == 250 && settled.Find(2).Bought[E] == 250 && settled.Find(2).MoneyDelta == -1,
            "settlement entries round-trip");
        Check(settled.Find(99) == null, "unknown player has no entry");
        for (int i = 0; i < bytes.Length; i++) Reject(() => codec.Decode(bytes.Take(i).ToArray()), "truncated settlement");

        settlement.Entries[1].PlayerId = 1;
        Reject(() => codec.Decode(codec.Encode(settlement)), "duplicate player in settlement");

        // The accept now carries the session mode; an unknown mode is refused.
        var accept = (HandshakeResponse)codec.Decode(codec.Encode(HandshakeResponse.Accept(5, true, SessionMode.TradeRegion)));
        Check(accept.Accepted && accept.AssignedPlayerId == 5 && accept.Mode == SessionMode.TradeRegion,
            "handshake carries the trade-region mode");
        byte[] acceptBytes = codec.Encode(HandshakeResponse.Accept(5));
        acceptBytes[acceptBytes.Length - 1] = 9;
        Reject(() => codec.Decode(acceptBytes), "unknown session mode");
    }

    private static void MarketChecks()
    {
        TradePrice[] prices = Prices(exportPrice: 1f, importPrice: 3f);

        // One seller, one buyer, the buyer needs less than is offered.
        var result = RegionalMarket.Settle(1, new[]
        {
            City(1, electricity: new TradeFlow(1000, 0)),
            City(2, electricity: new TradeFlow(0, 400)),
        }, prices);
        Check(result.Find(1).Sold[E] == 400 && result.Find(2).Bought[E] == 400, "the smaller side is matched in full");
        // Regional price 2: the seller earns 2 - 1 more per unit, the buyer saves 3 - 2 per unit.
        Check(result.Find(1).MoneyDelta == 400 && result.Find(2).MoneyDelta == 400, "both sides gain against vanilla");

        // Two sellers share a short demand pro rata; rounding goes down.
        result = RegionalMarket.Settle(2, new[]
        {
            City(1, electricity: new TradeFlow(300, 0)),
            City(2, electricity: new TradeFlow(600, 0)),
            City(3, electricity: new TradeFlow(0, 100)),
        }, prices);
        Check(result.Find(1).Sold[E] == 33 && result.Find(2).Sold[E] == 66 && result.Find(3).Bought[E] == 100,
            "sellers share a short demand by their surplus");
        Check(result.Find(1).Sold[E] + result.Find(2).Sold[E] <= result.Find(3).Bought[E],
            "the region never sells more than it was asked for");

        // A city that exports and imports the same resource trades only its net.
        result = RegionalMarket.Settle(3, new[]
        {
            City(1, electricity: new TradeFlow(500, 200)),
            City(2, electricity: new TradeFlow(0, 1000)),
        }, prices);
        Check(result.Find(1).Sold[E] == 300 && result.Find(2).Bought[E] == 300, "flows are netted per city");

        // Resources are independent; a region with only sellers trades nothing.
        result = RegionalMarket.Settle(4, new[]
        {
            City(1, electricity: new TradeFlow(100, 0), water: new TradeFlow(0, 50)),
            City(2, electricity: new TradeFlow(100, 0), water: new TradeFlow(80, 0)),
        }, prices);
        Check(result.Find(1).Sold[E] == 0 && result.Find(2).Sold[E] == 0, "no buyer, no electricity trade");
        Check(result.Find(1).Bought[W] == 50 && result.Find(2).Sold[W] == 50, "water is matched on its own");

        // Huge amounts do not overflow.
        result = RegionalMarket.Settle(5, new[]
        {
            City(1, electricity: new TradeFlow(TradeResources.MaxAmount, 0)),
            City(2, electricity: new TradeFlow(0, TradeResources.MaxAmount - 1)),
        }, prices);
        Check(result.Find(2).Bought[E] == TradeResources.MaxAmount - 1, "large amounts settle without overflow");

        Check(TradePrice.Between(1f, 3f, 2f).Regional == 3f && TradePrice.Between(1f, 3f, -1f).Regional == 1f,
            "the seller share is clamped to the vanilla range");
    }

    private static void GoodsChecks()
    {
        Check(Enum.GetValues(typeof(TradeResource)).Length == TradeResources.Count, "Count matches the enum");
        Check(!TradeResources.IsGoods(S) && TradeResources.IsGoods(TradeResources.FirstGoods) &&
              TradeResources.IsGoods(TradeResources.Count - 1) && !TradeResources.IsGoods(TradeResources.Count),
            "utilities and goods are told apart");

        // Goods are matched per resource with their own price, independent of the utilities.
        const int grain = (int)TradeResource.Grain, steel = (int)TradeResource.Steel;
        TradePrice[] prices = Prices(1f, 3f);
        prices[grain] = TradePrice.Between(10f, 14f);
        var seller = City(1, electricity: new TradeFlow(0, 100));
        seller.Flows[grain] = new TradeFlow(500, 0);
        seller.Flows[steel] = new TradeFlow(70, 0);
        var buyer = City(2, electricity: new TradeFlow(100, 0));
        buyer.Flows[grain] = new TradeFlow(0, 200);
        TradeSettlementMessage result = RegionalMarket.Settle(1, new[] { seller, buyer }, prices);
        Check(result.Find(1).Sold[grain] == 200 && result.Find(2).Bought[grain] == 200, "goods are matched");
        Check(result.Find(1).Sold[steel] == 0, "goods nobody needs stay vanilla trade");
        // Grain: 200 * (12 - 10) for the seller, electricity 100 * (3 - 2) for the same city as buyer.
        Check(result.Find(1).MoneyDelta == 400 + 100 && result.Find(2).MoneyDelta == 400 + 100,
            "goods and utilities add up per city");

        // The worst cases still fit the codec caps: longest names, every resource at its bound.
        var codec = MessageCodec.CreateDefault();
        string longName = new string('\u00e4', 200);
        var report = new TradeReportMessage { PlayerName = longName, CityName = longName, Sequence = 1 };
        for (int r = 0; r < TradeResources.Count; r++)
            report.Flows[r] = new TradeFlow(TradeResources.MaxAmount, TradeResources.MaxAmount);
        var copy = (TradeReportMessage)codec.Decode(codec.Encode(report));
        Check(copy.Flows[TradeResources.Count - 1].Import == TradeResources.MaxAmount, "largest report round-trips");

        var settlement = new TradeSettlementMessage { Period = 1 };
        for (int i = 0; i < TradeSettlementMessage.MaxEntries; i++)
        {
            var entry = new TradeSettlementEntry { PlayerId = i, PlayerName = longName, CityName = longName };
            for (int r = 0; r < TradeResources.Count; r++)
                entry.Sold[r] = entry.Bought[r] = TradeResources.MaxAmount;
            settlement.Entries.Add(entry);
        }
        var settled = (TradeSettlementMessage)codec.Decode(codec.Encode(settlement));
        Check(settled.Entries.Count == TradeSettlementMessage.MaxEntries &&
              settled.Find(5).Bought[(int)TradeResource.Fish] == TradeResources.MaxAmount,
            "largest settlement round-trips");
    }

    private static void CoordinatorChecks()
    {
        var coordinator = new TradeCoordinator();
        TradePrice[] prices = Prices(1f, 3f);
        Check(coordinator.Settle(prices) == null && coordinator.Period == 0, "an empty window settles nothing");

        Check(coordinator.Submit(Report(1, 1, electricity: new TradeFlow(100, 0))), "first report accepted");
        Check(coordinator.Submit(Report(1, 2, electricity: new TradeFlow(50, 0))), "later report accepted");
        Check(!coordinator.Submit(Report(1, 2, electricity: new TradeFlow(999, 0))), "replayed sequence refused");
        Check(coordinator.Submit(Report(2, 1, electricity: new TradeFlow(0, 500))), "second city accepted");
        Check(coordinator.Submit(Report(3, 1, electricity: new TradeFlow(0, 10))), "third city accepted");
        coordinator.Forget(3);

        TradeSettlementMessage first = coordinator.Settle(prices);
        Check(first != null && first.Period == 1 && first.Entries.Count == 2, "a window with reports settles");
        Check(first.Entries[0].PlayerId == 1 && first.Entries[1].PlayerId == 2, "entries are ordered by player");
        Check(first.Find(1).Sold[E] == 150 && first.Find(2).Bought[E] == 150, "reports in a window add up");
        Check(first.Find(3) == null, "a city that left is not settled");

        Check(coordinator.Settle(prices) == null && coordinator.Period == 1, "a settled window is not settled twice");
        Check(!coordinator.Submit(Report(1, 1, electricity: new TradeFlow(1, 0))), "old sequences stay refused");
        Check(coordinator.Submit(Report(1, 3, electricity: new TradeFlow(10, 0))) &&
              coordinator.Submit(Report(2, 2, electricity: new TradeFlow(0, 10))), "the next window opens");
        Check(coordinator.Settle(prices).Period == 2, "periods count up");
    }

    private static void SessionChecks(SessionMode mode)
    {
        int port = FreePort();
        var host = new MultiplayerSession(null);
        var alice = new MultiplayerSession(null);
        var bob = new MultiplayerSession(null);
        var hostEvents = new Observer();
        var aliceEvents = new Observer();
        var bobEvents = new Observer();
        host.AddObserver(hostEvents);
        alice.AddObserver(aliceEvents);
        bob.AddObserver(bobEvents);
        var clock = Stopwatch.StartNew();
        void PumpUntil(Func<bool> done, string what)
        {
            long deadline = clock.ElapsedMilliseconds + 5000;
            do
            {
                host.Update(clock.ElapsedMilliseconds);
                alice.Update(clock.ElapsedMilliseconds);
                bob.Update(clock.ElapsedMilliseconds);
                if (done()) return;
                Thread.Sleep(5);
            } while (clock.ElapsedMilliseconds < deadline);
            throw new Exception("Trade session check timed out: " + what + ".");
        }

        try
        {
            host.StartHost(new MultiplayerConfig("Host", "127.0.0.1", port, useEncryption: false, mode: mode));
            // A client's own mode is ignored: it follows the host.
            alice.Join(new MultiplayerConfig("Alice", "127.0.0.1", port, useEncryption: false));
            bob.Join(new MultiplayerConfig("Bob", "127.0.0.1", port, useEncryption: false));
            PumpUntil(() => alice.Status == SessionStatus.Connected && bob.Status == SessionStatus.Connected, "join");
            Check(host.IsTradeRegion && alice.IsTradeRegion && bob.IsTradeRegion, "clients follow the host's mode");

            // No world is handed over in a trade region.
            Check(!host.BeginWorldSync(1, 1, host.Peers.Select(p => p.Connection).ToList()),
                "a trade-region host refuses to stream its world");
            alice.RequestWorldSync();
            alice.SendChat("fence-1");
            PumpUntil(() => bobEvents.Chats.Contains("fence-1"), "chat fence after a sync request");
            Check(!alice.WorldSyncSuspended && !bob.WorldSyncSuspended, "a client's sync request starts nothing");

            // Reports reach the host with the authenticated identity, whatever the client claims.
            var claim = Report(999, 1, electricity: new TradeFlow(800, 0));
            claim.PlayerName = "Impostor";
            claim.CityName = "Aldorf";
            Check(alice.SendTradeReport(claim), "a client can report");
            Check(bob.SendTradeReport(Report(0, 1, electricity: new TradeFlow(0, 300))), "a second client can report");
            Check(host.SendTradeReport(Report(0, 1, water: new TradeFlow(0, 40))), "the host reports locally");
            PumpUntil(() => hostEvents.Reports.Count == 3, "reports at the host");
            TradeReportMessage fromAlice = hostEvents.Reports.Single(r => r.CityName == "Aldorf");
            Check(fromAlice.PlayerId == alice.LocalPlayerId && fromAlice.PlayerName == "Alice",
                "the host stamps the reporting player");
            Check(aliceEvents.Reports.Count == 0 && bobEvents.Reports.Count == 0, "reports are not relayed to clients");

            // A second report inside the cooldown is dropped.
            Check(alice.SendTradeReport(Report(0, 2, electricity: new TradeFlow(1, 0))), "a quick second report is sent");
            alice.SendChat("fence-2");
            PumpUntil(() => bobEvents.Chats.Contains("fence-2"), "chat fence after a quick report");
            Check(hostEvents.Reports.Count == 3, "the host drops reports inside the cooldown");

            // The host settles and everyone receives the same outcome.
            var coordinator = new TradeCoordinator();
            foreach (TradeReportMessage report in hostEvents.Reports) coordinator.Submit(report);
            TradeSettlementMessage settlement = coordinator.Settle(Prices(1f, 3f));
            Check(host.BroadcastTradeSettlement(settlement), "the host broadcasts the settlement");
            PumpUntil(() => aliceEvents.Settlements.Count == 1 && bobEvents.Settlements.Count == 1 &&
                            hostEvents.Settlements.Count == 1, "settlement everywhere");
            TradeSettlementMessage atBob = bobEvents.Settlements[0];
            Check(atBob.Period == 1 && atBob.Find(alice.LocalPlayerId).Sold[E] == 300 &&
                  atBob.Find(bob.LocalPlayerId).Bought[E] == 300, "clients receive the settled amounts");
            Check(atBob.Find(alice.LocalPlayerId).MoneyDelta == 300 && atBob.Find(bob.LocalPlayerId).MoneyDelta == 300,
                "clients receive their money deltas");
            Check(!alice.BroadcastTradeSettlement(settlement), "a client cannot settle");

            // A forged settlement from a client is not relayed by the host.
            RawSend(alice, settlement);
            alice.SendChat("fence-3");
            PumpUntil(() => bobEvents.Chats.Contains("fence-3"), "chat fence after a forged settlement");
            Check(bobEvents.Settlements.Count == 1 && hostEvents.Settlements.Count == 1,
                "client-sent settlements go nowhere");
            Check(alice.Status == SessionStatus.Connected, "a forged settlement is dropped, not fatal");
        }
        finally { alice.Stop(); bob.Stop(); host.Stop(); }

        Check(!host.SendTradeReport(Report(0, 1)) && !host.IsTradeRegion, "no trade traffic offline");
    }

    private static void SharedCityRefusesTrade()
    {
        int port = FreePort();
        var host = new MultiplayerSession(null);
        var alice = new MultiplayerSession(null);
        var hostEvents = new Observer();
        host.AddObserver(hostEvents);
        var clock = Stopwatch.StartNew();
        try
        {
            host.StartHost(new MultiplayerConfig("Host", "127.0.0.1", port, useEncryption: false));
            alice.Join(new MultiplayerConfig("Alice", "127.0.0.1", port, useEncryption: false,
                mode: SessionMode.TradeRegion));
            long deadline = clock.ElapsedMilliseconds + 5000;
            while (alice.Status != SessionStatus.Connected && clock.ElapsedMilliseconds < deadline)
            {
                host.Update(clock.ElapsedMilliseconds);
                alice.Update(clock.ElapsedMilliseconds);
                Thread.Sleep(5);
            }
            Check(alice.Status == SessionStatus.Connected, "shared-city join");
            Check(!alice.IsTradeRegion && alice.Mode == SessionMode.SharedCity,
                "a client asking for a trade region still follows a shared-city host");
            Check(!alice.SendTradeReport(Report(0, 1)), "no trade reports in a shared city");

            // A client that sends one anyway is disconnected as a protocol violation.
            RawSend(alice, Report(0, 1, electricity: new TradeFlow(5, 0)));
            deadline = clock.ElapsedMilliseconds + 5000;
            while (host.Peers.Any(p => p.Handshaked) && clock.ElapsedMilliseconds < deadline)
            {
                host.Update(clock.ElapsedMilliseconds);
                alice.Update(clock.ElapsedMilliseconds);
                Thread.Sleep(5);
            }
            Check(!host.Peers.Any(p => p.Handshaked), "a shared-city host drops a client that sends trade reports");
            Check(hostEvents.Reports.Count == 0, "the report never reaches the host's observers");
        }
        finally { alice.Stop(); host.Stop(); }
    }

    private static TradePrice[] Prices(float exportPrice, float importPrice)
    {
        var prices = new TradePrice[TradeResources.Count];
        for (int r = 0; r < prices.Length; r++) prices[r] = TradePrice.Between(exportPrice, importPrice);
        return prices;
    }

    private static RegionalMarket.Participant City(int id, TradeFlow electricity = default, TradeFlow water = default,
        TradeFlow sewage = default)
    {
        var flows = new TradeFlow[TradeResources.Count];
        flows[E] = electricity;
        flows[W] = water;
        flows[S] = sewage;
        return new RegionalMarket.Participant { PlayerId = id, PlayerName = "P" + id, CityName = "C" + id, Flows = flows };
    }

    private static TradeReportMessage Report(int playerId, long sequence, TradeFlow electricity = default,
        TradeFlow water = default)
    {
        var report = new TradeReportMessage { PlayerId = playerId, PlayerName = "P" + playerId, Sequence = sequence };
        report.Flows[E] = electricity;
        report.Flows[W] = water;
        return report;
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static void RawSend(MultiplayerSession session, INetMessage message) => typeof(MultiplayerSession)
        .GetMethod("SendTo", BindingFlags.Instance | BindingFlags.NonPublic)
        .Invoke(session, new object[] { ConnectionId.Server, message });

    private static void Check(bool value, string why) { if (!value) throw new Exception(why); }

    private static void Reject(Action action, string what)
    {
        try { action(); }
        catch (ProtocolException) { return; }
        throw new Exception("Malformed trade message was accepted: " + what + ".");
    }

    private sealed class Observer : SessionObserver
    {
        public readonly List<TradeReportMessage> Reports = new List<TradeReportMessage>();
        public readonly List<TradeSettlementMessage> Settlements = new List<TradeSettlementMessage>();
        public readonly List<string> Chats = new List<string>();
        public override void OnTradeReportReceived(TradeReportMessage report) => Reports.Add(report);
        public override void OnTradeSettlementReceived(TradeSettlementMessage settlement) => Settlements.Add(settlement);
        public override void OnChatReceived(string senderName, string text) => Chats.Add(text);
    }
}
