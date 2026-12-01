#include "game/Combat.h"

namespace game {

const SkillDef* FindSkill(std::uint32_t skillId) {
    for (std::size_t i = 0; i < kSkillCount; ++i) {
        if (kSkills[i].id == skillId) return &kSkills[i];
    }
    return nullptr;
}

CastResult CheckCast(std::uint32_t skillId, bool casterAlive, std::uint32_t nowTick, std::uint32_t readyTick,
                     const SkillDef** skill) {
    if (!casterAlive) return CastResult::CasterDead;

    const SkillDef* def = FindSkill(skillId);
    if (def == nullptr) return CastResult::UnknownSkill;
    if (nowTick < readyTick) return CastResult::OnCooldown;

    if (skill != nullptr) *skill = def;
    return CastResult::Ok;
}

std::uint32_t ClampViewTick(std::uint32_t viewTick, std::uint32_t nowTick, std::uint32_t maxRewind) {
    if (viewTick >= nowTick) return nowTick;
    const std::uint32_t oldest = nowTick > maxRewind ? nowTick - maxRewind : 0;
    return viewTick < oldest ? oldest : viewTick;
}

bool WithinDistance(Vec2 a, Vec2 b, float limit) {
    const double dx = static_cast<double>(a.x) - static_cast<double>(b.x);
    const double dz = static_cast<double>(a.z) - static_cast<double>(b.z);
    const double reach = static_cast<double>(limit);
    return dx * dx + dz * dz <= reach * reach;
}

CastResult CheckTarget(const SkillDef& skill, const Combatant& caster, const Combatant* target) {
    if (target == nullptr || target->id == caster.id) return CastResult::InvalidTarget;
    if (target->hp <= 0) return CastResult::TargetDead;
    if (!WithinDistance(caster.position, target->position, skill.range)) return CastResult::OutOfRange;
    return CastResult::Ok;
}

void CollectAreaVictims(const SkillDef& skill, const Combatant& caster, const std::vector<Combatant>& others,
                        std::vector<std::size_t>& victims) {
    victims.clear();
    for (std::size_t i = 0; i < others.size(); ++i) {
        const Combatant& other = others[i];
        if (other.id == caster.id || other.hp <= 0) continue;
        if (WithinDistance(caster.position, other.position, skill.radius)) victims.push_back(i);
    }
}

int ApplyDamage(int hp, int damage) {
    const int remaining = hp - damage;
    return remaining > 0 ? remaining : 0;
}

std::uint32_t ReadyTickAfterCast(std::uint32_t castTick, const SkillDef& skill) {
    return castTick + static_cast<std::uint32_t>(skill.cooldownTicks);
}

}  // namespace game
