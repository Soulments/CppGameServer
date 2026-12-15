#!/usr/bin/env python3
"""UDP 스냅샷 서버 통합 테스트: 토큰 연결, TCP 폴백, 잘못된 데이터그램 무응답, 전환 시 틱 연속성, 이벤트는 TCP 유지.

사용법:
    python3 tools/test_udp.py --server build/cppgameserver
    python3 tools/test_udp.py --server build/Release/cppgameserver.exe   (Windows)

서버를 두 번 띄운다: UDP 를 켠 서버(기본)와 끈 서버(시작 옵션 udp=0). 프로토콜 라이브러리 없이 와이어 형식을 직접 다룬다.
loopback 에서는 UDP 데이터그램이 사라지지 않으므로 "유실 없음"을 전제로 틱이 정확히 이어지는지 확인한다 (손실·역전은 클라이언트 테스트와 측정이 다룬다).
"""

import argparse
import itertools
import os
import random
import select
import socket
import struct
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from testlib import (  # noqa: E402
    LOGIN_REQUEST,
    MAX_DATAGRAM,
    MOVE_INPUT,
    PING,
    PLAYER_JOINED,
    PLAYER_LEFT,
    PONG,
    RESULT_DUPLICATE_NICKNAME,
    RESULT_OK,
    SKILL_EVENT,
    SKILL_OK,
    SKILL_RESULT,
    UDP_HELLO,
    UDP_HELLO_ACK,
    UDP_READY,
    WORLD_SNAPSHOT,
    connect,
    decode_message,
    expect_closed,
    field_bytes,
    field_varint,
    get_varint,
    join_room,
    login_request,
    login_with_token,
    pack,
    parse_login_response,
    parse_login_udp_token,
    parse_player_joined,
    parse_player_left,
    parse_skill_event,
    parse_skill_result,
    parse_snapshot,
    recv_packet,
    run_suite,
    skill_request,
    stream_for,
    udp_expect_silence,
    udp_fallback_request,
    udp_handshake,
    udp_hello,
    udp_ready,
    udp_recv,
    udp_socket,
)

IDLE_TIMEOUT = 10
RANGED = 2  # proto/skills.csv: 사거리 12, 피해 25

_names = itertools.count(1)
_rooms = itertools.count(500)  # 테스트마다 다른 방 번호를 쓴다


def nick():
    return f"u{next(_names)}"


def new_room():
    return next(_rooms)


class Client:
    """TCP 세션 하나와 UDP 소켓 하나. 받은 스냅샷을 도착한 전송(tcp/udp)과 함께 기록한다."""

    def __init__(self, port):
        self.port = port
        self.tcp = connect(port)
        self.stream = stream_for(self.tcp)
        self.nick = nick()
        result, player, token = login_with_token(self.tcp, self.nick)
        assert result == RESULT_OK, result
        self.id = player[0]
        self.token = token
        self.udp = udp_socket()
        self.snaps = []       # (channel, tick, players)
        self.other = []       # 스냅샷이 아닌 TCP 패킷 (type, payload)
        self.udp_other = []   # 스냅샷이 아닌 UDP 데이터그램
        self.closed = False

    def join(self, room):
        result, _, players = join_room(self.tcp, room)
        assert result == RESULT_OK, result
        return players

    def hello(self, timeout=1.0):
        """UdpHello 를 보내고 서버가 토큰을 돌려주면 True."""
        return udp_handshake(self.udp, self.port, self.token, timeout) == self.token

    def ready(self):
        self.tcp.sendall(udp_ready())

    def fallback(self):
        self.tcp.sendall(udp_fallback_request())

    def clear(self):
        self.snaps = []
        self.other = []
        self.udp_other = []

    def pump(self, seconds):
        """seconds 동안 TCP 와 UDP 에서 오는 것을 모두 읽어 기록한다."""
        end = time.time() + seconds
        while True:
            remaining = end - time.time()
            if remaining <= 0:
                break
            socks = [self.tcp] + ([self.udp] if self.udp else [])
            try:
                readable, _, _ = select.select(socks, [], [], min(remaining, 0.05))
            except (OSError, ValueError):
                break
            if self.tcp in readable:
                self._drain_tcp()
            if self.udp is not None and self.udp in readable:
                self._drain_udp()

    def _drain_tcp(self):
        try:
            packet = self.stream.read_packet(1.0)
            while packet is not None:
                ptype, payload = packet
                if ptype == WORLD_SNAPSHOT:
                    tick, players = parse_snapshot(payload)
                    self.snaps.append(("tcp", tick, players))
                else:
                    self.other.append((ptype, payload))
                packet = self.stream.read_packet(0)
        except ConnectionError:
            self.closed = True

    def _drain_udp(self):
        while True:
            packet = udp_recv(self.udp, 0.001)
            if packet is None:
                return
            ptype, payload, _ = packet
            if ptype == WORLD_SNAPSHOT:
                tick, players = parse_snapshot(payload)
                self.snaps.append(("udp", tick, players))
            else:
                self.udp_other.append((ptype, payload))

    def ticks(self, channel):
        return [tick for ch, tick, _ in self.snaps if ch == channel]

    def close(self):
        for sock in (self.tcp, self.udp):
            if sock is not None:
                try:
                    sock.close()
                except OSError:
                    pass
        self.udp = None


