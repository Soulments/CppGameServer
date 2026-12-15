#!/usr/bin/env python3
"""지연·손실 프록시(tools/latency_proxy.py) 자체의 검증. 측정 도구가 정확해야 측정 결과를 믿을 수 있다.

사용법:  python3 tools/test_proxy.py --server build/cppgameserver

서버에 Ping 을 보내고 Pong 이 돌아오는 시간으로 확인한다.
  - 프록시 없음:   왕복이 짧다 (기준값)
  - 편도 50ms:     왕복이 100ms 이상이고 지나치게 크지 않다
  - 손실 100%:     모든 덩어리가 양방향으로 재전송 대기만큼 늦는다 (왕복 >= 2 * rto)
  - 손실 30%:      일부만 늦고, 순서는 유지된다 (TCP 처럼 뒤따르는 데이터가 앞지르지 못한다)
  - --udp:         같은 번호의 UDP 포트로 UdpHello 를 보내 UdpHelloAck 가 돌아오는 시간으로 확인한다.
                   지연이 양방향에 들어가고, 손실은 데이터그램을 실제로 버리며 (재전송 없음), --udp 가 없으면 UDP 포트가 열리지 않는다.
"""

import argparse
import os
import subprocess
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from testlib import (PING, PONG, ServerProcess, connect, free_port, login_with_token, pack, stream_for,  # noqa: E402
                     udp_expect_silence, udp_handshake, udp_recv, udp_hello, udp_socket)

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


def udp_round_trips(proxy_port, token, count):
    """UdpHello 를 count 번 보내 (응답을 받은 횟수, 왕복 시간 목록) 을 돌려준다. 응답이 없으면 0.6초 기다리고 다음으로 넘어간다."""
    udp = udp_socket()
    times = []
    try:
        for _ in range(count):
            sent = time.time()
            if udp_handshake(udp, proxy_port, token, timeout=0.6) is not None:
                times.append(time.time() - sent)
    finally:
        udp.close()
    return times


def new_token(port):
    """서버에 로그인해서 UDP 토큰을 받는다 (연결은 테스트가 끝날 때까지 유지해야 토큰이 살아 있다)."""
    sock = connect(port)
    result, _, token = login_with_token(sock, "px%d" % (time.time_ns() % 100000))
    assert token, "server must hand out a udp token"
    return sock, token


def test_udp_delay_is_applied_in_both_directions(port):
    proxy = Proxy(port, "--delay-ms", "50", "--udp")
    sock, token = new_token(port)
    try:
        times = udp_round_trips(proxy.port, token, 8)
        assert len(times) == 8, f"no loss configured, but only {len(times)} of 8 acks arrived"
        assert min(times) >= 0.098, f"round trip must include 2 x 50ms: min {min(times) * 1000:.0f}ms"
        assert max(times) < 0.16, f"too much extra delay: max {max(times) * 1000:.0f}ms"
    finally:
        sock.close()
        proxy.close()


def test_udp_loss_drops_datagrams_without_retransmission(port):
    proxy = Proxy(port, "--delay-ms", "5", "--udp", "--udp-loss-percent", "100")
    sock, token = new_token(port)
    try:
        udp = udp_socket()
        try:
            for _ in range(5):
                udp.sendto(udp_hello(token), ("127.0.0.1", proxy.port))
            assert udp_recv(udp, 0.6) is None, "100% loss: nothing may come back"
            udp_expect_silence(udp, 0.3)  # 지연된 재전송도 없다
        finally:
            udp.close()
    finally:
        sock.close()
        proxy.close()


def test_udp_loss_percent_defaults_to_loss_percent_and_is_per_direction(port):
    # 편도 손실 50% 라면 왕복 성공률은 25% 안팎이다 (보낼 때 한 번, 돌아올 때 한 번 판정)
    proxy = Proxy(port, "--delay-ms", "1", "--udp", "--loss-percent", "50", "--seed", "5")
    sock, token = new_token(port)
    try:
        times = udp_round_trips(proxy.port, token, 60)
        assert 4 <= len(times) <= 30, f"expected about 15 of 60 round trips to survive 50% loss each way, got {len(times)}"
    finally:
        sock.close()
        proxy.close()


def test_udp_port_is_closed_without_the_udp_option(port):
    proxy = Proxy(port, "--delay-ms", "5")
    sock, token = new_token(port)
    try:
        assert udp_round_trips(proxy.port, token, 2) == [], "without --udp the proxy must not open the UDP port"
    finally:
        sock.close()
        proxy.close()


def test_udp_reply_goes_back_to_the_sender_and_clients_are_separate(port):
    proxy = Proxy(port, "--delay-ms", "5", "--udp")
    sock_a, token_a = new_token(port)
    sock_b, token_b = new_token(port)
    try:
        a, b = udp_socket(), udp_socket()
        try:
            a.sendto(udp_hello(token_a), ("127.0.0.1", proxy.port))
            b.sendto(udp_hello(token_b), ("127.0.0.1", proxy.port))
            pa, pb = udp_recv(a, 1.0), udp_recv(b, 1.0)
            assert pa is not None and pb is not None, "both clients must get their own ack"
            assert pa[2][1] == proxy.port and pb[2][1] == proxy.port, "acks must come from the proxy port, not the server"
            assert pa[1] != pb[1], "each client must get the ack of its own token"
            udp_expect_silence(a, 0.2)
            udp_expect_silence(b, 0.2)
        finally:
            a.close()
            b.close()
    finally:
        sock_a.close()
        sock_b.close()
        proxy.close()


TESTS = [
    test_baseline_without_proxy,
    test_one_way_delay_is_applied_in_both_directions,
    test_full_loss_delays_every_chunk_by_the_retransmission_wait_each_way,
    test_partial_loss_delays_some_and_keeps_order,
    test_udp_delay_is_applied_in_both_directions,
    test_udp_loss_drops_datagrams_without_retransmission,
    test_udp_loss_percent_defaults_to_loss_percent_and_is_per_direction,
    test_udp_port_is_closed_without_the_udp_option,
    test_udp_reply_goes_back_to_the_sender_and_clients_are_separate,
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
