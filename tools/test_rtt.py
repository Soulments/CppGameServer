#!/usr/bin/env python3
"""RTT 프로브 통합 테스트: 서버가 프로브를 보내고, 응답으로 RTT 를 재고, 잘못된 응답에 속지 않는지 확인한다.

사용법:
    python3 tools/test_rtt.py --server build/cppgameserver
    python3 tools/test_rtt.py --server build/Release/cppgameserver.exe   (Windows)

서버를 적응형 켬(`adaptive 1`)으로 띄운다. 확인하는 것:
  - 프로브: 응답할 수 있다고 알린 클라이언트가 방에 있는 동안 1초마다 오고, id 가 1씩 늘고, 서버 시작 기준 시각이 들어 있다
  - 프로브를 받지 못하는 경우: 알리지 않은 클라이언트(옛 클라이언트), 방에 들어가기 전, 서버가 적응형을 끈 경우
  - 응답 검증: 시각 불일치, 중복, 프로브 id 재사용, 보낸 적 없는 id, 기한을 넘긴 응답은 표본이 되지 않는다
  - 부정 사용: 응답을 가끔 늦춰도 추정치가 오르지 않는다 (모든 응답을 늦추면 오른다: 한계), 응답을 안 보내면 추정치가 없다
  - 프로토콜 위반(해석할 수 없는 응답, 클라이언트가 보낸 프로브, 응답 폭주)은 연결 종료, 값이 틀린 응답은 무시

서버가 세션이 끝날 때 남기는 `rtt probes: sent N, accepted N, ...` 줄(닉네임으로 구분)로 세션별 결과를 확인한다.
"""

import argparse
import itertools
import os
import re
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from testlib import (  # noqa: E402
    PING,
    PONG,
    RESULT_OK,
    RTT_PROBE,
    RTT_PROBE_REPLY,
    SKILL_RESULT,
    WORLD_SNAPSHOT,
    ServerProcess,
    connect,
    expect_closed,
    free_port,
    join_room,
    login,
    pack,
    parse_rtt_probe,
    parse_skill_result,
    parse_snapshot,
    rtt_probe_reply,
    run_suite,
    stream_for,
)

IDLE_TIMEOUT = 30
SERVER_PATH = None
SERVER = None  # run_suite 가 띄운 서버 (로그를 읽는 데 쓴다)
_names = itertools.count(1)
_rooms = itertools.count(700)

STATS_LINE = re.compile(
    r"\] (?P<name>\S+) rtt probes: sent (?P<sent>\d+), accepted (?P<accepted>\d+), unknown (?P<unknown>\d+), "
    r"duplicate (?P<duplicate>\d+), mismatch (?P<mismatch>\d+), late (?P<late>\d+), estimate_ms (?P<estimate>-?[\d.]+)"
)


def new_room():
    return next(_rooms)


def new_name():
    return "rtt%d" % next(_names)


