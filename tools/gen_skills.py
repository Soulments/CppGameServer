#!/usr/bin/env python3
"""proto/skills.csv 에서 서버(C++)와 클라이언트(C#)의 스킬 테이블을 생성한다.

    python3 tools/gen_skills.py            # 생성 파일을 다시 쓴다
    python3 tools/gen_skills.py --check    # 생성 파일이 CSV 와 일치하는지만 검사한다 (CI 에서 사용, 다르면 종료 코드 1)

생성 파일은 커밋한다. 생성 결과에는 시각 같은 가변 정보가 없어서 다시 생성해도 같은 내용이다.
"""

import csv
import math
import os
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
CSV_PATH = os.path.join(ROOT, "proto", "skills.csv")
CPP_PATH = os.path.join(ROOT, "server", "src", "game", "SkillTable.generated.h")
CS_PATH = os.path.join(ROOT, "client-unity", "Assets", "Scripts", "Combat", "SkillTable.generated.cs")

TICK_RATE = 20  # server/src/game/Simulation.h 의 kTickRate 와 같아야 한다
KINDS = {"target": "Target", "area": "Area"}


def load_skills():
    rows = []
    with open(CSV_PATH, encoding="utf-8", newline="") as f:
        lines = [line for line in f if line.strip() and not line.lstrip().startswith("#")]
    for row in csv.DictReader(lines):
        kind = row["kind"].strip()
        if kind not in KINDS:
            raise SystemExit(f"unknown kind '{kind}' in {CSV_PATH}")
        skill = {
            "id": int(row["id"]),
            "name": row["name"].strip(),
            "kind": kind,
            "range": float(row["range"]),
            "radius": float(row["radius"]),
            "damage": int(row["damage"]),
            "cooldown_seconds": float(row["cooldown_seconds"]),
        }
        # 초 -> 틱: 올림 (부동소수점 오차로 0.5초가 11틱이 되지 않게 아주 작은 값을 뺀다)
        skill["cooldown_ticks"] = max(1, math.ceil(skill["cooldown_seconds"] * TICK_RATE - 1e-9))
        rows.append(skill)

    ids = [s["id"] for s in rows]
    if len(set(ids)) != len(ids) or any(i <= 0 for i in ids):
        raise SystemExit("skill ids must be unique positive integers")
    names = [s["name"] for s in rows]
    if len(set(names)) != len(names):
        raise SystemExit("skill names must be unique")
    for s in rows:
        if s["kind"] == "target" and s["range"] <= 0:
            raise SystemExit(f"target skill '{s['name']}' needs range > 0")
        if s["kind"] == "area" and s["radius"] <= 0:
            raise SystemExit(f"area skill '{s['name']}' needs radius > 0")
        if s["damage"] <= 0:
            raise SystemExit(f"skill '{s['name']}' needs damage > 0")
    return rows


def f(value):
    """float 리터럴 (항상 소수점을 포함하고 정확히 표현되도록 repr 를 쓴다)."""
    text = repr(float(value))
    return text


def render_cpp(skills):
    lines = [
        "// 자동 생성 파일: 직접 고치지 마세요. proto/skills.csv 를 고친 뒤 python3 tools/gen_skills.py 를 실행하세요.",
        "#pragma once",
        "",
        "#include <cstddef>",
        "#include <cstdint>",
        "",
        "namespace game {",
        "",
        "enum class SkillKind { Target, Area };",
        "",
        "struct SkillDef {",
        "    std::uint32_t id;",
        "    const char* name;",
        "    SkillKind kind;",
        "    float range;          // Target: 사거리",
        "    float radius;         // Area: 반경",
        "    int damage;",
        "    int cooldownTicks;    // 서버 틱 단위 재사용 대기 시간",
        "};",
        "",
        "inline constexpr SkillDef kSkills[] = {",
    ]
    for s in skills:
        lines.append(
            f'    {{{s["id"]}, "{s["name"]}", SkillKind::{KINDS[s["kind"]]}, {f(s["range"])}f, {f(s["radius"])}f, '
            f'{s["damage"]}, {s["cooldown_ticks"]}}},'
        )
    lines += [
        "};",
        "",
        "inline constexpr std::size_t kSkillCount = sizeof(kSkills) / sizeof(kSkills[0]);",
        "",
        "}  // namespace game",
        "",
    ]
    return "\n".join(lines)


def render_cs(skills):
    lines = [
        "// 자동 생성 파일: 직접 고치지 마세요. proto/skills.csv 를 고친 뒤 python3 tools/gen_skills.py 를 실행하세요.",
        "namespace CppGameServer.Combat",
        "{",
        "    public enum SkillKind",
        "    {",
        "        Target,",
        "        Area,",
        "    }",
        "",
        "    public struct SkillDef",
        "    {",
        "        public uint Id;",
        "        public string Name;",
        "        public SkillKind Kind;",
        "        public float Range;          // Target: 사거리",
        "        public float Radius;         // Area: 반경",
        "        public int Damage;",
        "        public int CooldownTicks;    // 서버 틱 단위 재사용 대기 시간",
        "",
        "        public SkillDef(uint id, string name, SkillKind kind, float range, float radius, int damage, int cooldownTicks)",
        "        {",
        "            Id = id;",
        "            Name = name;",
        "            Kind = kind;",
        "            Range = range;",
        "            Radius = radius;",
        "            Damage = damage;",
        "            CooldownTicks = cooldownTicks;",
        "        }",
        "    }",
        "",
        "    public static class SkillTable",
        "    {",
        "        public static readonly SkillDef[] All = new SkillDef[]",
        "        {",
    ]
    for s in skills:
        lines.append(
            f'            new SkillDef({s["id"]}, "{s["name"]}", SkillKind.{KINDS[s["kind"]]}, {f(s["range"])}f, {f(s["radius"])}f, '
            f'{s["damage"]}, {s["cooldown_ticks"]}),'
        )
    lines += [
        "        };",
        "",
        "        public static bool TryGet(uint id, out SkillDef skill)",
        "        {",
        "            for (int i = 0; i < All.Length; i++)",
        "            {",
        "                if (All[i].Id == id)",
        "                {",
        "                    skill = All[i];",
        "                    return true;",
        "                }",
        "            }",
        "            skill = default(SkillDef);",
        "            return false;",
        "        }",
        "    }",
        "}",
        "",
    ]
    return "\n".join(lines)


def main():
    check = "--check" in sys.argv[1:]
    skills = load_skills()
    outputs = [(CPP_PATH, render_cpp(skills)), (CS_PATH, render_cs(skills))]

    stale = []
    for path, content in outputs:
        existing = None
        if os.path.exists(path):
            with open(path, encoding="utf-8", newline="") as fh:
                existing = fh.read()
        if existing != content:
            stale.append(path)
            if not check:
                os.makedirs(os.path.dirname(path), exist_ok=True)
                with open(path, "w", encoding="utf-8", newline="\n") as fh:
                    fh.write(content)

    rel = lambda p: os.path.relpath(p, ROOT)
    if check:
        if stale:
            print("generated skill tables are out of date: " + ", ".join(rel(p) for p in stale))
            print("run: python3 tools/gen_skills.py")
            return 1
        print("generated skill tables are up to date")
        return 0

    if stale:
        print("wrote: " + ", ".join(rel(p) for p in stale))
    else:
        print("already up to date")
    return 0


if __name__ == "__main__":
    sys.exit(main())
