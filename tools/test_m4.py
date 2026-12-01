#!/usr/bin/env python3
"""M4 서버 통합 테스트: 스킬 검증(쿨타임, 사거리, 대상), 조작된 요청 거부, HP·사망·부활, 이벤트 전달, 폭주 차단.

사용법:
    python3 tools/test_m4.py --server build/cppgameserver
    python3 tools/test_m4.py --server build/Release/cppgameserver.exe   (Windows)

스킬 수치는 서버와 같은 데이터 원본(proto/skills.csv)에서 읽는다. 기준 값: HP 100, 사망 후 60틱(3초) 뒤 부활.
스폰 위치: (-5,-5), (5,-5), (-5,5), (5,5) 순서라서 첫 두 플레이어는 거리 10 에서 시작한다.

사거리 경계는 서버가 가진 실제 위치(스냅샷)로 판정을 직접 계산해서 서버의 응답과 비교한다 (위치를 임의로 정할 수 없어서).
"""

import argparse
import itertools
import math
import os
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from testlib import (  # noqa: E402
    MAX_HP,
    MOVE_INPUT,
    PING,
    PLAYER_JOINED,
    PLAYER_LEFT,
    PONG,
    RESPAWN_TICKS,
    RESULT_OK,
    SKILL_CASTER_DEAD,
    SKILL_EVENT,
    SKILL_INVALID_TARGET,
    SKILL_NOT_IN_ROOM,
    SKILL_ON_COOLDOWN,
    SKILL_OK,
    SKILL_OUT_OF_RANGE,
    SKILL_RESULT,
    SKILL_STALE_REQUEST,
    SKILL_TARGET_DEAD,
    SKILL_UNKNOWN_SKILL,
    WORLD_SNAPSHOT,
    connect,
    expect_closed,
    join_room,
    load_skills,
    login,
    move_input,
    pack,
    parse_player_joined,
    parse_player_left,
    parse_skill_event,
    parse_skill_result,
    parse_snapshot,
    run_suite,
    skill_request,
    stream_for,
)

IDLE_TIMEOUT = 30
SKILLS = load_skills()
MELEE, RANGED, BURST = 1, 2, 3
_names = itertools.count(1)
_rooms = itertools.count(500)


def new_room():
    return next(_rooms)