class Client:
    """로그인하고(옵션으로 방에 입장하고) 패킷을 읽는 테스트 클라이언트. 프로브에 어떻게 응답할지는 on_probe 가 정한다."""

    def __init__(self, port, supports=True, room=None, name=None, on_probe=None):
        self.name = name or new_name()
        self.sock = connect(port)
        result, player = login(self.sock, self.name, supports_rtt_probe=supports)
        assert result == RESULT_OK, result
        self.player_id = player[0]
        self.joined_at = None
        if room is not None:
            result, _, _ = join_room(self.sock, room)
            assert result == RESULT_OK, result
            self.joined_at = time.monotonic()
        self.stream = stream_for(self.sock)
        self.on_probe = on_probe
        self.probes = []  # (id, server_time_us, 받은 시각)
        self.others = []  # 스냅샷, Pong, 프로브 외에 받은 패킷 종류
        self.scheduled = []  # (보낼 시각, 패킷 바이트)
        self.pongs = 0
        self.closed = False
        self.tick = 0  # 마지막으로 받은 스냅샷의 틱
        self.results = []  # 받은 SkillResult (test_adaptive.py 가 쓴다)

    def send(self, data):
        try:
            self.sock.sendall(data)
        except OSError:
            self.closed = True

    def send_at(self, delay, data):
        self.scheduled.append((time.monotonic() + delay, data))

    def step(self, wait=0.02):
        """패킷 하나를 읽어 처리하고, 보낼 때가 된 예약 패킷을 보낸다."""
        now = time.monotonic()
        due = [s for s in self.scheduled if s[0] <= now]
        self.scheduled = [s for s in self.scheduled if s[0] > now]
        for _, data in due:
            self.send(data)
        if self.closed:
            return
        try:
            packet = self.stream.read_packet(wait)
        except (ConnectionError, OSError):
            self.closed = True
            return
        if packet is None:
            return
        ptype, payload = packet
        if ptype == WORLD_SNAPSHOT:
            self.tick = parse_snapshot(payload)[0]
            return
        if ptype == PONG:
            self.pongs += 1
        elif ptype == SKILL_RESULT:
            self.results.append(parse_skill_result(payload))
        elif ptype == RTT_PROBE:
            probe_id, server_time_us = parse_rtt_probe(payload)
            self.probes.append((probe_id, server_time_us, time.monotonic()))
            if self.on_probe is not None:
                self.on_probe(self, probe_id, server_time_us)
        else:
            self.others.append(ptype)

    def echo(self, probe_id, server_time_us):
        """정상 클라이언트: 받은 프로브를 그대로 되돌린다."""
        self.send(rtt_probe_reply(probe_id, server_time_us))

    def alive(self):
        """Ping 에 Pong 이 오면 연결이 살아 있다."""
        before = self.pongs
        self.send(pack(PING, b"x" * 8))
        end = time.monotonic() + 1.5
        while time.monotonic() < end and self.pongs == before and not self.closed:
            self.step(0.05)
        return self.pongs > before and not self.closed

    def close(self):
        try:
            self.sock.close()
        except OSError:
            pass


def pump(clients, seconds):
    end = time.monotonic() + seconds
    while time.monotonic() < end:
        for c in clients:
            c.step(0.01)


def stats_of(client, timeout=3.0):
    """클라이언트를 닫고 서버가 세션 종료 때 남긴 프로브 통계 줄을 돌려준다 (정수 필드는 int, estimate 는 float)."""
    client.close()
    end = time.monotonic() + timeout
    while time.monotonic() < end:
        time.sleep(0.05)
        found = None
        for match in STATS_LINE.finditer(SERVER.output()):
            if match.group("name") == client.name:
                found = match
        if found is not None:
            result = {k: int(v) for k, v in found.groupdict().items() if k not in ("name", "estimate")}
            result["estimate"] = float(found.group("estimate"))
            return result
    return None


def has_log(text):
    return text in SERVER.output()


# --- 프로브 ---------------------------------------------------------------------------


def test_probes_arrive_every_second_and_the_estimate_becomes_ready(port):
    c = Client(port, room=new_room(), on_probe=Client.echo)
    pump([c], 3.6)
    assert not c.closed and not c.others, c.others
    assert 3 <= len(c.probes) <= 4, [p[0] for p in c.probes]
    assert [p[0] for p in c.probes] == list(range(1, len(c.probes) + 1)), "probe ids must start at 1 and grow by 1"
    assert c.probes[0][2] - c.joined_at < 0.6, "the first probe comes right after joining the room"
    for (_, t0, w0), (_, t1, w1) in zip(c.probes, c.probes[1:]):
        assert 0.85e6 <= t1 - t0 <= 1.25e6, f"server timestamps should be about 1s apart: {t1 - t0}"
        assert 0.85 <= w1 - w0 <= 1.25, f"probes should arrive about 1s apart: {w1 - w0}"
    assert 0 < c.probes[0][1] < 600e6, "the time is relative to the server start, not the machine's uptime"
    assert has_log(f"{c.name} rtt estimate ready"), "an estimate should be ready after 3 accepted samples"

    stats = stats_of(c)
    assert stats is not None, "the server logs the probe statistics when the session ends"
    assert stats["accepted"] >= 3 and stats["accepted"] >= stats["sent"] - 1, stats
    assert stats["unknown"] == stats["duplicate"] == stats["mismatch"] == stats["late"] == 0, stats
    assert 0 <= stats["estimate"] < 100, f"loopback RTT should be tiny: {stats}"


