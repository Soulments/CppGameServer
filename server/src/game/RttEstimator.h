#pragma once

#include <array>
#include <cstddef>
#include <cstdint>

namespace game {

// 서버가 직접 잰 왕복 시간(RTT) 표본에서 "이 플레이어의 지속적인 RTT"를 추정한다.
//
// 최근 kWindow 개 표본의 **최솟값**을 쓴다. 이유 (비교는 docs/decisions.md 11장):
//  - 클라이언트가 응답을 가끔 늦춰도 추정치가 오르지 않는다. 올리려면 창 안의 표본이 모두 늦어야 한다.
//  - TCP 손실 뒤 재전송을 기다리는 동안(head-of-line blocking) 생기는 일시적 정체가 추정치를 끌어올리지 못한다.
// 대가: 실제 RTT 가 올라가면 창이 모두 바뀔 때까지(kWindow 번 프로브) 추정치가 따라오지 않고, 정체가 계속되는 구간은 보상하지 못한다.
//
// 순수 계산 클래스다. 소켓도 시계도 읽지 않고 표본(마이크로초)만 받는다.
class RttEstimator {
public:
    static constexpr std::size_t kWindow = 8;      // 최근 몇 개 표본에서 최솟값을 고르나
    static constexpr std::size_t kMinSamples = 3;  // 이만큼 쌓이기 전에는 추정치를 쓰지 않는다 (Ready 가 false)

    void Clear();

    // 표본 하나(마이크로초)를 창에 넣는다. 음수는 받지 않고 false.
    bool AddSample(std::int64_t rttUs);

    std::size_t WindowCount() const { return count_; }          // 창 안의 표본 수 (최대 kWindow)
    std::uint64_t TotalAccepted() const { return total_; }       // 지금까지 받은 표본 수
    bool Ready() const { return count_ >= kMinSamples; }

    // 창 안의 최솟값. 표본이 없으면 0 (Ready 가 아닌 값은 쓰지 않는다).
    std::int64_t EstimateUs() const;

private:
    std::array<std::int64_t, kWindow> samples_{};
    std::size_t next_ = 0;  // 다음에 쓸 칸 (가장 오래된 표본의 칸)
    std::size_t count_ = 0;
    std::uint64_t total_ = 0;
};

}  // namespace game