class Player:
    """로그인하고 방에 입장한 테스트 클라이언트. 스냅샷, 스킬 결과, 스킬 이벤트를 모은다."""

    def __init__(self, port, room):
        self.sock = connect(port)
        result, self.info = login(self.sock, "p%d" % next(_names))
        assert result == RESULT_OK, result
        result, _, _ = join_room(self.sock, room)
        assert result == RESULT_OK, result
        self.stream = stream_for(self.sock)
        self.snap = None  # (tick, [player dict, ...]) 가장 최근 스냅샷
        self.result_list = []  # SkillResult 를 도착한 순서대로 쌓는다
        self.events = []  # SkillEvent 목록
        self.joined, self.left = [], []
        self._cast_seq = 0
        self._move_seq = 0
        self.id = self.info[0]

    # --- 수신 ---------------------------------------------------------------------

    def poll(self, duration):
        end = time.time() + duration
        while True:
            remaining = end - time.time()
            if remaining <= 0:
                return
            packet = self.stream.read_packet(remaining)
            if packet is None:
                return
            self._handle(*packet)

    def _handle(self, ptype, payload):
        if ptype == WORLD_SNAPSHOT:
            self.snap = parse_snapshot(payload)
        elif ptype == SKILL_RESULT:
            self.result_list.append(parse_skill_result(payload))
        elif ptype == SKILL_EVENT:
            self.events.append(parse_skill_event(payload))
        elif ptype == PLAYER_JOINED:
            self.joined.append(parse_player_joined(payload))
        elif ptype == PLAYER_LEFT:
            self.left.append(parse_player_left(payload))
        elif ptype == PONG:
            pass
        else:
            raise AssertionError(f"unexpected packet type {ptype}")

    def wait(self, predicate, timeout=3.0, what="condition"):
        end = time.time() + timeout
        while time.time() < end:
            if predicate():
                return
            self.poll(0.02)
        if predicate():
            return
        raise AssertionError(f"{what} not reached within {timeout}s")

    # --- 상태 -----------------------------------------------------------------------

    @property
    def tick(self):
        return self.snap[0] if self.snap else 0

    def entry(self, pid=None):
        pid = self.id if pid is None else pid
        for p in self.snap[1]:
            if p["id"] == pid:
                return p
        raise AssertionError(f"player {pid} not in the latest snapshot")

    def pos(self, pid=None):
        e = self.entry(pid)
        return e["x"], e["z"]

    def hp(self, pid=None):
        return self.entry(pid)["hp"]

    def dist_to(self, other_id):
        ax, az = self.pos()
        bx, bz = self.pos(other_id)
        return math.hypot(ax - bx, az - bz)

    # --- 이동 -----------------------------------------------------------------------

    def send_move(self, dx, dz):
        self._move_seq += 1
        self.sock.sendall(move_input(self._move_seq, dx, dz))
        return self._move_seq

    def settle(self):
        """정지 입력을 보내고 위치가 더 변하지 않을 때까지 기다린다."""
        seq = self.send_move(0.0, 0.0)
        self.wait(lambda: self.snap and self.entry()["seq"] == seq, 3.0, "stop applied")
        while True:
            before = self.pos()
            self.poll(0.15)
            if self.pos() == before:
                return

    def move_to(self, gx, gz, tolerance=0.4, timeout=10.0):
        """목표 지점 근처(오차 약 tolerance + 오버슈트 0.5)까지 이동하고 멈춘다."""
        end = time.time() + timeout
        last_dir = None
        while time.time() < end:
            self.poll(0.03)
            x, z = self.pos()
            dx, dz = gx - x, gz - z
            dist = math.hypot(dx, dz)
            if dist <= tolerance:
                break
            direction = (round(dx / dist, 2), round(dz / dist, 2))
            if direction != last_dir:
                self.send_move(*direction)
                last_dir = direction
        else:
            raise AssertionError(f"did not reach ({gx}, {gz}) in {timeout}s")
        self.settle()

    def nudge(self, dir_x, magnitude=0.04):
        """작은 입력으로 조금 움직이고 멈춘다 (크기 0.04 는 한 틱에 0.01 유닛). 실제로 움직인 거리는 위치로 확인한다."""
        seq = self.send_move(dir_x * magnitude, 0.0)
        self.wait(lambda: self.entry()["seq"] == seq, 3.0, "nudge applied")
        self.settle()

    # --- 스킬 -----------------------------------------------------------------------

    def cast(self, skill, target=0, seq=None):
        if seq is None:
            self._cast_seq += 1
            seq = self._cast_seq
        else:
            self._cast_seq = max(self._cast_seq, seq)
        self.sock.sendall(skill_request(seq, skill, target))
        return seq

    def cast_and_wait(self, skill, target=0, seq=None):
        count = len(self.result_list)
        seq = self.cast(skill, target, seq)
        self.wait(lambda: len(self.result_list) > count, 3.0, f"result for request {seq}")
        return self.result_list[count]  # 요청마다 응답이 하나씩 순서대로 온다

    def cast_when_ready(self, skill, target=0):
        """쿨타임이 끝나는 틱의 스냅샷을 받은 뒤 시전한다 (결과가 OK 가 아니면 그대로 돌려준다)."""
        first = self.cast_and_wait(skill, target)
        if first["result"] != SKILL_ON_COOLDOWN:
            return first
        self.wait(lambda: self.tick >= first["ready_tick"], 5.0, "cooldown to end")
        return self.cast_and_wait(skill, target)

    def event_after(self, count):
        self.wait(lambda: len(self.events) > count, 3.0, "skill event")
        return self.events[count]

    def close(self):
        try:
            self.sock.close()
        except OSError:
            pass


class Room:
    def __init__(self, port, count):
        number = new_room()
        self.players = [Player(port, number) for _ in range(count)]
        for p in self.players:
            p.wait(lambda p=p: p.snap and len(p.snap[1]) == count, 3.0, "everyone in the snapshot")

    def __enter__(self):
        return self.players

    def __exit__(self, *exc):
        for p in self.players:
            p.close()


def close_to(a, b, distance):
    """b 를 a 의 +x 쪽 distance 지점 근처로 옮긴다 (실제 거리는 오버슈트만큼 다를 수 있다)."""
    ax, az = a.pos()
    b.move_to(ax + distance, az)
    a.poll(0.2)


# --- 기본 동작 -------------------------------------------------------------------------