def assert_contiguous(ticks, what):
    """틱이 중복도 빠짐도 없이 이어지는가 (도착 순서와 무관하게 집합으로 본다)."""
    assert ticks, f"{what}: no snapshots"
    ordered = sorted(ticks)
    assert len(set(ordered)) == len(ordered), f"{what}: duplicate ticks {ordered}"
    assert ordered == list(range(ordered[0], ordered[0] + len(ordered))), f"{what}: gap in ticks {ordered}"


def assert_tick_order(ticks, what):
    assert all(b == a + 1 for a, b in zip(ticks, ticks[1:])), f"{what}: ticks not consecutive in arrival order: {ticks}"


# --- 토큰과 연결 -----------------------------------------------------------------------


def test_login_gives_unique_udp_tokens(port):
    a, b = Client(port), Client(port)
    s = connect(port)
    try:
        assert a.token != 0 and b.token != 0, "tokens must be nonzero"
        assert a.token != b.token, "tokens must differ per session"
        assert a.token < 2**64 and b.token < 2**64

        # 실패한 로그인에는 토큰을 주지 않는다: 이미 쓰는 닉네임, 이미 로그인한 세션의 두 번째 로그인
        s.sendall(login_request(a.nick))
        result, _ = parse_login_response(recv_packet(s)[1])
        assert result == RESULT_DUPLICATE_NICKNAME
        s.sendall(login_request(nick()))
        payload = recv_packet(s)[1]
        assert parse_login_response(payload)[0] == RESULT_OK and parse_login_udp_token(payload) not in (0, a.token, b.token)
        s.sendall(login_request(nick()))
        payload = recv_packet(s)[1]
        assert parse_login_response(payload)[0] != RESULT_OK and parse_login_udp_token(payload) == 0
    finally:
        s.close()
        a.close()
        b.close()


def test_udp_port_is_the_tcp_port(port):
    # 서버가 TCP 와 같은 번호의 UDP 포트를 열었으므로 같은 번호를 다시 바인딩할 수 없다.
    # 서버가 열어 둔 주소(모든 인터페이스)와 같은 주소로 바인딩해야 한다: Windows 는 더 구체적인 주소(127.0.0.1)의 바인딩은
    # 허용하므로 그렇게 확인하면 열려 있는데도 비어 있다고 나온다 (CI 의 Windows 에서 확인).
    probe = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    try:
        try:
            probe.bind(("0.0.0.0", port))
        except OSError:
            return
        raise AssertionError("udp port %d is free: the server did not open it" % port)
    finally:
        probe.close()


