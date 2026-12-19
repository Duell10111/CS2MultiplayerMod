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

/// <summary>Trade region live ticker events (wire format, relay, rate limit) and the trade partner split.</summary>
internal static class RegionEventChecks
{
    public static void Run()
    {
        CodecChecks();
        SessionChecks();
        SharedCityRefusesEvents();
        LinkChecks();
        Console.WriteLine("Trade region live ticker and trade link checks passed.");
    }

    private static void CodecChecks()
    {
        var codec = MessageCodec.CreateDefault();
        var e = Event(RegionEventKind.Fire, "SolarPowerStation01", 3);
        e.PlayerId = 4;
        e.PlayerName = "Bob";
        e.CityName = "Bergheim";
        byte[] bytes = codec.Encode(e);
        var copy = (RegionEventMessage)codec.Decode(bytes);
        Check(copy.PlayerId == 4 && copy.PlayerName == "Bob" && copy.Kind == RegionEventKind.Fire &&
              copy.CityName == "Bergheim" && copy.Subject == "SolarPowerStation01" && copy.Count == 3,
            "region event round-trip");
        for (int i = 0; i < bytes.Length; i++) Reject(() => codec.Decode(bytes.Take(i).ToArray()), "truncated event");
        Reject(() => codec.Decode(codec.Encode(Event(RegionEventKind.Built, "x", 0))), "a zero count");
        Reject(() => codec.Decode(codec.Encode(Event(RegionEventKind.Built, "x", RegionEventMessage.MaxCount + 1))),
            "a count above the cap");
        Reject(() => codec.Decode(codec.Encode(Event(RegionEventKind.Built, "", 1))), "an empty subject");
        Reject(() => codec.Decode(codec.Encode(Event((RegionEventKind)9, "x", 1))), "an unknown kind");
        var longName = (RegionEventMessage)codec.Decode(codec.Encode(Event(RegionEventKind.Built, new string('a', 500), 1)));
        Check(longName.Subject.Length <= RegionEventMessage.MaxSubjectLength, "a long subject is cut to the cap");
    }

    private static void SessionChecks()
    {
        int port = FreePort();
        var host = new MultiplayerSession(null);
        var alice = new MultiplayerSession(null);
        var bob = new MultiplayerSession(null);
        var all = new[] { host, alice, bob };
        var events = all.ToDictionary(s => s, s => new Observer());
        foreach (MultiplayerSession s in all) s.AddObserver(events[s]);
        var clock = Stopwatch.StartNew();
        void Pump(Func<bool> done, string what, int ms = 8000)
        {
            long deadline = clock.ElapsedMilliseconds + ms;
            do
            {
                foreach (MultiplayerSession s in all) s.Update(clock.ElapsedMilliseconds);
                if (done()) return;
                Thread.Sleep(2);
            } while (clock.ElapsedMilliseconds < deadline);
            throw new Exception("Region event check timed out: " + what + ".");
        }

        try
        {
            host.StartHost(new MultiplayerConfig("Host", "127.0.0.1", port, useEncryption: false,
                mode: SessionMode.TradeRegion));
            alice.Join(new MultiplayerConfig("Alice", "127.0.0.1", port, useEncryption: false));
            bob.Join(new MultiplayerConfig("Bob", "127.0.0.1", port, useEncryption: false));
            Pump(() => alice.Status == SessionStatus.Connected && bob.Status == SessionStatus.Connected, "join");

            var claim = Event(RegionEventKind.Built, "Hospital01", 1);
            claim.PlayerId = 77;
            claim.PlayerName = "Impostor";
            Check(alice.SendRegionEvent(claim), "a client sends an event");
            Check(host.SendRegionEvent(Event(RegionEventKind.Fire, "School01", 1)), "the host sends an event");
            Pump(() => events[bob].Events.Any(x => x.Subject == "Hospital01") &&
                       events[bob].Events.Any(x => x.Subject == "School01") &&
                       events[alice].Events.Any(x => x.Subject == "School01") &&
                       events[host].Events.Any(x => x.Subject == "Hospital01"), "events everywhere");
            RegionEventMessage atBob = events[bob].Events.Single(x => x.Subject == "Hospital01");
            Check(atBob.PlayerId == alice.LocalPlayerId && atBob.PlayerName == "Alice", "the host stamps the sender");
            Check(events[bob].Events.Single(x => x.Subject == "School01").PlayerId == MultiplayerSession.HostPlayerId,
                "the host's event carries the host id");
            Check(!events[alice].Events.Any(x => x.Subject == "Hospital01"), "an event is not echoed to its sender");
            Check(!events[host].Events.Any(x => x.Subject == "School01"), "the host does not tell itself");

            // A burst beyond the bucket: the host relays at most the burst size.
            for (int i = 0; i < 20; i++) alice.SendRegionEvent(Event(RegionEventKind.Built, "Burst" + i, 1));
            Pump(() => events[bob].Events.Any(x => x.Subject.StartsWith("Burst")), "burst relayed");
            long until = clock.ElapsedMilliseconds + 300;
            while (clock.ElapsedMilliseconds < until)
            {
                foreach (MultiplayerSession s in all) s.Update(clock.ElapsedMilliseconds);
                Thread.Sleep(2);
            }
            int relayed = events[bob].Events.Count(x => x.Subject.StartsWith("Burst"));
            // One token was spent on Hospital01; one may have come back meanwhile.
            Check(relayed >= MultiplayerSession.RegionEventBurst - 1 && relayed <= MultiplayerSession.RegionEventBurst,
                "the host rate-limits a burst (relayed " + relayed + ")");
            Check(alice.Status == SessionStatus.Connected, "a chatty client is only throttled, not dropped");
        }
        finally
        {
            bob.Stop();
            alice.Stop();
            host.Stop();
        }
    }

