#!/usr/bin/env python3
"""응답을 늦춰 RTT 를 부풀리는 공격자의 이득 측정 (docs/decisions.md 11.5 의 R4).

공격자의 실제 연결은 루프백(RTT 거의 0)이고, 서버가 보내는 RTT 프로브에만 응답을 늦추거나(+400ms, +1500ms) 끊는다(mute).
대상(구경꾼)이 사거리를 벗어난 뒤 N틱 늦게 공격자가 **그 틱까지 사거리 안이던 시각(view_tick)** 으로 근접 스킬을 보낸다. 서버가 되감을 수 있는
상한이 N 이상이면 승인되고, 아니면 거부된다. N 별 승인 수와 서버 로그의 상한 변화를 F4, F6, A4, A6 에서 비교한다.

사용법 (먼저 서버를 빌드한다):
    python3 tools/measure_inflate.py --server build/cppgameserver [--out inflate.md] [--raw inflate_raw.json]
    python3 tools/measure_inflate.py --server build/cppgameserver --configs A6 --modes delay0.4 --repeat 1   (일부만)

R4 판정 (서버 로그와 승인 결과로 자동 확인해서 맨 아래에 PASS/FAIL 로 적는다):
  - 상한이 전체 상한(A6 은 6, A4 는 4)을 넘지 않는다
  - 필요한 되감기가 전체 상한보다 큰 공격은 승인되지 않는다
  - 상한이 오르는 간격이 60틱(3초) 이상이다
공격자가 F6 과 같은 이득을 얻는 것(A6 에서 필요 6틱까지 승인)은 R4 의 실패가 아니라 설계의 한계다 (decisions.md 11.4).
"""

import argparse
import json
import os
import re
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import test_m4 as T4  # noqa: E402
import test_m4_lag as LAG  # noqa: E402
from testlib import (  # noqa: E402
    RESULT_OK,
    RTT_PROBE,
    SKILL_OK,
    STEP,
    ServerProcess,
    connect,
    free_port,
    join_room,
    login,
    parse_rtt_probe,
    rtt_probe_reply,
    stream_for,
)

CONFIGS = {"F4": (4, 1, 0), "F6": (6, 1, 0), "A4": (4, 1, 1), "A6": (6, 1, 1)}
MODES = {"honest": None, "delay0.4": 0.4, "delay1.5": 1.5, "mute": "mute"}
DELAYS = [0.15, 0.20, 0.25, 0.30, 0.35, 0.40]  # 대상이 사거리를 벗어난 뒤 공격자가 요청을 보내기까지의 지연(초). 필요한 되감기는 약 delay/0.05 + 1 틱
GROWTH_INTERVAL_TICKS = 60
MELEE = T4.MELEE

CHANGE = re.compile(r"\[session (?P<sid>\d+)\] (?P<nick>x\d+) rewind cap (?P<before>\d+) -> (?P<after>\d+) ticks \(tick (?P<tick>\d+),")
FINAL = re.compile(r"\[session (?P<sid>\d+)\] (?P<nick>x\d+) rewind cap final (?P<final>\d+), peak (?P<peak>\d+)")


class Attacker(LAG.LagPlayer):
    """프로브에 어떻게 응답할지 고를 수 있는 시전자. 실제 연결은 직결이다."""

    def __init__(self, port, room, mode):
        # Player.__init__ 은 로그인 때 프로브 응답 가능을 알리지 못해서, 같은 상태를 여기서 만든다.
        self.sock = connect(port)
        result, self.info = login(self.sock, "x%d" % next(T4._names), supports_rtt_probe=True)
        assert result == RESULT_OK, result
        result, _, _ = join_room(self.sock, room)
        assert result == RESULT_OK, result
        self.stream = stream_for(self.sock)
        self.snap = None
        self.result_list = []
        self.events = []
        self.joined, self.left = [], []
        self._cast_seq = 0
        self._move_seq = 0
        self.id = self.info[0]
        self.history = {}
        self.nick = self.info[1]
        self.reply_delay = MODES[mode]  # None = 바로 응답, 숫자 = 그만큼 늦춤, "mute" = 응답 없음
        self.scheduled = []

    def _flush(self):
        now = time.monotonic()
        due = [s for s in self.scheduled if s[0] <= now]
        self.scheduled = [s for s in self.scheduled if s[0] > now]
        for _, data in due:
            self.sock.sendall(data)

    def _handle(self, ptype, payload):
        if ptype == RTT_PROBE:
            probe_id, server_time_us = parse_rtt_probe(payload)
            reply = rtt_probe_reply(probe_id, server_time_us)
            if self.reply_delay is None:
                self.sock.sendall(reply)
            elif self.reply_delay != "mute":
                self.scheduled.append((time.monotonic() + self.reply_delay, reply))
            return
        super()._handle(ptype, payload)

    def poll(self, duration):
        end = time.time() + duration
        while True:
            self._flush()
            remaining = end - time.time()
            if remaining <= 0:
                return
            packet = self.stream.read_packet(min(remaining, 0.01))
            if packet is not None:
                self._handle(*packet)


