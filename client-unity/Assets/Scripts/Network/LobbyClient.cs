using System;
using System.Collections.Generic;
using CppGameServer.Protocol;
using Google.Protobuf;

namespace CppGameServer.Network
{
    /// <summary>
    /// 로그인과 방 입장 프로토콜(proto/game.proto)을 다루는 클라이언트. GameClient 위에서 동작한다.
    /// 이벤트는 GameClient.Tick() 을 부르는 스레드(Unity 메인 스레드)에서 발생한다.
    ///
    /// 서버가 보낸 payload 를 해석하지 못하면(프로토콜 위반) 연결을 끊는다. 서버도 같은 정책이다.
    ///
    /// UDP 스냅샷 (UdpEnabled 를 켜면, docs/protocol.md 11장): 로그인 응답에 udp_token 이 있으면 UdpSnapshotTransport 로 UDP 를 연결하고,
    /// WorldSnapshot 이 TCP 와 UDP 두 곳에서 올 수 있다. SnapshotReceived 를 받는 쪽은 아래를 전제로 하면 된다.
    ///  - 틱이 앞선 것만 전달한다: 이미 전달한 틱 이하(옛 것, 중복)는 버린다. TCP 에서 늦게 도착한 스냅샷이 UDP 로 받은 최신 것을 덮어쓰지 않는다.
    ///  - 틱이 건너뛸 수 있다 (UDP 유실). 연속으로 온다고 가정하면 안 된다.
    ///  - PlayerLeft 를 받은 플레이어는 이후 늦게 도착한 스냅샷에 들어 있어도 지운다 (TCP 의 PlayerLeft 가 UDP 스냅샷보다 먼저 올 수 있다).
    ///  - PlayerJoined, SkillEvent 등 TCP 패킷과 스냅샷 사이의 순서는 보장되지 않는다. 스냅샷에 아직 알림을 받지 못한 플레이어가 있을 수 있다.
    /// </summary>
    public sealed class LobbyClient : IDisposable
    {
        private const uint RestartTickGap = 100;  // 틱 번호가 이보다 크게 줄면 서버가 다시 시작한 것으로 본다 (SnapshotInterpolator 와 같은 값)
        private const int MaxDeparted = 256;

        private readonly GameClient _client;
        private UdpSnapshotTransport _udp;
        private bool _inRoom;
        private bool _hasSnapshot;
        private uint _lastSnapshotTick;
        private readonly HashSet<ulong> _departed = new HashSet<ulong>();
        private readonly Queue<ulong> _departedOrder = new Queue<ulong>();

        /// <summary>로그인 응답. 성공이면 result 가 ResultOk 이고 player 가 채워진다.</summary>
        public event Action<ResultCode, PlayerInfo> LoginCompleted;

        /// <summary>방 입장 응답. 성공이면 입장한 본인을 포함한 방 전체 인원이 들어 있다.</summary>
        public event Action<JoinRoomResponse> RoomJoinCompleted;

        /// <summary>같은 방에 다른 플레이어가 들어왔다.</summary>
        public event Action<PlayerInfo> OtherPlayerJoined;

        /// <summary>같은 방의 다른 플레이어가 나갔다 (player_id).</summary>
        public event Action<ulong> OtherPlayerLeft;

        /// <summary>방에 있는 동안 서버 틱(20Hz)마다 오는 월드 스냅샷. 보간과 예측 보정은 이 이벤트를 받아서 처리한다.</summary>
        public event Action<WorldSnapshot> SnapshotReceived;

        /// <summary>내가 보낸 스킬 요청에 대한 서버의 응답 (SkillController.OnResult 에 연결한다).</summary>
        public event Action<SkillResult> SkillResultReceived;

        /// <summary>같은 방에서 성공한 시전 (내 시전도 포함). 표시는 SkillEventTimeline 으로 보간 시간축에 맞춘다.</summary>
        public event Action<SkillEvent> SkillEventReceived;

        /// <summary>
        /// 켜면(연결하기 전에 정한다) 서버가 UDP 토큰을 줄 때 스냅샷을 UDP 로 받는다. 기본은 꺼짐(TCP 만).
        /// UDP 가 막혔거나 서버가 UDP 를 끄고 있으면 자동으로 TCP 를 유지한다.
        /// </summary>
        public bool UdpEnabled { get; set; }

