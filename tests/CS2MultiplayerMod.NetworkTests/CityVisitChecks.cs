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

/// <summary>Trade region city cards and visits: wire format, host relay and replay, the visit routes.</summary>
internal static class CityVisitChecks
{
    private static readonly byte[] Jpeg = { 0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4, 5 };

    public static void Run()
    {
        CodecChecks();
        SessionChecks();
        SharedCityRefusesCards();
        Console.WriteLine("Trade region city card and visit checks passed.");
    }

    private static void CodecChecks()
    {
        var codec = MessageCodec.CreateDefault();

        var info = Card("Aldorf", 1234, preview: Jpeg, version: 2);
        info.PlayerId = 3;
        info.PlayerName = "Alice";
        info.VisitingPlayerId = 5;
        byte[] bytes = codec.Encode(info);
        var copy = (CityInfoMessage)codec.Decode(bytes);
        Check(copy.PlayerId == 3 && copy.PlayerName == "Alice" && copy.Present && copy.InCity &&
              copy.CityName == "Aldorf" && copy.Population == 1234 && copy.Money == 50_000 && copy.Milestone == 7 &&
              copy.Happiness == 61 && copy.AcceptsVisits && copy.VisitingPlayerId == 5 && copy.PreviewVersion == 2 &&
              copy.Preview.SequenceEqual(Jpeg), "city card round-trip");
        for (int i = 0; i < bytes.Length; i++) Reject(() => codec.Decode(bytes.Take(i).ToArray()), "truncated card");
        Reject(() => codec.Decode(codec.Encode(Card("x", 1, preview: new byte[] { 1, 2, 3, 4 }, version: 1))),
            "a preview that is not a JPEG");
        Reject(() => codec.Decode(codec.Encode(Card("x", 1, preview: Jpeg, version: 0))), "a preview without version");
        Reject(() => codec.Decode(codec.Encode(Card("x", -1))), "negative population");
        var unhappy = Card("x", 1);
        unhappy.Happiness = 101;
        Reject(() => codec.Decode(codec.Encode(unhappy)), "happiness above 100");
        var big = Card("x", 1, preview: new byte[CityInfoMessage.MaxPreviewBytes + 1], version: 1);
        big.Preview[0] = 0xFF; big.Preview[1] = 0xD8; big.Preview[2] = 0xFF;
        Reject(() => codec.Encode(big), "an oversized preview");

        var control = new VisitControlMessage(VisitStage.Refused, 9, 4, "Bob", VisitRefusal.NotAllowed);
        var controlCopy = (VisitControlMessage)codec.Decode(codec.Encode(control));
        Check(controlCopy.Stage == VisitStage.Refused && controlCopy.TransferId == 9 && controlCopy.PlayerId == 4 &&
              controlCopy.PlayerName == "Bob" && controlCopy.Reason == VisitRefusal.NotAllowed, "visit control round-trip");
        Check(((VisitControlMessage)codec.Decode(codec.Encode(new VisitControlMessage(VisitStage.Request, 0, 2))))
              .Stage == VisitStage.Request, "a first request has no transfer id");
        Check(((VisitControlMessage)codec.Decode(codec.Encode(
                  new VisitControlMessage(VisitStage.Refused, 0, 2, "", VisitRefusal.Gone)))).Reason == VisitRefusal.Gone,
            "an immediate refusal has no transfer id");
        Reject(() => codec.Decode(codec.Encode(new VisitControlMessage(VisitStage.Accepted, 0, 2))),
            "an acceptance without transfer id");
        byte[] stage = codec.Encode(control);
        stage[1] = 9;
        Reject(() => codec.Decode(stage), "an unknown visit stage");

        var data = new byte[] { 10, 20, 30, 40 };
        var chunk = new VisitChunkMessage(7, 2, 100, false, data, 3);
        var chunkCopy = (VisitChunkMessage)codec.Decode(codec.Encode(chunk));
        Check(chunkCopy.TransferId == 7 && chunkCopy.PlayerId == 2 && chunkCopy.TotalBytes == 100 && !chunkCopy.Last &&
              chunkCopy.Data.SequenceEqual(new byte[] { 10, 20, 30 }), "visit chunk round-trip");
        Reject(() => codec.Decode(codec.Encode(new VisitChunkMessage(7, 2, 2, true, data, 3))),
            "a chunk larger than its total");
        Reject(() => codec.Decode(codec.Encode(new VisitChunkMessage(0, 2, 10, true, data, 3))),
            "a chunk without transfer id");
    }

