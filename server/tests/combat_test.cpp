// 전투 규칙(Combat)의 단위 테스트. 세션이나 네트워크 없이 경계 조건을 정확히 확인한다.
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <vector>

#include "game/Combat.h"

namespace {

int g_failures = 0;

#define CHECK(condition)                                                              \
    do {                                                                              \
        if (!(condition)) {                                                           \
            std::fprintf(stderr, "FAIL %s:%d  %s\n", __FILE__, __LINE__, #condition); \
            ++g_failures;                                                             \
        }                                                                             \
    } while (0)

using game::CastResult;
using game::Combatant;
using game::SkillDef;
using game::Vec2;

Combatant Make(std::uint64_t id, float x, float z, int hp = game::kMaxHp) {
    Combatant c;
    c.id = id;
    c.position = Vec2{x, z};
    c.hp = hp;
    return c;
}

const SkillDef& Skill(std::uint32_t id) {
    const SkillDef* skill = game::FindSkill(id);
    if (skill == nullptr) {
        std::fprintf(stderr, "FAIL skill %u missing from the table\n", id);
        std::exit(1);
    }
    return *skill;
}

void TestSkillTable() {
    CHECK(game::kSkillCount >= 3);
    CHECK(game::FindSkill(0) == nullptr);
    CHECK(game::FindSkill(99) == nullptr);
    CHECK(game::FindSkill(0xFFFFFFFFu) == nullptr);

    for (std::size_t i = 0; i < game::kSkillCount; ++i) {
        const SkillDef& s = game::kSkills[i];
        CHECK(s.id > 0 && s.id < game::kSkillSlots);  // 쿨타임 배열 범위 안
        CHECK(s.damage > 0 && s.cooldownTicks >= 1);
        if (s.kind == game::SkillKind::Target) CHECK(s.range > 0.0f);
        if (s.kind == game::SkillKind::Area) CHECK(s.radius > 0.0f);
        CHECK(game::FindSkill(s.id) == &s);
    }

    // 쿨타임은 초 단위 값을 틱으로 올림한 것이다 (proto/skills.csv: 0.5초, 3초, 8초)
    CHECK(Skill(1).cooldownTicks == 10);
    CHECK(Skill(2).cooldownTicks == 60);
    CHECK(Skill(3).cooldownTicks == 160);
}

void TestCheckCastOrderAndCooldownBoundary() {
    const SkillDef* skill = nullptr;

    // 시전자 사망이 가장 먼저: 없는 스킬이어도 CasterDead
    CHECK(game::CheckCast(99, false, 100, 0, &skill) == CastResult::CasterDead);
    CHECK(game::CheckCast(1, false, 100, 0, &skill) == CastResult::CasterDead);

    // 그다음 없는 스킬: 쿨타임 중이어도 UnknownSkill
    CHECK(game::CheckCast(0, true, 100, 500, &skill) == CastResult::UnknownSkill);
    CHECK(game::CheckCast(99, true, 100, 500, &skill) == CastResult::UnknownSkill);

    // 쿨타임 경계: readyTick 100 이면 99 는 거부, 100 은 허용
    skill = nullptr;
    CHECK(game::CheckCast(1, true, 99, 100, &skill) == CastResult::OnCooldown);
    CHECK(skill == nullptr);  // 거부되면 스킬 정의를 돌려주지 않는다
    CHECK(game::CheckCast(1, true, 100, 100, &skill) == CastResult::Ok);
    CHECK(skill == game::FindSkill(1));
    CHECK(game::CheckCast(1, true, 101, 100, &skill) == CastResult::Ok);
    CHECK(game::CheckCast(1, true, 0, 0, &skill) == CastResult::Ok);  // 한 번도 안 쓴 스킬

    // 시전한 틱에서 정확히 cooldownTicks 뒤에 다시 쓸 수 있다
    const std::uint32_t ready = game::ReadyTickAfterCast(1000, Skill(1));
    CHECK(ready == 1010);
    CHECK(game::CheckCast(1, true, ready - 1, ready, &skill) == CastResult::OnCooldown);
    CHECK(game::CheckCast(1, true, ready, ready, &skill) == CastResult::Ok);
    // 같은 틱에 두 번 시전할 수 없다 (쿨타임이 최소 1틱)
    CHECK(game::CheckCast(1, true, 1000, ready, &skill) == CastResult::OnCooldown);
}

void TestWithinDistanceBoundary() {
    CHECK(game::WithinDistance(Vec2{0, 0}, Vec2{2, 0}, 2.0f));        // 정확히 사거리: 통과
    CHECK(!game::WithinDistance(Vec2{0, 0}, Vec2{2.0001f, 0}, 2.0f));  // 조금 넘으면 거부
    CHECK(game::WithinDistance(Vec2{0, 0}, Vec2{1.99f, 0}, 2.0f));
    CHECK(game::WithinDistance(Vec2{0, 0}, Vec2{0, -2}, 2.0f));
    CHECK(game::WithinDistance(Vec2{3, 4}, Vec2{0, 0}, 5.0f));        // 3-4-5: 대각선도 정확
    CHECK(!game::WithinDistance(Vec2{3, 4.01f}, Vec2{0, 0}, 5.0f));
    CHECK(game::WithinDistance(Vec2{1, 1}, Vec2{1, 1}, 0.0f));        // 같은 위치
    CHECK(game::WithinDistance(Vec2{-20, -20}, Vec2{20, 20}, 57.0f));
    CHECK(!game::WithinDistance(Vec2{-20, -20}, Vec2{20, 20}, 56.0f));
}

void TestCheckTarget() {
    const SkillDef& melee = Skill(1);   // 사거리 2
    const SkillDef& ranged = Skill(2);  // 사거리 12
    const Combatant caster = Make(1, 0, 0);

    // 대상이 없거나 본인이면 InvalidTarget
    CHECK(game::CheckTarget(melee, caster, nullptr) == CastResult::InvalidTarget);
    const Combatant self = Make(1, 0, 0);
    CHECK(game::CheckTarget(melee, caster, &self) == CastResult::InvalidTarget);

    // 사망한 대상은 거리보다 먼저 TargetDead
    const Combatant deadFar = Make(2, 100, 100, 0);
    CHECK(game::CheckTarget(melee, caster, &deadFar) == CastResult::TargetDead);

    // 사거리 경계 (근접 2.0, 원거리 12.0)
    CHECK(game::CheckTarget(melee, caster, &(const Combatant&)Make(2, 2.0f, 0)) == CastResult::Ok);
    CHECK(game::CheckTarget(melee, caster, &(const Combatant&)Make(2, 2.0001f, 0)) == CastResult::OutOfRange);
    CHECK(game::CheckTarget(melee, caster, &(const Combatant&)Make(2, 1.4f, 1.4f)) == CastResult::Ok);        // 1.98
    CHECK(game::CheckTarget(melee, caster, &(const Combatant&)Make(2, 1.5f, 1.5f)) == CastResult::OutOfRange);  // 2.12
    CHECK(game::CheckTarget(ranged, caster, &(const Combatant&)Make(2, 12.0f, 0)) == CastResult::Ok);
    CHECK(game::CheckTarget(ranged, caster, &(const Combatant&)Make(2, 12.0f, 0.01f)) == CastResult::OutOfRange);
    CHECK(game::CheckTarget(ranged, caster, &(const Combatant&)Make(2, 0, -11.99f)) == CastResult::Ok);
}

void TestAreaVictims() {
    const SkillDef& burst = Skill(3);  // 반경 4
    const Combatant caster = Make(1, 0, 0);
    std::vector<Combatant> others = {
        Make(2, 4.0f, 0),          // 정확히 반경: 포함
        Make(3, 4.0001f, 0),       // 조금 밖: 제외
        Make(4, 0, 3.9f),          // 안쪽: 포함
        Make(5, 1, 1, 0),          // 안쪽이지만 사망: 제외
        Make(1, 0.5f, 0.5f),       // 시전자와 같은 id: 제외
        Make(6, -2.0f, -2.0f),     // 거리 2.83: 포함
        Make(7, -3.0f, -3.0f),     // 거리 4.24: 제외
    };

    std::vector<std::size_t> victims = {42};  // 이전 내용은 지워져야 한다
    game::CollectAreaVictims(burst, caster, others, victims);
    CHECK(victims.size() == 3);
    if (victims.size() == 3) {
        CHECK(victims[0] == 0 && victims[1] == 2 && victims[2] == 5);  // 입력 순서 유지
    }

    // 아무도 없으면 비어 있다
    std::vector<Combatant> far = {Make(2, 30, 30), Make(3, -30, 0)};
    game::CollectAreaVictims(burst, caster, far, victims);
    CHECK(victims.empty());
    game::CollectAreaVictims(burst, caster, std::vector<Combatant>{}, victims);
    CHECK(victims.empty());
}

void TestDamage() {
    CHECK(game::ApplyDamage(100, 20) == 80);
    CHECK(game::ApplyDamage(20, 20) == 0);   // 정확히 0
    CHECK(game::ApplyDamage(10, 40) == 0);   // 0 미만으로 내려가지 않는다
    CHECK(game::ApplyDamage(0, 25) == 0);
    CHECK(game::ApplyDamage(1, 1) == 0);

    // 근접 스킬 5번이면 정확히 사망 (HP 100, 피해 20)
    int hp = game::kMaxHp;
    for (int i = 0; i < 4; ++i) hp = game::ApplyDamage(hp, Skill(1).damage);
    CHECK(hp == 20);
    hp = game::ApplyDamage(hp, Skill(1).damage);
    CHECK(hp == 0);

    CHECK(game::kRespawnTicks == 60);  // 3초
}

}  // namespace

int main() {
    TestSkillTable();
    TestCheckCastOrderAndCooldownBoundary();
    TestWithinDistanceBoundary();
    TestCheckTarget();
    TestAreaVictims();
    TestDamage();

    if (g_failures != 0) {
        std::fprintf(stderr, "%d check(s) failed\n", g_failures);
        return 1;
    }
    std::printf("all combat tests passed\n");
    return 0;
}