        /// <summary>
        /// 켜면(로그인하기 전에 정한다, 기본 켜짐) 로그인 요청에서 서버의 RTT 프로브(docs/protocol.md 12장)에 응답할 수 있다고 알린다.
        /// 서버가 적응형 지연 보상을 켠 경우에만 프로브가 오고, 응답은 GameClient 가 수신 스레드에서 되돌린다.
        /// 끄면 서버는 이 클라이언트를 재지 않고 기본 상한을 쓴다.
        /// </summary>
        public bool RttProbeEnabled { get; set; } = true;

        /// <summary>UDP 소켓을 만드는 함수 (호스트, 포트). 테스트에서 가짜 소켓으로 바꾼다.</summary>
        internal Func<string, int, IUdpSocket> UdpSocketFactory = (host, port) => new UdpSocketClient(host, port);

        public UdpTransportState UdpState { get { return _udp == null ? UdpTransportState.Off : _udp.State; } }
        public UdpSnapshotTransport UdpTransport { get { return _udp; } }
        public string UdpReason { get { return _udp == null ? null : _udp.Reason; } }

        // 지표 (테스트와 화면 표시용)
        public int SnapshotsFromTcp { get; private set; }
        public int SnapshotsFromUdp { get; private set; }

        /// <summary>틱이 앞서지 않아서(옛 것이거나 중복) 전달하지 않고 버린 스냅샷 수.</summary>
        public int StaleSnapshotsDropped { get; private set; }

        /// <summary>UDP 로 왔지만 해석할 수 없어서 버린 스냅샷 수 (TCP 와 달리 연결을 끊지 않는다).</summary>
        public int InvalidUdpSnapshots { get; private set; }

        public LobbyClient(GameClient client)
        {
            if (client == null) throw new ArgumentNullException("client");
            _client = client;
            _client.PacketReceived += OnPacket;
            _client.Ticked += OnClientTick;
            _client.Closed += OnClientClosed;
        }

        public void Dispose()
        {
            _client.PacketReceived -= OnPacket;
            _client.Ticked -= OnClientTick;
            _client.Closed -= OnClientClosed;
            DisposeUdp();
        }

        public bool Login(string nickname)
        {
            var request = new LoginRequest { Nickname = nickname ?? string.Empty, SupportsRttProbe = RttProbeEnabled };
            return _client.Send(PacketProtocol.LoginRequest, request.ToByteArray());
        }

        public bool JoinRoom(uint roomId)
        {
            var request = new JoinRoomRequest { RoomId = roomId };
            return _client.Send(PacketProtocol.JoinRoomRequest, request.ToByteArray());
        }

        /// <summary>
        /// 이동 입력을 보낸다. seq 는 1부터 늘려 가는 번호이고, 서버는 이전 값보다 작거나 같은 번호를 버린다.
        /// 방향은 서버가 크기를 1 이하로 제한한다. 위치가 아니라 입력을 보내는 것이 서버 권위 구조의 핵심이다.
        /// </summary>
        public bool SendMoveInput(uint seq, float dirX, float dirZ)
        {
            var input = new MoveInput { Seq = seq, DirX = dirX, DirZ = dirZ };
            return _client.Send(PacketProtocol.MoveInput, input.ToByteArray());
        }

        /// <summary>
        /// 스킬 요청을 보낸다. requestSeq 는 요청마다 새 번호(1부터)여야 하고, viewTick 은 내가 대상을 보던 서버 틱이다
        /// (0 이면 지연 보상 없이 서버의 현재 위치로 판정한다). 서버가 viewTick 을 상한(4틱)으로 자르므로 값을 부풀려도 이득이 없다.
        /// </summary>
        public bool SendSkillRequest(uint requestSeq, uint skillId, ulong targetId, uint viewTick)
        {
            var request = new SkillRequest { RequestSeq = requestSeq, SkillId = skillId, TargetId = targetId, ViewTick = viewTick };
            return _client.Send(PacketProtocol.SkillRequest, request.ToByteArray());
        }

        private void OnClientTick()
        {
            if (_udp != null) _udp.Tick(_client.Now, _inRoom);
        }

        private void OnClientClosed()
        {
            DisposeUdp();
        }

        private void DisposeUdp()
        {
            UdpSnapshotTransport udp = _udp;
            if (udp != null) udp.Dispose();  // 소켓과 수신 스레드를 닫는다 (어느 스레드에서 불려도 안전)
        }

