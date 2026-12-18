#!/usr/bin/env python3
"""적응형 지연 보상 상한 통합 테스트: 서버가 잰 RTT 로 플레이어마다 상한을 정하는지, 속여도 전체 상한과 상승 속도 제한을 넘지 못하는지 확인한다.

사용법:
    python3 tools/test_adaptive.py --server build/cppgameserver
    python3 tools/test_adaptive.py --server build/Release/cppgameserver.exe   (Windows)

상한을 **서버 밖에서** 읽는다: 대상이 사거리 밖일 때 view_tick=1 (아주 오래된 틱)로 스킬을 보내면 서버가 그 틱을 상한까지만 되감으므로
`SkillResult.tick - SkillResult.used_view_tick` 이 그 플레이어에게 지금 적용되는 상한이다 (스킬은 거부되고 쿨타임을 쓰지 않아서 반복할 수 있다).
서버 로그의 `rewind cap A -> B ticks (tick T, ...)` 줄(상한이 바뀐 틱)과 세션 종료 때의 `rewind cap final ..., peak ...` 줄도 함께 본다.

확인하는 것 (서버 전체 상한 6틱, 기본 상한 4틱, 상승은 60틱(3초)에 1틱):
  - 연결 직후에는 기본 상한이고, 정직한 낮은 RTT 는 상한을 낮춘다. 같은 방의 프로브를 받지 않는 플레이어는 기본 상한 그대로다 (플레이어마다 다르다)
  - 모든 응답을 늦춰 RTT 를 부풀려도 전체 상한(6, 다른 서버에서는 4)을 넘지 못하고, 1틱씩 3초 이상 간격으로만 오른다
  - 응답을 끊으면 10초 뒤 기본 상한으로 돌아간다 (오래된 추정치를 믿지 않는다)
  - 응답을 가끔 늦추는 것은 상한을 올리지 못한다
  - 응답이 없는 클라이언트, 시각을 위조한 응답, 모르는 id 로 보낸 응답, 기한을 넘긴 응답은 모두 기본 상한이다
  - 적응형을 끈 서버(옵션 없음 포함)는 이전처럼 모두에게 maxRewindTicks 를 그대로 쓴다. 전체 상한 0 이면 적응형이어도 보상이 꺼져 있다
"""

import argparse
import os
import re
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import test_rtt as R  # noqa: E402
from testlib import (  # noqa: E402
    PING,
    SKILL_OUT_OF_RANGE,
    ServerProcess,
    free_port,
    pack,
    rtt_probe_reply,
    run_suite,
    skill_request,
)

MELEE = 1
HARD_CAP = 6  # 이 파일의 주 서버의 전체 상한 (maxRewindTicks)
DEFAULT_CAP = 4  # 추정치가 없을 때의 기본 상한 (이전의 고정 상한)
GROWTH_INTERVAL_TICKS = 60
SERVER_PATH = None
SERVER = None  # run_suite 가 띄운 주 서버

CHANGE = re.compile(
    r"\] (?P<name>\S+) rewind cap (?P<before>\d+) -> (?P<after>\d+) ticks \(tick (?P<tick>\d+), (?P<why>[^)]*)\)"
)
FINAL = re.compile(
    r"\] (?P<name>\S+) rewind cap final (?P<final>\d+), peak (?P<peak>\d+), raised (?P<raised>\d+), "
    r"lowered (?P<lowered>\d+), hard cap (?P<hard>\d+)"
)


# --- 도구 --------------------------------------------------------------------------------


def echo(client, probe_id, server_time_us):
    client.echo(probe_id, server_time_us)


def delayed(seconds):
    """모든 응답을 seconds 만큼 늦추는 on_probe. client.muted 가 켜지면 더 이상 응답하지 않는다."""

    def handler(client, probe_id, server_time_us):
        if getattr(client, "muted", False):
            return
        client.send_at(seconds, rtt_probe_reply(probe_id, server_time_us))

    return handler


