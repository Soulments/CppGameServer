#!/usr/bin/env python3
"""M4 지연 보상 통합 테스트: 같은 상황에서 보상이 없으면 거부되고 보상이 있으면 승인되는지, 위조한 틱이 잘리는지 확인한다.

사용법:
    python3 tools/test_m4_lag.py --server build/cppgameserver
    python3 tools/test_m4_lag.py --server build/Release/cppgameserver.exe   (Windows)

상황: 대상(B)이 시전자(A) 곁에서 +x 로 달려 멀어진다 (틱당 0.25 유닛). A 는 B 가 사거리 안에 있던 마지막 스냅샷의 틱 N 을
view_tick 으로 달아, 약 2~3틱 늦게 요청을 보낸다. 서버가 요청을 처리하는 틱 M 에는 B 가 이미 사거리 밖이다.
  - view_tick = 0 (보상 없음): 현재 위치로 판정해서 거부된다.
  - view_tick = N (보상):      틱 N 의 B 위치로 판정해서 승인된다.

판정은 A 가 받은 스냅샷 기록(틱별 위치)과 SkillResult.tick / used_view_tick 으로 직접 계산한 값과 비교한다.
서버 스케줄링 때문에 조건(틱 간격)이 맞지 않은 시도는 버리고 다시 한다.
"""

import argparse
import math
import os
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import test_m4  # noqa: E402
from test_m4 import BURST, MELEE, RANGED, SKILLS, Player, close_to, new_room  # noqa: E402
from testlib import (  # noqa: E402
    ServerProcess,
    free_port,
    SKILL_OK,
    SKILL_ON_COOLDOWN,
    SKILL_OUT_OF_RANGE,
    SKILL_STALE_REQUEST,
    SKILL_UNKNOWN_SKILL,
    STEP,
    WORLD_SNAPSHOT,
    parse_snapshot,
    run_suite,
    skill_request,
)

MAX_REWIND_TICKS = 4  # server/src/game/Combat.h 의 kMaxRewindTicks 와 같아야 한다
DELAY_SECONDS = 0.12  # 사거리를 막 벗어나기 직전 틱을 본 뒤 요청을 보내기까지의 지연 (약 2.4틱)
ATTEMPTS = 6


def expected_view_tick(view, now):
    """서버의 ClampViewTick 을 테스트 쪽에서 따로 구현한 것 (view 0 은 "보상 없음")."""
    if view == 0 or view >= now:
        return now
    return max(view, now - MAX_REWIND_TICKS if now > MAX_REWIND_TICKS else 0)


class LagPlayer(Player):
    """스냅샷마다 모든 플레이어의 위치를 틱별로 기록한다."""

    def __init__(self, port, room):
        super().__init__(port, room)
        self.history = {}  # tick -> {player id: (x, z)}

    def _handle(self, ptype, payload):
        super()._handle(ptype, payload)
        if ptype == WORLD_SNAPSHOT:
            tick, players = self.snap
            self.history[tick] = {p["id"]: (p["x"], p["z"]) for p in players}

    def dist_at(self, tick_a, tick_b, other_id):
        """tick_a 의 내 위치와 tick_b 의 other 위치 사이 거리 (서버와 같이 시전자는 현재, 대상은 되감은 틱)."""
        ax, az = self.history[tick_a][self.id]
        bx, bz = self.history[tick_b][other_id]
        return math.hypot(ax - bx, az - bz)

    def cast_view(self, skill, target, view_tick, seq=None):
        if seq is None:
            self._cast_seq += 1
            seq = self._cast_seq
        else:
            self._cast_seq = max(self._cast_seq, seq)
        self.sock.sendall(skill_request(seq, skill, target, view_tick))
        return seq

    def cast_view_and_wait(self, skill, target, view_tick, seq=None):
        count = len(self.result_list)
        self.cast_view(skill, target, view_tick, seq)
        self.wait(lambda: len(self.result_list) > count, 3.0, "skill result")
        return self.result_list[count]