        private void StartUdp(ulong token)
        {
            if (!UdpEnabled || token == 0 || _udp != null) return;  // 서버가 UDP 를 쓰지 않거나(토큰 0) 쓰지 않기로 했다: TCP 만
            try
            {
                _udp = new UdpSnapshotTransport(UdpSocketFactory(_client.Host, _client.Port), token, _client.Send);
            }
            catch (Exception)
            {
                return;  // 소켓을 만들 수 없다 (주소를 찾지 못함 등): 스냅샷은 TCP 로 계속 온다
            }
            _udp.SnapshotReceived += OnUdpSnapshot;
            _udp.Start(_client.Now);
        }

        internal void OnUdpSnapshot(byte[] payload)
        {
            WorldSnapshot snapshot;
            try
            {
                snapshot = WorldSnapshot.Parser.ParseFrom(payload);
            }
            catch (InvalidProtocolBufferException)
            {
                InvalidUdpSnapshots++;  // 믿을 수 없는 전송이라 연결을 끊지 않고 이 데이터그램만 버린다
                return;
            }
            Deliver(snapshot, true);
        }

        private void Deliver(WorldSnapshot snapshot, bool fromUdp)
        {
            if (_hasSnapshot && snapshot.Tick <= _lastSnapshotTick && _lastSnapshotTick - snapshot.Tick <= RestartTickGap)
            {
                StaleSnapshotsDropped++;  // 옛 틱이거나 TCP/UDP 양쪽에서 온 중복
                return;
            }
            _hasSnapshot = true;
            _lastSnapshotTick = snapshot.Tick;

            if (_departed.Count > 0)
            {
                for (int i = snapshot.Players.Count - 1; i >= 0; i--)
                {
                    if (_departed.Contains(snapshot.Players[i].PlayerId)) snapshot.Players.RemoveAt(i);
                }
            }

            if (fromUdp) SnapshotsFromUdp++; else SnapshotsFromTcp++;
            var handler = SnapshotReceived;
            if (handler != null) handler(snapshot);
        }

        private void MarkDeparted(ulong playerId)
        {
            if (!_departed.Add(playerId)) return;
            _departedOrder.Enqueue(playerId);
            if (_departedOrder.Count > MaxDeparted) _departed.Remove(_departedOrder.Dequeue());
        }

        internal void OnPacket(ushort type, byte[] payload)
        {
            try
            {
                switch (type)
                {
                    case PacketProtocol.LoginResponse:
                    {
                        var response = LoginResponse.Parser.ParseFrom(payload);
                        if (response.Result == ResultCode.ResultOk) StartUdp(response.UdpToken);
                        var handler = LoginCompleted;
                        if (handler != null) handler(response.Result, response.Player);
                        break;
                    }
                    case PacketProtocol.JoinRoomResponse:
                    {
                        var response = JoinRoomResponse.Parser.ParseFrom(payload);
                        if (response.Result == ResultCode.ResultOk) _inRoom = true;
                        var handler = RoomJoinCompleted;
                        if (handler != null) handler(response);
                        break;
                    }
                    case PacketProtocol.PlayerJoined:
                    {
                        var message = PlayerJoined.Parser.ParseFrom(payload);
                        var handler = OtherPlayerJoined;
                        if (handler != null) handler(message.Player);
                        break;
                    }
                    case PacketProtocol.PlayerLeft:
                    {
                        var message = PlayerLeft.Parser.ParseFrom(payload);
                        MarkDeparted(message.PlayerId);
                        var handler = OtherPlayerLeft;
                        if (handler != null) handler(message.PlayerId);
                        break;
                    }
                    case PacketProtocol.WorldSnapshot:
                    {
                        Deliver(WorldSnapshot.Parser.ParseFrom(payload), false);
                        break;
                    }
                    case PacketProtocol.SkillResult:
                    {
                        var result = SkillResult.Parser.ParseFrom(payload);
                        var handler = SkillResultReceived;
                        if (handler != null) handler(result);
                        break;
                    }
                    case PacketProtocol.SkillEvent:
                    {
                        var skillEvent = SkillEvent.Parser.ParseFrom(payload);
                        var handler = SkillEventReceived;
                        if (handler != null) handler(skillEvent);
                        break;
                    }
                    case PacketProtocol.Pong:
                        break;  // GameClient 가 RTT 를 처리한다
                    case PacketProtocol.RttProbe:
                        RttProbe.Parser.ParseFrom(payload);  // 해석할 수 없는 프로브는 프로토콜 위반 (아래 catch). 응답은 GameClient 가 이미 되돌렸다
                        break;
                    default:
                        _client.Disconnect();  // 서버가 보낼 수 없는 타입: 프로토콜 위반
                        break;
                }
            }
            catch (InvalidProtocolBufferException)
            {
                _client.Disconnect();
            }
        }
    }
}
