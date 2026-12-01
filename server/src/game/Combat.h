#pragma once

#include <cstddef>
#include <cstdint>
#include <vector>

#include "game/Simulation.h"
#include "game/SkillTable.generated.h"

namespace game {

// 전투 규칙. 세션이나 네트워크에 의존하지 않는 순수 함수들이라 단위 테스트로 경계까지 검증한다.
constexpr int kMaxHp = 100;
constexpr std::uint32_t kRespawnTicks = 60;  // 사망 후 부활까지 3초
constexpr std::size_t kSkillSlots = 8;       // 쿨타임 배열 크기 (스킬 번호는 이보다 작아야 한다)

// 지연 보상으로 되감을 수 있는 최대 틱 수 (4틱 = 200ms). 클라이언트가 보내는 view_tick 을 믿지 않고 이 범위로 자른다.
// 되감기로 생기는 사거리 이득은 최대 "대상의 이동 속도 x 200ms"(속도 5 이면 1유닛)로 제한된다.
constexpr std::uint32_t kMaxRewindTicks = 4;

enum class CastResult {
    Ok,
    CasterDead,
    UnknownSkill,
    OnCooldown,
    InvalidTarget,
    TargetDead,
    OutOfRange,
};

// 전투 판정에 필요한 플레이어 정보.
struct Combatant {
    std::uint64_t id = 0;
    Vec2 position;
    int hp = 0;
};

// 스킬 번호로 테이블에서 찾는다. 없으면 nullptr.
const SkillDef* FindSkill(std::uint32_t skillId);

// 1단계 검증 (시전자 상태, 스킬 번호, 쿨타임). 순서: 시전자 사망 -> 없는 스킬 -> 쿨타임.
// readyTick 은 이 스킬을 다시 쓸 수 있는 틱이고, nowTick >= readyTick 이면 쿨타임이 끝난 것이다.
// Ok 이면 *skill 에 스킬 정의를 돌려준다.
CastResult CheckCast(std::uint32_t skillId, bool casterAlive, std::uint32_t nowTick, std::uint32_t readyTick,
                     const SkillDef** skill);

// 2단계 검증 (단일 대상 스킬의 대상). 순서: 대상 없음/본인 -> 대상 사망 -> 사거리.
// target 이 nullptr 이면 대상이 없는 것이다. 사거리는 두 위치 사이 거리가 range 이하이면 통과한다 (경계 포함).
CastResult CheckTarget(const SkillDef& skill, const Combatant& caster, const Combatant* target);

// 범위 스킬의 피해자: 시전자를 제외하고 살아 있으며 반경 이하(경계 포함)에 있는 사람의 인덱스 (others 의 순서 유지).
void CollectAreaVictims(const SkillDef& skill, const Combatant& caster, const std::vector<Combatant>& others,
                        std::vector<std::size_t>& victims);

// 지연 보상에 쓸 틱을 정한다 (view_tick 은 클라이언트의 주장이라 믿지 않는다).
// 미래이거나 지금인 틱은 지금으로, maxRewind 보다 오래된 틱은 지금 - maxRewind 로 자른다. 0 틱 아래로는 내려가지 않는다.
std::uint32_t ClampViewTick(std::uint32_t viewTick, std::uint32_t nowTick, std::uint32_t maxRewind);

// 두 위치 사이 거리가 limit 이하인가 (double 로 계산해서 경계에서 float 오차가 끼지 않게 한다).
bool WithinDistance(Vec2 a, Vec2 b, float limit);

// 피해를 적용한 HP (0 미만으로 내려가지 않는다).
int ApplyDamage(int hp, int damage);

// 시전 틱에서 다시 쓸 수 있는 틱.
std::uint32_t ReadyTickAfterCast(std::uint32_t castTick, const SkillDef& skill);

}  // namespace game
