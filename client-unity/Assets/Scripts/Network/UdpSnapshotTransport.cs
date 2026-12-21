using System;
using CppGameServer.Protocol;
using Google.Protobuf;

namespace CppGameServer.Network
{
    public enum UdpTransportState
    {
        Off,          // 쓰지 않는다 (시작 전, 또는 서버가 UDP 토큰을 주지 않음)
        Handshaking,  // UdpHello 를 반복해서 보내며 UdpHelloAck 를 기다린다. 스냅샷은 TCP
        Waiting,      // UdpReady 를 보냈고 첫 UDP 스냅샷을 기다린다
        Active,       // UDP 스냅샷이 온다
        FellBack,     // UDP 스냅샷이 끊겨서 TCP 복귀를 요청했다. 이 연결에서는 다시 UDP 로 가지 않는다
        Failed,       // 시간 안에 UdpHelloAck 를 받지 못해 포기했다. 스냅샷은 계속 TCP
    }

    /// <summary>
    /// 스냅샷을 UDP 로 받는 연결 절차와 TCP 복귀 규칙 (docs/protocol.md 11장). Unity API 와 스레드에 의존하지 않는 순수 C# 이고,
    /// 시각은 호출하는 쪽이 넘긴다 (단조 증가하는 초 단위). 소켓과 TCP 전송은 주입받아서 테스트에서 바꿀 수 있다.
    ///
    /// 절차
    ///  1. Start: UdpHello(토큰)를 보내고 응답이 올 때까지 HelloIntervalSeconds 마다 반복한다. HandshakeTimeoutSeconds 안에
    ///     UdpHelloAck 가 오지 않으면 포기하고(Failed) 스냅샷은 계속 TCP 로 받는다. UDP 가 막힌 네트워크에서도 게임은 된다.
    ///  2. UdpHelloAck 를 받으면 TCP 로 UdpReady 를 보낸다. 그 틱부터 서버는 스냅샷을 UDP 로 보낸다.
    ///  3. 전환 뒤 SilenceSeconds(1초) 동안 UDP 스냅샷이 오지 않으면 TCP 로 UdpFallbackRequest 를 보내 돌아간다.
    ///     방 밖에서는 서버가 스냅샷을 보내지 않으므로, 방에 있는 동안(inRoom)만 센다 (방에 들어간 시각, UdpReady 를 보낸 시각,
    ///     마지막 UDP 스냅샷을 받은 시각 중 가장 늦은 때부터).
    ///  4. UdpReady 를 보낸 뒤(Waiting, Active) KeepAliveSeconds 마다 UdpHello 를 다시 보낸다. 방에 들어가기 전에도 보내서 매핑이 만료되지 않게 한다. 클라이언트가 보내는 것이 없으면 공유기(NAT)가 UDP 매핑을
    ///     지울 수 있고, 주소가 바뀐 경우 서버가 새 주소를 알게 된다 (서버는 같은 토큰의 Hello 로 주소를 갱신한다).
    ///
    /// UDP 는 믿을 수 없는 전송이라서 형식이 틀리거나 모르는 종류의 데이터그램은 연결을 끊지 않고 버린다 (TCP 의 프로토콜 위반 정책과 다르다).
    /// </summary>
    public sealed class UdpSnapshotTransport : IDisposable
    {
        public const double HelloIntervalSeconds = 0.2;
        public const double HandshakeTimeoutSeconds = 3.0;
        public const double SilenceSeconds = 1.0;
        public const double KeepAliveSeconds = 2.0;

        /// <summary>UDP 로 받은 WorldSnapshot 의 payload. 메인 스레드(Tick 을 부르는 스레드)에서 발생한다.</summary>
        public event Action<byte[]> SnapshotReceived;

        private readonly IUdpSocket _socket;
        private readonly ulong _token;
        private readonly Func<ushort, byte[], bool> _sendTcp;
        private readonly byte[] _helloDatagram;

        private double _startedAt;
        private double _nextHelloAt;
        private double _readyAt;
        private double _joinedAt = -1;
        private double _lastSnapshotAt = -1;
        private double _nextKeepAliveAt;

        public UdpTransportState State { get; private set; }

        /// <summary>Failed 나 FellBack 이 된 이유 (화면 표시와 로그용).</summary>
        public string Reason { get; private set; }

        /// <summary>Start 부터 UdpHelloAck 를 받을 때까지 걸린 시간(초). 받기 전에는 -1.</summary>
        public double HandshakeSeconds { get; private set; }

        // 지표 (테스트와 화면 표시용)
        public int HellosSent { get; private set; }
        public int DatagramsReceived { get; private set; }
        public int InvalidDatagrams { get; private set; }
        public int SnapshotsReceived { get; private set; }

