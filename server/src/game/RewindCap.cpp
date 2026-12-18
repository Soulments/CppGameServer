#include "game/RewindCap.h"

#include <algorithm>

namespace game {

std::uint32_t DefaultRewindTicks(std::uint32_t hardTicks, const RewindCapPolicy& policy) {
    return std::min(policy.defaultTicks, hardTicks);
}

std::uint32_t TargetRewindTicks(std::int64_t rttUs, std::uint32_t hardTicks, const RewindCapPolicy& policy) {
    const std::int64_t rtt = std::max<std::int64_t>(rttUs, 0);
    // 올림 나눗셈: ceil((rtt + 보간 지연) / 틱 길이)
    const std::int64_t wanted = (rtt + policy.interpolationUs + policy.tickUs - 1) / policy.tickUs + policy.marginTicks;
    // 하한을 먼저 적용하고 전체 상한을 마지막에 적용해서 전체 상한이 항상 이긴다 (하한이 전체 상한보다 커도, 전체 상한 0 이어도).
    // std::clamp(값, 하한, 상한) 은 하한이 상한보다 크면 동작이 정해져 있지 않아서 쓰지 않는다.
    return static_cast<std::uint32_t>(std::min<std::int64_t>(std::max<std::int64_t>(wanted, policy.minTicks), hardTicks));
}

RewindCap::RewindCap(std::uint32_t hardTicks, const RewindCapPolicy& policy, std::uint32_t startTick)
    : policy_(policy),
      hard_(hardTicks),
      current_(DefaultRewindTicks(hardTicks, policy)),
      target_(current_),
      peak_(current_),
      lastRaiseTick_(startTick) {}

void RewindCap::Update(std::uint32_t tick, const RttEstimator& estimator, std::uint32_t lastSampleTick) {
    usedEstimate_ = estimator.Ready() && lastSampleTick != 0 && tick >= lastSampleTick &&
                    tick - lastSampleTick <= policy_.staleTicks;
    target_ = usedEstimate_ ? TargetRewindTicks(estimator.EstimateUs(), hard_, policy_) : DefaultRewindTicks(hard_, policy_);

    if (target_ < current_) {
        current_ = target_;
        ++lowers_;
    } else if (target_ > current_ && tick >= lastRaiseTick_ && tick - lastRaiseTick_ >= policy_.growthIntervalTicks) {
        ++current_;
        lastRaiseTick_ = tick;
        ++raises_;
    }
    peak_ = std::max(peak_, current_);
}

}  // namespace game