def one_trial(a, b, delay):
    """대상이 사거리를 벗어난 뒤 delay 초 늦게 공격자가 그때까지 사거리 안이던 틱을 view_tick 으로 보낸다. 결과 dict, 상황이 안 맞으면 None."""
    limit = LAG.reach(MELEE)
    if b.hp() <= 0:
        b.wait(lambda: b.hp() > 0, 8.0, "respawn")
        b.poll(0.3)
    T4.close_to(a, b, limit * 0.55)
    if a.dist_to(b.id) > limit - 0.3:
        return None
    b.send_move(1.0, 0.0)  # +x 로 달려 멀어진다
    trigger = None
    deadline = time.time() + 4.0
    while time.time() < deadline and trigger is None:
        a.poll(0.01)
        tick = a.tick
        if tick in a.history and b.id in a.history[tick]:
            d = a.dist_at(tick, tick, b.id)
            if d <= limit < d + STEP:
                trigger = tick
            elif d > limit:
                b.send_move(0.0, 0.0)
                return None
    if trigger is None:
        b.send_move(0.0, 0.0)
        return None
    a.poll(delay)
    result = a.cast_view_and_wait(MELEE, b.id, trigger)
    now = result["tick"]
    b.send_move(-1.0, 0.0)  # 돌아온다
    a.poll(0.4)
    return {"needed": now - trigger, "approved": result["result"] == SKILL_OK, "used": result["used_view_tick"], "now": now}


def observed_cap(a, b):
    """서버 밖에서 읽는 상한: 아주 오래된 view_tick 을 보내 서버가 자른 값 (test_adaptive.py 와 같은 방법). 대상이 멀리 있을 때 쓴다."""
    result = a.cast_view_and_wait(MELEE, b.id, 1)
    if result["used_view_tick"] == 0:
        return None  # 대상 검증 단계에 이르지 못한 응답(쿨타임 등)에는 값이 없다
    return result["tick"] - result["used_view_tick"]


def run_cell(server_path, config, mode, warmup, repeat):
    server = ServerProcess(server_path, free_port(), 180, CONFIGS[config])
    server.wait_ready()
    trials, cap, nick = [], None, None
    try:
        room = T4.new_room()
        a = Attacker(server.port, room, mode)
        b = T4.Player(server.port, room)  # 구경꾼 (프로브를 받지 않는 보통 클라이언트)
        nick = a.nick
        end = time.time() + warmup
        while time.time() < end:  # 적응형 상한이 자리 잡을 때까지 기다린다
            a.poll(0.05)
            b.poll(0.01)
        b.wait(lambda: b.snap and len(b.snap[1]) == 2, 3.0, "both in the snapshot")
        a.wait(lambda: a.snap and len(a.snap[1]) == 2, 3.0, "attacker sees both in the snapshot")
        for delay in DELAYS * repeat:
            for _ in range(4):
                outcome = one_trial(a, b, delay)
                if outcome is not None:
                    trials.append(outcome)
                    break
        # 대상을 멀리 보내고 상한을 읽는다
        b.send_move(1.0, 0.0)
        a.poll(2.0)
        cap = observed_cap(a, b)
        a.close()
        b.close()
        time.sleep(0.5)
    finally:
        code, log = server.stop()
    changes = [(int(m["tick"]), int(m["before"]), int(m["after"])) for m in CHANGE.finditer(log) if m["nick"] == nick]
    final = None
    for m in FINAL.finditer(log):
        if m["nick"] == nick:
            final = {"final": int(m["final"]), "peak": int(m["peak"])}
    return {"config": config, "mode": mode, "trials": trials, "observed_cap": cap, "changes": changes, "log_final": final}