def test_ranged_hit_updates_hp_and_notifies_the_room(port):
    other_room = new_room()
    c = Player(port, other_room)
    try:
        with Room(port, 2) as (a, b):
            result = a.cast_and_wait(RANGED, b.id)  # 거리 10 <= 사거리 12
            assert result["result"] == SKILL_OK and result["skill"] == RANGED, result
            for p in (a, b):  # 시전자도 방 전체에 포함된다
                event = p.event_after(0)
                assert event["caster"] == a.id and event["skill"] == RANGED, event
                assert event["hits"] == [{"target": b.id, "damage": SKILLS[RANGED]["damage"],
                                          "hp_after": MAX_HP - SKILLS[RANGED]["damage"]}], event
            event = a.events[0]
            assert result["ready_tick"] == event["tick"] + SKILLS[RANGED]["cooldown_ticks"], (result, event)

            b.wait(lambda: b.hp() == MAX_HP - SKILLS[RANGED]["damage"], 2.0, "hp in the snapshot")
            a.wait(lambda: a.hp(b.id) == MAX_HP - SKILLS[RANGED]["damage"], 2.0, "hp in the other snapshot")
            assert a.hp() == MAX_HP  # 시전자는 맞지 않았다

            c.poll(0.4)  # 다른 방은 아무 이벤트도 받지 않는다
            assert c.events == [] and c.result_list == []
    finally:
        c.close()


def test_new_players_start_with_full_hp(port):
    with Room(port, 3) as players:
        for p in players:
            for entry in p.snap[1]:
                assert entry["hp"] == MAX_HP, entry


def test_melee_needs_range_and_a_rejection_keeps_the_cooldown_free(port):
    with Room(port, 2) as (a, b):
        far = a.cast_and_wait(MELEE, b.id)  # 거리 10 > 사거리 2
        assert far["result"] == SKILL_OUT_OF_RANGE, far
        close_to(a, b, 1.0)
        assert a.dist_to(b.id) <= SKILLS[MELEE]["range"]
        near = a.cast_and_wait(MELEE, b.id)  # 거부된 요청은 쿨타임을 쓰지 않아서 바로 쓸 수 있다
        assert near["result"] == SKILL_OK, near
        event = a.event_after(0)
        assert event["hits"][0]["damage"] == SKILLS[MELEE]["damage"] and event["hits"][0]["hp_after"] == MAX_HP - 20, event


def test_cooldown_is_enforced_in_ticks(port):
    with Room(port, 2) as (a, b):
        first = a.cast_and_wait(RANGED, b.id)
        assert first["result"] == SKILL_OK, first
        cast_tick = a.event_after(0)["tick"]
        ready = first["ready_tick"]
        assert ready == cast_tick + SKILLS[RANGED]["cooldown_ticks"]

        again = a.cast_and_wait(RANGED, b.id)  # 곧바로 다시: 쿨타임
        assert again["result"] == SKILL_ON_COOLDOWN and again["ready_tick"] == ready, again

        # 끝나기 한 틱 전 스냅샷을 받자마자 보낸다. 거부되거나, 그 사이 서버가 그 틱을 처리했다면 이벤트 틱이 ready 이상이어야 한다.
        a.wait(lambda: a.tick >= ready - 1, 6.0, "tick before the cooldown ends")
        events_before = len(a.events)
        early = a.cast_and_wait(RANGED, b.id)
        if early["result"] == SKILL_OK:
            assert a.event_after(events_before)["tick"] >= ready, "accepted before the cooldown ended"
            return
        assert early["result"] == SKILL_ON_COOLDOWN, early

        a.wait(lambda: a.tick >= ready, 3.0, "cooldown end tick")
        late = a.cast_and_wait(RANGED, b.id)  # 정확히 끝난 틱부터는 가능
        assert late["result"] == SKILL_OK, late
        assert a.event_after(events_before)["tick"] >= ready


def test_cooldowns_are_per_player_and_per_skill(port):
    with Room(port, 2) as (a, b):
        assert a.cast_and_wait(RANGED, b.id)["result"] == SKILL_OK
        assert a.cast_and_wait(RANGED, b.id)["result"] == SKILL_ON_COOLDOWN
        assert b.cast_and_wait(RANGED, a.id)["result"] == SKILL_OK  # 상대의 쿨타임과 무관
        # 같은 시전자의 다른 스킬은 따로 계산한다: 범위 스킬은 대상 없이 바로 쓸 수 있다
        assert a.cast_and_wait(BURST)["result"] == SKILL_OK


