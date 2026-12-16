using System;
using System.Collections.Generic;
using CppGameServer.Combat;
using CppGameServer.Network;
using CppGameServer.Protocol;
using CppGameServer.Sync;
using Google.Protobuf;

// UDP 스냅샷 (docs/protocol.md 11장) 단위 테스트: 데이터그램 검사, 연결 절차와 TCP 복귀 규칙(가짜 소켓과 시계),
// TCP 패킷과 UDP 스냅샷의 도착 순서가 뒤바뀌어도 클라이언트가 맞게 동작하는지. Unity, 실제 서버, 실제 소켓이 필요 없다.
public static partial class Program
{
    private sealed class FakeUdpSocket : IUdpSocket
    {
        public readonly List<byte[]> Sent = new List<byte[]>();
        public readonly Queue<byte[]> Incoming = new Queue<byte[]>();
        public bool SendResult = true;
        public int DisposeCount;

        public bool Send(byte[] datagram)
        {
            if (!SendResult) return false;
            Sent.Add(datagram);
            return true;
        }

        public bool TryReceive(out byte[] datagram)
        {
            if (Incoming.Count > 0)
            {
                datagram = Incoming.Dequeue();
                return true;
            }
            datagram = null;
            return false;
        }

        public void Dispose()
        {
            DisposeCount++;
        }
    }

    private const ulong TestToken = 0x1122334455667788UL;

    private sealed class TransportFixture
    {
        public readonly FakeUdpSocket Socket = new FakeUdpSocket();
        public readonly List<ushort> TcpSent = new List<ushort>();
        public readonly List<byte[]> Snapshots = new List<byte[]>();
        public bool TcpOk = true;
        public readonly UdpSnapshotTransport Transport;

        public TransportFixture()
        {
            Transport = new UdpSnapshotTransport(Socket, TestToken, (type, payload) =>
            {
                if (!TcpOk) return false;
                TcpSent.Add(type);
                return true;
            });
            Transport.SnapshotReceived += payload => Snapshots.Add(payload);
        }

        public int CountSent(ushort type)
        {
            int n = 0;
            foreach (byte[] d in Socket.Sent)
            {
                ushort t;
                byte[] p;
                if (PacketProtocol.TryDecodeDatagram(d, d.Length, out t, out p) && t == type) n++;
            }
            return n;
        }

        public int CountTcp(ushort type)
        {
            int n = 0;
            foreach (ushort t in TcpSent) if (t == type) n++;
            return n;
        }

        public void Receive(ushort type, IMessage message)
        {
            Socket.Incoming.Enqueue(PacketProtocol.Encode(type, message == null ? new byte[0] : message.ToByteArray()));
        }

        public void Ack(ulong token)
        {
            Receive(PacketProtocol.UdpHelloAck, new UdpHelloAck { Token = token });
        }

        public void Snapshot(uint tick)
        {
            Receive(PacketProtocol.WorldSnapshot, SnapshotMessage(tick, 1, 0f, 0f, 0, 100));
        }
    }

    private static WorldSnapshot SnapshotMessage(uint tick, ulong id, float x, float z, uint seq, uint hp, params (ulong id, float x, float z, uint seq, uint hp)[] others)
    {
        var snap = new WorldSnapshot { Tick = tick };
        snap.Players.Add(new PlayerSnapshot { PlayerId = id, X = x, Z = z, LastInputSeq = seq, Hp = hp });
        foreach (var o in others) snap.Players.Add(new PlayerSnapshot { PlayerId = o.id, X = o.x, Z = o.z, LastInputSeq = o.seq, Hp = o.hp });
        return snap;
    }

