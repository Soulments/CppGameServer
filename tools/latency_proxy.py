#!/usr/bin/env python3
"""지연(과 지터)을 넣는 TCP 프록시.

클라이언트와 서버 사이에 두면 양방향 모두에 편도 지연이 더해진다. 클라이언트 예측처럼 지연이 있어야 의미가 보이는
기능을 시험하거나(Unity 클라이언트의 접속 주소를 프록시 포트로 바꾼다), 테스트에서 네트워크 지연을 재현하는 데 쓴다.

    python3 tools/latency_proxy.py --listen 7778 --target 7777 --delay-ms 60 --jitter-ms 20

- 각 방향의 데이터는 "도착한 시각 + delay + 0~jitter 의 난수" 이후에 전달된다. TCP 처럼 순서는 유지하므로 앞선 데이터보다
  먼저 나가지 않는다 (지터가 크면 데이터가 뭉쳐서 나갈 수 있다).
- 패킷 손실: 이 프록시는 TCP 위에서 동작하므로 데이터가 실제로 사라지지는 않는다 (TCP 가 재전송해서 반드시 도착한다).
  애플리케이션이 겪는 것은 "손실 -> 재전송 대기 -> 뒤따르는 데이터도 줄줄이 지연(head-of-line blocking)"이다.
  --loss-percent 로 데이터 덩어리(read 한 번 = 보통 패킷 1~몇 개)마다 그 확률로 --rto-ms(기본 200ms, 리눅스 TCP 의 최소 재전송 대기)만큼
  추가로 지연시킨다. 순서는 유지하므로 뒤따르는 데이터도 함께 밀린다. 실제 네트워크의 손실 패턴(빠른 재전송, 연속 손실)과는 다르다.
- --udp 를 주면 같은 번호의 UDP 포트도 열어 서버의 UDP 포트로 중계한다 (스냅샷을 UDP 로 받는 클라이언트용). 데이터그램마다
  같은 지연 + 지터를 더하고 (지터가 크면 순서가 바뀐다, UDP 이므로 순서를 맞춰 주지 않는다), --udp-loss-percent
  (기본값은 --loss-percent) 확률로 정말로 버린다. TCP 쪽 손실은 위처럼 "재전송 대기"로만 흉내 내지만 UDP 쪽 손실은 실제 폐기다.
  클라이언트 주소마다 서버로 가는 소켓을 따로 두어 서버가 클라이언트별 주소를 구분할 수 있게 한다.
  --udp 를 주지 않으면 UDP 포트를 열지 않는다 (같은 포트에 다른 UDP 중계기를 두는 테스트가 있다).
- 실제 손실은 tc netem 이 가장 정확하다. 이 프록시는 netem 을 쓸 수 없는 환경(CI, Windows, 일부 컨테이너)을 위한 것이다.
"""

import argparse
import asyncio
import random
import signal
import time


async def pump(reader, writer, delay, jitter, rng, loss=0.0, rto=0.2, counters=None):
    queue = asyncio.Queue()

    async def sender():
        try:
            while True:
                item = await queue.get()
                if item is None:
                    break
                due, data = item
                wait = due - time.monotonic()
                if wait > 0:
                    await asyncio.sleep(wait)
                writer.write(data)
                await writer.drain()
        except (ConnectionError, OSError):
            pass
        finally:
            try:
                writer.close()
            except OSError:
                pass

    task = asyncio.create_task(sender())
    last_due = 0.0
    try:
        while True:
            data = await reader.read(65536)
            if not data:
                break
            extra = 0.0
            if loss > 0.0 and rng.random() < loss:
                extra = rto  # 손실로 보고 재전송 대기만큼 지연 (뒤따르는 데이터도 순서 때문에 함께 밀린다)
                if counters is not None:
                    counters["lost"] = counters.get("lost", 0) + 1
            if counters is not None:
                counters["chunks"] = counters.get("chunks", 0) + 1
            due = max(time.monotonic() + delay + rng.uniform(0.0, jitter) + extra, last_due)
            last_due = due
            await queue.put((due, data))
    except (ConnectionError, OSError):
        pass
    finally:
        await queue.put(None)
        await task