def test_hello_gets_ack_with_the_token(port):
    c = Client(port)
    try:
        for _ in range(3):  # 클라이언트는 응답이 올 때까지 반복해서 보낸다: 매번 응답한다
            assert c.hello(), "no UdpHelloAck for a valid token"
        # 응답 데이터그램의 정확한 모양: [payloadSize][type=17][token]
        c.udp.sendto(udp_hello(c.token), ("127.0.0.1", port))
        ptype, payload, addr = udp_recv(c.udp, 1.0)
        assert ptype == UDP_HELLO_ACK and addr[1] == port
        assert get_varint(decode_message(payload), 1) == c.token
        # Hello 만으로는 전환되지 않는다 (아직 방에도 없다): 다른 패킷이 오지 않는다
        udp_expect_silence(c.udp, 0.3)
    finally:
        c.close()


def test_hello_at_the_size_limit_is_accepted(port):
    """경계: 정확히 1200바이트인 유효한 Hello 는 응답하고 1201바이트는 응답하지 않는다."""
    c = Client(port)
    try:
        for total, expect_ack in ((MAX_DATAGRAM, True), (MAX_DATAGRAM + 1, False)):
            base = field_varint(1, c.token)
            # 모르는 필드(15번, 길이 지정)로 크기를 채운다: protobuf 로는 유효하고 토큰도 맞다
            pad = total - 4 - len(base)
            data_len = pad - 1 - (2 if pad - 3 > 127 else 1)
            payload = base + field_bytes(15, b"x" * data_len)
            datagram = pack(UDP_HELLO, payload)
            assert len(datagram) == total, (len(datagram), total)
            c.udp.sendto(datagram, ("127.0.0.1", port))
            packet = udp_recv(c.udp, 0.6)
            if expect_ack:
                assert packet is not None and packet[0] == UDP_HELLO_ACK, f"{total} bytes must be accepted"
            else:
                assert packet is None, f"{total} bytes must be dropped silently"
    finally:
        c.close()


def test_bad_datagrams_get_no_response(port):
    victim = Client(port)
    attacker = udp_socket()  # 응답이 오면 이 소켓에 보인다
    try:
        t = victim.token
        good = field_varint(1, t)
        junk = random.Random(5)
        bad = {
            "empty datagram": b"",
            "1 byte": b"\x10",
            "3 bytes (truncated header)": b"\x00\x00\x10",
            "header only: no token": pack(UDP_HELLO),
            "token 0": udp_hello(0),
            "unknown token": udp_hello(t ^ 0x5555555555555555),
            "payloadSize larger than the datagram": struct.pack("<HH", len(good) + 5, UDP_HELLO) + good,
            "payloadSize smaller than the datagram": struct.pack("<HH", len(good) - 1, UDP_HELLO) + good,
            "trailing byte": udp_hello(t) + b"\x00",
            "truncated": udp_hello(t)[:-1],
            "garbage protobuf": pack(UDP_HELLO, b"\xff" * 9),
            "truncated varint": pack(UDP_HELLO, b"\x08"),
            "valid hello but type Ping": pack(PING, good),
            "valid hello but type MoveInput": pack(MOVE_INPUT, good),
            "valid hello but type WorldSnapshot": pack(WORLD_SNAPSHOT, good),
            "valid hello but type UdpHelloAck": pack(UDP_HELLO_ACK, good),
            "valid hello but type UdpReady": pack(UDP_READY, good),
            "valid hello but type LoginRequest": pack(LOGIN_REQUEST, good),
            "type 0": pack(0, good),
            "type 65535": pack(65535, good),
            "random 100 bytes": bytes(junk.randrange(256) for _ in range(100)),
            "random 2000 bytes": bytes(junk.randrange(256) for _ in range(2000)),
            "65000 bytes": struct.pack("<HH", 64996, UDP_HELLO) + b"\x08" * 64996,
        }
        for name, datagram in bad.items():
            attacker.sendto(datagram, ("127.0.0.1", port))
            time.sleep(0.005)
        udp_expect_silence(attacker, 0.6)

        # 서버는 멀쩡하다: TCP 세션이 유지되고 정상 Hello 는 응답받는다
        assert udp_handshake(attacker, port, t) == t, "server must still answer a valid hello"
        victim.tcp.sendall(pack(PING, b"alive"))
        ptype, payload = stream_for(victim.tcp).read_packet(2.0)
        assert ptype == PONG and payload == b"alive"
    finally:
        attacker.close()
        victim.close()