def test_no_probe_for_clients_that_did_not_opt_in(port):
    old = Client(port, supports=False, room=new_room())  # 옛 클라이언트: 프로브를 모른다
    waiting = Client(port, supports=True, room=None)  # 로그인만 하고 방에는 아직 없다
    pump([old, waiting], 2.6)
    assert not old.probes and not old.others and not old.closed
    assert not waiting.probes and not waiting.others and not waiting.closed
    assert old.alive() and waiting.alive()
    assert stats_of(old, 1.0) is None and stats_of(waiting, 1.0) is None, "no probe state is kept for them"


def test_adaptive_off_server_sends_no_probes(port):
    # 기본 옵션(adaptive 0)의 서버: 프로브를 알린 클라이언트에게도 아무것도 보내지 않아서 동작이 이전과 같다
    off_port = free_port()
    off = ServerProcess(SERVER_PATH, off_port, IDLE_TIMEOUT)
    try:
        off.wait_ready()
        c = Client(off_port, supports=True, room=new_room())
        pump([c], 2.6)
        assert not c.probes and not c.others and not c.closed
        c.send(rtt_probe_reply(1, 12345))  # 프로브를 받은 적 없는 응답도 연결을 끊지 않고 무시한다
        assert c.alive()
        c.close()
        time.sleep(0.2)
        assert "rtt probes:" not in off.output(), off.output()
    finally:
        code, output = off.stop()
        if sys.platform != "win32":
            assert code == 0, f"exit code {code}\n{output}"


# --- 응답 검증 ------------------------------------------------------------------------


def test_bad_replies_do_not_become_samples(port):
    seen = {}

    def script(c, probe_id, server_time_us):
        seen[probe_id] = server_time_us
        if probe_id == 1:
            c.send(rtt_probe_reply(1, server_time_us + 7))  # 시각이 기록과 다르다: 소비하지 않는다
            c.send(rtt_probe_reply(1, server_time_us))      # 진짜 응답: 표본
            c.send(rtt_probe_reply(1, server_time_us))      # 중복 두 번
            c.send(rtt_probe_reply(1, server_time_us))
            c.send(rtt_probe_reply(77, server_time_us))     # 보낸 적 없는 id
            c.send(pack(RTT_PROBE_REPLY, b""))              # id 0 (필드 없음)
        elif probe_id == 2:
            c.send(rtt_probe_reply(2, server_time_us))      # 표본
            c.send(rtt_probe_reply(1, seen[1]))              # 이미 응답한 id 를 다시 쓴다 (id 재사용)
        elif probe_id == 3:
            c.send_at(2.4, rtt_probe_reply(3, server_time_us))  # 기한(2초)을 넘긴 응답: 표본이 되지 않는다

    c = Client(port, room=new_room(), on_probe=script)
    pump([c], 4.9)
    assert not c.closed and not c.others, "wrong replies are value errors: ignored, the connection stays"
    assert c.alive()
    stats = stats_of(c)
    assert stats is not None
    assert stats["accepted"] == 2, stats
    assert stats["mismatch"] == 1, stats
    assert stats["duplicate"] == 3, stats
    assert stats["unknown"] == 2, stats
    assert stats["late"] == 1, stats
    assert stats["estimate"] == -1.0, f"2 samples are not enough for an estimate: {stats}"


def test_reply_before_a_probe_exists_is_ignored(port):
    # 연결 직후: 로그인하기 전, 방에 들어가기 전, 프로브가 오기 전의 응답은 모두 무시한다
    early = connect(port)
    early.sendall(rtt_probe_reply(1, 99))  # 로그인 전
    result, _ = login(early, new_name(), supports_rtt_probe=True)
    assert result == RESULT_OK
    early.sendall(rtt_probe_reply(1, 99))  # 방에 들어가기 전
    early.close()

    c = Client(port, room=new_room(), on_probe=Client.echo)
    c.send(rtt_probe_reply(1, 99))  # 첫 프로브보다 먼저 보낸 추측 응답 (id 를 맞혀도 서버 시각을 모른다)
    pump([c], 1.4)
    assert not c.closed and not c.others
    assert c.probes, "the first probe still arrives"
    stats = stats_of(c)
    assert stats is not None
    assert stats["unknown"] + stats["mismatch"] == 1, f"the guessed reply must be rejected: {stats}"
    assert stats["accepted"] >= 1, f"the real reply to probe 1 is still accepted: {stats}"


