#include "game/RttEstimator.h"

#include <algorithm>

namespace game {

void RttEstimator::Clear() {
    samples_.fill(0);
    next_ = 0;
    count_ = 0;
    total_ = 0;
}

bool RttEstimator::AddSample(std::int64_t rttUs) {
    if (rttUs < 0) return false;
    samples_[next_] = rttUs;  // 창이 가득 차 있으면 가장 오래된 표본을 덮어쓴다
    next_ = (next_ + 1) % kWindow;
    if (count_ < kWindow) ++count_;
    ++total_;
    return true;
}

std::int64_t RttEstimator::EstimateUs() const {
    if (count_ == 0) return 0;
    // 창이 덜 찼을 때 쓰인 칸은 0 ~ count_-1 이다 (next_ 는 count_ 와 같다). 가득 차면 전체.
    const std::size_t used = count_;
    return *std::min_element(samples_.begin(), samples_.begin() + static_cast<std::ptrdiff_t>(used));
}

}  // namespace game
