#!/usr/bin/env python3
"""적응형 지연 보상 상한 측정: 고정 4틱(F4), 고정 6틱(F6), 적응형 전체 상한 4(A4)와 6(A6)을 같은 조건에서 비교한다.

판단 기준과 방법은 docs/decisions.md 11.5 에 측정 전에 적어 두었다. 이 스크립트는 그 칸(구성 x 조건)을 돌려서 표로 만든다.

사용법 (먼저 서버와 클라이언트 테스트를 빌드한다):
    cmake --build build
    dotnet build tools/client-tests -c Release
    python3 tools/measure_adaptive.py --server build/cppgameserver --raw adaptive_raw.json --out adaptive.md
    python3 tools/measure_adaptive.py --server build/cppgameserver --configs F4,A6 --cells rtt200@0.1 --reps 1   (일부만)

칸 이름은 조건@여유(사거리 끝 몇 유닛 안쪽에서 쏘나). 한 번(rep)은 서버와 지연 프록시를 새로 띄워서 방 2개에서 모드(view_tick 보냄/없음)마다 4번씩 시도한다.
적응형 구성은 방에 입장한 뒤 --warmup 초(기본 10) 기다려서 상한이 자리 잡은 다음 시도를 시작한다 (--warmup 0 이면 연결 직후 시도).
서버 로그에서 시전자("la" 로 시작하는 닉네임)의 상한 변화를 읽어서, 자리 잡은 값과 첫 시도 시점의 상태를 표에 함께 적는다.
전송: 스냅샷도 프로브도 TCP 다 (측정 클라이언트가 UDP 를 쓰지 않는다). 지연과 손실은 tools/latency_proxy.py 가 TCP 위에서 흉내 낸다.
"""

import argparse
import json
import os
import re
import subprocess
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import measure as M  # noqa: E402
from testlib import ServerProcess, free_port  # noqa: E402

# 서버 인자: maxRewindTicks udp adaptive
CONFIGS = {"F4": (4, 1, 0), "F6": (6, 1, 0), "A4": (4, 1, 1), "A6": (6, 1, 1)}
CONFIG_TEXT = {
    "F4": "고정 4틱 (이전 기본)",
    "F6": "고정 6틱",
    "A4": "적응형, 전체 상한 4",
    "A6": "적응형, 전체 상한 6",
}

# 조건 이름 -> (편도 지연 ms, 지터 ms, 손실 %). tools/measure.py 의 값을 그대로 쓴다.
CONDITION_VALUES = {c[0]: (c[1], c[2], c[3]) for c in M.CONDITIONS if not c[7]}
CONDITION_TEXT = {c[0]: c[4] for c in M.CONDITIONS if not c[7]}

DEFAULT_CELLS = [
    "direct@0.4", "rtt50@0.4", "rtt100@0.4", "rtt200@0.4", "rtt100-loss2@0.4", "rtt100-loss5@0.4",
    "direct@0.1", "rtt50@0.1", "rtt100@0.1", "rtt200@0.1",
]

CHANGE = re.compile(r"\[session (?P<sid>\d+)\] (?P<nick>la\d+) rewind cap (?P<before>\d+) -> (?P<after>\d+) ticks \(tick (?P<tick>\d+),")
FINAL = re.compile(
    r"\[session (?P<sid>\d+)\] (?P<nick>la\d+) rewind cap final (?P<final>\d+), peak (?P<peak>\d+), raised (?P<raised>\d+), "
    r"lowered (?P<lowered>\d+), hard cap (?P<hard>\d+)"
)


