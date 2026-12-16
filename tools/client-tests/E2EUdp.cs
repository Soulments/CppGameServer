using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using CppGameServer.Network;
using CppGameServer.Protocol;
using CppGameServer.Sync;

// 실제 서버와 실제 UDP 소켓으로 UDP 스냅샷을 검증한다 (docs/protocol.md 11장).
//  - 직접 연결: UDP 로 전환되고 이후 스냅샷은 거의 UDP 로 온다.
//  - 손실과 순서 뒤바뀜을 일으키는 UDP 중계기를 사이에 두고: 예측이 어긋나지 않는다.
//  - 중계기를 끊으면 1초쯤 뒤 TCP 로 돌아와 스냅샷이 이어진다. 처음부터 막혀 있으면 포기하고 TCP 를 유지한다.
//  - 방 입장과 퇴장(TCP) 알림이 UDP 스냅샷과 섞여도 나간 플레이어가 되살아나지 않는다.
// TCP 쪽은 tools/latency_proxy.py 를 지연 0 으로 두어 서버에 이어 주고, 같은 번호의 UDP 포트는 아래 UdpRelay 가 연다.
public static partial class Program
{
    /// <summary>
    /// 클라이언트와 서버 UDP 포트 사이의 중계기. 방향마다 확률적으로 버리고, 지연에 지터를 더해서 순서를 뒤바꿀 수 있다.
    /// Cut 을 켜면 양방향을 모두 버린다 (네트워크가 끊긴 것처럼).
    /// </summary>
    private sealed class UdpRelay : IDisposable
    {
        public double Loss;
        public double DelayMs;
        public double JitterMs;
        public volatile bool Cut;
        public int Forwarded, Dropped;

        private readonly UdpClient _front;  // 클라이언트가 보는 포트
        private readonly UdpClient _back;   // 서버로 가는 소켓
        private readonly Random _rng;
        private readonly object _lock = new object();
        private volatile IPEndPoint _client;
        private volatile bool _closed;

        public UdpRelay(int listenPort, int serverPort, int seed)
        {
            _rng = new Random(seed);
            _front = new UdpClient(new IPEndPoint(IPAddress.Loopback, listenPort));
            _back = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            _back.Connect(IPAddress.Loopback, serverPort);
            new Thread(() => Pump(true)) { IsBackground = true }.Start();
            new Thread(() => Pump(false)) { IsBackground = true }.Start();
        }

        private bool Decide(out int delayMs)
        {
            lock (_lock)
            {
                delayMs = (int)(DelayMs + (JitterMs > 0 ? _rng.NextDouble() * JitterMs : 0.0));
                return !Cut && !(Loss > 0 && _rng.NextDouble() < Loss);
            }
        }

        private void Pump(bool fromClient)
        {
            UdpClient source = fromClient ? _front : _back;
            while (!_closed)
            {
                byte[] data;
                try
                {
                    var from = new IPEndPoint(IPAddress.Any, 0);
                    data = source.Receive(ref from);
                    if (fromClient) _client = from;
                }
                catch (SocketException)
                {
                    if (_closed) return;
                    continue;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }

                int delay;
                if (!Decide(out delay))
                {
                    Interlocked.Increment(ref Dropped);
                    continue;
                }
                Interlocked.Increment(ref Forwarded);
                Action send = () =>
                {
                    if (_closed) return;
                    try
                    {
                        if (fromClient) _back.Send(data, data.Length);
                        else if (_client != null) _front.Send(data, data.Length, _client);
                    }
                    catch (Exception)
                    {
                        // 닫는 중이거나 상대가 없다: UDP 이므로 버려진 것과 같다.
                    }
                };
                if (delay <= 0) send();
                else Task.Delay(delay).ContinueWith(_ => send());
            }
        }

        public void Dispose()
        {
            _closed = true;
            _front.Close();
            _back.Close();
        }
    }

    private sealed class UdpMovePeer
    {
        public readonly Peer Peer;
        public readonly PredictedPlayer Predicted;
        public readonly List<double> Arrivals = new List<double>();
        public readonly Stopwatch Watch = Stopwatch.StartNew();
        public int Ghosts;
        public bool LeftSeen;
        public ulong LeftId;
        public bool JoinSeen;

        public UdpMovePeer(int port, bool udp)
        {
            Peer = new Peer(port, udp);
            Predicted = new PredictedPlayer((seq, x, z) => Peer.Lobby.SendMoveInput(seq, x, z));
        }

        public double Now { get { return Watch.Elapsed.TotalSeconds; } }
    }