def test_token_dies_with_the_session(port):
    c = Client(port)
    try:
        assert c.hello()
        c.tcp.close()
        time.sleep(0.4)
        c.udp.sendto(udp_hello(c.token), ("127.0.0.1", port))
        udp_expect_silence(c.udp, 0.5)
    finally:
        c.close()


def test_udp_only_packet_types_over_tcp_close_the_connection(port):
    for ptype in (UDP_HELLO, UDP_HELLO_ACK):
        c = Client(port)
        try:
            c.tcp.sendall(pack(ptype, field_varint(1, c.token)))
            expect_closed(c.tcp, 3.0)
        finally:
            c.close()
    # 해석할 수 없는 UdpReady / UdpFallbackRequest 는 프로토콜 위반
    for ptype in (UDP_READY, 15):
        c = Client(port)
        try:
            c.tcp.sendall(pack(ptype, b"\xff\xff"))
            expect_closed(c.tcp, 3.0)
        finally:
            c.close()
    # 정상(빈) 요청은 연결을 유지한다
    c = Client(port)
    try:
        c.tcp.sendall(udp_ready() + udp_fallback_request() + pack(PING, b"ok"))
        ptype, payload = stream_for(c.tcp).read_packet(2.0)
        assert ptype == PONG and payload == b"ok"
    finally:
        c.close()


# --- 전환과 폴백 -----------------------------------------------------------------------


def test_snapshots_stay_on_tcp_until_ready(port):
    a = Client(port)
    try:
        a.join(new_room())
        assert a.hello()
        a.pump(0.7)
        assert len(a.ticks("tcp")) >= 8, "snapshots must keep coming over tcp after hello"
        assert not a.ticks("udp"), "hello alone must not move snapshots to udp"
        assert_contiguous(a.ticks("tcp"), "tcp before ready")
    finally:
        a.close()


def test_switch_to_udp_keeps_ticks_continuous(port):
    room = new_room()
    a, b = Client(port), Client(port)
    try:
        a.join(room)
        b.join(room)
        assert a.hello()
        a.pump(0.4)
        a.ready()
        a.pump(1.2)

        tcp, udp = a.ticks("tcp"), a.ticks("udp")
        assert tcp and udp, f"expected snapshots on both channels (tcp {len(tcp)}, udp {len(udp)})"
        assert len(udp) >= 15, f"only {len(udp)} udp snapshots in 1.2s"
        assert max(tcp) < min(udp), "after the switch no snapshot may arrive on tcp again"
        assert_contiguous(tcp + udp, "tcp + udp across the switch")  # 전환 순간에 틱이 빠지거나 두 번 오지 않는다
        assert_tick_order(udp, "udp arrival order on loopback")
        for ch, tick, players in a.snaps:
            assert [p["id"] for p in players] == [a.id, b.id], f"{ch} snapshot players {players}"
            assert all(p["hp"] == 100 for p in players)

        # 같은 방의 다른 세션은 전환과 무관하다: 계속 TCP 만, 틱도 연속
        b.pump(0.1)
        assert not b.ticks("udp") and b.ticks("tcp")
        assert_contiguous(b.ticks("tcp"), "b over tcp")
        b.snaps = []
        b.pump(0.5)
        assert b.udp is not None
        udp_expect_silence(b.udp, 0.1)
    finally:
        a.close()
        b.close()


def test_ready_before_joining_a_room(port):
    a = Client(port)
    try:
        assert a.hello()
        a.ready()
        time.sleep(0.2)
        a.join(new_room())
        a.pump(0.8)
        assert not a.ticks("tcp"), "the first snapshot of the room must already come over udp"
        assert len(a.ticks("udp")) >= 10
        assert_contiguous(a.ticks("udp"), "udp from the start")
    finally:
        a.close()