class LagRoom:
    def __init__(self, port, count=2):
        number = new_room()
        self.players = [LagPlayer(port, number) for _ in range(count)]
        for p in self.players:
            p.wait(lambda p=p: p.snap and len(p.snap[1]) == count, 3.0, "everyone in the snapshot")

    def __enter__(self):
        return self.players

    def __exit__(self, *exc):
        for p in self.players:
            p.close()


def reach(skill_id):
    s = SKILLS[skill_id]
    return s["range"] if s["kind"] == "target" else s["radius"]


def chase(port, skill_id, use_view_tick):
    """B 가 사거리를 막 벗어나는 상황을 만들고 요청을 한 번 보낸다. 조건이 맞지 않으면 None (다시 시도)."""
    limit = reach(skill_id)
    with LagRoom(port) as (a, b):
        close_to(a, b, limit * 0.55)
        if a.dist_to(b.id) > limit - 0.3:
            return None  # 오버슈트로 처음부터 사거리 끝이다
        b.send_move(1.0, 0.0)  # +x 로 달려 멀어진다

        trigger = None
        deadline = time.time() + 4.0
        while time.time() < deadline and trigger is None:
            a.poll(0.01)
            tick = a.tick
            if tick in a.history and b.id in a.history[tick]:
                d = a.dist_at(tick, tick, b.id)
                if d <= limit < d + STEP:  # 사거리 안에서 본 마지막 틱
                    trigger = tick
                elif d > limit:
                    return None  # 놓쳤다
        if trigger is None:
            return None

        a.poll(DELAY_SECONDS)
        view = trigger if use_view_tick else 0
        result = a.cast_view_and_wait(skill_id, b.id, view)
        now = result["tick"]
        a.wait(lambda: now in a.history, 3.0, "snapshot of the processing tick")
        if now - trigger > MAX_REWIND_TICKS or now - trigger < 2:
            return None  # 틱 간격이 시나리오와 다르다 (서버 스케줄링 지연)

        event = None
        if skill_id == BURST and result["result"] == SKILL_OK:
            event = a.event_after(0)
        return {
            "result": result,
            "trigger": trigger,
            "now": now,
            "d_now": a.dist_at(now, now, b.id),
            "d_view": a.dist_at(now, trigger, b.id),
            "hit_ids": [h["target"] for h in event["hits"]] if event else [],
            "b_id": b.id,
        }


def chase_with_retries(port, skill_id, use_view_tick):
    for _ in range(ATTEMPTS):
        outcome = chase(port, skill_id, use_view_tick)
        if outcome is not None:
            return outcome
    raise AssertionError(f"could not set up the scenario in {ATTEMPTS} attempts")


# --- 보상 있음 / 없음 비교 -----------------------------------------------------------------------


def check_comparison(port, skill_id):
    limit = reach(skill_id)

    without = chase_with_retries(port, skill_id, False)
    assert without["d_now"] > limit >= without["d_view"], without  # 상황 자체가 경계를 가른다
    assert without["result"]["used_view_tick"] == without["now"], without
    if SKILLS[skill_id]["kind"] == "target":
        assert without["result"]["result"] == SKILL_OUT_OF_RANGE, without  # 보상이 없으면 거부된다
    else:
        assert without["hit_ids"] == [] or without["result"]["result"] == SKILL_OK
        assert without["b_id"] not in without["hit_ids"], without  # 범위 스킬은 성공하지만 맞지 않는다

    with_comp = chase_with_retries(port, skill_id, True)
    assert with_comp["d_now"] > limit >= with_comp["d_view"], with_comp
    assert with_comp["result"]["used_view_tick"] == with_comp["trigger"], with_comp  # 클라이언트가 본 틱 그대로
    assert with_comp["result"]["result"] == SKILL_OK, with_comp  # 같은 상황인데 승인된다
    if SKILLS[skill_id]["kind"] == "area":
        assert with_comp["hit_ids"] == [with_comp["b_id"]], with_comp


def test_melee_rejected_without_compensation_and_accepted_with_it(port):
    check_comparison(port, MELEE)


def test_ranged_rejected_without_compensation_and_accepted_with_it(port):
    check_comparison(port, RANGED)