    // 접속하고 로그인해서 방에 들어간 뒤 이동 입력을 보내며 스냅샷을 예측에 먹이는 클라이언트를 만든다.
    private static UdpMovePeer JoinUdpPeer(int port, bool udp, uint room, string namePrefix)
    {
        var m = new UdpMovePeer(port, udp);
        Check(PumpUntil(() => m.Peer.Connected, 5, m.Peer), namePrefix + ": connected");
        m.Peer.Lobby.Login(namePrefix + (DateTime.UtcNow.Ticks % 1000000));
        Check(PumpUntil(() => m.Peer.LoginResult.HasValue, 5, m.Peer) && m.Peer.LoginResult == ResultCode.ResultOk, namePrefix + ": logged in");
        m.Peer.Lobby.JoinRoom(room);
        Check(PumpUntil(() => m.Peer.Room != null, 5, m.Peer) && m.Peer.Room.Result == ResultCode.ResultOk, namePrefix + ": joined room " + room);

        ulong me = m.Peer.PlayerId;
        m.Peer.Lobby.SnapshotReceived += snap =>
        {
            m.Arrivals.Add(m.Now);
            foreach (PlayerSnapshot p in snap.Players)
            {
                if (p.PlayerId == me) m.Predicted.OnSnapshot(snap.Tick, p.X, p.Z, p.LastInputSeq, p.Hp > 0);
                if (m.LeftSeen && p.PlayerId == m.LeftId) m.Ghosts++;  // PlayerLeft 를 받은 뒤에 전달된 스냅샷에 나간 플레이어가 있다
            }
        };
        m.Peer.Lobby.OtherPlayerJoined += p => m.JoinSeen = true;
        m.Peer.Lobby.OtherPlayerLeft += id => { m.LeftSeen = true; m.LeftId = id; };
        return m;
    }

    // 지정한 시각(초)까지 프레임을 돌린다. 오른쪽으로 moveFrom~moveTo 구간에 이동한다.
    private static void RunFrames(UdpMovePeer m, double untilSeconds, double moveFrom, double moveTo, Action onFrame = null)
    {
        while (m.Now < untilSeconds)
        {
            m.Peer.Client.Tick();
            double now = m.Now;
            m.Predicted.Update(now, now >= moveFrom && now < moveTo ? 1f : 0f, 0f);
            if (onFrame != null) onFrame();
            Thread.Sleep(8);
        }
    }

    private static double MaxGap(List<double> arrivals, double from, double to)
    {
        double max = 0, previous = -1;
        foreach (double t in arrivals)
        {
            if (t < from) { previous = t; continue; }
            if (t > to) break;
            if (previous >= 0) max = Math.Max(max, t - previous);
            previous = t;
        }
        return max;
    }

    private static string UdpSummary(UdpMovePeer m)
    {
        LobbyClient l = m.Peer.Lobby;
        UdpSnapshotTransport t = l.UdpTransport;
        return "state " + l.UdpState + ", snapshots udp " + l.SnapshotsFromUdp + " / tcp " + l.SnapshotsFromTcp + ", stale " + l.StaleSnapshotsDropped
               + (t != null ? ", hellos " + t.HellosSent + ", handshake " + t.HandshakeSeconds.ToString("F3") + "s" : "")
               + "; prediction: corrections " + m.Predicted.CorrectionCount + " (max " + m.Predicted.MaxCorrection.ToString("F3") + "), snaps "
               + m.Predicted.SnapCount + ", gaps " + m.Predicted.GapCount + ", stale " + m.Predicted.StaleDropped;
    }