        /// <param name="socket">서버 UDP 포트에 연결된 소켓. 이 객체가 Dispose 할 때 함께 닫는다.</param>
        /// <param name="token">LoginResponse.udp_token</param>
        /// <param name="sendTcp">TCP 로 패킷을 보낸다 (GameClient.Send). 성공 여부를 돌려준다.</param>
        public UdpSnapshotTransport(IUdpSocket socket, ulong token, Func<ushort, byte[], bool> sendTcp)
        {
            if (socket == null) throw new ArgumentNullException("socket");
            if (sendTcp == null) throw new ArgumentNullException("sendTcp");
            _socket = socket;
            _token = token;
            _sendTcp = sendTcp;
            _helloDatagram = PacketProtocol.Encode(PacketProtocol.UdpHello, new UdpHello { Token = token }.ToByteArray());
            State = UdpTransportState.Off;
            HandshakeSeconds = -1;
        }

        public void Start(double now)
        {
            if (State != UdpTransportState.Off) return;
            State = UdpTransportState.Handshaking;
            _startedAt = now;
            SendHello(now);
        }

        /// <summary>메인 스레드에서 매 프레임 부른다. 받은 데이터그램을 처리하고 반복 전송과 TCP 복귀 규칙을 적용한다.</summary>
        public void Tick(double now, bool inRoom)
        {
            if (State == UdpTransportState.Off || State == UdpTransportState.Failed) return;

            byte[] datagram;
            while (_socket.TryReceive(out datagram))
            {
                OnDatagram(datagram, now);
            }

            switch (State)
            {
                case UdpTransportState.Handshaking:
                    if (now - _startedAt >= HandshakeTimeoutSeconds)
                    {
                        Fail("no UdpHelloAck within " + HandshakeTimeoutSeconds.ToString("F0") + "s (udp blocked or server udp off)");
                    }
                    else if (now >= _nextHelloAt)
                    {
                        SendHello(now);
                    }
                    break;

                case UdpTransportState.Waiting:
                case UdpTransportState.Active:
                    CheckSilence(now, inRoom);
                    if (now >= _nextKeepAliveAt)
                    {
                        SendHello(now);
                        _nextKeepAliveAt = now + KeepAliveSeconds;
                    }
                    break;
            }
        }

        public void Dispose()
        {
            _socket.Dispose();
        }

        private void OnDatagram(byte[] datagram, double now)
        {
            DatagramsReceived++;
            ushort type;
            byte[] payload;
            if (!PacketProtocol.TryDecodeDatagram(datagram, datagram.Length, out type, out payload))
            {
                InvalidDatagrams++;
                return;
            }

            switch (type)
            {
                case PacketProtocol.UdpHelloAck:
                    if (State == UdpTransportState.Handshaking && TokenOf(payload) == _token) OnAck(now);
                    break;

                case PacketProtocol.WorldSnapshot:
                    // 전환 전(Handshaking)과 포기한 뒤에는 서버가 UDP 로 보낼 이유가 없다. 복귀한 뒤에 늦게 도착한 것은 받는다
                    // (같은 틱이나 옛 틱은 LobbyClient 가 버린다).
                    if (State == UdpTransportState.Waiting || State == UdpTransportState.Active || State == UdpTransportState.FellBack)
                    {
                        SnapshotsReceived++;
                        _lastSnapshotAt = now;
                        if (State == UdpTransportState.Waiting)
                        {
                            State = UdpTransportState.Active;
                            _nextKeepAliveAt = now + KeepAliveSeconds;
                        }
                        var handler = SnapshotReceived;
                        if (handler != null) handler(payload);
                    }
                    break;

                default:
                    InvalidDatagrams++;  // 서버가 UDP 로 보내지 않는 종류
                    break;
            }
        }

        private void OnAck(double now)
        {
            // TCP 전송이 실패하면(연결이 끊김) 상태를 바꾸지 않는다. 서버가 Hello 를 계속 받으면 다음 Ack 에서 다시 시도한다.
            if (!_sendTcp(PacketProtocol.UdpReady, new byte[0])) return;
            State = UdpTransportState.Waiting;
            _readyAt = now;
            _nextKeepAliveAt = now + KeepAliveSeconds;
            HandshakeSeconds = now - _startedAt;
        }

        private void CheckSilence(double now, bool inRoom)
        {
            if (!inRoom)
            {
                _joinedAt = -1;  // 방 밖에서는 서버가 스냅샷을 보내지 않는다
                return;
            }
            if (_joinedAt < 0) _joinedAt = now;

            double reference = Math.Max(Math.Max(_readyAt, _joinedAt), _lastSnapshotAt);
            if (now - reference < SilenceSeconds) return;

            if (_sendTcp(PacketProtocol.UdpFallbackRequest, new byte[0]))
            {
                State = UdpTransportState.FellBack;
                Reason = "no udp snapshot for " + SilenceSeconds.ToString("F1") + "s";
            }
        }

        private void SendHello(double now)
        {
            if (_socket.Send(_helloDatagram)) HellosSent++;
            _nextHelloAt = now + HelloIntervalSeconds;
        }

        private void Fail(string reason)
        {
            State = UdpTransportState.Failed;
            Reason = reason;
            _socket.Dispose();  // 쓰지 않을 소켓과 수신 스레드를 정리한다
        }

        private static ulong TokenOf(byte[] payload)
        {
            try
            {
                return UdpHelloAck.Parser.ParseFrom(payload).Token;
            }
            catch (InvalidProtocolBufferException)
            {
                return 0;
            }
        }
    }
}
