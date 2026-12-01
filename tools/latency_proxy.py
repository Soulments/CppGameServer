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
"""

import argparse
import asyncio
import random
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


async def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--listen", type=int, required=True, help="프록시가 받을 포트")
    parser.add_argument("--target", type=int, required=True, help="실제 서버 포트")
    parser.add_argument("--target-host", default="127.0.0.1")
    parser.add_argument("--delay-ms", type=float, default=60.0, help="편도 지연 (왕복은 이 값의 2배)")
    parser.add_argument("--jitter-ms", type=float, default=0.0, help="지연에 더해지는 0 ~ 이 값의 난수")
    parser.add_argument("--loss-percent", type=float, default=0.0, help="데이터 덩어리가 손실로 간주되어 재전송 대기(--rto-ms)만큼 더 지연될 확률 (%%)")
    parser.add_argument("--rto-ms", type=float, default=200.0, help="손실 시 추가 지연 (TCP 재전송 대기)")
    parser.add_argument("--seed", type=int, default=1)
    args = parser.parse_args()

    delay, jitter = args.delay_ms / 1000.0, args.jitter_ms / 1000.0
    server = await asyncio.start_server(
        lambda r, w: handle(r, w, args.target_host, args.target, delay, jitter, args.seed, args.loss_percent / 100.0, args.rto_ms / 1000.0),
        "127.0.0.1",
        args.listen,
    )
    print(f"latency proxy 127.0.0.1:{args.listen} -> {args.target_host}:{args.target}, "
          f"one-way delay {args.delay_ms:g}ms + 0~{args.jitter_ms:g}ms jitter"
          + (f", simulated loss {args.loss_percent:g}% (+{args.rto_ms:g}ms retransmission wait)" if args.loss_percent > 0 else ""), flush=True)
    async with server:
        await server.serve_forever()


if __name__ == "__main__":
    try:
        asyncio.run(main())
    except KeyboardInterrupt:
        pass
