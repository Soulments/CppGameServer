#!/usr/bin/env python3
"""스냅샷 전송 비교: 같은 네트워크 조건에서 스냅샷을 TCP 로 받을 때와 UDP 로 받을 때를 나란히 잰다.

사용법 (먼저 서버와 클라이언트 테스트를 빌드한다):
    cmake --build build
    dotnet build tools/client-tests -c Release
    python3 tools/measure_transport.py --server build/cppgameserver --method sim [--only direct,rtt100] [--reps 3] [--out result.md]
    sudo python3 tools/measure_transport.py --server build/cppgameserver --method nft   # 리눅스 + root + nft

--method 는 손실을 만드는 방법이다 (지연은 두 방법 모두 tools/latency_proxy.py 가 넣는다. 이 환경에는 tc netem 이 없다).
  sim  프록시가 모두 흉내 낸다. UDP 손실은 데이터그램을 실제로 버리지만, TCP 손실은 데이터가 사라지지 않고
       "재전송 대기(200ms) + 뒤따르는 데이터 지연"으로만 흉내 낸다 (실제 TCP 의 재전송 동작이 아니다). 어느 OS 에서나 돈다.
  nft  리눅스 nftables 가 클라이언트 쪽 포트(프록시 포트)의 패킷을 양방향으로 실제로 버린다. TCP 도 진짜 커널 재전송을 겪는다.
       다만 지연은 그 뒤(프록시)에 붙으므로 손실 구간의 왕복이 거의 0이다. 재전송이 실제 100ms 경로보다 빨리 일어나서 TCP 에 유리하다.
       CI 에서는 돌지 않는다 (root 와 nft 가 필요하다).
두 방법 모두 근사다. 어느 쪽이 실제 네트워크의 상한이나 하한인지는 이 측정만으로 알 수 없다 (B 도 실제 재전송 대기보다 짧거나
연속 손실이 없어서 TCP 에 유리할 수 있다). 그래서 두 결과를 나란히 보고 방향이 같은지만 본다.

조건: 이름, 편도 지연(ms), 지터(ms), 방향별 손실(%). 조건×전송(tcp, udp)마다 --reps 번 재고, 반복마다 서버를 새로 띄운다.
TCP 서버는 UDP 를 끈 서버(같은 빌드, udp 인자 0), UDP 서버는 켠 서버다. 결과는 반복 사이의 중앙값이고 (최댓값 계열은 최댓값) 한 번이 약 30초 걸린다.
UDP 쪽은 UDP 가 끝까지 Active 였고 TCP 로 스냅샷이 오지 않은 실행만 쓴다 (아닌 실행은 제외하고 이유를 출력한다).
"""

import argparse
import atexit
import os
import re
import shutil
import signal
import statistics
import subprocess
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from testlib import ServerProcess, free_port  # noqa: E402

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
CLIENT = os.path.join(ROOT, "tools", "client-tests", "bin", "Release", "net8.0", "ClientTests.dll")
PROXY = os.path.join(ROOT, "tools", "latency_proxy.py")
NFT_TABLE = "cppgs_measure_loss"

# 이름, 편도 지연(ms), 지터(ms), 방향별 손실(%), 설명
CONDITIONS = [
    ("direct", 0, 0, 0.0, "프록시 없음 (루프백)"),
    ("rtt100", 50, 10, 0.0, "왕복 약 100ms"),
    ("rtt100-loss2", 50, 10, 2.0, "왕복 100ms + 손실 2% (방향별)"),
    ("rtt100-loss5", 50, 10, 5.0, "왕복 100ms + 손실 5% (방향별)"),
]

LINE = re.compile(r"^MEASURE (\w+)=(\S+)$")
# 반복 사이에서 중앙값 대신 최댓값을 쓰는 값 (최악의 경우를 보여 주는 지표)
WORST_CASE = ("snapshot_gap_max_ms", "snapshot_burst_max", "prediction_max_correction", "prediction_max_frame_jump")


def nft_available():
    return sys.platform.startswith("linux") and shutil.which("nft") is not None and hasattr(os, "geteuid") and os.geteuid() == 0


def nft_apply(port, loss_percent):
    """클라이언트가 보는 포트(프록시 포트)로 들어오는 TCP/UDP 패킷을 양방향으로 loss_percent% 확률로 버린다 (SYN/ACK 포함, 실제 네트워크처럼)."""
    n = int(round(loss_percent))
    rules = []
    for proto in ("tcp", "udp"):
        for side in ("dport", "sport"):  # 클라이언트 -> 프록시, 프록시 -> 클라이언트
            rules.append(f'    iifname "lo" {proto} {side} {port} numgen random mod 100 < {n} counter drop')
    text = f"table inet {NFT_TABLE} {{\n  chain input {{\n    type filter hook input priority -100; policy accept;\n" + "\n".join(rules) + "\n  }\n}\n"
    subprocess.run(["nft", "-f", "-"], input=text, text=True, check=True)