def test_area_skill_hits_only_players_in_radius(port):
    with Room(port, 3) as (a, b, c):
        close_to(a, b, 2.5)  # b 는 반경 4 안, c 는 스폰 위치(거리 10)에 그대로
        radius = SKILLS[BURST]["radius"]
        assert a.dist_to(b.id) <= radius and a.dist_to(c.id) > radius

        # target_id 를 아무렇게나 넣어도 범위 스킬은 무시하고 서버가 피해자를 계산한다
        result = a.cast_and_wait(BURST, target=c.id)
        assert result["result"] == SKILL_OK, result
        event = a.event_after(0)
        assert [h["target"] for h in event["hits"]] == [b.id], event
        assert event["hits"][0]["damage"] == SKILLS[BURST]["damage"]
        assert event["hits"][0]["hp_after"] == MAX_HP - SKILLS[BURST]["damage"]

        c.wait(lambda: len(c.events) == 1, 2.0, "event reached the bystander")
        c.wait(lambda: c.hp() == MAX_HP and c.hp(b.id) == MAX_HP - 40, 2.0, "hp of the bystander's view")
        a.poll(0.2)
        assert a.hp() == MAX_HP  # 시전자는 자기 범위 스킬에 맞지 않는다

        again = a.cast_and_wait(BURST)
        assert again["result"] == SKILL_ON_COOLDOWN and again["ready_tick"] == result["ready_tick"], again


def test_area_skill_with_nobody_in_range_still_succeeds(port):
    with Room(port, 1) as (a,):
        result = a.cast_and_wait(BURST)
        assert result["result"] == SKILL_OK, result
        assert a.event_after(0)["hits"] == []


# --- 사거리 경계 (서버가 가진 위치로 판정을 직접 계산해서 비교) ------------------------------


def approach_band(mover, target_id, lo, hi, direction_to_reduce, tries=40):
    """mover 와 target 의 거리가 [lo, hi] 안이 될 때까지 조금씩 움직인다. 정지한 상태의 거리를 돌려준다."""
    mid = (lo + hi) / 2.0
    for _ in range(tries):
        d = mover.dist_to(target_id)
        if lo <= d <= hi:
            return d
        gap = abs(d - mid)
        magnitude = 0.5 if gap > 0.15 else (0.16 if gap > 0.05 else 0.04)  # 멀수록 크게, 가까울수록 한 틱 0.01 단위로
        mover.nudge(direction_to_reduce if d > hi else -direction_to_reduce, magnitude)
    raise AssertionError(f"could not settle the distance into [{lo}, {hi}]: {mover.dist_to(target_id)}")


def check_range_boundary(port, skill_id, start_move, reduce_dir):
    rng = SKILLS[skill_id]["range"]
    with Room(port, 2) as (a, b):
        if start_move is not None:
            a.move_to(*start_move)
        # 사거리를 아주 조금(0.3% ~ 3%) 넘는 거리: 거부
        d = approach_band(a, b.id, rng + 0.004, rng + 0.03, reduce_dir)
        assert d > rng
        result = a.cast_and_wait(skill_id, b.id)
        assert result["result"] == SKILL_OUT_OF_RANGE, (d, rng, result)
        # 사거리를 아주 조금 안쪽으로: 허용
        d = approach_band(a, b.id, rng - 0.03, rng - 0.004, reduce_dir)
        assert d < rng
        result = a.cast_and_wait(skill_id, b.id)
        assert result["result"] == SKILL_OK, (d, rng, result)


def test_melee_range_boundary(port):
    # 근접 사거리 2: b 는 (5, -5) 에 있다. a 를 x=2.6 근처(거리 약 2.4)까지 옮긴 뒤 작은 입력으로 경계를 훑는다
    check_range_boundary(port, MELEE, (2.6, -5.0), reduce_dir=+1.0)


def test_ranged_range_boundary(port):
    # 원거리 사거리 12: a 를 x=-6.8 근처(거리 약 11.8)로 옮긴 뒤 경계를 훑는다 (+x 로 가면 가까워진다)
    check_range_boundary(port, RANGED, (-6.8, -5.0), reduce_dir=+1.0)


# --- 조작된 요청 거부 ----------------------------------------------------------------------