    private static void RunE2EUdp(int serverPort, int proxyPort)
    {
        var rng = new Random();
        uint room = 600 + (uint)rng.Next(0, 300);

        // ---- 1. 직접 연결 ----
        {
            var m = JoinUdpPeer(serverPort, true, room++, "ud");
            bool active = PumpUntil(() => m.Peer.Lobby.UdpState == UdpTransportState.Active, 5, m.Peer);
            Check(active, "direct: switched to UDP (state " + m.Peer.Lobby.UdpState + ")");
            int tcpAtSwitch = m.Peer.Lobby.SnapshotsFromTcp;
            double t0 = m.Now;
            RunFrames(m, t0 + 4.0, t0 + 0.5, t0 + 3.0);
            Console.WriteLine("  direct: " + UdpSummary(m));
            Check(m.Peer.Lobby.SnapshotsFromTcp - tcpAtSwitch <= 2, "after the switch snapshots do not come over TCP: " + (m.Peer.Lobby.SnapshotsFromTcp - tcpAtSwitch));
            Check(m.Peer.Lobby.SnapshotsFromUdp >= 60, "about 20 snapshots per second over UDP: " + m.Peer.Lobby.SnapshotsFromUdp);
            Check(m.Peer.Lobby.UdpTransport.HandshakeSeconds >= 0 && m.Peer.Lobby.UdpTransport.HandshakeSeconds < 1.0, "handshake took " + m.Peer.Lobby.UdpTransport.HandshakeSeconds.ToString("F3") + "s");
            Check(MaxGap(m.Arrivals, t0, t0 + 4.0) < 0.3, "no stall on loopback: max gap " + MaxGap(m.Arrivals, t0, t0 + 4.0).ToString("F3") + "s");
            Check(m.Predicted.SnapCount == 0 && m.Predicted.MaxCorrection <= 0.6f, "prediction stays in agreement over UDP");
            Check(m.Peer.Disconnects.Count == 0, "no disconnects");
            m.Peer.Client.Dispose();
        }

        // ---- 2. 손실과 순서 뒤바뀜이 있는 UDP (중계기). TCP 는 지연 0 프록시로 이어 준다 ----
        {
            using (var relay = new UdpRelay(proxyPort, serverPort, 7) { Loss = 0.2, DelayMs = 20, JitterMs = 60 })
            {
                var m = JoinUdpPeer(proxyPort, true, room++, "ul");
                bool active = PumpUntil(() => m.Peer.Lobby.UdpState == UdpTransportState.Active, 8, m.Peer);
                Check(active, "lossy relay: switched to UDP despite 20% loss each way (state " + m.Peer.Lobby.UdpState + ")");
                double t0 = m.Now;
                RunFrames(m, t0 + 8.0, t0 + 0.5, t0 + 3.5);
                Console.WriteLine("  lossy relay (20% loss each way, 20-80ms, reordering): " + UdpSummary(m) + "; relay forwarded " + relay.Forwarded + ", dropped " + relay.Dropped);
                Check(relay.Dropped > 20, "the relay really dropped datagrams: " + relay.Dropped);
                Check(m.Peer.Lobby.UdpState == UdpTransportState.Active, "stayed on UDP while loss is moderate (state " + m.Peer.Lobby.UdpState + ")");
                Check(m.Peer.Lobby.SnapshotsFromUdp >= 80, "snapshots keep arriving over UDP: " + m.Peer.Lobby.SnapshotsFromUdp);
                Check(m.Predicted.GapCount > 5, "the client saw skipped ticks: " + m.Predicted.GapCount);
                Check(m.Predicted.SnapCount == 0, "prediction never snapped");
                Check(m.Predicted.MaxCorrection <= 0.6f, "corrections stay small: " + m.Predicted.MaxCorrection);
                float serverX = 0;
                foreach (PlayerSnapshot p in m.Peer.Latest.Players) if (p.PlayerId == m.Peer.PlayerId) serverX = p.X;
                Check(Math.Abs(m.Predicted.X - serverX) < 0.3f, "settled on the server position: predicted " + m.Predicted.X.ToString("F2") + " vs server " + serverX.ToString("F2"));
                Check(m.Peer.Disconnects.Count == 0, "no disconnects");
                m.Peer.Client.Dispose();
            }
        }

        // ---- 3. 전환한 뒤 UDP 가 끊긴다: 1초쯤 뒤 TCP 로 복귀하고 스냅샷이 이어진다 ----
        {
            using (var relay = new UdpRelay(proxyPort, serverPort, 8))
            {
                var m = JoinUdpPeer(proxyPort, true, room++, "uc");
                Check(PumpUntil(() => m.Peer.Lobby.UdpState == UdpTransportState.Active, 5, m.Peer), "cut test: switched to UDP");
                double t0 = m.Now;
                RunFrames(m, t0 + 1.0, 0, 0);
                int tcpBefore = m.Peer.Lobby.SnapshotsFromTcp;
                double cutAt = m.Now;
                relay.Cut = true;
                double fellBackAt = -1;
                RunFrames(m, cutAt + 4.0, 0, 0, () =>
                {
                    if (fellBackAt < 0 && m.Peer.Lobby.UdpState == UdpTransportState.FellBack) fellBackAt = m.Now;
                });
                Console.WriteLine("  cut: " + UdpSummary(m) + "; fell back " + (fellBackAt - cutAt).ToString("F2") + "s after the cut, max gap "
                                  + MaxGap(m.Arrivals, cutAt - 0.5, cutAt + 4.0).ToString("F2") + "s");
                Check(fellBackAt >= 0, "fell back to TCP after the cut");
                Check(fellBackAt - cutAt >= 0.9 && fellBackAt - cutAt <= 1.6, "within about 1 second of silence: " + (fellBackAt - cutAt).ToString("F2") + "s");
                Check(m.Peer.Lobby.SnapshotsFromTcp - tcpBefore >= 40, "snapshots arrive over TCP again: " + (m.Peer.Lobby.SnapshotsFromTcp - tcpBefore));
                Check(MaxGap(m.Arrivals, cutAt - 0.5, cutAt + 4.0) <= 1.6, "the stall is bounded by the 1s silence rule: " + MaxGap(m.Arrivals, cutAt - 0.5, cutAt + 4.0).ToString("F2") + "s");
                Check(m.Peer.Disconnects.Count == 0, "the TCP connection stayed up");
                m.Peer.Client.Dispose();
            }
        }

        // ---- 4. 처음부터 UDP 가 막혀 있다: 포기하고 TCP 를 유지한다 ----
        {
            using (var relay = new UdpRelay(proxyPort, serverPort, 9) { Cut = true })
            {
                var m = JoinUdpPeer(proxyPort, true, room++, "ub");
                double t0 = m.Now;
                RunFrames(m, t0 + 4.2, t0 + 0.5, t0 + 2.0);
                Console.WriteLine("  blocked: " + UdpSummary(m));
                Check(m.Peer.Lobby.UdpState == UdpTransportState.Failed, "gave up after the handshake timeout (state " + m.Peer.Lobby.UdpState + ")");
                Check(m.Peer.Lobby.SnapshotsFromUdp == 0 && m.Peer.Lobby.SnapshotsFromTcp >= 60, "snapshots stayed on TCP: " + m.Peer.Lobby.SnapshotsFromTcp);
                Check(MaxGap(m.Arrivals, t0, t0 + 4.2) < 0.5, "TCP snapshots never stalled: " + MaxGap(m.Arrivals, t0, t0 + 4.2).ToString("F2") + "s");
                Check(m.Predicted.SnapCount == 0, "prediction fine on TCP");
                Check(m.Peer.Disconnects.Count == 0, "no disconnects");
                m.Peer.Client.Dispose();
            }
        }

        // ---- 5. 입장/퇴장 알림(TCP)과 UDP 스냅샷이 섞인다 ----
        {
            var a = JoinUdpPeer(serverPort, true, room, "ua");
            Check(PumpUntil(() => a.Peer.Lobby.UdpState == UdpTransportState.Active, 5, a.Peer), "roster: first client on UDP");
            var b = JoinUdpPeer(serverPort, true, room, "ub2");
            bool bothActive = PumpUntil(() => b.Peer.Lobby.UdpState == UdpTransportState.Active && a.JoinSeen, 5, a.Peer, b.Peer);
            Check(bothActive, "roster: second client on UDP, first saw PlayerJoined");
            ulong bId = b.Peer.PlayerId;
            double t0 = a.Now;
            while (a.Now < t0 + 1.0)
            {
                a.Peer.Client.Tick();
                b.Peer.Client.Tick();
                Thread.Sleep(8);
            }
            bool seesB = false;
            foreach (PlayerSnapshot p in a.Peer.Latest.Players) if (p.PlayerId == bId) seesB = true;
            Check(seesB, "roster: the latest snapshot lists both players");
            b.Peer.Client.Dispose();  // 퇴장 (서버가 세션을 정리하고 PlayerLeft 를 보낸다)
            bool left = PumpUntil(() => a.LeftSeen, 3, a.Peer);
            Check(left && a.LeftId == bId, "roster: PlayerLeft delivered over TCP");
            double t1 = a.Now;
            while (a.Now < t1 + 1.0)
            {
                a.Peer.Client.Tick();
                Thread.Sleep(8);
            }
            bool stillThere = false;
            foreach (PlayerSnapshot p in a.Peer.Latest.Players) if (p.PlayerId == bId) stillThere = true;
            Check(!stillThere, "roster: the player who left is gone from the latest snapshot");
            Check(a.Ghosts == 0, "roster: no snapshot delivered after PlayerLeft contains the player who left: " + a.Ghosts);
            Check(a.Peer.Lobby.UdpState == UdpTransportState.Active, "roster: first client stayed on UDP");
            a.Peer.Client.Dispose();
        }
    }

    private static void RunE2EUdpOff(int port)
    {
        var m = JoinUdpPeer(port, true, 700 + (uint)new Random().Next(0, 200), "uo");
        double t0 = m.Now;
        RunFrames(m, t0 + 2.5, t0 + 0.3, t0 + 1.5);
        Console.WriteLine("  udp off: " + UdpSummary(m));
        Check(m.Peer.Lobby.UdpState == UdpTransportState.Off && m.Peer.Lobby.UdpTransport == null, "no UDP transport was created (the server gave no token)");
        Check(m.Peer.Lobby.SnapshotsFromUdp == 0 && m.Peer.Lobby.SnapshotsFromTcp >= 40, "snapshots over TCP: " + m.Peer.Lobby.SnapshotsFromTcp);
        Check(m.Predicted.SnapCount == 0 && m.Peer.Disconnects.Count == 0, "prediction fine, no disconnects");
        m.Peer.Client.Dispose();
    }
}