def test_ready_without_hello_is_ignored(port):
    a = Client(port)
    try:
        a.join(new_room())
        a.ready()  # 서버가 이 세션의 UDP 주소를 모른다
        a.pump(0.8)
        assert len(a.ticks("tcp")) >= 10 and not a.ticks("udp")
        assert_contiguous(a.ticks("tcp"), "tcp after an ignored ready")
        a.clear()
        # 늦게라도 Hello 를 받으면 그다음 Ready 로 전환된다
        assert a.hello()
        a.ready()
        a.pump(0.8)
        assert a.ticks("udp") and max(a.ticks("tcp") or [0]) < min(a.ticks("udp"))
    finally:
        a.close()


def other_ip_socket():
    """같은 컴퓨터의 다른 IP(127.0.0.2)에서 보내는 소켓. 출발지 IP 가 TCP 상대와 다른 Hello 를 흉내 낸다. 쓸 수 없으면 None."""
    s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    try:
        s.bind(("127.0.0.2", 0))
    except OSError:
        s.close()
        return None
    return s


def test_hello_from_another_ip_is_ignored(port):
    # 토큰은 UDP Hello 로 평문 전송된다. 로그인한 클라이언트가 출발지를 남의 주소로 위조한 Hello 와 UdpReady 만으로 스냅샷 스트림을
    # 피해자에게 돌리지 못하도록, 출발지 IP 가 TCP 상대 IP 와 다른 Hello 는 응답도 기억도 하지 않는다 (포트는 달라도 된다).
    spoof = other_ip_socket()
    if spoof is None:
        print("SKIP  test_hello_from_another_ip_is_ignored: cannot bind 127.0.0.2 on this machine")
        return
    a = Client(port)
    try:
        a.join(new_room())
        # 1) 처음부터 다른 IP 에서 온 Hello: 응답 없음. UdpReady 를 보내도 주소를 모르므로 TCP 유지
        assert udp_handshake_from(spoof, port, a.token) is None, "got an ack for a hello from another ip"
        a.ready()
        a.pump(0.8)
        assert len(a.ticks("tcp")) >= 10 and not a.ticks("udp"), "snapshots must stay on tcp"
        assert not (udp_recv(spoof, 0.1)), "nothing may reach the other ip"

        # 2) 정상 Hello 로 UDP 로 전환한 뒤에, 다른 IP 의 Hello 가 와도 스트림은 그대로
        a.clear()
        assert a.hello()
        a.ready()
        a.pump(0.6)
        assert len(a.ticks("udp")) >= 8
        for _ in range(5):
            spoof.sendto(udp_hello(a.token), ("127.0.0.1", port))
            a.pump(0.1)
        a.clear()
        a.pump(0.6)
        assert len(a.ticks("udp")) >= 8 and not a.ticks("tcp"), "the stream must stay on the real address"
        assert udp_recv(spoof, 0.2) is None, "nothing may reach the other ip"
    finally:
        spoof.close()
        a.close()


def udp_handshake_from(sock, port, token, timeout=0.4):
    """sock 에서 UdpHello 를 보내고 UdpHelloAck 가 오면 토큰을, 없으면 None 을 돌려준다."""
    sock.sendto(udp_hello(token), ("127.0.0.1", port))
    packet = udp_recv(sock, timeout)
    return None if packet is None else get_varint(decode_message(packet[1]), 1)


def test_fallback_to_tcp_and_back(port):
    a = Client(port)
    try:
        a.join(new_room())
        a.pump(0.4)  # 처음에는 TCP
        assert a.hello()
        a.ready()
        a.pump(0.6)
        a.fallback()
        a.pump(0.8)
        a.ready()
        a.pump(0.8)

        udp = a.ticks("udp")
        tcp = a.ticks("tcp")
        assert udp and tcp
        # tcp -> udp -> tcp -> udp: 전체가 중복도 빠짐도 없이 이어지고, 두 번째 TCP 구간은 UDP 구간 사이에 있다
        assert_contiguous(tcp + udp, "tcp/udp across fallback and re-ready")
        by_tick = {t: ch for ch, t, _ in a.snaps}
        channels = [by_tick[t] for t in sorted(by_tick)]
        runs = [ch for i, ch in enumerate(channels) if i == 0 or ch != channels[i - 1]]
        assert runs == ["tcp", "udp", "tcp", "udp"], f"channel runs {runs}"
    finally:
        a.close()