def nft_dropped():
    """규칙별로 실제로 버린 패킷 수 (예: "tcp dport 17951: 12"). 손실이 정말 적용됐는지 확인하는 데 쓴다."""
    listing = subprocess.run(["nft", "list", "table", "inet", NFT_TABLE], capture_output=True, text=True).stdout
    return ", ".join(f"{m.group(1)} {m.group(2)} {m.group(3)}: {m.group(4)}" for m in
                     re.finditer(r"(tcp|udp) (dport|sport) (\d+) .*?counter packets (\d+)", listing))


def nft_clear():
    subprocess.run(["nft", "delete", "table", "inet", NFT_TABLE], capture_output=True)


def stop_proxy(proxy):
    """프록시를 SIGTERM 으로 끝내고(정리하면서 UDP 통계를 출력한다), 통계가 있으면 보여 준다. 안 끝나면 죽인다."""
    try:
        proxy.terminate()
        output, _ = proxy.communicate(timeout=5)
        for line in output.splitlines():
            if line.startswith("UDP relay:"):
                print(f"    {line}", file=sys.stderr, flush=True)
    except subprocess.TimeoutExpired:
        proxy.kill()
        proxy.wait()


def run_once(server_path, transport, delay, jitter, loss, method, seed, snapshot_seconds):
    """한 번 잰다. 돌려주는 값: (MEASURE 값 dict, 실패한 검사 목록)."""
    port = free_port()
    server = ServerProcess(server_path, port, 60, extra_args=(4, 1 if transport == "udp" else 0))
    proxy = None
    target = port
    nft_on = False
    try:
        server.wait_ready()
        if delay > 0 or loss > 0:
            proxy_port = free_port()
            args = [sys.executable, PROXY, "--listen", str(proxy_port), "--target", str(port), "--delay-ms", str(delay),
                    "--jitter-ms", str(jitter), "--seed", str(seed)]
            if transport == "udp":
                args.append("--udp")
            if method == "sim" and loss > 0:
                args += ["--loss-percent", str(loss)]
            proxy = subprocess.Popen(args, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
            proxy.stdout.readline()
            target = proxy_port
            if method == "nft" and loss > 0:
                nft_apply(proxy_port, loss)
                nft_on = True
        result = subprocess.run(["dotnet", CLIENT, "measure-transport", str(target), transport, str(snapshot_seconds)],
                                capture_output=True, text=True, timeout=300)
    finally:
        if nft_on:
            print(f"    nft dropped packets: {nft_dropped()}", file=sys.stderr, flush=True)
            nft_clear()
        if proxy:
            stop_proxy(proxy)
        server.stop()
    values = {}
    for line in result.stdout.splitlines():
        m = LINE.match(line.strip())
        if m:
            values[m.group(1)] = m.group(2)
    failures = [l for l in result.stdout.splitlines() if l.startswith("FAIL")]
    return values, failures


def aggregate(runs):
    """반복들의 값을 하나로 합친다. 숫자가 아닌 값(nan)은 건너뛴다."""
    merged = {}
    keys = set()
    for r in runs:
        keys.update(r)
    for key in keys:
        numbers = []
        for r in runs:
            try:
                v = float(r[key])
            except (KeyError, ValueError):
                continue
            if v == v:  # nan 제외
                numbers.append(v)
        if numbers:
            merged[key] = max(numbers) if key in WORST_CASE else statistics.median(numbers)
    return merged


def num(values, key, digits=0):
    v = values.get(key)
    return "-" if v is None else f"{v:.{digits}f}"


def table(rows):
    out = ["| 조건 | 전송 | 도착 간격 p50 / p99 / 최대 (ms) | 한 번에 도착한 최대 스냅샷 수 | 받은 스냅샷 (%) | 외삽 프레임 (%) | 예측 보정 / 일치 | 스냅 | 최대 보정 (유닛) | 최대 프레임 점프 (유닛) | 앵커 추정 / 틱 공백 |",
           "| --- | --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |"]
    for name, transport, v, used, failed in rows:
        label = transport.upper() + ("" if not failed else f" (실패 {failed}회 제외)")
        if v is None:
            out.append(f"| {name} | {label} | 측정 실패 | | | | | | | | |")
            continue
        extra = ""
        if transport == "udp" and v.get("udp_active", 1) < 1:
            label += " (UDP 연결 안 됨, TCP 로 측정)"
        out.append(
            f"| {name} | {label} | {num(v, 'snapshot_gap_p50_ms')} / {num(v, 'snapshot_gap_p99_ms')} / {num(v, 'snapshot_gap_max_ms')} | "
            f"{num(v, 'snapshot_burst_max')} | {num(v, 'snapshot_received_percent', 1)} | {num(v, 'extrapolating_frames_percent', 1)} | "
            f"{num(v, 'prediction_corrections')} / {num(v, 'prediction_agreements')} | {num(v, 'prediction_snaps')} | "
            f"{num(v, 'prediction_max_correction', 2)} | {num(v, 'prediction_max_frame_jump', 2)} | "
            f"{num(v, 'prediction_anchor_guessed')} / {num(v, 'prediction_gaps')}{extra} |")
    return out


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--server", required=True)
    parser.add_argument("--method", choices=("sim", "nft", "both"), default="sim")
    parser.add_argument("--only", help="쉼표로 구분한 조건 이름만 실행")
    parser.add_argument("--reps", type=int, default=3, help="조건×전송마다 반복할 횟수 (중앙값을 쓴다)")
    parser.add_argument("--seconds", type=float, default=15.0, help="스냅샷 도착 간격을 재는 시간 (초)")
    parser.add_argument("--out", help="결과 표를 파일로도 저장")
    args = parser.parse_args()

    if not os.path.exists(args.server) or not os.path.exists(CLIENT):
        print("build the server and tools/client-tests first (see the usage at the top of this file)")
        return 2
    methods = ["sim", "nft"] if args.method == "both" else [args.method]
    if "nft" in methods:
        if not nft_available():
            print("--method nft needs Linux, root and the nft command; use --method sim here")
            return 2
        nft_clear()
        atexit.register(nft_clear)
    selected = set(args.only.split(",")) if args.only else None
    # SIGTERM 으로 끝나도 finally 와 atexit(nft 규칙 삭제, 서버·프록시 정리)이 돌게 한다
    signal.signal(signal.SIGTERM, lambda *_: sys.exit(143))

    out = []
    any_failed = False
    for method in methods:
        title = {"sim": "프록시 시뮬레이션 (UDP 는 실제 폐기, TCP 손실은 재전송 대기 지연으로 흉내)",
                 "nft": "nftables 실제 패킷 폐기 (TCP 도 커널 재전송을 겪음, 지연은 손실 구간 뒤에 추가)"}[method]
        rows = []
        for name, delay, jitter, loss, description in CONDITIONS:
            if selected and name not in selected:
                continue
            # 손실이 없는 조건은 두 방법이 같으므로 sim 에서만 잰다
            if method == "nft" and loss == 0 and "sim" in methods:
                continue
            for transport in ("tcp", "udp"):
                runs, failed = [], 0
                started = time.time()
                for rep in range(args.reps):
                    values, failures = run_once(args.server, transport, delay, jitter, loss, method, rep + 1, args.seconds)
                    reason = None
                    if failures:
                        reason = failures[:2]
                    elif not values:
                        reason = "no output"
                    elif transport == "udp" and values.get("udp_active") != "1":
                        reason = "udp never became active"
                    elif transport == "udp" and values.get("udp_active_at_end") != "1":
                        reason = "udp fell back to tcp during the measurement"
                    elif transport == "udp" and float(values.get("snapshots_from_tcp", "0")) > 0:
                        reason = "snapshots arrived over tcp during the udp measurement"
                    if reason:
                        failed += 1
                        print(f"  [{method} {name} {transport} rep {rep + 1}] excluded: {reason}", file=sys.stderr, flush=True)
                        continue
                    runs.append(values)
                any_failed |= failed > 0
                merged = aggregate(runs) if runs else None
                rows.append((name, transport, merged, len(runs), failed))
                print(f"[{method} {name} {transport}] {len(runs)}/{args.reps} runs in {time.time() - started:.0f}s", file=sys.stderr, flush=True)
        out.append(f"### 방법: {method} — {title}\n")
        out.extend(table(rows))
        out.append("")
    text = "\n".join(out)
    print(text)
    if args.out:
        with open(args.out, "w", encoding="utf-8") as f:
            f.write(text + "\n")
    return 1 if any_failed else 0


if __name__ == "__main__":
    sys.exit(main())
