#include "game/PositionHistory.h"

namespace game {

void PositionHistory::Clear() {
    count_ = 0;
    next_ = 0;
}

void PositionHistory::Record(std::uint32_t tick, Vec2 position) {
    if (count_ > 0) {
        Entry& newest = entries_[NewestIndex()];
        if (tick == newest.tick) {
            newest.position = position;  // 같은 틱은 덮어쓴다
            return;
        }
        if (tick < newest.tick) Clear();  // 틱이 거꾸로 갔다: 이전 기록은 믿을 수 없다
    }

    entries_[next_] = Entry{tick, position};
    next_ = (next_ + 1) % kCapacity;
    if (count_ < kCapacity) ++count_;
}

std::uint32_t PositionHistory::OldestTick() const {
    return count_ == 0 ? 0 : entries_[OldestIndex()].tick;
}

std::uint32_t PositionHistory::NewestTick() const {
    return count_ == 0 ? 0 : entries_[NewestIndex()].tick;
}

Vec2 PositionHistory::At(std::uint32_t tick, Vec2 fallback) const {
    if (count_ == 0) return fallback;

    // 가장 최근 기록부터 거슬러 올라가며 tick 이하인 첫 기록을 찾는다.
    std::size_t index = NewestIndex();
    for (std::size_t i = 0; i < count_; ++i) {
        if (entries_[index].tick <= tick) return entries_[index].position;
        index = (index + kCapacity - 1) % kCapacity;
    }
    return entries_[OldestIndex()].position;  // tick 이 기록보다 이르다: 가장 오래된 기록
}

}  // namespace game