    private static void SharedCityRefusesEvents()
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
            alice.Join(new MultiplayerConfig("Alice", "127.0.0.1", port, useEncryption: false));
            long deadline = clock.ElapsedMilliseconds + 5000;
            while (alice.Status != SessionStatus.Connected && clock.ElapsedMilliseconds < deadline)
            {
                host.Update(clock.ElapsedMilliseconds);
                alice.Update(clock.ElapsedMilliseconds);
                Thread.Sleep(5);
            }
            Check(alice.Status == SessionStatus.Connected, "shared-city join");
            Check(!alice.SendRegionEvent(Event(RegionEventKind.Built, "x", 1)), "no events in a shared city");

            typeof(MultiplayerSession).GetMethod("SendTo", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(alice, new object[] { ConnectionId.Server, Event(RegionEventKind.Built, "x", 1) });
            deadline = clock.ElapsedMilliseconds + 5000;
            while (host.Peers.Any(p => p.Handshaked) && clock.ElapsedMilliseconds < deadline)
            {
                host.Update(clock.ElapsedMilliseconds);
                alice.Update(clock.ElapsedMilliseconds);
                Thread.Sleep(5);
            }
            Check(!host.Peers.Any(p => p.Handshaked), "a shared-city host drops a client that sends an event");
            Check(hostEvents.Events.Count == 0, "the event never reaches the host's observers");
        }
        finally { alice.Stop(); host.Stop(); }
    }

    private static void LinkChecks()
    {
        int power = (int)TradeResource.Electricity;
        int water = (int)TradeResource.FreshWater;
        var settlement = new TradeSettlementMessage { Period = 1 };
        settlement.Prices[power] = new TradePrice(1f, 3f, 2f);
        // Alice sells 90 power, Bob and Carol buy 60 and 30; Carol sells 10 water to Bob.
        settlement.Entries.Add(Entry(1, sold: (power, 90)));
        settlement.Entries.Add(Entry(2, bought: (power, 60), bought2: (water, 10)));
        settlement.Entries.Add(Entry(3, bought: (power, 30), sold: (water, 10)));

        List<TradeLink> links = TradeLinks.Split(settlement);
        TradeLink ab = links.Single(l => l.Seller == 1 && l.Buyer == 2 && l.Resource == power);
        TradeLink ac = links.Single(l => l.Seller == 1 && l.Buyer == 3 && l.Resource == power);
        TradeLink cb = links.Single(l => l.Seller == 3 && l.Buyer == 2 && l.Resource == water);
        Check(links.Count == 3, "one link per seller, buyer and resource");
        Check(Near(ab.Amount, 60) && Near(ac.Amount, 30) && Near(cb.Amount, 10), "amounts split pro rata");
        Check(Near(ab.SellerMoney, 60) && Near(ab.BuyerMoney, 60), "money per link from the settlement prices");
        Check(Near(cb.SellerMoney, 0) && Near(cb.BuyerMoney, 0), "no prices, no money");

        // Two sellers, one buyer who got less than offered (rounded down): split by what was sold.
        var two = new TradeSettlementMessage { Period = 2 };
        two.Entries.Add(Entry(1, sold: (power, 30)));
        two.Entries.Add(Entry(2, sold: (power, 10)));
        two.Entries.Add(Entry(3, bought: (power, 40)));
        List<TradeLink> twoLinks = TradeLinks.Split(two);
        Check(Near(twoLinks.Single(l => l.Seller == 1).Amount, 30) && Near(twoLinks.Single(l => l.Seller == 2).Amount, 10),
            "two sellers keep their own amounts");
        Check(TradeLinks.Split(null).Count == 0 && TradeLinks.Split(new TradeSettlementMessage { Period = 3 }).Count == 0,
            "nothing to split");
    }

    private static TradeSettlementEntry Entry(int id, (int r, long n) sold = default, (int r, long n) bought = default,
        (int r, long n) bought2 = default)
    {
        var e = new TradeSettlementEntry { PlayerId = id, PlayerName = "P" + id };
        if (sold.n > 0) e.Sold[sold.r] = sold.n;
        if (bought.n > 0) e.Bought[bought.r] = bought.n;
        if (bought2.n > 0) e.Bought[bought2.r] = bought2.n;
        return e;
    }

    private static bool Near(double a, double b) => Math.Abs(a - b) < 1e-6;

    private static RegionEventMessage Event(RegionEventKind kind, string subject, int count) =>
        new RegionEventMessage { Kind = kind, Subject = subject, Count = count, CityName = "C" };

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static void Check(bool value, string why) { if (!value) throw new Exception(why); }

    private static void Reject(Action action, string what)
    {
        try { action(); }
        catch (ProtocolException) { return; }
        throw new Exception("Malformed region event was accepted: " + what + ".");
    }

    private sealed class Observer : SessionObserver
    {
        public readonly List<RegionEventMessage> Events = new List<RegionEventMessage>();
        public override void OnRegionEvent(RegionEventMessage regionEvent) => Events.Add(regionEvent);
    }
}
