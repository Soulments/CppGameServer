#!/usr/bin/env python3
"""네트워크 조건별 측정: 서버와 지연·손실 프록시를 띄우고 클라이언트 측정(tools/client-tests 의 measure)을 돌려 표로 정리한다.

사용법 (먼저 서버와 클라이언트 테스트를 빌드한다):
    cmake --build build
    dotnet build tools/client-tests -c Release
    python3 tools/measure.py --server build/cppgameserver [--only direct,rtt100] [--out result.md]

조건 이름:값은 편도 지연(ms), 지터(ms), 손실(%). 프록시는 TCP 위에서 손실을 "재전송 대기 + 뒤따르는 데이터 지연"으로 흉내 낸다
(데이터가 실제로 사라지지는 않는다. tools/latency_proxy.py 참고). 조건마다 서버를 새로 띄워서 서로 영향을 주지 않는다.
한 조건에 1~2분이 걸린다.
"""

import argparse
import os
import re
import subprocess
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from testlib import ServerProcess, free_port  # noqa: E402

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
CLIENT = os.path.join(ROOT, "tools", "client-tests", "bin", "Release", "net8.0", "ClientTests.dll")
PROXY = os.path.join(ROOT, "tools", "latency_proxy.py")

# 이름, 편도 지연(ms), 지터(ms), 손실(%), 설명, 사거리 끝 여유(유닛), 서버 되감기 상한(틱), 지연 보상만 측정할지
# 여유가 작을수록 "화면에서는 사거리 안인데 서버 위치로는 밖"인 경계에 가까워서 상한 부족이 드러난다.
CONDITIONS = [
    ("direct", 0, 0, 0.0, "프록시 없음 (루프백)", 0.4, 4, False),
    ("rtt50", 25, 5, 0.0, "왕복 약 50ms (같은 지역)", 0.4, 4, False),
    ("rtt100", 50, 10, 0.0, "왕복 약 100ms", 0.4, 4, False),
    ("rtt200", 100, 15, 0.0, "왕복 약 200ms (먼 지역)", 0.4, 4, False),
    ("rtt100-loss2", 50, 10, 2.0, "왕복 100ms + 손실 2%", 0.4, 4, False),
    ("rtt100-loss5", 50, 10, 5.0, "왕복 100ms + 손실 5%", 0.4, 4, False),
    # 상한 비교: 사거리 끝 0.1유닛 안쪽에서 쏜다
    ("edge-rtt50-cap4", 25, 5, 0.0, "왕복 50ms, 서버 상한 4틱", 0.1, 4, True),
    ("edge-rtt100-cap4", 50, 10, 0.0, "왕복 100ms, 서버 상한 4틱", 0.1, 4, True),
    ("edge-rtt100-cap6", 50, 10, 0.0, "왕복 100ms, 서버 상한 6틱", 0.1, 6, True),
    ("edge-rtt200-cap4", 100, 15, 0.0, "왕복 200ms, 서버 상한 4틱", 0.1, 4, True),
    ("edge-rtt200-cap6", 100, 15, 0.0, "왕복 200ms, 서버 상한 6틱", 0.1, 6, True),
    ("edge-rtt200-cap8", 100, 15, 0.0, "왕복 200ms, 서버 상한 8틱", 0.1, 8, True),
    ("edge-rtt100-off", 50, 10, 0.0, "왕복 100ms, 지연 보상 끔 (상한 0)", 0.1, 0, True),
]

LINE = re.compile(r"^MEASURE (\w+)=(\S+)$")