def test_area_skill_uses_the_rewound_position_of_victims(port):
    check_comparison(port, BURST)


# --- 위조한 틱 -------------------------------------------------------------------------------------


def test_forged_old_tick_is_clamped_to_the_rewind_limit(port):
    """B 가 사거리 안에 있던 오래된 틱(start)을 보내도 되감기는 4틱까지다. 그 시점에는 이미 사거리 밖이라 거부된다."""
    limit = reach(MELEE)
    with LagRoom(port) as (a, b):
        close_to(a, b, limit * 0.55)
        a.poll(0.15)
        start = a.tick  # 이 틱의 B 는 정지해 있고 사거리 안이다
        assert a.dist_at(start, start, b.id) <= limit
        b.send_move(1.0, 0.0)
        a.wait(lambda: a.tick in a.history and b.id in a.history[a.tick]
               and a.dist_at(a.tick, a.tick, b.id) >= limit + 1.5, 5.0, "target far away")
        result = a.cast_view_and_wait(MELEE, b.id, start)
        now = result["tick"]
        a.wait(lambda: now in a.history, 3.0, "snapshot")
        assert now - start > MAX_REWIND_TICKS, (now, start)  # 위조 틱이 상한보다 오래되었다
        assert a.dist_at(now, start, b.id) <= limit  # 상한 없이 start 까지 되감으면 승인되었을 상황
        assert result["used_view_tick"] == now - MAX_REWIND_TICKS, result
        assert a.dist_at(now, result["used_view_tick"], b.id) > limit
        assert result["result"] == SKILL_OUT_OF_RANGE, result  # 상한 덕분에 거부된다


def test_future_and_huge_ticks_are_clamped_to_now(port):
    with LagRoom(port) as (a, b):
        for view in (0, 0xFFFFFFFF, 1_000_000):
            result = a.cast_view_and_wait(MELEE, b.id, view)  # 거리 10: 어느 쪽이든 사거리 밖
            assert result["result"] == SKILL_OUT_OF_RANGE, result
            assert result["used_view_tick"] == result["tick"], (view, result)
            assert result["tick"] >= a.tick - 1


def test_used_view_tick_follows_the_clamp_rule(port):
    with LagRoom(port) as (a, b):
        a.poll(0.3)
        for back in (0, 1, 2, 3, 4, 5, 8, 15):
            view = max(1, a.tick - back)
            result = a.cast_view_and_wait(MELEE, b.id, view)  # 사거리 밖이어도 used_view_tick 은 채워진다
            expected = expected_view_tick(view, result["tick"])
            assert result["used_view_tick"] == expected, (back, view, result)
            assert result["tick"] - result["used_view_tick"] <= MAX_REWIND_TICKS
            a.poll(0.02)


def test_view_tick_never_changes_validation_before_the_target_stage(port):
    """보상은 대상의 위치에만 영향을 준다: 쿨타임, 요청 번호, 없는 스킬 검증은 view_tick 과 무관하다."""
    with LagRoom(port) as (a, b):
        first = a.cast_view_and_wait(RANGED, b.id, a.tick - 2)  # 거리 10 <= 12
        assert first["result"] == SKILL_OK, first
        assert first["tick"] > 0 and first["used_view_tick"] > 0

        cooldown = a.cast_view_and_wait(RANGED, b.id, a.tick - 2)
        assert cooldown["result"] == SKILL_ON_COOLDOWN and cooldown["used_view_tick"] == 0, cooldown
        assert cooldown["tick"] > 0  # 거부 응답에도 처리한 틱이 있다

        stale = a.cast_view_and_wait(MELEE, b.id, a.tick, seq=1)  # 이미 쓴 번호
        assert stale["result"] == SKILL_STALE_REQUEST and stale["used_view_tick"] == 0, stale

        unknown = a.cast_view_and_wait(99, b.id, a.tick)
        assert unknown["result"] == SKILL_UNKNOWN_SKILL and unknown["used_view_tick"] == 0, unknown