def pump_alive(clients, seconds):
    """clients 를 seconds 동안 돌린다. 응답하지 않는 클라이언트도 유휴 종료되지 않게 1초마다 Ping 을 보낸다."""
    end = time.monotonic() + seconds
    next_ping = 0.0
    while time.monotonic() < end:
        if time.monotonic() >= next_ping:
            for c in clients:
                c.send(pack(PING, b"keepalive"))
            next_ping = time.monotonic() + 1.0
        for c in clients:
            c.step(0.005)


def observe_cap(all_clients, caster, target, timeout=3.0):
    """caster 에게 지금 적용되는 상한(틱). 사거리 밖 대상에게 아주 오래된 view_tick 으로 스킬을 보내 서버가 자른 값을 읽는다."""
    caster.cast_seq = getattr(caster, "cast_seq", 0) + 1
    count = len(caster.results)
    caster.send(skill_request(caster.cast_seq, MELEE, target.player_id, view_tick=1))
    end = time.monotonic() + timeout
    while len(caster.results) == count and time.monotonic() < end:
        for c in all_clients:
            c.step(0.005)
    assert len(caster.results) > count, "no SkillResult"
    result = caster.results[count]
    assert result["result"] == SKILL_OUT_OF_RANGE, result  # 대상이 멀리 있어서 거부된다 (쿨타임을 쓰지 않는다)
    assert result["used_view_tick"] != 0, result
    return result["tick"] - result["used_view_tick"]


def changes_of(server, client):
    return [
        {"before": int(m["before"]), "after": int(m["after"]), "tick": int(m["tick"]), "why": m["why"]}
        for m in CHANGE.finditer(server.output())
        if m["name"] == client.name
    ]


def final_of(server, client, timeout=3.0):
    """클라이언트를 닫고 서버가 세션 종료 때 남기는 상한 요약 줄을 돌려준다."""
    client.close()
    end = time.monotonic() + timeout
    while time.monotonic() < end:
        time.sleep(0.05)
        found = [m for m in FINAL.finditer(server.output()) if m["name"] == client.name]
        if found:
            m = found[-1]
            return {k: int(v) for k, v in m.groupdict().items() if k != "name"}
    return None


def pair(port, on_probe, supports=True):
    """프로브를 받는 플레이어 a 와 같은 방의 구경꾼 b (프로브를 받지 않음, 대상으로만 쓴다)."""
    room = R.new_room()
    a = R.Client(port, supports=supports, room=room, on_probe=on_probe)
    b = R.Client(port, supports=False, room=room)
    return a, b


def started_server(extra_args):
    server = ServerProcess(SERVER_PATH, free_port(), R.IDLE_TIMEOUT, extra_args)
    server.wait_ready()
    return server


def stop(server):
    server.stop()


# --- 정직한 클라이언트 -------------------------------------------------------------------


def test_default_cap_at_first_then_a_low_rtt_lowers_it_per_player(port):
    a, b = pair(port, echo)
    both = [a, b]
    pump_alive(both, 0.5)
    assert observe_cap(both, a, b) == DEFAULT_CAP, "right after joining, before any estimate, the default cap applies"
    pump_alive(both, 1.0)
    assert observe_cap(both, a, b) == DEFAULT_CAP, "2 samples are not enough"

    end = time.monotonic() + 8.0
    while time.monotonic() < end and not changes_of(SERVER, a):
        pump_alive(both, 0.1)
    changed = changes_of(SERVER, a)
    assert changed, "a low rtt should lower the cap once the estimate is ready"
    assert (changed[0]["before"], changed[0]["after"]) == (DEFAULT_CAP, 3), changed
    assert "rtt estimate" in changed[0]["why"], changed

    # 같은 방의 프로브를 받지 않는 플레이어는 그대로다: 상한은 플레이어마다 다르다
    pump_alive(both, 0.5)
    assert observe_cap(both, a, b) == 3
    assert observe_cap(both, b, a) == DEFAULT_CAP
    assert changes_of(SERVER, b) == [], "a player that does not answer probes never gets a computed cap"

    summary = final_of(SERVER, a)
    assert summary == {"final": 3, "peak": DEFAULT_CAP, "raised": 0, "lowered": 1, "hard": HARD_CAP}, summary
    b.close()


# --- 부정 사용 -------------------------------------------------------------------------------