def test_hello_from_a_new_address_moves_the_stream(port):
    a = Client(port)
    second = udp_socket()
    try:
        a.join(new_room())
        assert a.hello()
        assert udp_handshake(second, port, a.token) == a.token  # NAT 주소가 바뀐 클라이언트의 Hello
        a.ready()
        a.pump(0.8)
        assert not a.ticks("udp"), "the old socket must not receive snapshots after the address changed"
        got = []
        deadline = time.time() + 0.4
        while time.time() < deadline:
            packet = udp_recv(second, 0.05)
            if packet:
                got.append(packet)
        assert len(got) >= 5 and all(p[0] == WORLD_SNAPSHOT for p in got), f"new address got {len(got)} datagrams"

        # 이미 UDP 로 가는 중에 원래 주소에서 Hello 를 다시 보내면 스트림이 거기로 돌아간다
        assert a.hello()
        a.clear()
        a.pump(0.6)
        assert len(a.ticks("udp")) >= 8
        while udp_recv(second, 0.05):
            pass
        udp_expect_silence(second, 0.2)
    finally:
        second.close()
        a.close()


def test_closed_udp_socket_does_not_disturb_the_server(port):
    room = new_room()
    a, b = Client(port), Client(port)
    try:
        a.join(room)
        b.join(room)
        assert a.hello()
        a.ready()
        a.pump(0.3)
        a.udp.close()  # 이후 서버가 보내는 데이터그램은 닫힌 포트로 간다 (Windows 는 ICMP 오류가 수신 오류로 보인다)
        a.udp = None
        b.snaps = []
        b.pump(1.0)
        assert_contiguous(b.ticks("tcp"), "b keeps receiving while a's udp port is closed")
        a.tcp.sendall(pack(PING, b"x"))
        a.pump(0.3)
        assert any(t == PONG for t, _ in a.other), "a's tcp connection is still served"
        a.clear()
        a.fallback()  # 클라이언트가 UDP 가 안 된다고 판단하면 TCP 로 복귀한다
        a.pump(0.6)
        assert len(a.ticks("tcp")) >= 8
    finally:
        a.close()
        b.close()


# --- TCP 로 가는 것들은 그대로 ---------------------------------------------------------------


def test_events_and_roster_changes_stay_on_tcp(port):
    room = new_room()
    a, b = Client(port), Client(port)
    c = None
    try:
        a.join(room)
        b.join(room)
        assert a.hello()
        a.ready()
        a.pump(0.3)
        a.clear()

        # 새 플레이어: PlayerJoined 는 TCP, 이후 스냅샷은 UDP 로 3명
        c = Client(port)
        c.join(room)
        a.pump(0.5)
        joined = [parse_player_joined(p) for t, p in a.other if t == PLAYER_JOINED]
        assert joined and joined[0][0] == c.id
        assert not a.udp_other, "no non-snapshot datagram may come over udp"
        assert a.snaps and all(ch == "udp" for ch, _, _ in a.snaps)
        assert any(len(players) == 3 for _, _, players in a.snaps), "udp snapshots must show the new player"

        # 스킬: 결과는 요청자에게, 이벤트는 방 전원에게 TCP 로. HP 는 UDP 스냅샷에 반영된다
        a.clear()
        b.tcp.sendall(skill_request(1, RANGED, a.id))
        b_stream = stream_for(b.tcp)
        result = None
        for _ in range(300):  # b 는 TCP 스냅샷이 쌓여 있다 (b 는 UDP 를 쓰지 않는다)
            packet = b_stream.read_packet(1.0)
            if packet is None:
                break
            if packet[0] == SKILL_RESULT:
                result = parse_skill_result(packet[1])
                break
        assert result and result["result"] == SKILL_OK, result
        a.pump(0.5)
        events = [parse_skill_event(p) for t, p in a.other if t == SKILL_EVENT]
        assert events and events[0]["hits"][0]["target"] == a.id and events[0]["hits"][0]["hp_after"] == 75
        assert any(p["id"] == a.id and p["hp"] == 75 for _, _, ps in a.snaps for p in ps), "udp snapshots must show hp 75"
        assert all(ch == "udp" for ch, _, _ in a.snaps)

        # 퇴장: PlayerLeft 는 TCP
        a.clear()
        c.close()
        c = None
        a.pump(0.6)
        left = [parse_player_left(p) for t, p in a.other if t == PLAYER_LEFT]
        assert left, "PlayerLeft must come over tcp"
        assert any(len(players) == 2 for _, _, players in a.snaps[-3:]), "udp snapshots drop the player who left"
    finally:
        a.close()
        b.close()
        if c:
            c.close()


