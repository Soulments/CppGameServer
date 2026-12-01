#pragma once

#include <algorithm>
#include <cstdint>

namespace game {

// 틱 1회를 처리하는 데 걸린 시간의 누적 통계 (서버 종료 때 로그로 남긴다). 틱 예산은 50ms(20Hz)다.
struct TickStats {
    std::uint64_t ticks = 0;
    std::uint64_t totalMicros = 0;
    std::uint64_t maxMicros = 0;
    std::uint64_t slowTicks = 0;  // 처리 시간이 slowThresholdMicros 를 넘은 틱 (예산의 20%)
    std::uint64_t resyncs = 0;    // 밀려서 시계를 다시 맞춘 횟수

    static constexpr std::uint64_t kSlowThresholdMicros = 10000;

    void Add(std::uint64_t micros) {
        ++ticks;
        totalMicros += micros;
        maxMicros = std::max(maxMicros, micros);
        if (micros > kSlowThresholdMicros) ++slowTicks;
    }

    std::uint64_t AverageMicros() const { return ticks == 0 ? 0 : totalMicros / ticks; }
};

}  // namespace game
