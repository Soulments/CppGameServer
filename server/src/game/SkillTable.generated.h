// 자동 생성 파일: 직접 고치지 마세요. proto/skills.csv 를 고친 뒤 python3 tools/gen_skills.py 를 실행하세요.
#pragma once

#include <cstddef>
#include <cstdint>

namespace game {

enum class SkillKind { Target, Area };

struct SkillDef {
    std::uint32_t id;
    const char* name;
    SkillKind kind;
    float range;          // Target: 사거리
    float radius;         // Area: 반경
    int damage;
    int cooldownTicks;    // 서버 틱 단위 재사용 대기 시간
};

inline constexpr SkillDef kSkills[] = {
    {1, "melee", SkillKind::Target, 2.0f, 0.0f, 20, 10},
    {2, "ranged", SkillKind::Target, 12.0f, 0.0f, 25, 60},
    {3, "burst", SkillKind::Area, 0.0f, 4.0f, 40, 160},
};

inline constexpr std::size_t kSkillCount = sizeof(kSkills) / sizeof(kSkills[0]);

}  // namespace game
