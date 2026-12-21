#include "game/RttProbeTracker.h"

namespace game {

RttProbeTracker::Probe RttProbeTracker::Issue(std::int64_t nowUs) {
    ++lastId_;
    Slot& slot = slots_[lastId_ % kSlots];  // 8개 전의 프로브가 있던 칸을 덮어쓴다 (프로브 주기보다 기한이 훨씬 짧아서 이미 끝난 것이다)
    slot.state = State::Pending;
    slot.id = lastId_;
    slot.sentUs = nowUs;
    ++stats_.sent;

    Probe probe;
    probe.id = lastId_;
    probe.sentUs = static_cast<std::uint64_t>(nowUs);
    return probe;
}

RttProbeTracker::Reply RttProbeTracker::OnReply(std::uint32_t id, std::uint64_t echoedSentUs, std::int64_t nowUs,
                                                std::int64_t* rttUs) {
    if (id == 0 || id > lastId_) {
        ++stats_.unknownId;
        return Reply::UnknownId;
    }
    Slot& slot = slots_[id % kSlots];
    if (slot.state == State::Free || slot.id != id) {
        ++stats_.unknownId;  // 이미 새 프로브가 그 칸을 덮어썼다
        return Reply::UnknownId;
    }
    if (slot.state == State::Answered) {
        ++stats_.duplicate;
        return Reply::Duplicate;
    }

    // 여기부터는 우리가 보낸 프로브에 대한 첫 응답이다. 시각이 기록과 다르면 위조이거나 다른 프로브의 것이다.
    // 진짜 응답이 뒤따를 수 있어서 이 프로브는 소비하지 않는다. 시계가 거꾸로 가는 입력도 같은 취급이다.
    if (echoedSentUs != static_cast<std::uint64_t>(slot.sentUs) || nowUs < slot.sentUs) {
        ++stats_.timeMismatch;
        return Reply::TimeMismatch;
    }

    slot.state = State::Answered;
    const std::int64_t rtt = nowUs - slot.sentUs;
    if (rtt > kTimeoutUs) {
        ++stats_.late;
        return Reply::Late;
    }

    ++stats_.accepted;
    if (rttUs != nullptr) *rttUs = rtt;
    return Reply::Accepted;
}

std::size_t RttProbeTracker::InFlight(std::int64_t nowUs) const {
    std::size_t count = 0;
    for (const Slot& slot : slots_) {
        if (slot.state == State::Pending && nowUs - slot.sentUs <= kTimeoutUs) ++count;
    }
    return count;
}

}  // namespace game