def run_once(server_path, args, delay, jitter, loss, margin, warmup):
    port = free_port()
    server = ServerProcess(server_path, port, 60, extra_args=args)
    server.wait_ready()
    proxy = None
    target = port
    try:
        if delay > 0 or loss > 0:
            proxy_port = free_port()
            proxy = subprocess.Popen(
                [sys.executable, M.PROXY, "--listen", str(proxy_port), "--target", str(port), "--delay-ms", str(delay),
                 "--jitter-ms", str(jitter), "--loss-percent", str(loss), "--seed", "3"],
                stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
            proxy.stdout.readline()
            target = proxy_port
        command = ["dotnet", M.CLIENT, "measure", str(target), str(margin), "lag-only", str(warmup)]
        result = subprocess.run(command, capture_output=True, text=True, timeout=900)
    finally:
        if proxy:
            proxy.kill()
            proxy.wait()
        code, log = server.stop()
    values = {}
    for line in result.stdout.splitlines():
        m = M.LINE.match(line.strip())
        if m:
            values[m.group(1)] = m.group(2)
    failures = [l for l in result.stdout.splitlines() if l.startswith("FAIL")]
    if result.returncode != 0 and not failures:
        failures.append("client exit code %d" % result.returncode)

    # 시전자("la...")의 상한: 바뀐 틱과 세션 종료 때의 요약
    casters = {}
    for m in CHANGE.finditer(log):
        casters.setdefault(m["nick"], {"changes": [], "sid": int(m["sid"])})["changes"].append((int(m["tick"]), int(m["before"]), int(m["after"])))
    for m in FINAL.finditer(log):
        c = casters.setdefault(m["nick"], {"changes": [], "sid": int(m["sid"])})
        c.update(final=int(m["final"]), peak=int(m["peak"]), hard=int(m["hard"]))
    caster_list = []
    for nick, c in casters.items():
        c["nick"] = nick
        c["last_change_tick"] = c["changes"][-1][0] if c["changes"] else 0
        caster_list.append(c)
    return {"values": values, "failures": failures, "casters": caster_list,
            "first_trial_ticks": [int(float(values[k])) for k in ("lag_first_trial_tick_1", "lag_first_trial_tick_2") if k in values]}


def parse_cell(text):
    name, margin = text.split("@")
    return name, float(margin)


def aggregate(runs):
    """rep 들을 합친다: 승인 수와 시도 수는 더하고, 상한은 시전자별 값을 모은다."""
    def total(key):
        return sum(int(float(r["values"].get(key, 0))) for r in runs)

    needed = []
    for r in runs:
        # 필요한 되감기 틱: 중앙값과 최대는 rep 별로만 나와서 최대 중 최대와 중앙값의 목록을 남긴다
        v = r["values"]
        if "lag_needed_rewind_ticks_max" in v and v["lag_needed_rewind_ticks_max"] != "nan":
            needed.append((float(v["lag_needed_rewind_ticks_median"]), int(float(v["lag_needed_rewind_ticks_max"]))))
    casters = [c for r in runs for c in r["casters"]]
    # 첫 시도 시점에 상한이 이미 자리 잡았는지: 시전자의 마지막 상한 변화 틱이 그 방의 첫 시도 틱보다 앞서야 한다.
    # 시전자는 세션 번호 순서가 방 입장 순서(방 1, 방 2)와 같다. 로그와 개수가 맞지 않으면 확인할 수 없으므로 무효로 본다.
    settled_ok = True
    for r in runs:
        ordered = sorted(r["casters"], key=lambda c: c["sid"])
        if not ordered:
            continue  # 고정 상한 구성: 상한 로그가 없다
        if len(ordered) != len(r["first_trial_ticks"]):
            settled_ok = False
            continue
        for c, first_trial in zip(ordered, r["first_trial_ticks"]):
            if c["last_change_tick"] >= first_trial:
                settled_ok = False
    return {
        "with": total("lag_hits_with_view_tick"),
        "without": total("lag_hits_without_view_tick"),
        "trials": total("lag_trials_per_mode"),
        "setup_failures": total("lag_setup_failures"),
        "needed": needed,
        "casters": casters,
        "settled_ok": settled_ok,
        "failures": [f for r in runs for f in r["failures"]],
    }


def render(results, configs, cells):
    out = []
    for margin in (0.4, 0.1):
        rows = [c for c in cells if parse_cell(c)[1] == margin]
        if not rows:
            continue
        out.append("")
        out.append(f"사거리 끝 {margin}유닛 안쪽에서 공격 (view_tick 보낸 승인 수 / 시도 수. 괄호는 view_tick 없이 보낸 승인 수):")
        out.append("")
        out.append("| 조건 | " + " | ".join(configs) + " | 적응형 시전자 상한 (자리 잡은 값 / 최대) |")
        out.append("| --- | " + " | ".join("---:" for _ in configs) + " | --- |")
        for cell in rows:
            name, _ = parse_cell(cell)
            cols = []
            caps = []
            for cfg in configs:
                a = results.get((cfg, cell))
                if a is None:
                    cols.append("-")
                    continue
                cols.append(f"{a['with']} / {a['trials']} ({a['without']})" + (f" 준비 실패 {a['setup_failures']}" if a["setup_failures"] else ""))
                if cfg.startswith("A"):
                    finals = [str(c.get("final", "?")) for c in a["casters"]]
                    peaks = [str(c.get("peak", "?")) for c in a["casters"]]
                    flag = "" if a["settled_ok"] else " 무효: 첫 시도 전에 자리 잡지 못함"
                    caps.append(f"{cfg}: {','.join(finals)} / {','.join(peaks)}{flag}")
            out.append(f"| {name} | " + " | ".join(cols) + " | " + "; ".join(caps) + " |")
    return "\n".join(out)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--server", required=True)
    parser.add_argument("--configs", default="F4,F6,A4,A6")
    parser.add_argument("--cells", default=",".join(DEFAULT_CELLS))
    parser.add_argument("--reps", type=int, default=2)
    parser.add_argument("--warmup", type=float, default=10.0, help="적응형 구성이 시도 전에 기다리는 시간(초). 0 이면 연결 직후")
    parser.add_argument("--raw", help="원자료(JSON)를 저장할 파일")
    parser.add_argument("--out", help="결과 표를 저장할 파일")
    args = parser.parse_args()

    if not os.path.exists(args.server) or not os.path.exists(M.CLIENT):
        print("build the server and tools/client-tests first (see the usage at the top of this file)")
        return 2
    configs = args.configs.split(",")
    cells = args.cells.split(",")
    results, raw, bad = {}, [], 0
    for cell in cells:
        name, margin = parse_cell(cell)
        delay, jitter, loss = CONDITION_VALUES[name] if name in CONDITION_VALUES else (0, 0, 0.0)
        for cfg in configs:
            started = time.time()
            warmup = args.warmup if cfg.startswith("A") else 0.0
            runs = [run_once(args.server, CONFIGS[cfg], delay, jitter, loss, margin, warmup) for _ in range(args.reps)]
            results[(cfg, cell)] = agg = aggregate(runs)
            raw.append({"config": cfg, "cell": cell, "warmup": warmup, "runs": runs})
            if agg["failures"] or not agg["settled_ok"]:
                bad += 1
            print(f"[{cfg} {cell}] with {agg['with']}/{agg['trials']} without {agg['without']} setup_failures {agg['setup_failures']} "
                  f"casters {[(c.get('final'), c.get('peak')) for c in agg['casters']]} settled {agg['settled_ok']} "
                  f"{len(agg['failures'])} failures ({time.time() - started:.0f}s)", file=sys.stderr, flush=True)
    text = render(results, configs, cells)
    print(text)
    if args.out:
        with open(args.out, "w", encoding="utf-8") as f:
            f.write(text + "\n")
    if args.raw:
        with open(args.raw, "w", encoding="utf-8") as f:
            json.dump(raw, f, ensure_ascii=False, indent=1)
    return 1 if bad else 0


if __name__ == "__main__":
    sys.exit(main())
