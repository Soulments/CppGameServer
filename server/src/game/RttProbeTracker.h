#pragma once

#include <array>
#include <cstddef>
#include <cstdint>

namespace game {

// 서버가 보낸 RTT 프로브와 클라이언트의 응답을 짝지어 검증한다. 세션(플레이어)마다 하나.
//
// 서버는 프로브마다 (id, 보낸 서버 시각)을 자기 쪽에 기록해 두고, 응답이 오면 **자기가 기록한 시각**과 지금 시각의 차이를 RTT 로 쓴다.
// 응답에 담겨 오는 시각은 기록과 같은지 확인하는 데만 쓰고 계산에는 쓰지 않는다 (클라이언트가 보내는 시각 값은 믿지 않는다).
// 이 확인이 막는 것: 프로브를 받기도 전에 id 를 추측해서 미리 보낸 응답(RTT 를 작게 보이게 함), 다른 프로브의 시각을 붙인 응답.
//
// 순수 계산 클래스다. 시계는 읽지 않고, 호출하는 쪽이 같은 단조 시계의 마이크로초 값을 넘긴다.
class RttProbeTracker {
public:
    static constexpr std::size_t kSlots = 8;               // 기록해 두는 프로브 수 (id 순환)
    static constexpr std::int64_t kTimeoutUs = 2'000'000;  // 이보다 늦은 응답은 표본으로 쓰지 않는다 (2초)

    struct Probe {
        std::uint32_t id = 0;
        std::uint64_t sentUs = 0;
    };

    enum class Reply {
        Accepted,      // 표본으로 쓴다
        UnknownId,     // 보낸 적 없는 id (위조, 미래 id, 이미 덮어써진 옛 id)
        Duplicate,     // 이미 응답을 받은 id (같은 응답을 다시 보냄, id 재사용)
        TimeMismatch,  // id 는 맞지만 응답에 담긴 서버 시각이 우리가 기록한 것과 다름 (이 id 는 소비하지 않는다)
        Late,          // 기한(kTimeoutUs)을 넘긴 뒤에 온 응답 (표본으로 쓰지 않고 id 를 소비한다)
    };

    struct Stats {
        std::uint64_t sent = 0;
        std::uint64_t accepted = 0;
        std::uint64_t unknownId = 0;
        std::uint64_t duplicate = 0;
        std::uint64_t timeMismatch = 0;
        std::uint64_t late = 0;
    };

    // 새 프로브를 만든다. id 는 1부터 1씩 늘고, 보낸 시각을 기록한다. 이 프로브를 실제로 보내는 것은 호출하는 쪽이다.
    Probe Issue(std::int64_t nowUs);

    // 응답을 검증한다. Accepted 이면 *rttUs 에 서버가 직접 계산한 RTT(마이크로초)를 돌려준다.
    Reply OnReply(std::uint32_t id, std::uint64_t echoedSentUs, std::int64_t nowUs, std::int64_t* rttUs);

    // 응답을 기다리는 중이고 아직 기한 안인 프로브 수. 응답하지 않는 클라이언트에게 프로브가 쌓이지 않게 하는 데 쓴다.
    std::size_t InFlight(std::int64_t nowUs) const;

    std::uint32_t last_id() const { return lastId_; }
    const Stats& stats() const { return stats_; }

private:
    enum class State : std::uint8_t { Free, Pending, Answered };

    struct Slot {
        State state = State::Free;
        std::uint32_t id = 0;
        std::int64_t sentUs = 0;
    };

    std::array<Slot, kSlots> slots_{};
    std::uint32_t lastId_ = 0;
    Stats stats_;
};

}  // namespace game