def test_tampered_requests_are_rejected_without_side_effects(port):
    other = Player(port, new_room())
    try:
        with Room(port, 2) as (a, b):
            far = 999999999
            table = [
                ("skill 0", dict(skill=0, target=b.id), SKILL_UNKNOWN_SKILL),
                ("skill 4 (just past the table)", dict(skill=4, target=b.id), SKILL_UNKNOWN_SKILL),
                ("skill 7 (inside the cooldown array)", dict(skill=7, target=b.id), SKILL_UNKNOWN_SKILL),
                ("skill 8 (array size)", dict(skill=8, target=b.id), SKILL_UNKNOWN_SKILL),
                ("skill 99", dict(skill=99, target=b.id), SKILL_UNKNOWN_SKILL),
                ("skill 2^32-1", dict(skill=0xFFFFFFFF, target=b.id), SKILL_UNKNOWN_SKILL),
                ("no target on a single-target skill", dict(skill=RANGED, target=0), SKILL_INVALID_TARGET),
                ("target that does not exist", dict(skill=RANGED, target=far), SKILL_INVALID_TARGET),
                ("target id 2^64-1", dict(skill=RANGED, target=2**64 - 1), SKILL_INVALID_TARGET),
                ("targeting yourself", dict(skill=RANGED, target=a.id), SKILL_INVALID_TARGET),
                ("target in another room", dict(skill=RANGED, target=other.id), SKILL_INVALID_TARGET),
                ("melee on a target 10 units away", dict(skill=MELEE, target=b.id), SKILL_OUT_OF_RANGE),
            ]
            for description, request, expected in table:
                result = a.cast_and_wait(request["skill"], request["target"])
                assert result["result"] == expected, (description, result)
                assert result["ready_tick"] == 0 or expected == SKILL_ON_COOLDOWN, (description, result)

            a.poll(0.4)
            b.poll(0.4)
            assert a.events == [] and b.events == [], "a rejected request must not notify anyone"
            assert b.hp() == MAX_HP and a.hp() == MAX_HP, "a rejected request must not hurt anyone"

            # 거부된 요청이 쿨타임을 쓰지 않았다: 바로 정상 시전이 된다
            assert a.cast_and_wait(RANGED, b.id)["result"] == SKILL_OK
    finally:
        other.close()


def test_replayed_and_stale_request_numbers_are_rejected(port):
    with Room(port, 2) as (a, b):
        assert a.cast_and_wait(RANGED, b.id, seq=5)["result"] == SKILL_OK
        a.event_after(0)

        for seq in (5, 4, 1, 0):  # 같은 번호를 그대로 재전송, 더 작은 번호, 0
            result = a.cast_and_wait(RANGED, b.id, seq=seq)
            assert result["result"] == SKILL_STALE_REQUEST, (seq, result)

        a.poll(0.5)
        assert len(a.events) == 1, "a replayed request must not cast twice"
        b.wait(lambda: b.hp() == MAX_HP - SKILLS[RANGED]["damage"], 2.0, "the one hit in b's snapshot")
        b.poll(0.4)
        assert b.hp() == MAX_HP - SKILLS[RANGED]["damage"], "the replays must not have hurt b again"

        # 번호는 거부된 요청에서도 소비된다: 쿨타임으로 거부된 번호 6 을 다시 보내면 낡은 요청이다
        assert a.cast_and_wait(RANGED, b.id, seq=6)["result"] == SKILL_ON_COOLDOWN
        assert a.cast_and_wait(RANGED, b.id, seq=6)["result"] == SKILL_STALE_REQUEST
        assert a.cast_and_wait(RANGED, b.id, seq=7)["result"] == SKILL_ON_COOLDOWN  # 새 번호는 정상 처리


def test_skill_before_login_or_before_joining_a_room(port):
    s = connect(port)
    try:
        stream = stream_for(s)
        s.sendall(skill_request(1, RANGED, 1))  # 로그인도 하기 전
        ptype, payload = stream.read_packet(2)
        assert ptype == SKILL_RESULT and parse_skill_result(payload)["result"] == SKILL_NOT_IN_ROOM

        assert login(s, "q%d" % next(_names))[0] == RESULT_OK  # 로그인만 하고 방에는 없다
        s.sendall(skill_request(2, RANGED, 1))
        ptype, payload = stream.read_packet(2)
        assert ptype == SKILL_RESULT and parse_skill_result(payload)["result"] == SKILL_NOT_IN_ROOM

        s.sendall(pack(PING, b"alive"))  # 연결은 유지된다
        assert stream.read_packet(2) == (PONG, b"alive")
    finally:
        s.close()