def test_rooms_are_isolated_over_udp(port):
    a1, a2, d = Client(port), Client(port), Client(port)
    try:
        room_a, room_d = new_room(), new_room()
        a1.join(room_a)
        a2.join(room_a)
        d.join(room_d)
        for c in (a1, a2, d):
            assert c.hello()
            c.ready()
        for c in (a1, a2, d):
            c.pump(0.0)
        a1.clear()
        a2.clear()
        d.clear()
        deadline = time.time() + 0.8
        while time.time() < deadline:
            for c in (a1, a2, d):
                c.pump(0.05)
        assert {p["id"] for _, _, ps in a1.snaps for p in ps} == {a1.id, a2.id}
        assert {p["id"] for _, _, ps in a2.snaps for p in ps} == {a1.id, a2.id}
        assert {p["id"] for _, _, ps in d.snaps for p in ps} == {d.id}
        assert a1.ticks("udp") and a2.ticks("udp") and d.ticks("udp")
        for c in (a1, a2, d):
            assert not c.ticks("tcp")
    finally:
        for c in (a1, a2, d):
            c.close()


# --- UDP 를 끈 서버 --------------------------------------------------------------------


def test_udp_disabled_server_stays_on_tcp(port):
    probe = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    try:
        probe.bind(("127.0.0.1", port))  # 서버가 UDP 포트를 열지 않았으니 우리가 열 수 있다
    finally:
        probe.close()

    a = Client(port)
    try:
        assert a.token == 0, "no udp token when the server runs without udp"
        a.join(new_room())
        a.udp.sendto(udp_hello(random.getrandbits(63) | 1), ("127.0.0.1", port))
        udp_expect_silence(a.udp, 0.4)
        a.ready()  # 무시되고 TCP 유지
        a.pump(0.8)
        assert len(a.ticks("tcp")) >= 10 and not a.ticks("udp")
        assert_contiguous(a.ticks("tcp"), "tcp on a udp-disabled server")
        assert not a.closed
    finally:
        a.close()


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--server", required=True)
    args = parser.parse_args()

    udp_on = [
        test_login_gives_unique_udp_tokens,
        test_udp_port_is_the_tcp_port,
        test_hello_gets_ack_with_the_token,
        test_hello_at_the_size_limit_is_accepted,
        test_bad_datagrams_get_no_response,
        test_token_dies_with_the_session,
        test_udp_only_packet_types_over_tcp_close_the_connection,
        test_snapshots_stay_on_tcp_until_ready,
        test_switch_to_udp_keeps_ticks_continuous,
        test_ready_before_joining_a_room,
        test_ready_without_hello_is_ignored,
        test_fallback_to_tcp_and_back,
        test_hello_from_a_new_address_moves_the_stream,
        test_hello_from_another_ip_is_ignored,
        test_closed_udp_socket_does_not_disturb_the_server,
        test_events_and_roster_changes_stay_on_tcp,
        test_rooms_are_isolated_over_udp,
    ]
    # 서버 인자: maxRewindTicks=4, udp=1 / udp=0
    code = run_suite(args.server, IDLE_TIMEOUT, udp_on, "UDP snapshots", extra_args=(4, 1))
    code_off = run_suite(args.server, IDLE_TIMEOUT, [test_udp_disabled_server_stays_on_tcp], "UDP disabled", extra_args=(4, 0))
    return 0 if code == 0 and code_off == 0 else 1


if __name__ == "__main__":
    sys.exit(main())