async def handle(client_reader, client_writer, target_host, target_port, delay, jitter, seed, loss=0.0, rto=0.2):
    try:
        server_reader, server_writer = await asyncio.open_connection(target_host, target_port)
    except OSError as e:
        print(f"cannot reach {target_host}:{target_port}: {e}")
        client_writer.close()
        return

    rng = random.Random(seed)
    counters = {}
    up = asyncio.create_task(pump(client_reader, server_writer, delay, jitter, rng, loss, rto, counters))
    down = asyncio.create_task(pump(server_reader, client_writer, delay, jitter, rng, loss, rto, counters))
    # 한쪽이 끝나면 다른 쪽도 정리한다
    await asyncio.wait({up, down}, return_when=asyncio.FIRST_COMPLETED)
    for task in (up, down):
        task.cancel()
    for writer in (client_writer, server_writer):
        try:
            writer.close()
        except OSError:
            pass
    if loss > 0.0:
        print(f"connection closed: {counters.get('lost', 0)} of {counters.get('chunks', 0)} chunks delayed by the simulated loss", flush=True)


class UdpRelay(asyncio.DatagramProtocol):
    """클라이언트가 보는 UDP 포트. 클라이언트 주소마다 서버로 가는 소켓(Upstream)을 하나씩 만든다."""

    IDLE_SECONDS = 60.0  # 이 시간 동안 양방향 모두 데이터가 없는 클라이언트의 중계를 닫는다

    def __init__(self, target, delay, jitter, loss, seed, idle_seconds=IDLE_SECONDS):
        self.target = target
        self.idle_seconds = idle_seconds
        self.delay, self.jitter, self.loss = delay, jitter, loss
        self.rng = random.Random(seed)
        self.transport = None
        self.upstreams = {}  # 클라이언트 주소 -> [Upstream 프로토콜, 마지막 활동 시각 (어느 방향이든)]
        self.stats = {"up": 0, "up_lost": 0, "down": 0, "down_lost": 0}

    def connection_made(self, transport):
        self.transport = transport

    def schedule(self, send, key):
        """손실이면 버리고, 아니면 delay + 0~jitter 뒤에 send() 를 부른다. 지터 때문에 순서가 바뀔 수 있다."""
        self.stats[key] += 1
        if self.loss > 0.0 and self.rng.random() < self.loss:
            self.stats[key + "_lost"] += 1
            return
        asyncio.get_running_loop().call_later(max(0.0, self.delay + self.rng.uniform(0.0, self.jitter)), send)

    def datagram_received(self, data, addr):
        entry = self.upstreams.get(addr)
        if entry is None:
            entry = [Upstream(self, addr), 0.0]
            self.upstreams[addr] = entry
            asyncio.ensure_future(entry[0].open(self.target))
        entry[1] = time.monotonic()
        upstream = entry[0]
        self.schedule(lambda: upstream.send(data), "up")

    def forward_to_client(self, data, addr):
        entry = self.upstreams.get(addr)
        if entry is not None:
            entry[1] = time.monotonic()  # 받기만 하는 클라이언트도 활동 중으로 본다
        self.schedule(lambda: self.transport.sendto(data, addr), "down")

    def sweep(self):
        now = time.monotonic()
        for addr in [a for a, (_, last) in self.upstreams.items() if now - last > self.idle_seconds]:
            self.upstreams.pop(addr)[0].close()

    def summary(self):
        s = self.stats
        return (f"UDP relay: client->server {s['up']} datagrams ({s['up_lost']} dropped), "
                f"server->client {s['down']} datagrams ({s['down_lost']} dropped)")

    def close(self):
        for upstream, _ in self.upstreams.values():
            upstream.close()
        self.upstreams.clear()
        if self.transport:
            self.transport.close()


class Upstream(asyncio.DatagramProtocol):
    """서버 UDP 포트로 연결된 소켓 하나 (클라이언트 하나에 대응)."""

    def __init__(self, relay, client_addr):
        self.relay, self.client_addr = relay, client_addr
        self.transport = None
        self.pending = []

    async def open(self, target):
        loop = asyncio.get_running_loop()
        try:
            self.transport, _ = await loop.create_datagram_endpoint(lambda: self, remote_addr=target)
        except OSError as e:
            print(f"cannot open a UDP socket to {target[0]}:{target[1]}: {e}", flush=True)
            self.relay.upstreams.pop(self.client_addr, None)
            return
        for data in self.pending:
            self.transport.sendto(data)
        self.pending.clear()

    def send(self, data):
        if self.transport is None:
            self.pending.append(data)
        else:
            self.transport.sendto(data)

    def datagram_received(self, data, addr):
        self.relay.forward_to_client(data, self.client_addr)

    def error_received(self, exc):
        pass  # 서버가 꺼져 있거나 포트가 닫혀 있다. 클라이언트가 보기에는 응답이 없을 뿐이다

    def close(self):
        if self.transport:
            self.transport.close()


