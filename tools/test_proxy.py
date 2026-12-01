#!/usr/bin/env python3
"""지연·손실 프록시(tools/latency_proxy.py) 자체의 검증. 측정 도구가 정확해야 측정 결과를 믿을 수 있다.

사용법:  python3 tools/test_proxy.py --server build/cppgameserver

서버에 Ping 을 보내고 Pong 이 돌아오는 시간으로 확인한다.
  - 프록시 없음:   왕복이 짧다 (기준값)
  - 편도 50ms:     왕복이 100ms 이상이고 지나치게 크지 않다
  - 손실 100%:     모든 덩어리가 양방향으로 재전송 대기만큼 늦는다 (왕복 >= 2 * rto)
  - 손실 30%:      일부만 늦고, 순서는 유지된다 (TCP 처럼 뒤따르는 데이터가 앞지르지 못한다)
"""

import argparse
import os
import subprocess
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from testlib import PING, PONG, ServerProcess, connect, free_port, pack, stream_for  # noqa: E402

PROXY = os.path.join(os.path.dirname(os.path.abspath(__file__)), "latency_proxy.py")


class Proxy:
    def __init__(self, target, *extra):
        self.port = free_port()
        self.proc = subprocess.Popen(
            [sys.executable, PROXY, "--listen", str(self.port), "--target", str(target), *extra],
            stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
        self.proc.stdout.readline()  # 시작 메시지 (리슨 준비 완료)

    def close(self):
        self.proc.kill()
        self.proc.wait()


def round_trips(port, count, spacing=0.0):
    """Ping 을 count 번 보내고 (순서대로 돌아온 payload 가 맞는지, 왕복 시간 목록) 을 돌려준다."""
    sock = connect(port)
    stream = stream_for(sock)
    times, in_order = [], True
    try:
        for i in range(count):
            payload = i.to_bytes(4, "little")
            sent = time.time()
            sock.sendall(pack(PING, payload))
            packet = stream.read_packet(5.0)
            if packet is None or packet[0] != PONG or packet[1] != payload:
                in_order = False
                break
            times.append(time.time() - sent)
            if spacing:
                time.sleep(spacing)
    finally:
        sock.close()
    return in_order, times


def test_baseline_without_proxy(port):
    ok, times = round_trips(port, 10)
    assert ok and max(times) < 0.05, times


def test_one_way_delay_is_applied_in_both_directions(port):
    proxy = Proxy(port, "--delay-ms", "50")
    try:
        ok, times = round_trips(proxy.port, 10)
        assert ok, "pongs came back wrong or out of order"
        assert min(times) >= 0.098, f"round trip must include 2 x 50ms: min {min(times) * 1000:.0f}ms"
        assert max(times) < 0.15, f"too much extra delay: max {max(times) * 1000:.0f}ms"
    finally:
        proxy.close()


def test_full_loss_delays_every_chunk_by_the_retransmission_wait_each_way(port):
    proxy = Proxy(port, "--delay-ms", "10", "--loss-percent", "100", "--rto-ms", "150")
    try:
        ok, times = round_trips(proxy.port, 4)
        assert ok
        assert min(times) >= 0.32, f"each direction waits rto: min {min(times) * 1000:.0f}ms"  # 2 x (10 + 150)
        assert max(times) < 0.5, f"max {max(times) * 1000:.0f}ms"
    finally:
        proxy.close()


def test_partial_loss_delays_some_and_keeps_order(port):
    proxy = Proxy(port, "--delay-ms", "10", "--loss-percent", "30", "--rto-ms", "100", "--seed", "7")
    try:
        ok, times = round_trips(proxy.port, 40, spacing=0.01)
        assert ok, "pongs came back wrong or out of order"
        slow = sum(1 for t in times if t > 0.12)
        fast = sum(1 for t in times if t < 0.08)
        assert slow >= 5, f"some round trips must hit the simulated loss: {slow} slow"
        assert fast >= 5, f"most should not: {fast} fast"
    finally:
        proxy.close()


TESTS = [
    test_baseline_without_proxy,
    test_one_way_delay_is_applied_in_both_directions,
    test_full_loss_delays_every_chunk_by_the_retransmission_wait_each_way,
    test_partial_loss_delays_some_and_keeps_order,
]


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--server", required=True)
    args = parser.parse_args()

    if not os.path.exists(args.server):
        print(f"server binary not found: {args.server}")
        return 2
    port = free_port()
    server = ServerProcess(args.server, port, 30)
    failed = 0
    try:
        server.wait_ready()
        for test in TESTS:
            try:
                test(port)
                print(f"PASS  {test.__name__}")
            except Exception as e:  # noqa: BLE001
                failed += 1
                print(f"FAIL  {test.__name__}: {e!r}")
    finally:
        server.stop()
    print("\nall tests passed (latency proxy)" if not failed else f"\n{failed} test(s) failed (latency proxy)")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