def caster_chase(port):
    """시전자 A 가 정지한 B 에게서 달려 멀어진다. A 가 막 사거리를 벗어난 직후에 오래된 view_tick 으로 요청한다."""
    limit = reach(MELEE)
    with LagRoom(port) as (a, b):
        close_to(a, b, limit * 0.55)
        a.poll(0.15)
        if a.dist_to(b.id) > limit - 0.3:
            return None
        a.send_move(-1.0, 0.0)  # 대상 반대쪽(-x)으로 달린다
        deadline = time.time() + 4.0
        while time.time() < deadline:
            a.poll(0.01)
            tick = a.tick
            if tick in a.history and a.dist_at(tick, tick, b.id) > limit:
                break
        else:
            return None
        result = a.cast_view_and_wait(MELEE, b.id, a.tick - MAX_REWIND_TICKS)
        now = result["tick"]
        a.wait(lambda: now in a.history, 3.0, "snapshot")
        used = result["used_view_tick"]
        return {
            "result": result,
            "d_now": a.dist_at(now, now, b.id),
            "d_caster_rewound": a.dist_at(used, used, b.id),  # 시전자까지 되감았다면 쓰였을 거리 (B 는 정지)
        }


def test_the_caster_position_is_never_rewound(port):
    """시전자 쪽은 항상 현재 위치다: 오래된 view_tick 으로 자신의 위치를 유리하게 만들 수 없다."""
    limit = reach(MELEE)
    for _ in range(ATTEMPTS):
        outcome = caster_chase(port)
        if outcome is None or outcome["d_caster_rewound"] > limit or outcome["d_now"] <= limit:
            continue  # 시전자를 되감으면 달라지는 상황이 아니다: 다시 시도
        assert outcome["result"]["result"] == SKILL_OUT_OF_RANGE, outcome
        return
    raise AssertionError(f"could not set up the scenario in {ATTEMPTS} attempts")


SERVER_PATH = None


def with_server(max_rewind):
    """되감기 상한을 다르게 준 서버를 따로 띄워서 (서버, 포트) 를 돌려준다."""
    port = free_port()
    server = ServerProcess(SERVER_PATH, port, 30, extra_args=(max_rewind,))
    server.wait_ready()
    return server, port


def test_the_rewind_limit_is_a_server_option(port):
    """서버를 시작할 때 정한 상한이 그대로 적용된다 (클라이언트가 바꿀 수 없다). 0 이면 지연 보상이 꺼진다."""
    for limit in (0, 2, 8):
        server, p = with_server(limit)
        try:
            with LagRoom(p) as (a, b):
                a.poll(0.6)  # 틱이 충분히 쌓이게 한다
                for back in (0, 1, 2, 3, 5, 8, 12):
                    view = max(1, a.tick - back)  # 요청을 보내기 전에 정한다 (기다리는 동안 a.tick 이 바뀐다)
                    result = a.cast_view_and_wait(MELEE, b.id, view)
                    now = result["tick"]
                    expected = now if view >= now else max(view, now - limit)
                    assert result["used_view_tick"] == expected, (limit, back, view, result)
                    assert now - result["used_view_tick"] <= limit, (limit, result)
                    a.poll(0.02)
        finally:
            server.stop()


TESTS = [
    test_the_rewind_limit_is_a_server_option,
    test_melee_rejected_without_compensation_and_accepted_with_it,
    test_ranged_rejected_without_compensation_and_accepted_with_it,
    test_area_skill_uses_the_rewound_position_of_victims,
    test_forged_old_tick_is_clamped_to_the_rewind_limit,
    test_future_and_huge_ticks_are_clamped_to_now,
    test_used_view_tick_follows_the_clamp_rule,
    test_view_tick_never_changes_validation_before_the_target_stage,
    test_the_caster_position_is_never_rewound,
]


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--server", required=True, help="서버 실행 파일 경로")
    args = parser.parse_args()
    global SERVER_PATH
    SERVER_PATH = args.server
    return run_suite(args.server, test_m4.IDLE_TIMEOUT, TESTS, "M4 lag compensation")


if __name__ == "__main__":
    sys.exit(main())
