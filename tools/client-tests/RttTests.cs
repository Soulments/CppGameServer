using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using CppGameServer.Network;
using CppGameServer.Protocol;
using Google.Protobuf;

// 서버가 직접 재는 RTT (docs/protocol.md 12장)의 클라이언트 쪽:
//   - 로그인 요청에서 프로브에 응답할 수 있다고 알린다
//   - 서버의 프로브를 받으면 payload 를 그대로 되돌린다 (수신 스레드에서 바로: 메인 스레드가 Tick() 을 부르지 않아도)
//   - 프로브가 연결을 끊지 않는다 (docs/troubleshooting.md 2번: 새 패킷 타입을 서버가 보낼 수 있게 되면 수신 분기도 같이 고쳐야 한다)
public static partial class Program
{
    /// <summary>실제 TCP 소켓으로 서버 역할만 하는 도구. 서버의 구현 없이 클라이언트가 보내는 바이트를 그대로 볼 수 있다.</summary>
    private sealed class FakeServer : IDisposable
    {
        private readonly TcpListener _listener;
        private TcpClient _peer;
        private NetworkStream _stream;

        public FakeServer()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
        }

        public int Port { get { return ((IPEndPoint)_listener.LocalEndpoint).Port; } }

        public bool Accept(int timeoutMs)
        {
            var task = _listener.AcceptTcpClientAsync();
            if (!task.Wait(timeoutMs)) return false;
            _peer = task.Result;
            _peer.NoDelay = true;
            _stream = _peer.GetStream();
            return true;
        }

        public void Write(ushort type, byte[] payload)
        {
            byte[] data = PacketProtocol.Encode(type, payload);
            _stream.Write(data, 0, data.Length);
        }

        public bool TryReadPacket(int timeoutMs, out ushort type, out byte[] payload)
        {
            type = 0;
            payload = null;
            try
            {
                _stream.ReadTimeout = timeoutMs;
                var header = new byte[PacketProtocol.HeaderSize];
                ReadFully(header, header.Length);
                ushort size;
                PacketProtocol.DecodeHeader(header, out size, out type);
                payload = new byte[size];
                ReadFully(payload, size);
                return true;
            }
            catch (IOException)
            {
                return false;  // 시간 초과 또는 연결 종료
            }
        }

        private void ReadFully(byte[] buffer, int count)
        {
            int offset = 0;
            while (offset < count)
            {
                int read = _stream.Read(buffer, offset, count - offset);
                if (read <= 0) throw new IOException("closed");
                offset += read;
            }
        }