# --- 사망과 부활 -------------------------------------------------------------------------------


def test_death_blocks_actions_then_respawns_at_the_spawn_point(port):
    with Room(port, 2) as (a, b):
        spawn_b = b.pos()
        close_to(a, b, 1.0)
        hits_needed = math.ceil(MAX_HP / SKILLS[MELEE]["damage"])
        for i in range(hits_needed):
            result = a.cast_when_ready(MELEE, b.id)
            assert result["result"] == SKILL_OK, (i, result)
        kill_event = a.events[-1]
        assert kill_event["hits"][0]["hp_after"] == 0, kill_event
        a.wait(lambda: a.hp(b.id) == 0, 2.0, "dead in the snapshot")
        b.wait(lambda: b.hp() == 0, 2.0, "dead in the snapshot")
        death_tick = kill_event["tick"]

        assert b.cast_and_wait(RANGED, a.id)["result"] == SKILL_CASTER_DEAD  # 사망 상태에서는 시전할 수 없다
        assert a.cast_when_ready(MELEE, b.id)["result"] == SKILL_TARGET_DEAD  # 이미 죽은 대상

        # 사망 중에는 이동 입력이 위치를 바꾸지 못한다
        dead_pos = b.pos()
        b.send_move(1.0, 0.0)
        b.poll(0.6)
        assert b.pos() == dead_pos, (dead_pos, b.pos())
        b.send_move(0.0, 0.0)

        # 사망 후 60틱(3초) 뒤 스폰 위치에서 만피로 부활한다
        b.wait(lambda: b.hp() == MAX_HP, 5.0, "respawn")
        assert b.tick >= death_tick + RESPAWN_TICKS, (b.tick, death_tick)
        assert b.tick <= death_tick + RESPAWN_TICKS + 3, (b.tick, death_tick)
        b.poll(0.2)
        assert b.pos() == spawn_b, (b.pos(), spawn_b)
        assert b.cast_and_wait(RANGED, a.id)["result"] == SKILL_OK  # 부활하면 다시 시전할 수 있다


# --- 연결 계층 --------------------------------------------------------------------------------


def test_skill_request_flood_disconnects(port):
    with Room(port, 2) as (a, b):
        flood = b"".join(skill_request(i + 1, RANGED, b.id) for i in range(500))
        try:
            a.sock.sendall(flood)
        except (BrokenPipeError, ConnectionError):
            pass
        elapsed = expect_closed(a.sock, 2)  # 유휴 타임아웃이 아니라 폭주 방어 때문에 바로 끊겨야 한다
        assert elapsed < 2, elapsed


def test_malformed_and_wrong_direction_packets_disconnect(port):
    cases = [
        ("garbage protobuf", SKILL_REQUEST_TYPE, b"\xff\xff"),
        ("truncated field", SKILL_REQUEST_TYPE, b"\x0a\x09ab"),
        ("SkillResult sent by a client", SKILL_RESULT, b""),
        ("SkillEvent sent by a client", SKILL_EVENT, b""),
    ]
    for description, ptype, payload in cases:
        with Room(port, 1) as (p,):
            p.sock.sendall(pack(ptype, payload))
            try:
                expect_closed(p.sock, 2)
            except AssertionError as e:
                raise AssertionError(f"{description}: {e}")


SKILL_REQUEST_TYPE = 11

TESTS = [
    test_ranged_hit_updates_hp_and_notifies_the_room,
    test_new_players_start_with_full_hp,
    test_melee_needs_range_and_a_rejection_keeps_the_cooldown_free,
    test_cooldown_is_enforced_in_ticks,
    test_cooldowns_are_per_player_and_per_skill,
    test_area_skill_hits_only_players_in_radius,
    test_area_skill_with_nobody_in_range_still_succeeds,
    test_melee_range_boundary,
    test_ranged_range_boundary,
    test_tampered_requests_are_rejected_without_side_effects,
    test_replayed_and_stale_request_numbers_are_rejected,
    test_skill_before_login_or_before_joining_a_room,
    test_death_blocks_actions_then_respawns_at_the_spawn_point,
    test_skill_request_flood_disconnects,
    test_malformed_and_wrong_direction_packets_disconnect,
]


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--server", required=True, help="서버 실행 파일 경로")
    args = parser.parse_args()
    return run_suite(args.server, IDLE_TIMEOUT, TESTS, "M4 skills")


if __name__ == "__main__":
    sys.exit(main())
