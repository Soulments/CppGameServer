#!/usr/bin/env python3
"""지연(과 지터)을 넣는 TCP 프록시.

클라이언트와 서버 사이에 두면 양방향 모두에 편도 지연이 더해진다. 클라이언트 예측처럼 지연이 있어야 의미가 보이는
기능을 시험하거나(Unity 클라이언트의 접속 주소를 프록시 포트로 바꾼다), 테스트에서 네트워크 지연을 재현하는 데 쓴다.

    python3 tools/latency_proxy.py --listen 7778 --target 7777 --delay-ms 60 --jitter-ms 20

- 각 방향의 데이터는 "도착한 시각 + delay + 0~jitter 의 난수" 이후에 전달된다. TCP 처럼 순서는 유지하므로 앞선 데이터보다
  먼저 나가지 않는다 (지터가 크면 데이터가 뭉쳐서 나갈 수 있다).
- 패킷 손실은 흉내 내지 않는다. TCP 에서 손실은 재전송 지연으로 나타나므로, 필요하면 지터를 키워서 비슷한 정체를 만든다.
"""

import argparse
import asyncio
import random
import time


async def pump(reader, writer, delay, jitter, rng):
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
            due = max(time.monotonic() + delay + rng.uniform(0.0, jitter), last_due)
            last_due = due
            await queue.put((due, data))
    except (ConnectionError, OSError):
        pass
    finally:
        await queue.put(None)
        await task


async def handle(client_reader, client_writer, target_host, target_port, delay, jitter, seed):
    try:
        server_reader, server_writer = await asyncio.open_connection(target_host, target_port)
    except OSError as e:
        print(f"cannot reach {target_host}:{target_port}: {e}")
        client_writer.close()
        return

    rng = random.Random(seed)
    up = asyncio.create_task(pump(client_reader, server_writer, delay, jitter, rng))
    down = asyncio.create_task(pump(server_reader, client_writer, delay, jitter, rng))
    # 한쪽이 끝나면 다른 쪽도 정리한다
    await asyncio.wait({up, down}, return_when=asyncio.FIRST_COMPLETED)
    for task in (up, down):
        task.cancel()
    for writer in (client_writer, server_writer):
        try:
            writer.close()
        except OSError:
            pass


async def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--listen", type=int, required=True, help="프록시가 받을 포트")
    parser.add_argument("--target", type=int, required=True, help="실제 서버 포트")
    parser.add_argument("--target-host", default="127.0.0.1")
    parser.add_argument("--delay-ms", type=float, default=60.0, help="편도 지연 (왕복은 이 값의 2배)")
    parser.add_argument("--jitter-ms", type=float, default=0.0, help="지연에 더해지는 0 ~ 이 값의 난수")
    parser.add_argument("--seed", type=int, default=1)
    args = parser.parse_args()

    delay, jitter = args.delay_ms / 1000.0, args.jitter_ms / 1000.0
    server = await asyncio.start_server(
        lambda r, w: handle(r, w, args.target_host, args.target, delay, jitter, args.seed),
        "127.0.0.1",
        args.listen,
    )
    print(f"latency proxy 127.0.0.1:{args.listen} -> {args.target_host}:{args.target}, "
          f"one-way delay {args.delay_ms:g}ms + 0~{args.jitter_ms:g}ms jitter", flush=True)
    async with server:
        await server.serve_forever()


if __name__ == "__main__":
    try:
        asyncio.run(main())
    except KeyboardInterrupt:
        pass