    private static void SessionChecks()
    {
        int port = FreePort();
        var host = new MultiplayerSession(null);
        var alice = new MultiplayerSession(null);
        var bob = new MultiplayerSession(null);
        var carol = new MultiplayerSession(null);
        var all = new List<MultiplayerSession> { host, alice, bob };
        var events = new Dictionary<MultiplayerSession, Observer>();
        foreach (MultiplayerSession s in new[] { host, alice, bob, carol })
        {
            events[s] = new Observer();
            s.AddObserver(events[s]);
        }
        var clock = Stopwatch.StartNew();
        void PumpUntil(Func<bool> done, string what)
        {
            long deadline = clock.ElapsedMilliseconds + 8000;
            do
            {
                foreach (MultiplayerSession s in all) s.Update(clock.ElapsedMilliseconds);
                if (done()) return;
                Thread.Sleep(2);
            } while (clock.ElapsedMilliseconds < deadline);
            throw new Exception("City/visit check timed out: " + what + ".");
        }

        try
        {
            host.StartHost(new MultiplayerConfig("Host", "127.0.0.1", port, useEncryption: false,
                mode: SessionMode.TradeRegion));
            alice.Join(new MultiplayerConfig("Alice", "127.0.0.1", port, useEncryption: false));
            bob.Join(new MultiplayerConfig("Bob", "127.0.0.1", port, useEncryption: false));
            PumpUntil(() => alice.Status == SessionStatus.Connected && bob.Status == SessionStatus.Connected, "join");

            // ---- City cards ----
            var claim = Card("Aldorf", 900, preview: Jpeg, version: 1);
            claim.PlayerId = 77;
            claim.PlayerName = "Impostor";
            claim.Present = false;
            Check(alice.SendCityInfo(claim), "a client sends its card");
            Check(host.SendCityInfo(Card("Hafen", 5000)), "the host sends its card");
            PumpUntil(() => events[bob].Cards.Count(c => c.CityName == "Aldorf") == 1 &&
                            events[bob].Cards.Any(c => c.CityName == "Hafen") &&
                            events[alice].Cards.Any(c => c.CityName == "Hafen") &&
                            events[host].Cards.Any(c => c.CityName == "Aldorf"), "cards everywhere");
            CityInfoMessage atBob = events[bob].Cards.Single(c => c.CityName == "Aldorf");
            Check(atBob.PlayerId == alice.LocalPlayerId && atBob.PlayerName == "Alice" && atBob.Present &&
                  atBob.Preview.SequenceEqual(Jpeg), "the host stamps and relays a card with its preview");
            Check(events[alice].Cards.Any(c => c.CityName == "Aldorf" && c.PlayerId == alice.LocalPlayerId),
                "a player sees their own card");
            Check(events[alice].Cards.Count(c => c.CityName == "Aldorf") == 1, "a card is not echoed to its sender");
            Check(events[bob].Cards.Single(c => c.CityName == "Hafen").PlayerId == MultiplayerSession.HostPlayerId,
                "the host's card carries the host id");

            // An update without a new preview keeps the stored one for later joiners.
            Thread.Sleep((int)MultiplayerSession.MinCityInfoIntervalMs + 50);
            Check(alice.SendCityInfo(Card("Aldorf", 950, version: 1)), "a stats-only update");
            PumpUntil(() => events[bob].Cards.Any(c => c.Population == 950), "stats-only update relayed");

            // Too soon after the previous card: dropped by the host.
            alice.SendCityInfo(Card("Aldorf", 999, version: 1));
            alice.SendChat("fence-card");
            PumpUntil(() => events[bob].Chats.Contains("fence-card"), "fence after a quick card");
            Check(!events[bob].Cards.Any(c => c.Population == 999), "the host drops cards inside the cooldown");

            all.Add(carol);
            carol.Join(new MultiplayerConfig("Carol", "127.0.0.1", port, useEncryption: false));
            PumpUntil(() => carol.Status == SessionStatus.Connected &&
                            events[carol].Cards.Any(c => c.CityName == "Aldorf") &&
                            events[carol].Cards.Any(c => c.CityName == "Hafen"), "replay to a late joiner");
            CityInfoMessage replayed = events[carol].Cards.Single(c => c.CityName == "Aldorf");
            Check(replayed.Population == 950 && replayed.Preview.SequenceEqual(Jpeg),
                "the replay holds the latest figures and the earlier preview");

            // ---- Visits ----
            // Bob visits Alice: the request reaches Alice with Bob's identity.
            Check(bob.RequestVisit(alice.LocalPlayerId), "a client asks for a visit");
            Check(!bob.RequestVisit(bob.LocalPlayerId), "nobody visits their own city");
            PumpUntil(() => events[alice].Requests.Count >= 1, "visit request at the visited player");
            (long id, int requester, string name) request = events[alice].Requests.Last();
            Check(request.requester == bob.LocalPlayerId && request.name == "Bob", "the host names the visitor");
            alice.AcceptVisit(request.id);
            PumpUntil(() => events[bob].Answers.Any(a => a.Stage == VisitStage.Accepted), "acceptance at the visitor");
            VisitControlMessage accepted = events[bob].Answers.Single(a => a.Stage == VisitStage.Accepted);
            Check(accepted.PlayerId == alice.LocalPlayerId && accepted.PlayerName == "Alice" &&
                  accepted.TransferId == request.id, "the acceptance names the visited city");

            byte[] city = new byte[700 * 1024];
            new Random(5).NextBytes(city);
            using (var source = new BlobSource(new System.IO.MemoryStream(city, false)))
            {
                Check(alice.StartVisitUpload(request.id, request.requester, source), "the visited player uploads");
                Check(!alice.StartVisitUpload(request.id, request.requester, source), "one upload at a time");
            }
            PumpUntil(() => events[bob].Copies.Count == 1, "city copy at the visitor");
            Check(events[bob].Copies[0].source == alice.LocalPlayerId && events[bob].Copies[0].data.SequenceEqual(city),
                "the visitor receives the exact copy from the visited player");
            Check(!alice.VisitUploadActive && bob.PendingVisitTarget == 0, "the visit is closed on both sides");
            Check(events[host].Copies.Count == 0 && events[carol].Copies.Count == 0, "nobody else receives the copy");

            // Alice visits the host's city: the host serves it directly.
            Check(alice.RequestVisit(MultiplayerSession.HostPlayerId), "a client asks to visit the host");
            PumpUntil(() => events[host].Requests.Count == 1, "request at the host");
            (long hostId, int hostRequester, string _) = events[host].Requests[0];
            Check(hostRequester == alice.LocalPlayerId, "the host sees who visits");
            host.AcceptVisit(hostId);
            byte[] hostCity = new byte[300 * 1024 + 17];
            new Random(6).NextBytes(hostCity);
            using (var source = new BlobSource(new System.IO.MemoryStream(hostCity, false)))
                Check(host.StartVisitUpload(hostId, hostRequester, source), "the host uploads its city");
            PumpUntil(() => events[alice].Copies.Count == 1, "host city at the visitor");
            Check(events[alice].Copies[0].source == MultiplayerSession.HostPlayerId &&
                  events[alice].Copies[0].data.SequenceEqual(hostCity), "the host's copy arrives intact");

            // The host visits Bob, who refuses.
            Check(host.RequestVisit(bob.LocalPlayerId), "the host asks for a visit");
            PumpUntil(() => events[bob].Requests.Count == 1, "request from the host at Bob");
            bob.RefuseVisit(events[bob].Requests[0].id, VisitRefusal.NotAllowed);
            PumpUntil(() => events[host].Answers.Any(a => a.Stage == VisitStage.Refused), "refusal at the host");
            Check(events[host].Answers.Single().Reason == VisitRefusal.NotAllowed &&
                  events[host].Answers.Single().PlayerId == bob.LocalPlayerId, "the refusal reason reaches the visitor");
            Check(host.PendingVisitTarget == 0, "a refusal closes the pending visit");

            // Bob asks again within the cooldown.
            Check(bob.RequestVisit(alice.LocalPlayerId), "a quick second request is sent");
            PumpUntil(() => events[bob].Answers.Any(a => a.Reason == VisitRefusal.TooSoon), "cooldown refusal");

            // Carol visits Alice and cancels after the acceptance.
            int aliceRequests = events[alice].Requests.Count;
            Check(carol.RequestVisit(alice.LocalPlayerId), "a third player asks for a visit");
            PumpUntil(() => events[alice].Requests.Count == aliceRequests + 1, "Carol's request at Alice");
            long carolVisit = events[alice].Requests.Last().id;
            alice.AcceptVisit(carolVisit);
            PumpUntil(() => events[carol].Answers.Any(a => a.Stage == VisitStage.Accepted), "acceptance at Carol");
            carol.CancelVisit();
            PumpUntil(() => events[alice].Canceled.Contains(carolVisit), "cancel at the visited player");

            // A visited player who leaves ends the visit for the visitor.
            Thread.Sleep((int)MultiplayerSession.MinVisitRequestIntervalMs + 50);
            Check(carol.RequestVisit(bob.LocalPlayerId), "Carol asks to visit Bob");
            PumpUntil(() => events[bob].Requests.Count == 2, "Carol's request at Bob");
            bob.Stop();
            all.Remove(bob);
            PumpUntil(() => events[carol].Answers.Any(a => a.Reason == VisitRefusal.Gone), "the visitor learns of the leave");
            PumpUntil(() => events[carol].Cards.Any(c => !c.Present && c.PlayerName == "Bob") ||
                            !events[carol].Cards.Any(c => c.PlayerName == "Bob"), "a leave removes the card");
        }
        finally { carol.Stop(); alice.Stop(); bob.Stop(); host.Stop(); }

        Check(!host.SendCityInfo(Card("x", 1)) && !host.RequestVisit(2), "no cards or visits offline");
    }

