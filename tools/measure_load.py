#!/usr/bin/env python3
"""서버 부하 측정: 동시 접속자 수에 따른 틱 처리 시간, 스냅샷 도착 간격, 서버 CPU 사용률.

사용법:
    python3 tools/measure_load.py --server build/cppgameserver --clients 8,40,100,200 --seconds 10

접속자는 4명씩 방에 들어가 (방 정원) 서로 다른 방향으로 계속 움직인다 (입력을 바꿔 가며 보낸다).
- 틱 처리 시간: 서버가 종료할 때 남기는 "tick stats" 로그 (틱 1회 처리 + 스냅샷 직렬화·전송 호출까지. 예산은 50ms)
- 스냅샷 도착 간격: 클라이언트(이 스크립트)가 본 연속 스냅샷 사이의 시간. 20Hz 면 50ms 근처여야 한다.
  이 값에는 서버뿐 아니라 이 스크립트(파이썬 스레드)의 지연도 섞인다. 접속자가 많을수록 측정 쪽이 먼저 한계에 닿을 수 있다.
- CPU: 서버 프로세스가 쓴 CPU 시간 / 실제 경과 시간 (코어 1개 기준 %). 서버는 스레드 1개다.

로컬 루프백에서 한 대의 컴퓨터로 서버와 접속자를 같이 돌리므로 절대값이 아니라 접속자 수에 따른 변화를 보는 용도다.
"""

import argparse
import math
import os
import random
import re
import resource
import sys
import threading
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from testlib import (  # noqa: E402
    MOVE_INPUT,
    RESULT_OK,
    WORLD_SNAPSHOT,
    ServerProcess,
    connect,
    free_port,
    join_room,
    login,
    move_input,
    stream_for,
)

STATS_RE = re.compile(r"tick stats: (\d+) ticks, avg (\d+) us, max (\d+) us, slow\(>10ms\) (\d+), resyncs (\d+)")


def percentile(values, p):
    if not values:
        return 0.0
    ordered = sorted(values)
    index = min(len(ordered) - 1, max(0, math.ceil(p / 100.0 * len(ordered)) - 1))
    return ordered[index]


class Client(threading.Thread):
    def __init__(self, port, index, stop_at):
        super().__init__(daemon=True)
        self.port, self.index, self.stop_at = port, index, stop_at
        self.arrivals = []
        self.error = None
        self.ready = threading.Event()

    def run(self):
        try:
            sock = connect(self.port)
            result, _ = login(sock, f"load{self.index}")
            assert result == RESULT_OK, result
            result, _, _ = join_room(sock, 1 + self.index // 4)
            assert result == RESULT_OK, result
            stream = stream_for(sock)
            self.ready.set()
            rng = random.Random(self.index)
            seq, next_input = 0, 0.0
            while time.time() < self.stop_at:
                now = time.time()
                if now >= next_input:  # 0.3초마다 방향을 바꾼다
                    seq += 1
                    angle = rng.uniform(0, 2 * math.pi)
                    sock.sendall(move_input(seq, math.cos(angle), math.sin(angle)))
                    next_input = now + 0.3
                packet = stream.read_packet(0.2)
                if packet is not None and packet[0] == WORLD_SNAPSHOT:
                    self.arrivals.append(time.time())
            sock.close()
        except Exception as e:  # noqa: BLE001
            self.error = repr(e)
            self.ready.set()


def run_case(server_path, clients, seconds):
    port = free_port()
    server = ServerProcess(server_path, port, 30)
    server.wait_ready()
    before = resource.getrusage(resource.RUSAGE_CHILDREN)
    wall_start = time.time()
    stop_at = wall_start + seconds + 3.0  # 접속 시간 여유
    threads = [Client(port, i, stop_at) for i in range(clients)]
    for t in threads:
        t.start()
        time.sleep(0.002)
    for t in threads:
        t.ready.wait(10)
    for t in threads:
        t.join(seconds + 15)
    wall = time.time() - wall_start
    code, output = server.stop()
    after = resource.getrusage(resource.RUSAGE_CHILDREN)

    errors = [t.error for t in threads if t.error]
    gaps = []
    for t in threads:
        # 가입 직후와 종료 직전의 가장자리 1초를 빼고 본다
        arrivals = [a for a in t.arrivals if t.arrivals and t.arrivals[0] + 1.0 <= a <= stop_at - 1.0]
        gaps.extend((b - a) * 1000.0 for a, b in zip(arrivals, arrivals[1:]))
    match = STATS_RE.search(output)
    cpu = (after.ru_utime + after.ru_stime) - (before.ru_utime + before.ru_stime)
    return {
        "clients": clients,
        "errors": len(errors),
        "first_error": errors[0] if errors else "",
        "tick": tuple(int(g) for g in match.groups()) if match else None,
        "gap_p50": percentile(gaps, 50),
        "gap_p99": percentile(gaps, 99),
        "gap_max": max(gaps) if gaps else 0.0,
        "cpu_percent": 100.0 * cpu / wall if wall > 0 else 0.0,
        "exit": code,
    }


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--server", required=True)
    parser.add_argument("--clients", default="8,40,100,200", help="쉼표로 구분한 접속자 수 목록")
    parser.add_argument("--seconds", type=float, default=10.0)
    args = parser.parse_args()
    if not os.path.exists(args.server):
        print(f"server binary not found: {args.server}")
        return 2

    print("| 접속자 | 방 | 틱 처리 평균 | 틱 처리 최대 | 10ms 초과 틱 | 스냅샷 간격 p50 / p99 / 최대 (ms) | 서버 CPU | 오류 |")
    print("| ---: | ---: | ---: | ---: | ---: | --- | ---: | ---: |")
    failed = False
    for count in [int(x) for x in args.clients.split(",")]:
        r = run_case(args.server, count, args.seconds)
        tick = r["tick"]
        avg, mx, slow = (f"{tick[1]} µs", f"{tick[2]} µs", str(tick[3])) if tick else ("?", "?", "?")
        print(f"| {count} | {(count + 3) // 4} | {avg} | {mx} | {slow} | "
              f"{r['gap_p50']:.1f} / {r['gap_p99']:.1f} / {r['gap_max']:.1f} | {r['cpu_percent']:.1f}% | {r['errors']} |", flush=True)
        if r["errors"] or tick is None or r["exit"] != 0:
            failed = True
            print(f"  ! case failed: {r['first_error']} (exit {r['exit']})")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