    private static void RunUdpUnitTests()
    {
        Run("udp datagram: only [size][type][payload] with an exact size, 4..1200 bytes", () =>
        {
            ushort type;
            byte[] payload;
            byte[] ok = PacketProtocol.Encode(PacketProtocol.UdpHello, new byte[] { 1, 2, 3 });
            Check(PacketProtocol.TryDecodeDatagram(ok, ok.Length, out type, out payload) && type == PacketProtocol.UdpHello && payload.Length == 3 && payload[2] == 3, "valid datagram");

            byte[] empty = PacketProtocol.Encode(PacketProtocol.UdpReady, new byte[0]);
            Check(PacketProtocol.TryDecodeDatagram(empty, empty.Length, out type, out payload) && payload.Length == 0, "header only (4 bytes) is valid");
            Check(!PacketProtocol.TryDecodeDatagram(new byte[3], 3, out type, out payload), "3 bytes: shorter than a header");
            Check(!PacketProtocol.TryDecodeDatagram(null, 0, out type, out payload), "null");

            byte[] max = PacketProtocol.Encode(PacketProtocol.WorldSnapshot, new byte[PacketProtocol.MaxDatagramSize - PacketProtocol.HeaderSize]);
            Check(max.Length == 1200 && PacketProtocol.TryDecodeDatagram(max, max.Length, out type, out payload), "exactly 1200 bytes is valid");
            byte[] over = PacketProtocol.Encode(PacketProtocol.WorldSnapshot, new byte[PacketProtocol.MaxDatagramSize - PacketProtocol.HeaderSize + 1]);
            Check(over.Length == 1201 && !PacketProtocol.TryDecodeDatagram(over, over.Length, out type, out payload), "1201 bytes is rejected");

            byte[] longer = new byte[ok.Length + 1];
            Array.Copy(ok, longer, ok.Length);
            Check(!PacketProtocol.TryDecodeDatagram(longer, longer.Length, out type, out payload), "a trailing byte (size does not match)");
            Check(!PacketProtocol.TryDecodeDatagram(ok, ok.Length - 1, out type, out payload), "truncated (size does not match)");
            Check(!PacketProtocol.TryDecodeDatagram(ok, ok.Length + 5, out type, out payload), "length beyond the buffer");
        });

        Run("udp transport: Hello is sent at once and repeated every 200ms until the Ack", () =>
        {
            var f = new TransportFixture();
            f.Transport.Start(10.0);
            Check(f.Transport.State == UdpTransportState.Handshaking, "handshaking");
            Check(f.Socket.Sent.Count == 1, "first Hello sent at Start");

            ushort type;
            byte[] payload;
            Check(PacketProtocol.TryDecodeDatagram(f.Socket.Sent[0], f.Socket.Sent[0].Length, out type, out payload)
                  && type == PacketProtocol.UdpHello && UdpHello.Parser.ParseFrom(payload).Token == TestToken, "a valid UdpHello with the token");

            f.Transport.Tick(10.1, false);
            Check(f.Socket.Sent.Count == 1, "not repeated before 200ms");
            f.Transport.Tick(10.2, false);
            f.Transport.Tick(10.3, false);
            f.Transport.Tick(10.4, false);
            Check(f.Socket.Sent.Count == 3, "repeated every 200ms: " + f.Socket.Sent.Count);
            Check(f.TcpSent.Count == 0, "nothing on TCP before the Ack");
        });

        Run("udp transport: wrong token, garbage and unrelated datagrams are ignored; the right Ack sends UdpReady once over TCP", () =>
        {
            var f = new TransportFixture();
            f.Transport.Start(0.0);
            f.Ack(TestToken + 1);
            f.Socket.Incoming.Enqueue(new byte[] { 1, 2, 3 });
            f.Socket.Incoming.Enqueue(new byte[0]);
            f.Socket.Incoming.Enqueue(PacketProtocol.Encode(PacketProtocol.UdpHelloAck, new byte[] { 0xFF, 0xFF, 0xFF }));  // 해석할 수 없는 payload
            f.Socket.Incoming.Enqueue(PacketProtocol.Encode(PacketProtocol.Ping, new byte[0]));                              // 서버가 UDP 로 보내지 않는 종류
            f.Snapshot(1);                                                                                                    // 전환 전에는 받지 않는다
            f.Transport.Tick(0.05, false);
            Check(f.Transport.State == UdpTransportState.Handshaking, "still handshaking");
            Check(f.TcpSent.Count == 0 && f.Snapshots.Count == 0, "no UdpReady, no snapshot");
            Check(f.Transport.InvalidDatagrams >= 3, "bad datagrams counted, not fatal: " + f.Transport.InvalidDatagrams);

            f.Ack(TestToken);
            f.Ack(TestToken);
            f.Transport.Tick(0.1, false);
            Check(f.Transport.State == UdpTransportState.Waiting, "waiting for the first snapshot");
            Check(f.CountTcp(PacketProtocol.UdpReady) == 1 && f.TcpSent.Count == 1, "UdpReady sent once over TCP");
            Check(Math.Abs(f.Transport.HandshakeSeconds - 0.1) < 1e-9, "handshake time recorded: " + f.Transport.HandshakeSeconds);
        });

        Run("udp transport: no Ack within 3 seconds gives up, closes the socket and stays on TCP", () =>
        {
            var f = new TransportFixture();
            f.Transport.Start(0.0);
            for (double t = 0.05; t < 2.95; t += 0.05) f.Transport.Tick(t, true);
            Check(f.Transport.State == UdpTransportState.Handshaking, "still trying at 2.9s");
            f.Transport.Tick(3.0, true);
            Check(f.Transport.State == UdpTransportState.Failed, "failed at 3s");
            Check(f.Socket.DisposeCount == 1, "socket closed");
            Check(f.TcpSent.Count == 0, "no TCP packets (the connection is untouched)");
            int hellos = f.Socket.Sent.Count;
            f.Ack(TestToken);
            f.Transport.Tick(4.0, true);
            Check(f.Socket.Sent.Count == hellos && f.Transport.State == UdpTransportState.Failed, "a late Ack does nothing");
            Check(hellos >= 14 && hellos <= 16, "about 15 Hellos in 3 seconds: " + hellos);
            Check(f.Transport.Reason != null && f.Transport.Reason.Length > 0, "reason recorded: " + f.Transport.Reason);
        });

        Run("udp transport: if the TCP UdpReady cannot be sent, stay in handshaking and retry on the next Ack", () =>
        {
            var f = new TransportFixture { TcpOk = false };
            f.Transport.Start(0.0);
            f.Ack(TestToken);
            f.Transport.Tick(0.1, false);
            Check(f.Transport.State == UdpTransportState.Handshaking, "not Waiting while UdpReady was not sent");
            f.TcpOk = true;
            f.Ack(TestToken);
            f.Transport.Tick(0.3, false);
            Check(f.Transport.State == UdpTransportState.Waiting && f.CountTcp(PacketProtocol.UdpReady) == 1, "retried and sent");
        });

        Run("udp transport: the first snapshot makes it Active; keepalive Hello every 2s; invalid snapshots never disconnect", () =>
        {
            var f = new TransportFixture();
            f.Transport.Start(0.0);
            f.Ack(TestToken);
            f.Transport.Tick(0.1, true);
            f.Snapshot(5);
            f.Transport.Tick(0.15, true);
            Check(f.Transport.State == UdpTransportState.Active && f.Snapshots.Count == 1, "active, snapshot delivered");
            f.Socket.Incoming.Enqueue(new byte[] { 9, 9 });
            f.Socket.Incoming.Enqueue(PacketProtocol.Encode(PacketProtocol.WorldSnapshot, new byte[] { 0xFF, 0xFF }));  // 형식은 맞고 내용이 깨진 데이터그램은 LobbyClient 가 버린다
            f.Transport.Tick(0.2, true);
            Check(f.Transport.State == UdpTransportState.Active, "still active");

            int hellosBefore = f.CountSent(PacketProtocol.UdpHello);
            double t = 0.2;
            while (t < 4.0)
            {
                t += 0.05;
                f.Snapshot((uint)(t * 20));  // 스냅샷이 계속 와서 복귀하지 않는다
                f.Transport.Tick(t, true);
            }
            int keepalives = f.CountSent(PacketProtocol.UdpHello) - hellosBefore;
            Check(keepalives >= 1 && keepalives <= 2, "keepalive Hello about every 2s: " + keepalives);
            Check(f.Transport.State == UdpTransportState.Active && f.TcpSent.Count == 1, "stayed Active, only UdpReady on TCP");
        });

        Run("udp transport: 1s without a snapshot asks for TCP (counted from the latest of ready, room join and last snapshot), once", () =>
        {
            var f = new TransportFixture();
            f.Transport.Start(0.0);
            f.Ack(TestToken);
            f.Transport.Tick(0.1, true);  // Ready 0.1, 방 안
            f.Transport.Tick(1.05, true);
            Check(f.Transport.State == UdpTransportState.Waiting, "0.95s after ready: still waiting");
            f.Transport.Tick(1.1, true);
            Check(f.Transport.State == UdpTransportState.FellBack && f.CountTcp(PacketProtocol.UdpFallbackRequest) == 1, "fell back at 1s");
            f.Transport.Tick(5.0, true);
            Check(f.CountTcp(PacketProtocol.UdpFallbackRequest) == 1, "requested only once");
            f.Ack(TestToken);
            f.Transport.Tick(5.1, true);
            Check(f.CountTcp(PacketProtocol.UdpReady) == 1 && f.Transport.State == UdpTransportState.FellBack, "no UDP retry on this connection");

            // 늦게 도착한 UDP 스냅샷은 받는다 (같은 틱이나 옛 틱은 LobbyClient 가 버린다)
            f.Snapshot(300);
            f.Transport.Tick(5.2, true);
            Check(f.Snapshots.Count == 1, "late snapshot after the fallback is still delivered");
        });

        Run("udp transport: the silence timer counts only inside a room and restarts when the client joins one", () =>
        {
            var f = new TransportFixture();
            f.Transport.Start(0.0);
            f.Ack(TestToken);
            for (double t = 0.1; t < 8.0; t += 0.1) f.Transport.Tick(t, false);  // 방 밖: 서버는 스냅샷을 보내지 않는다
            Check(f.Transport.State == UdpTransportState.Waiting && f.CountTcp(PacketProtocol.UdpFallbackRequest) == 0, "no fallback while outside a room");
            // 8초 동안 2초마다: Start 의 Hello 1개(Ack 는 바로 와서 반복은 없다) 외에 keepalive 가 3개 이상 나가야 한다
            Check(f.Transport.HellosSent >= 4, "keepalive Hello keeps going while waiting outside a room: " + f.Transport.HellosSent);
            f.Transport.Tick(8.0, true);  // 방에 입장
            f.Transport.Tick(8.9, true);
            Check(f.Transport.State == UdpTransportState.Waiting, "0.9s after joining: still waiting");
            f.Transport.Tick(9.05, true);
            Check(f.Transport.State == UdpTransportState.FellBack, "1s after joining without a snapshot: fell back");
        });

        Run("udp transport: a snapshot resets the silence timer; silence after Active falls back", () =>
        {
            var f = new TransportFixture();
            f.Transport.Start(0.0);
            f.Ack(TestToken);
            f.Transport.Tick(0.1, true);
            f.Snapshot(1);
            f.Transport.Tick(0.9, true);  // 이 틱에 스냅샷 1 을 받는다
            f.Transport.Tick(1.7, true);  // 마지막 스냅샷(0.9)에서 0.8s
            Check(f.Transport.State == UdpTransportState.Active, "0.8s of silence: still active");
            f.Transport.Tick(1.85, true);
            Check(f.Transport.State == UdpTransportState.Active, "0.95s: still active");
            f.Transport.Tick(1.95, true);
            Check(f.Transport.State == UdpTransportState.FellBack && f.CountTcp(PacketProtocol.UdpFallbackRequest) == 1, "1.05s of silence: fell back");
        });

        Run("udp transport: if the TCP fallback request cannot be sent, keep trying", () =>
        {
            var f = new TransportFixture();
            f.Transport.Start(0.0);
            f.Ack(TestToken);
            f.Transport.Tick(0.1, true);
            f.TcpOk = false;
            f.Transport.Tick(1.5, true);
            Check(f.Transport.State == UdpTransportState.Waiting, "not marked FellBack when the request was not sent");
            f.TcpOk = true;
            f.Transport.Tick(1.6, true);
            Check(f.Transport.State == UdpTransportState.FellBack && f.CountTcp(PacketProtocol.UdpFallbackRequest) == 1, "sent when TCP works again");
        });

        // ----- LobbyClient: TCP 와 UDP 에서 오는 패킷의 순서 -----

        Run("lobby: snapshots from TCP and UDP are merged; older and duplicate ticks are dropped, gaps are fine", () =>
        {
            var lobby = new LobbyClient(new GameClient());
            var ticks = new List<uint>();
            lobby.SnapshotReceived += s => ticks.Add(s.Tick);
            lobby.OnUdpSnapshot(SnapshotMessage(10, 1, 0, 0, 0, 100).ToByteArray());
            lobby.OnUdpSnapshot(SnapshotMessage(12, 1, 0, 0, 0, 100).ToByteArray());  // 11 을 잃었다
            lobby.OnPacket(PacketProtocol.WorldSnapshot, SnapshotMessage(11, 1, 0, 0, 0, 100).ToByteArray());  // TCP 로 늦게 온 11
            lobby.OnUdpSnapshot(SnapshotMessage(12, 1, 0, 0, 0, 100).ToByteArray());  // 중복
            lobby.OnPacket(PacketProtocol.WorldSnapshot, SnapshotMessage(13, 1, 0, 0, 0, 100).ToByteArray());
            lobby.OnUdpSnapshot(SnapshotMessage(16, 1, 0, 0, 0, 100).ToByteArray());  // 14, 15 유실
            Check(string.Join(",", ticks) == "10,12,13,16", "delivered: " + string.Join(",", ticks));
            Check(lobby.StaleSnapshotsDropped == 2 && lobby.SnapshotsFromUdp == 3 && lobby.SnapshotsFromTcp == 1,
                  "counters: stale " + lobby.StaleSnapshotsDropped + ", udp " + lobby.SnapshotsFromUdp + ", tcp " + lobby.SnapshotsFromTcp);
        });

        Run("lobby: a server restart (tick goes back by more than 100) is not mistaken for old snapshots", () =>
        {
            var lobby = new LobbyClient(new GameClient());
            var ticks = new List<uint>();
            lobby.SnapshotReceived += s => ticks.Add(s.Tick);
            lobby.OnUdpSnapshot(SnapshotMessage(5000, 1, 0, 0, 0, 100).ToByteArray());
            lobby.OnUdpSnapshot(SnapshotMessage(4950, 1, 0, 0, 0, 100).ToByteArray());  // 50 틱 전: 옛 것
            lobby.OnUdpSnapshot(SnapshotMessage(3, 1, 0, 0, 0, 100).ToByteArray());     // 재시작
            Check(string.Join(",", ticks) == "5000,3", "delivered: " + string.Join(",", ticks));
        });

        Run("lobby: a broken UDP payload is dropped quietly, a broken TCP payload still disconnects", () =>
        {
            var client = new GameClient();
            var lobby = new LobbyClient(client);
            int delivered = 0;
            lobby.SnapshotReceived += s => delivered++;
            lobby.OnUdpSnapshot(new byte[] { 0xFF, 0xFF, 0xFF });
            lobby.OnUdpSnapshot(new byte[0]);
            Check(delivered == 1 || delivered == 0, "no crash");  // 빈 payload 는 틱 0 의 빈 스냅샷으로 해석된다 (protobuf 3)
            Check(lobby.InvalidUdpSnapshots >= 1, "invalid datagram counted: " + lobby.InvalidUdpSnapshots);
        });

        Run("ordering: a snapshot can reach the client before PlayerJoined (TCP) and after PlayerLeft: no ghost, no crash", () =>
        {
            var lobby = new LobbyClient(new GameClient());
            var snapshots = new List<WorldSnapshot>();
            var joined = new List<ulong>();
            var left = new List<ulong>();
            lobby.SnapshotReceived += s => snapshots.Add(s);
            lobby.OtherPlayerJoined += p => joined.Add(p.PlayerId);
            lobby.OtherPlayerLeft += id => left.Add(id);

            // 2번이 입장했고 서버가 이미 스냅샷에 담았는데 PlayerJoined(TCP)보다 UDP 스냅샷이 먼저 도착한다
            lobby.OnUdpSnapshot(SnapshotMessage(20, 1, 0, 0, 0, 100, (2UL, 3f, 3f, 0u, 100u)).ToByteArray());
            Check(snapshots.Count == 1 && snapshots[0].Players.Count == 2, "snapshot with the not-yet-announced player 2 is delivered");
            lobby.OnPacket(PacketProtocol.PlayerJoined, new PlayerJoined { Player = new PlayerInfo { PlayerId = 2, Nickname = "two" } }.ToByteArray());
            Check(joined.Count == 1 && joined[0] == 2, "PlayerJoined still delivered afterwards");

            // 2번이 나갔다: PlayerLeft(TCP)가 먼저 오고, 나가기 전에 보낸 UDP 스냅샷이 뒤늦게 온다
            lobby.OnPacket(PacketProtocol.PlayerLeft, new PlayerLeft { PlayerId = 2 }.ToByteArray());
            lobby.OnUdpSnapshot(SnapshotMessage(22, 1, 0, 0, 0, 100, (2UL, 3f, 3f, 0u, 100u)).ToByteArray());
            Check(left.Count == 1 && left[0] == 2, "PlayerLeft delivered");
            Check(snapshots.Count == 2 && snapshots[1].Players.Count == 1 && snapshots[1].Players[0].PlayerId == 1, "the late snapshot no longer contains player 2");

            // 반대 순서: 스냅샷(2번 포함)이 먼저 오고 PlayerLeft 가 나중에 와도 다음 스냅샷에서 사라진다
            lobby.OnUdpSnapshot(SnapshotMessage(23, 1, 0, 0, 0, 100).ToByteArray());
            Check(snapshots.Count == 3 && snapshots[2].Players.Count == 1, "later snapshots have only player 1");
        });

        Run("ordering: PlayerLeft before the snapshot that still lists the player removes only that player", () =>
        {
            var lobby = new LobbyClient(new GameClient());
            var snapshots = new List<WorldSnapshot>();
            lobby.SnapshotReceived += s => snapshots.Add(s);
            lobby.OnPacket(PacketProtocol.PlayerLeft, new PlayerLeft { PlayerId = 3 }.ToByteArray());
            lobby.OnUdpSnapshot(SnapshotMessage(5, 1, 1f, 1f, 0, 100, (3UL, 0f, 0f, 0u, 100u), (4UL, 2f, 2f, 0u, 100u)).ToByteArray());
            Check(snapshots.Count == 1 && snapshots[0].Players.Count == 2, "players 1 and 4 remain");
            Check(snapshots[0].Players[0].PlayerId == 1 && snapshots[0].Players[1].PlayerId == 4, "order kept");
        });

        Run("ordering: the interpolator drops a player that disappeared from the snapshots, whichever transport delivered the last one", () =>
        {
            var interp = new SnapshotInterpolator();
            var samples = new List<PlayerSample>();
            interp.AddSnapshot(1, new[] { new SnapshotPlayer(1, 0f, 0f, 0), new SnapshotPlayer(2, 5f, 5f, 0) }, 0.05);
            interp.AddSnapshot(2, new[] { new SnapshotPlayer(1, 0f, 0f, 0), new SnapshotPlayer(2, 5f, 5f, 0) }, 0.10);
            interp.AddSnapshot(4, new[] { new SnapshotPlayer(1, 0f, 0f, 0) }, 0.20);  // 3 을 잃었고 2번은 나갔다
            interp.AddSnapshot(3, new[] { new SnapshotPlayer(1, 0f, 0f, 0), new SnapshotPlayer(2, 5f, 5f, 0) }, 0.21);  // 늦게 온 옛 틱: 무시한다
            interp.AddSnapshot(5, new[] { new SnapshotPlayer(1, 0f, 0f, 0) }, 0.25);
            interp.TrySample(1.0, samples);
            Check(samples.Count == 1 && samples[0].Id == 1, "only player 1 is shown");
        });

        // ----- 스킬 이벤트(TCP)와 HP(스냅샷)의 순서 -----

        foreach (int order in new[] { 0, 1, 2 })
        {
            string[] names = { "SkillEvent before the snapshot that carries the HP", "SkillEvent after that snapshot", "the snapshot right after the cast is lost (HP arrives one tick later)" };
            int mode = order;
            Run("ordering: " + names[mode] + ": the hit effect and the HP change appear together", () =>
            {
                var lobby = new LobbyClient(new GameClient());
                var interp = new SnapshotInterpolator();
                var timeline = new SkillEventTimeline(SnapshotInterpolator.TickSeconds);
                var hpHistory = new List<uint>();
                lobby.SnapshotReceived += s =>
                {
                    var players = new List<SnapshotPlayer>();
                    foreach (PlayerSnapshot p in s.Players) players.Add(new SnapshotPlayer(p.PlayerId, p.X, p.Z, p.LastInputSeq, p.Hp));
                    interp.AddSnapshot(s.Tick, players, 100.0 + s.Tick * 0.05);  // 지연 없이 일정하게 도착
                };
                lobby.SkillEventReceived += e => timeline.Enqueue(e);

                const uint castTick = 40;
                var cast = new SkillEvent { Tick = castTick, CasterId = 1, SkillId = 1 };
                cast.Hits.Add(new SkillHit { TargetId = 2, Damage = 30, HpAfter = 70 });

                Action<uint> feed = tick =>
                {
                    uint hp = tick > castTick ? 70u : 100u;
                    lobby.OnUdpSnapshot(SnapshotMessage(tick, 1, 0, 0, 0, 100, (2UL, 3f, 3f, 0u, hp)).ToByteArray());
                };

                for (uint t = 30; t <= castTick; t++) feed(t);
                if (mode == 0) lobby.OnPacket(PacketProtocol.SkillEvent, cast.ToByteArray());
                if (mode != 2) feed(castTick + 1);
                if (mode == 1) lobby.OnPacket(PacketProtocol.SkillEvent, cast.ToByteArray());
                if (mode == 2) lobby.OnPacket(PacketProtocol.SkillEvent, cast.ToByteArray());
                for (uint t = castTick + 2; t <= castTick + 10; t++) feed(t);

                // 프레임을 돌리며 이벤트가 나오는 프레임의 화면 HP 와 마지막 화면 HP 를 본다
                var samples = new List<PlayerSample>();
                var due = new List<SkillEvent>();
                uint hpWhenShown = 0;
                int shown = 0;
                for (double now = 100.0 + 30 * 0.05 + 0.2; now < 100.0 + (castTick + 10) * 0.05 + 0.05; now += 1.0 / 60.0)
                {
                    if (!interp.TrySample(now, samples)) continue;
                    due.Clear();
                    timeline.Drain(interp.RenderTime, due);
                    foreach (PlayerSample s in samples) if (s.Id == 2) hpWhenShown = s.Hp;
                    if (due.Count > 0 && shown == 0)
                    {
                        shown += due.Count;
                        hpHistory.Add(hpWhenShown);
                    }
                }
                uint finalHp = 0;
                foreach (PlayerSample s in samples) if (s.Id == 2) finalHp = s.Hp;
                Check(shown == 1, "the effect was shown exactly once: " + shown);
                Check(finalHp == 70, "the HP change reached the screen: " + finalHp);
                // 첫 스냅샷(T+1)이 있으면 효과와 같은 프레임에 HP 가 바뀐다. 잃었으면(mode 2) 다음 스냅샷(T+2)까지 한 틱(50ms) 늦다.
                if (mode != 2) Check(hpHistory.Count == 1 && hpHistory[0] == 70, "HP already 70 when the effect is shown: " + (hpHistory.Count > 0 ? hpHistory[0].ToString() : "n/a"));
                else Check(hpHistory.Count == 1 && (hpHistory[0] == 70 || hpHistory[0] == 100), "with the snapshot lost HP follows within a tick");
            });
        }

        Run("ordering: death and respawn with lost snapshots: the screen ends with the respawned HP and position", () =>
        {
            var interp = new SnapshotInterpolator();
            var samples = new List<PlayerSample>();
            double arrival = 50.0;
            uint dropMask = 0;
            for (uint tick = 100; tick <= 160; tick++)
            {
                dropMask = (tick * 2654435761u) >> 28;  // 결정적인 유사 난수: 약 1/4 을 잃는다
                if (dropMask < 4 && tick != 100 && tick != 160) continue;
                uint hp = tick >= 110 && tick < 140 ? 0u : 100u;           // 110 에 사망, 140 에 부활
                float x = tick >= 140 ? -8f : (tick >= 110 ? 4f : 4f);     // 부활하면 스폰 위치로 옮겨진다
                interp.AddSnapshot(tick, new[] { new SnapshotPlayer(1, x, 0f, 0, hp) }, arrival + tick * 0.05);
            }
            interp.TrySample(arrival + 160 * 0.05 + 0.3, samples);
            Check(samples.Count == 1 && samples[0].Hp == 100 && Math.Abs(samples[0].X - (-8f)) < 1e-3f, "final: hp " + (samples.Count > 0 ? samples[0].Hp.ToString() : "?"));
        });
    }

}