    private static void SharedCityRefusesCards()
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
            Check(!alice.SendCityInfo(Card("x", 1)) && !alice.RequestVisit(1), "no cards or visits in a shared city");

            RawSend(alice, new VisitControlMessage(VisitStage.Request, 0, 1));
            deadline = clock.ElapsedMilliseconds + 5000;
            while (host.Peers.Any(p => p.Handshaked) && clock.ElapsedMilliseconds < deadline)
            {
                host.Update(clock.ElapsedMilliseconds);
                alice.Update(clock.ElapsedMilliseconds);
                Thread.Sleep(5);
            }
            Check(!host.Peers.Any(p => p.Handshaked), "a shared-city host drops a client that asks for a visit");
            Check(hostEvents.Requests.Count == 0, "the request never reaches the host's observers");
        }
        finally { alice.Stop(); host.Stop(); }
    }

    private static CityInfoMessage Card(string city, int population, byte[] preview = null, int version = 0) =>
        new CityInfoMessage
        {
            PlayerName = "P",
            InCity = true,
            CityName = city,
            Population = population,
            Money = 50_000,
            Milestone = 7,
            Happiness = 61,
            AcceptsVisits = true,
            PreviewVersion = version,
            Preview = preview ?? Array.Empty<byte>(),
        };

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
        throw new Exception("Malformed city/visit message was accepted: " + what + ".");
    }

    private sealed class Observer : SessionObserver
    {
        public readonly List<CityInfoMessage> Cards = new List<CityInfoMessage>();
        public readonly List<(long id, int requester, string name)> Requests = new List<(long, int, string)>();
        public readonly List<long> Canceled = new List<long>();
        public readonly List<VisitControlMessage> Answers = new List<VisitControlMessage>();
        public readonly List<(int source, byte[] data)> Copies = new List<(int, byte[])>();
        public readonly List<string> Chats = new List<string>();
        public override void OnCityInfoReceived(CityInfoMessage info) => Cards.Add(info);
        public override void OnVisitRequested(long transferId, int requesterId, string requesterName) =>
            Requests.Add((transferId, requesterId, requesterName));
        public override void OnVisitCanceled(long transferId) => Canceled.Add(transferId);
        public override void OnVisitAnswered(VisitControlMessage answer) => Answers.Add(answer);
        public override void OnVisitReceived(int sourcePlayerId, long transferId, byte[] data) =>
            Copies.Add((sourcePlayerId, data));
        public override void OnChatReceived(string senderName, string text) => Chats.Add(text);
    }
}