# --- 부정 사용 ------------------------------------------------------------------------


def test_delaying_some_replies_does_not_raise_the_estimate(port):
    def sporadic(c, probe_id, server_time_us):
        if probe_id % 2 == 0:
            c.send_at(0.7, rtt_probe_reply(probe_id, server_time_us))  # 짝수 번호만 700ms 늦춘다
        else:
            c.echo(probe_id, server_time_us)

    def constant(c, probe_id, server_time_us):
        c.send_at(0.3, rtt_probe_reply(probe_id, server_time_us))  # 모든 응답을 300ms 늦춘다

    a = Client(port, room=new_room(), on_probe=sporadic)
    b = Client(port, room=new_room(), on_probe=constant)
    pump([a, b], 5.6)
    assert not a.closed and not b.closed
    sa, sb = stats_of(a), stats_of(b)
    assert sa is not None and sb is not None
    assert sa["accepted"] >= 5 and sa["late"] == 0, sa
    assert 0 <= sa["estimate"] < 100, f"delaying every other reply must not raise the estimate: {sa}"
    # 한계: 모든 응답을 늦추면 서버는 그것을 실제 지연과 구별하지 못한다. 막는 것은 추정치가 아니라 상한(전체 상한, 상승 속도 제한)이다.
    assert 290 <= sb["estimate"] < 450, f"delaying every reply raises the estimate by about the delay: {sb}"


def test_a_client_that_never_replies_gets_no_estimate(port):
    c = Client(port, room=new_room(), on_probe=None)
    end = time.monotonic() + 4.6
    next_ping = time.monotonic()
    while time.monotonic() < end:
        if time.monotonic() >= next_ping:
            c.send(pack(PING, b"keepalive"))
            next_ping = time.monotonic() + 1.0
        c.step(0.02)
    assert not c.closed and not c.others
    assert len(c.probes) >= 4, "the server keeps probing, but does not pile probes up"
    stats = stats_of(c)
    assert stats is not None
    assert stats["accepted"] == 0 and stats["estimate"] == -1.0, stats


# --- 프로토콜 위반 ------------------------------------------------------------------------


def test_protocol_violations_close_the_connection(port):
    # 서버가 보내는 타입(RttProbe)을 클라이언트가 보냄
    a = Client(port, room=new_room())
    a.send(pack(RTT_PROBE, b"\x08\x01"))
    expect_closed(a.sock, 2.0)
    a.close()

    # 해석할 수 없는 응답 (방에 있는 클라이언트)
    b = Client(port, room=new_room())
    b.send(pack(RTT_PROBE_REPLY, b"\x0a\x05ab"))
    expect_closed(b.sock, 2.0)
    b.close()

    # 해석할 수 없는 응답은 상태가 없는 연결에서도 프로토콜 위반이다 (값 검사보다 먼저)
    c = Client(port, supports=False, room=None)
    c.send(pack(RTT_PROBE_REPLY, b"\x0a\x05ab"))
    expect_closed(c.sock, 2.0)
    c.close()

    # 응답 폭주: 한 틱(50ms)에 20개를 넘는 응답
    d = Client(port, room=new_room())
    d.send(b"".join(rtt_probe_reply(5000 + i, 1) for i in range(400)))
    expect_closed(d.sock, 2.0)
    d.close()
    assert has_log("RttProbeReply flood")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--server", required=True, help="서버 실행 파일 경로")
    args = parser.parse_args()
    global SERVER_PATH
    SERVER_PATH = args.server

    def keep(server):
        global SERVER
        SERVER = server

    tests = [
        test_probes_arrive_every_second_and_the_estimate_becomes_ready,
        test_no_probe_for_clients_that_did_not_opt_in,
        test_adaptive_off_server_sends_no_probes,
        test_bad_replies_do_not_become_samples,
        test_reply_before_a_probe_exists_is_ignored,
        test_delaying_some_replies_does_not_raise_the_estimate,
        test_a_client_that_never_replies_gets_no_estimate,
        test_protocol_violations_close_the_connection,
    ]
    # 서버 인자: maxRewindTicks=4, udp=1, adaptive=1
    return run_suite(args.server, IDLE_TIMEOUT, tests, "RTT probes", extra_args=(4, 1, 1), server_hook=keep)


if __name__ == "__main__":
    sys.exit(main())