        public void Dispose()
        {
            if (_peer != null) _peer.Close();
            _listener.Stop();
        }
    }

    private static bool WaitFor(Func<bool> condition, double seconds)
    {
        var end = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < end)
        {
            if (condition()) return true;
            Thread.Sleep(5);
        }
        return condition();
    }

    private static bool Same(byte[] a, byte[] b)
    {
        if (a == null || b == null || a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
        return true;
    }

    private static void RunRttUnitTests()
    {
        Run("rtt: login tells the server the client can answer probes (and can be turned off)", () =>
        {
            foreach (bool enabled in new[] { true, false })
            {
                using (var server = new FakeServer())
                using (var client = new GameClient())
                {
                    var lobby = new LobbyClient(client) { RttProbeEnabled = enabled };
                    client.Connect("127.0.0.1", server.Port);
                    Check(server.Accept(3000), "client connected");
                    Check(WaitFor(() => client.IsConnected, 3), "client reports connected");
                    Check(lobby.Login("rtt-unit"), "login sent");
                    ushort type;
                    byte[] payload;
                    Check(server.TryReadPacket(2000, out type, out payload) && type == PacketProtocol.LoginRequest, "LoginRequest received");
                    LoginRequest request = LoginRequest.Parser.ParseFrom(payload);
                    Check(request.Nickname == "rtt-unit", "nickname kept");
                    Check(request.SupportsRttProbe == enabled, "supports_rtt_probe is " + enabled + ", got " + request.SupportsRttProbe);
                }
            }
            Check(new LobbyClient(new GameClient()).RttProbeEnabled, "enabled by default");
        });

        Run("rtt: a probe is echoed byte for byte from the receive thread, even when the main thread never ticks", () =>
        {
            using (var server = new FakeServer())
            using (var client = new GameClient())
            {
                new LobbyClient(client);
                client.Connect("127.0.0.1", server.Port);
                Check(server.Accept(3000) && WaitFor(() => client.IsConnected, 3), "connected");

                // 알려진 필드 뒤에 모르는 필드(15번 varint)를 붙여서, 되돌리는 쪽이 해석해서 다시 만드는 것이 아니라 그대로 복사하는지 본다
                byte[] known = new RttProbe { ProbeId = 7, ServerTimeUs = 123456789012UL }.ToByteArray();
                var probe = new byte[known.Length + 2];
                Buffer.BlockCopy(known, 0, probe, 0, known.Length);
                probe[known.Length] = (15 << 3) | 0;
                probe[known.Length + 1] = 42;

                server.Write(PacketProtocol.RttProbe, probe);  // client.Tick() 는 한 번도 부르지 않는다
                ushort type;
                byte[] reply;
                Check(server.TryReadPacket(1000, out type, out reply), "a reply arrives without the main thread");
                Check(type == PacketProtocol.RttProbeReply, "reply type is RttProbeReply (19), got " + type);
                Check(Same(reply, probe), "reply payload is identical to the probe payload");
                RttProbeReply parsed = RttProbeReply.Parser.ParseFrom(reply);
                Check(parsed.ProbeId == 7 && parsed.ServerTimeUs == 123456789012UL, "the echoed fields can be parsed as RttProbeReply");
                Check(WaitFor(() => client.RttProbesAnswered == 1, 1), "answered count: " + client.RttProbesAnswered);

                for (uint id = 8; id <= 10; id++)
                {
                    server.Write(PacketProtocol.RttProbe, new RttProbe { ProbeId = id, ServerTimeUs = id * 1000UL }.ToByteArray());
                }
                for (uint id = 8; id <= 10; id++)
                {
                    Check(server.TryReadPacket(1000, out type, out reply) && type == PacketProtocol.RttProbeReply
                          && RttProbeReply.Parser.ParseFrom(reply).ProbeId == id, "reply to probe " + id + " in order");
                }
                Check(WaitFor(() => client.RttProbesAnswered == 4, 1), "answered 4: " + client.RttProbesAnswered);
            }
        });

        Run("rtt: a probe does not disconnect the lobby client, a malformed one does, other unknown types still do", () =>
        {
            foreach (int kind in new[] { 0, 1, 2 })
            {
                var client = new GameClient();
                var lobby = new LobbyClient(client);
                var reasons = new List<string>();
                client.Disconnected += reasons.Add;
                byte[] payload;
                ushort type = PacketProtocol.RttProbe;
                if (kind == 0) payload = new RttProbe { ProbeId = 1, ServerTimeUs = 5 }.ToByteArray();
                else if (kind == 1) payload = new byte[] { 0x0a, 0x05, 0x61 };  // 길이 5 라고 해 놓고 1바이트뿐
                else { payload = new byte[0]; type = 99; }                       // 모르는 타입
                lobby.OnPacket(type, payload);
                client.Tick();
                bool disconnected = reasons.Count > 0;
                Check(disconnected == (kind != 0),
                      (kind == 0 ? "valid probe" : kind == 1 ? "malformed probe" : "unknown type 99") + ": disconnected=" + disconnected);
            }
        });
    }

    /// <summary>실제 서버(적응형 켬)에 새 클라이언트와 프로브를 모르는 옛 클라이언트를 같은 방에 붙여서, 프로브에 응답하고 연결이 끊기지 않는지 본다.</summary>
    private static void RunE2ERtt(int port)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Func<double> now = () => clock.Elapsed.TotalSeconds;

        var fresh = new Peer(port);
        var old = new Peer(port);
        old.Lobby.RttProbeEnabled = false;  // 프로브를 모르는 옛 클라이언트와 같은 로그인 요청
        Check(PumpUntil(() => fresh.Connected && old.Connected, 5, fresh, old), "both connected");

        string suffix = (DateTime.UtcNow.Ticks % 1000000).ToString();
        fresh.Lobby.Login("rf" + suffix);
        old.Lobby.Login("ro" + suffix);
        Check(PumpUntil(() => fresh.LoginResult.HasValue && old.LoginResult.HasValue, 3, fresh, old)
              && fresh.LoginResult == ResultCode.ResultOk && old.LoginResult == ResultCode.ResultOk, "both logged in");

        uint room = 300 + (uint)new Random().Next(0, 200);
        fresh.Lobby.JoinRoom(room);
        old.Lobby.JoinRoom(room);
        Check(PumpUntil(() => fresh.Room != null && old.Room != null, 3, fresh, old), "both joined room " + room);

        // 프로브는 방에 있는 동안 1초마다 온다. 4번 응답할 때까지 기다린다 (연결이 끊기지 않는지는 그 사이 계속 확인한다).
        double start = now();
        bool answered = PumpUntil(() => fresh.Client.RttProbesAnswered >= 4, 7, fresh, old);
        Console.WriteLine("  e2e metrics: " + fresh.Client.RttProbesAnswered + " probes answered in " + (now() - start).ToString("F1")
                          + "s, snapshots " + fresh.SnapshotCount + " / " + old.SnapshotCount);
        Check(answered, "the new client answered at least 4 probes: " + fresh.Client.RttProbesAnswered);
        Check(fresh.Disconnects.Count == 0, "the new client was not disconnected by probes: " + string.Join(",", fresh.Disconnects));
        Check(old.Client.RttProbesAnswered == 0, "the old client never received a probe: " + old.Client.RttProbesAnswered);
        Check(old.Disconnects.Count == 0, "the old client was not disconnected: " + string.Join(",", old.Disconnects));
        Check(fresh.SnapshotCount > 40 && old.SnapshotCount > 40, "both keep receiving snapshots");
        Check(fresh.Latest != null && old.Latest != null && fresh.Latest.Players.Count == 2 && old.Latest.Players.Count == 2, "both see 2 players");
        fresh.Client.Dispose();
        old.Client.Dispose();
    }
}
