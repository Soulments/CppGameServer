#pragma once

#include <cstdint>

#include "game/Combat.h"
#include "game/RttEstimator.h"
#include "game/Simulation.h"

namespace game {

// 플레이어별 지연 보상 상한(되감을 수 있는 틱 수)을 RTT 추정치에서 정하는 규칙 (docs/decisions.md 11장).
// 목표 = ceil((RTT + 보간 지연) / 틱 길이) + 여유 틱, 이것을 [하한, 전체 상한] 안으로 자른다.
// 이 식은 docs/measurements.md 2장의 "필요한 되감기 ≈ (왕복 + 보간 지연 100ms) / 50ms" 에서 온 **가설**이고, 측정으로 확인한다.
struct RewindCapPolicy {
    std::int64_t interpolationUs = 100'000;  // 클라이언트가 스냅샷을 이만큼 늦게 보여 준다 (client-unity 의 보간 지연)
    std::int64_t tickUs = 1'000'000 / kTickRate;
    std::uint32_t marginTicks = 0;           // 목표에 더하는 여유 틱
    std::uint32_t minTicks = 2;              // 추정치가 있을 때의 하한 (direct 조건에서 필요한 틱 수, 측정 2장). 전체 상한이 더 작으면 전체 상한이 우선
    std::uint32_t defaultTicks = kMaxRewindTicks;  // 추정치가 없거나 오래됐을 때의 상한 (적응형을 쓰지 않던 때의 고정 상한과 같다)
    std::uint32_t growthIntervalTicks = 60;  // 상한은 이 틱 수에 1틱씩만 오른다 (60틱 = 3초). 내려가는 것은 제한하지 않는다
    std::uint32_t staleTicks = 200;          // 이 틱 수 동안 표본이 새로 들어오지 않으면 추정치를 믿지 않는다 (200틱 = 10초)
};

// RTT 추정치(마이크로초)에 대한 목표 상한. 순수 함수. hardTicks 가 0 이면 지연 보상을 끈 것이라 항상 0.
std::uint32_t TargetRewindTicks(std::int64_t rttUs, std::uint32_t hardTicks, const RewindCapPolicy& policy);

// 추정치가 없을 때 쓰는 상한: min(defaultTicks, 전체 상한).
std::uint32_t DefaultRewindTicks(std::uint32_t hardTicks, const RewindCapPolicy& policy);

// 플레이어 1명의 상한 상태. 매 틱 Update 를 부르면 상한이 목표를 따라간다.
//   - 시작은 기본 상한이다. 추정치가 준비되기 전, 표본이 오래 끊긴 뒤에도 기본 상한이다.
//   - 목표가 현재보다 낮으면 바로 내려간다 (내려가는 것은 위험이 줄어드는 방향이다).
//   - 목표가 높으면 growthIntervalTicks 마다 1틱씩만 오른다 (시작 시점부터 한 번 기다린 뒤 오른다).
//   - 전체 상한(hardTicks)을 넘지 않는다.
class RewindCap {
public:
    RewindCap(std::uint32_t hardTicks, const RewindCapPolicy& policy, std::uint32_t startTick);

    // lastSampleTick: 마지막으로 표본이 받아들여진 틱 (0 = 아직 없음). 호출은 틱 번호가 줄지 않게 한다.
    void Update(std::uint32_t tick, const RttEstimator& estimator, std::uint32_t lastSampleTick);

    std::uint32_t current() const { return current_; }
    std::uint32_t target() const { return target_; }
    std::uint32_t hard() const { return hard_; }
    std::uint32_t peak() const { return peak_; }
    std::uint64_t raises() const { return raises_; }
    std::uint64_t lowers() const { return lowers_; }
    bool usedEstimate() const { return usedEstimate_; }  // 마지막 Update 에서 추정치를 목표 계산에 썼나

private:
    RewindCapPolicy policy_;
    std::uint32_t hard_;
    std::uint32_t current_;
    std::uint32_t target_;
    std::uint32_t peak_;
    std::uint32_t lastRaiseTick_;
    std::uint64_t raises_ = 0;
    std::uint64_t lowers_ = 0;
    bool usedEstimate_ = false;
};

}  // namespace game
