#pragma once

#include <array>
#include <cstddef>
#include <cstdint>

#include "game/Simulation.h"

namespace game {

// 플레이어 1명의 최근 위치 기록 (틱마다 한 칸). 지연 보상이 "그 틱에 대상이 어디 있었나"를 알아내는 데 쓴다.
// 고정 크기 링 버퍼라서 할당이 없고, 오래된 기록은 자동으로 덮어쓴다.
class PositionHistory {
public:
    static constexpr std::size_t kCapacity = 16;  // 지연 보상 상한(4틱)보다 충분히 크다

    void Clear();

    // tick 의 위치를 기록한다. 같은 틱이면 덮어쓰고, 틱이 거꾸로 가면(재입장 등) 기록을 비우고 새로 시작한다.
    void Record(std::uint32_t tick, Vec2 position);

    bool Empty() const { return count_ == 0; }
    std::size_t Size() const { return count_; }
    std::uint32_t OldestTick() const;
    std::uint32_t NewestTick() const;

    // tick 이하에서 가장 최근에 기록된 위치. tick 이 가장 오래된 기록보다 이르면 가장 오래된 기록을,
    // 가장 최근 기록보다 늦으면 가장 최근 기록을 돌려준다. 기록이 없으면 fallback.
    Vec2 At(std::uint32_t tick, Vec2 fallback) const;

private:
    struct Entry {
        std::uint32_t tick = 0;
        Vec2 position;
    };

    std::size_t NewestIndex() const { return (next_ + kCapacity - 1) % kCapacity; }
    std::size_t OldestIndex() const { return (next_ + kCapacity - count_) % kCapacity; }

    std::array<Entry, kCapacity> entries_{};
    std::size_t count_ = 0;
    std::size_t next_ = 0;  // 다음에 쓸 칸
};

}  // namespace game