async def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--listen", type=int, required=True, help="프록시가 받을 포트")
    parser.add_argument("--target", type=int, required=True, help="실제 서버 포트")
    parser.add_argument("--target-host", default="127.0.0.1")
    parser.add_argument("--delay-ms", type=float, default=60.0, help="편도 지연 (왕복은 이 값의 2배)")
    parser.add_argument("--jitter-ms", type=float, default=0.0, help="지연에 더해지는 0 ~ 이 값의 난수")
    parser.add_argument("--loss-percent", type=float, default=0.0, help="데이터 덩어리가 손실로 간주되어 재전송 대기(--rto-ms)만큼 더 지연될 확률 (%%)")
    parser.add_argument("--rto-ms", type=float, default=200.0, help="손실 시 추가 지연 (TCP 재전송 대기)")
    parser.add_argument("--udp", action="store_true", help="같은 번호의 UDP 포트도 열어 서버의 UDP 포트(--target 과 같은 번호)로 중계한다")
    parser.add_argument("--udp-loss-percent", type=float, default=None, help="UDP 데이터그램을 실제로 버릴 확률 (%%). 기본값은 --loss-percent")
    parser.add_argument("--udp-idle-seconds", type=float, default=UdpRelay.IDLE_SECONDS, help="양방향 모두 이 시간 동안 데이터가 없는 UDP 클라이언트의 중계를 닫는다")
    parser.add_argument("--seed", type=int, default=1)
    args = parser.parse_args()

    delay, jitter = args.delay_ms / 1000.0, args.jitter_ms / 1000.0
    server = await asyncio.start_server(
        lambda r, w: handle(r, w, args.target_host, args.target, delay, jitter, args.seed, args.loss_percent / 100.0, args.rto_ms / 1000.0),
        "127.0.0.1",
        args.listen,
    )
    relay = None
    if args.udp:
        udp_loss = (args.loss_percent if args.udp_loss_percent is None else args.udp_loss_percent) / 100.0
        loop = asyncio.get_running_loop()
        _, relay = await loop.create_datagram_endpoint(
            lambda: UdpRelay((args.target_host, args.target), delay, jitter, udp_loss, args.seed + 1000, args.udp_idle_seconds),
            local_addr=("127.0.0.1", args.listen))
    print(f"latency proxy 127.0.0.1:{args.listen} -> {args.target_host}:{args.target}, "
          f"one-way delay {args.delay_ms:g}ms + 0~{args.jitter_ms:g}ms jitter"
          + (f", simulated loss {args.loss_percent:g}% (+{args.rto_ms:g}ms retransmission wait)" if args.loss_percent > 0 else "")
          + (f", UDP relay on the same port (datagram loss {udp_loss * 100:g}%)" if relay else ""), flush=True)
    # SIGTERM 으로 끝낼 때도 정리하고 UDP 통계를 출력한다 (Windows 는 시그널 핸들러를 못 달아서 건너뛴다)
    stop = asyncio.Event()
    try:
        asyncio.get_running_loop().add_signal_handler(signal.SIGTERM, stop.set)
    except (NotImplementedError, ValueError, AttributeError):
        pass
    sweep_every = max(0.05, min(10.0, args.udp_idle_seconds / 2.0))
    try:
        async with server:
            while not stop.is_set():
                try:
                    await asyncio.wait_for(stop.wait(), timeout=sweep_every)
                except asyncio.TimeoutError:
                    if relay is not None:
                        relay.sweep()
    finally:
        if relay is not None:
            print(relay.summary(), flush=True)
            relay.close()


if __name__ == "__main__":
    try:
        asyncio.run(main())
    except KeyboardInterrupt:
        pass