def run_condition(server_path, name, delay, jitter, loss, margin, rewind, lag_only):
    port = free_port()
    server = ServerProcess(server_path, port, 30, extra_args=(rewind,))
    server.wait_ready()
    proxy = None
    target = port
    try:
        if delay > 0 or loss > 0:
            proxy_port = free_port()
            proxy = subprocess.Popen(
                [sys.executable, PROXY, "--listen", str(proxy_port), "--target", str(port), "--delay-ms", str(delay),
                 "--jitter-ms", str(jitter), "--loss-percent", str(loss), "--seed", "3"],
                stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
            proxy.stdout.readline()
            target = proxy_port
        command = ["dotnet", CLIENT, "measure", str(target), str(margin)] + (["lag-only"] if lag_only else [])
        result = subprocess.run(command, capture_output=True, text=True, timeout=600)
    finally:
        if proxy:
            proxy.kill()
            proxy.wait()
        code, _ = server.stop()
    values = {}
    for line in result.stdout.splitlines():
        m = LINE.match(line.strip())
        if m:
            values[m.group(1)] = m.group(2)
    failures = [l for l in result.stdout.splitlines() if l.startswith("FAIL")]
    return values, failures


def fmt(values, key, suffix="", default="-"):
    v = values.get(key)
    return default if v is None or v == "nan" else v + suffix


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--server", required=True)
    parser.add_argument("--only", help="쉼표로 구분한 조건 이름만 실행")
    parser.add_argument("--out", help="결과 표를 파일로도 저장")
    args = parser.parse_args()

    if not os.path.exists(args.server) or not os.path.exists(CLIENT):
        print("build the server and tools/client-tests first (see the usage at the top of this file)")
        return 2
    selected = set(args.only.split(",")) if args.only else None
    rows = []
    for name, delay, jitter, loss, description, margin, rewind, lag_only in CONDITIONS:
        if selected and name not in selected:
            continue
        started = time.time()
        values, failures = run_condition(args.server, name, delay, jitter, loss, margin, rewind, lag_only)
        rows.append((name, description, values, failures, lag_only))
        print(f"[{name}] done in {time.time() - started:.0f}s" + (f", {len(failures)} check failure(s): {failures[:2]}" if failures else ""),
              file=sys.stderr, flush=True)

    general = [r for r in rows if not r[4]]
    edge = [r for r in rows if r[4]]
    out = []
    if general:
        out.append("| 조건 | 설명 | 왕복(ms) | 입력→화면 예측 (ms) | 입력→화면 보간만 (ms) | 예측 보정 / 일치 | 스냅 | 최대 프레임 점프 (유닛) |")
        out.append("| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |")
        for name, description, v, _, _ in general:
            out.append(f"| {name} | {description} | {fmt(v, 'rtt_ms')} | {fmt(v, 'input_to_display_prediction_ms')} | "
                       f"{fmt(v, 'input_to_display_interpolation_only_ms')} | {fmt(v, 'prediction_corrections')} / {fmt(v, 'prediction_agreements')} | "
                       f"{fmt(v, 'prediction_snaps')} | {fmt(v, 'prediction_max_frame_jump')} |")
        out.append("")
        out.append("| 조건 | 스냅샷 도착 간격 p50 / p99 / 최대 (ms) | 한 번에 도착한 최대 스냅샷 수 | 외삽 프레임 (%) |")
        out.append("| --- | --- | ---: | ---: |")
        for name, _, v, _, _ in general:
            out.append(f"| {name} | {fmt(v, 'snapshot_gap_p50_ms')} / {fmt(v, 'snapshot_gap_p99_ms')} / {fmt(v, 'snapshot_gap_max_ms')} | "
                       f"{fmt(v, 'snapshot_burst_max')} | {fmt(v, 'extrapolating_frames_percent')} |")
        out.append("")
        out.append("| 조건 | 사거리 끝 0.4유닛 안쪽 공격 승인: view_tick 보냄 | view_tick 없음 | 필요한 되감기 틱 (중앙값 / 최대) | 상한(4틱)에 닿은 시도 | 준비 실패 |")
        out.append("| --- | ---: | ---: | ---: | ---: | ---: |")
        for name, _, v, _, _ in general:
            t = fmt(v, "lag_trials_per_mode", default="?")
            out.append(f"| {name} | {fmt(v, 'lag_hits_with_view_tick')} / {t} | {fmt(v, 'lag_hits_without_view_tick')} / {t} | "
                       f"{fmt(v, 'lag_needed_rewind_ticks_median')} / {fmt(v, 'lag_needed_rewind_ticks_max')} | {fmt(v, 'lag_trials_reaching_the_4_tick_cap')} | {fmt(v, 'lag_setup_failures')} |")
    if edge:
        out.append("")
        out.append("| 조건 (사거리 끝 0.1유닛 안쪽에서 공격) | view_tick 보냄 승인 | view_tick 없음 승인 | 필요한 되감기 틱 (중앙값 / 최대) | 준비 실패 |")
        out.append("| --- | ---: | ---: | ---: | ---: |")
        for name, description, v, _, _ in edge:
            t = fmt(v, "lag_trials_per_mode", default="?")
            out.append(f"| {description} | {fmt(v, 'lag_hits_with_view_tick')} / {t} | {fmt(v, 'lag_hits_without_view_tick')} / {t} | "
                       f"{fmt(v, 'lag_needed_rewind_ticks_median')} / {fmt(v, 'lag_needed_rewind_ticks_max')} | {fmt(v, 'lag_setup_failures')} |")
    text = "\n".join(out)
    print(text)
    if args.out:
        with open(args.out, "w", encoding="utf-8") as f:
            f.write(text + "\n")
    return 1 if any(r[3] for r in rows) else 0


if __name__ == "__main__":
    sys.exit(main())