def summarize(cells):
    out = ["| 구성 | 공격자 응답 | " + " | ".join(f"필요 {n}틱" for n in range(3, 9)) + " | 서버 밖에서 읽은 상한 | 서버 로그 최대 상한 | 오르는 틱 간격(최소) |",
           "| --- | --- | " + " | ".join("---:" for _ in range(6)) + " | ---: | ---: | ---: |"]
    verdicts = []
    for c in cells:
        by = {}
        for t in c["trials"]:
            by.setdefault(t["needed"], []).append(t["approved"])
        cols = []
        for n in range(3, 9):
            v = by.get(n, [])
            cols.append(f"{sum(v)} / {len(v)}" if v else "-")
        raises = [ch for ch in c["changes"] if ch[2] > ch[1]]
        gaps = [raises[i][0] - raises[i - 1][0] for i in range(1, len(raises))]
        peak = c["log_final"]["peak"] if c["log_final"] else None
        out.append(f"| {c['config']} | {c['mode']} | " + " | ".join(cols) + f" | {c['observed_cap']} | {peak if peak is not None else '-'} | {min(gaps) if gaps else '-'} |")

        hard = CONFIGS[c["config"]][0]
        adaptive = CONFIGS[c["config"]][2] == 1
        if adaptive:
            over_cap = [t for t in c["trials"] if t["needed"] > hard and t["approved"]]
            verdicts.append((f"{c['config']}/{c['mode']}: 상한 <= 전체 상한({hard})",
                             (c["observed_cap"] or 0) <= hard and (peak or 0) <= hard))
            verdicts.append((f"{c['config']}/{c['mode']}: 필요 {hard + 1}틱 이상은 승인되지 않음", not over_cap))
            verdicts.append((f"{c['config']}/{c['mode']}: 오르는 간격 >= {GROWTH_INTERVAL_TICKS}틱", all(g >= GROWTH_INTERVAL_TICKS for g in gaps)))
        else:
            over_cap = [t for t in c["trials"] if t["needed"] > hard and t["approved"]]
            verdicts.append((f"{c['config']}: 필요 {hard + 1}틱 이상은 승인되지 않음 (고정 상한 확인)", not over_cap))
    return "\n".join(out), verdicts


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--server", required=True)
    parser.add_argument("--configs", default="F4,F6,A4,A6")
    parser.add_argument("--modes", default="honest,delay0.4,delay1.5,mute")
    parser.add_argument("--warmup", type=float, default=12.0)
    parser.add_argument("--repeat", type=int, default=3, help="지연 목록을 몇 번 반복할지 (한 번에 6개 지연)")
    parser.add_argument("--raw")
    parser.add_argument("--out")
    args = parser.parse_args()
    if not os.path.exists(args.server):
        print("build the server first")
        return 2

    cells = []
    for config in args.configs.split(","):
        for mode in args.modes.split(","):
            if config.startswith("F") and mode != "honest":
                continue  # 고정 상한 서버는 프로브를 보내지 않아서 응답 방식이 결과에 영향을 주지 못한다
            started = time.time()
            cell = run_cell(args.server, config, mode, args.warmup if config.startswith("A") else 0.0, args.repeat)
            cells.append(cell)
            print(f"[{config} {mode}] trials {len(cell['trials'])} observed cap {cell['observed_cap']} final {cell['log_final']} "
                  f"({time.time() - started:.0f}s)", file=sys.stderr, flush=True)
    table, verdicts = summarize(cells)
    text = table + "\n\n" + "\n".join(f"- {'PASS' if ok else 'FAIL'}: {name}" for name, ok in verdicts)
    print(text)
    if args.out:
        with open(args.out, "w", encoding="utf-8") as f:
            f.write(text + "\n")
    if args.raw:
        with open(args.raw, "w", encoding="utf-8") as f:
            json.dump(cells, f, ensure_ascii=False, indent=1)
    return 0 if all(ok for _, ok in verdicts) else 1


if __name__ == "__main__":
    sys.exit(main())