def test_inflating_every_reply_is_bounded_by_the_hard_cap_and_the_growth_rate(port):
    """모든 응답을 400ms 늦추면 서버는 실제 RTT 400ms 와 구별하지 못한다 (한계). 막는 것은 전체 상한과 상승 속도다."""
    server4 = started_server((4, 1, 1))  # 전체 상한이 기본 상한과 같은 서버: 부풀려도 오르지 않는다
    try:
        a6, b6 = pair(port, delayed(0.4))
        a4, b4 = pair(server4.port, delayed(0.4))
        everyone = [a6, b6, a4, b4]
        seen6 = []
        start = time.monotonic()
        while time.monotonic() - start < 8.0:
            pump_alive(everyone, 0.5)
            seen6.append(observe_cap(everyone, a6, b6))
        seen4 = observe_cap(everyone, a4, b4)

        assert max(seen6) == HARD_CAP, f"the cap should reach the hard cap but not pass it: {seen6}"
        assert seen6 == sorted(seen6), f"the cap only grows while the estimate stays high: {seen6}"
        assert seen6[0] == DEFAULT_CAP
        assert seen4 == 4, "with hard cap 4 inflating cannot raise the cap"

        raised = changes_of(SERVER, a6)
        assert [(c["before"], c["after"]) for c in raised] == [(4, 5), (5, 6)], raised
        assert raised[1]["tick"] - raised[0]["tick"] >= GROWTH_INTERVAL_TICKS, raised  # 1틱씩, 3초 이상 간격
        assert changes_of(server4, a4) == [], "a hard cap equal to the default leaves nothing to raise"

        # 응답을 끊으면 오래된 추정치를 10초 뒤부터 믿지 않고 기본 상한으로 돌아간다
        a6.muted = True
        end = time.monotonic() + 14.0
        while time.monotonic() < end and len(changes_of(SERVER, a6)) < 3:
            pump_alive(everyone, 0.25)
        after_mute = changes_of(SERVER, a6)
        assert len(after_mute) == 3, after_mute
        assert (after_mute[2]["before"], after_mute[2]["after"]) == (6, DEFAULT_CAP), after_mute
        assert "no usable rtt estimate" in after_mute[2]["why"], after_mute
        assert observe_cap(everyone, a6, b6) == DEFAULT_CAP

        s6, s4 = final_of(SERVER, a6), final_of(server4, a4)
        assert s6["peak"] == HARD_CAP and s6["raised"] == 2 and s6["lowered"] == 1, s6
        assert s4["peak"] == 4 and s4["raised"] == 0 and s4["lowered"] == 0, s4
        for c in (b6, b4):
            c.close()
    finally:
        stop(server4)


def test_delaying_only_some_replies_does_not_raise_the_cap(port):
    def sporadic(client, probe_id, server_time_us):
        if probe_id % 2 == 0:
            client.send_at(0.7, rtt_probe_reply(probe_id, server_time_us))  # 짝수 번호만 700ms 늦춘다
        else:
            client.echo(probe_id, server_time_us)

    a, b = pair(port, sporadic)
    c, d = pair(port, delayed(0.4))  # 비교: 모든 응답을 늦추면 오른다
    everyone = [a, b, c, d]
    pump_alive(everyone, 7.2)
    assert observe_cap(everyone, a, b) == 3, "min filter ignores the delayed half"
    assert observe_cap(everyone, c, d) >= DEFAULT_CAP + 1, "delaying every reply does raise the cap (the limit of this design)"
    sa, sc = final_of(SERVER, a), final_of(SERVER, c)
    assert sa["raised"] == 0 and sa["peak"] == DEFAULT_CAP and sa["final"] == 3, sa
    assert sc["raised"] >= 1 and sc["peak"] <= HARD_CAP, sc
    b.close()
    d.close()


def test_no_usable_reply_keeps_the_default_cap(port):
    """응답이 없거나, 시각을 위조했거나, 모르는 id 로 답하거나, 기한(2초)을 넘겨 답하는 클라이언트는 표본이 없어서 기본 상한이다."""

    def forged_time(client, probe_id, server_time_us):
        client.send(rtt_probe_reply(probe_id, server_time_us + 1))

    def unknown_id(client, probe_id, server_time_us):
        client.send(rtt_probe_reply(probe_id + 1000, server_time_us))

    n, bn = pair(port, None)
    f, bf = pair(port, forged_time)
    u, bu = pair(port, unknown_id)
    late, bl = pair(port, delayed(2.5))
    everyone = [n, bn, f, bf, u, bu, late, bl]
    pump_alive(everyone, 6.5)
    for caster, target in ((n, bn), (f, bf), (u, bu), (late, bl)):
        assert observe_cap(everyone, caster, target) == DEFAULT_CAP, caster.name
        assert changes_of(SERVER, caster) == [], (caster.name, changes_of(SERVER, caster))
    for caster in (n, f, u, late):
        summary = final_of(SERVER, caster)
        assert summary["raised"] == 0 and summary["lowered"] == 0 and summary["final"] == DEFAULT_CAP, summary
    for c in (bn, bf, bu, bl):
        c.close()


def test_a_client_that_did_not_opt_in_keeps_the_default_cap_on_an_adaptive_server(port):
    a, b = pair(port, None, supports=False)
    everyone = [a, b]
    pump_alive(everyone, 5.0)
    assert observe_cap(everyone, a, b) == DEFAULT_CAP
    assert changes_of(SERVER, a) == []
    assert not a.probes, "no probes without the opt-in"
    a.close()
    b.close()


# --- 적응형을 끈 서버 ----------------------------------------------------------------------


def test_adaptive_off_servers_use_max_rewind_ticks_for_everyone(port):
    """옵션 없이 띄운 서버(이전과 같은 동작)와, 적응형 0 으로 전체 상한을 바꾼 서버: 응답하는 클라이언트도 모두 그 값 그대로다."""
    cases = [((), DEFAULT_CAP), ((4, 1, 0), 4), ((6, 1, 0), 6), ((2, 1, 0), 2), ((0, 1, 0), 0)]
    for args, expected in cases:
        server = started_server(args)
        try:
            a, b = pair(server.port, echo)
            both = [a, b]
            pump_alive(both, 0.4)
            assert observe_cap(both, a, b) == expected, (args, expected)
            pump_alive(both, 1.8)  # 프로브가 없으니 시간이 지나도 그대로다
            assert observe_cap(both, a, b) == expected, (args, expected)
            assert observe_cap(both, b, a) == expected, (args, expected)
            assert not a.probes
            assert "rewind cap" not in server.output(), args
            a.close()
            b.close()
        finally:
            stop(server)


def test_hard_cap_zero_keeps_compensation_off_even_when_adaptive(port):
    server = started_server((0, 1, 1))
    try:
        a, b = pair(server.port, echo)
        both = [a, b]
        pump_alive(both, 4.5)
        assert len(a.probes) >= 3, "the probes still run, only the cap stays at 0"
        assert observe_cap(both, a, b) == 0
        assert changes_of(server, a) == []
        summary = final_of(server, a)
        assert summary["final"] == 0 and summary["peak"] == 0 and summary["hard"] == 0, summary
        b.close()
    finally:
        stop(server)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--server", required=True, help="서버 실행 파일 경로")
    args = parser.parse_args()
    global SERVER_PATH
    SERVER_PATH = args.server

    def keep(server):
        global SERVER
        SERVER = server
        R.SERVER = server

    tests = [
        test_default_cap_at_first_then_a_low_rtt_lowers_it_per_player,
        test_inflating_every_reply_is_bounded_by_the_hard_cap_and_the_growth_rate,
        test_delaying_only_some_replies_does_not_raise_the_cap,
        test_no_usable_reply_keeps_the_default_cap,
        test_a_client_that_did_not_opt_in_keeps_the_default_cap_on_an_adaptive_server,
        test_adaptive_off_servers_use_max_rewind_ticks_for_everyone,
        test_hard_cap_zero_keeps_compensation_off_even_when_adaptive,
    ]
    # 서버 인자: maxRewindTicks=6 (전체 상한), udp=1, adaptive=1
    return run_suite(args.server, R.IDLE_TIMEOUT, tests, "adaptive rewind cap", extra_args=(HARD_CAP, 1, 1), server_hook=keep)


if __name__ == "__main__":
    sys.exit(main())
