#pragma once

#include <chrono>
#include <cstddef>
#include <cstdint>
#include <memory>
#include <string>
#include <unordered_map>
#include <unordered_set>
#include <vector>

#include "game/Combat.h"
#include "game/PositionHistory.h"
#include "game/RewindCap.h"
#include "game/RttEstimator.h"
#include "game/RttProbeTracker.h"
#include "net/PacketHandler.h"
#include "net/Session.h"

namespace game {

constexpr std::size_t kMaxRoomPlayers = 4;
constexpr std::uint32_t kMaxRoomId = 1000;
constexpr std::size_t kMaxNicknameBytes = 16;
// 한 틱(50ms) 동안 받을 수 있는 MoveInput 의 상한. 정상 클라이언트는 틱당 1~2개를 보내고,
// 네트워크 정체 뒤에 몰려 와도 이보다 훨씬 적다. 넘으면 폭주로 보고 연결을 끊는다.
constexpr int kMaxInputsPerTick = 100;
// 한 틱(50ms) 동안 받을 수 있는 SkillRequest 의 상한. 쿨타임이 있는 스킬을 이보다 빨리 보낼 이유가 없어서, 넘으면 폭주로 보고 연결을 끊는다.
constexpr int kMaxSkillRequestsPerTick = 20;

// RTT 프로브 (docs/protocol.md 12장). 프로브는 방에 있는 동안 1초마다 보내고, 응답을 기다리는 프로브가 이만큼 쌓이면 새로 보내지 않는다.
// 응답이 없는 클라이언트에게 프로브가 쌓이지 않게 하는 한도다 (기한 2초, 주기 1초라서 정상 클라이언트는 2개를 넘지 않는다).
constexpr std::uint32_t kRttProbeIntervalTicks = 20;
constexpr std::size_t kMaxRttProbesInFlight = 3;
// 한 틱(50ms) 동안 받을 수 있는 RttProbeReply 의 상한. 정상 클라이언트는 1초에 하나라서, 넘으면 폭주로 보고 연결을 끊는다.
constexpr int kMaxRttRepliesPerTick = 20;

// 로그인, 방 입장/퇴장, 이동 입력, 스킬 요청을 처리하고 매 틱 이동 시뮬레이션, 사망·부활, 스냅샷 전송을 한다.
// 모든 호출이 io_context 스레드 1개에서 순차 실행되므로 잠금이 필요 없다.
class GameHandler : public net::PacketHandler {
public:
    bool OnPacket(net::Session& session, std::uint16_t type, const std::uint8_t* data,
                  std::size_t size) override;
    void OnSessionClosed(net::Session& session) override;

    // 지연 보상으로 되감을 수 있는 최대 틱 수 (기본 kMaxRewindTicks = 4). 0 이면 지연 보상을 끈다.
    // 위치 기록 용량(PositionHistory::kCapacity)보다 작아야 해서 넘는 값은 그 한도로 줄인다. 서버를 시작할 때 한 번만 정한다.
    // 적응형이 꺼져 있으면 모든 플레이어에게 이 값을 그대로 쓴다. 적응형이 켜져 있으면 이 값은 **전체 상한**이고,
    // 플레이어마다 RTT 추정치에 맞춰 정한 상한이 이 값을 넘지 못한다.
    void SetMaxRewindTicks(std::uint32_t ticks);
    std::uint32_t max_rewind_ticks() const { return maxRewindTicks_; }

    // 적응형 지연 보상 (시작 옵션 adaptive, 기본 꺼짐). 켜면 서버가 RTT 프로브에 응답할 수 있다고 알린 클라이언트에게 프로브를 보내
    // RTT 를 직접 재고, 그 추정치로 플레이어별 지연 보상 상한을 정한다 (RewindCap, docs/decisions.md 11장).
    // 프로브에 응답하지 않는 클라이언트(옛 클라이언트, 응답 없음)와 추정치가 아직 없는 구간은 기본 상한(min(4, 전체 상한))이다.
    // 꺼져 있으면 프로브를 보내지 않고 동작은 이전과 같다. 서버를 시작할 때 한 번만 정한다.
    void SetAdaptiveRewind(bool enabled) { adaptive_ = enabled; }
    bool adaptive_rewind() const { return adaptive_; }

    // 서버 틱 1회: 방마다 이동을 적용하고 WorldSnapshot 을 방의 모든 플레이어에게 보낸다. GameLoop 가 부른다.
    void Tick(std::uint32_t tick);

private:
    struct Room {
        std::vector<std::shared_ptr<net::Session>> members;  // 입장 순서
    };

    bool HandleLogin(net::Session& session, const std::uint8_t* data, std::size_t size);
    bool HandleJoinRoom(net::Session& session, const std::uint8_t* data, std::size_t size);
    bool HandleMoveInput(net::Session& session, const std::uint8_t* data, std::size_t size);
    bool HandleSkillRequest(net::Session& session, const std::uint8_t* data, std::size_t size);
    bool HandleUdpReady(net::Session& session, const std::uint8_t* data, std::size_t size);
    bool HandleUdpFallback(net::Session& session, const std::uint8_t* data, std::size_t size);
    bool HandleRttProbeReply(net::Session& session, const std::uint8_t* data, std::size_t size);
    void MaybeSendRttProbe(net::Session& session, std::uint32_t tick);
    void UpdateRewindCap(net::Session& session, std::uint32_t tick);
    void LeaveRoom(net::Session& session);

    // 서버 단조 시계의 마이크로초 (서버 시작 후 경과). 프로브의 보낸 시각과 RTT 계산에 쓴다.
    std::int64_t NowUs() const;

    static bool IsValidNickname(const std::string& nickname);

    // 플레이어(세션)마다 하나. RTT 프로브를 받을 수 있는 클라이언트가 방에 있는 동안만 유지한다.
    struct RttState {
        RttState(std::uint32_t hardTicks, const RewindCapPolicy& policy, std::uint32_t startTick)
            : cap(hardTicks, policy, startTick) {}

        RttProbeTracker tracker;
        RttEstimator estimator;
        RewindCap cap;                     // 이 플레이어의 지연 보상 상한 (추정치로 정한다)
        std::uint32_t lastSampleTick = 0;  // 표본이 마지막으로 받아들여진 틱 (0 = 아직 없음)
        std::uint32_t lastProbeTick = 0;  // 0 = 아직 보낸 적 없음 (틱은 1부터)
        std::uint32_t replyTick = 0;      // repliesInTick 을 센 틱 번호
        int repliesInTick = 0;
        bool readyLogged = false;
    };

    std::uint32_t currentTick_ = 0;
    std::uint32_t maxRewindTicks_ = kMaxRewindTicks;  // 적응형이 꺼져 있으면 모두에게 적용하는 값, 켜져 있으면 전체 상한
    RewindCapPolicy rewindPolicy_;
    bool adaptive_ = false;
    std::chrono::steady_clock::time_point epoch_ = std::chrono::steady_clock::now();
    std::uint64_t nextPlayerId_ = 1;
    std::unordered_set<std::string> nicknamesInUse_;
    std::unordered_map<std::uint32_t, Room> rooms_;
    // 지연 보상용: 플레이어별 최근 위치 기록 (키는 player_id). 방에 있는 동안만 유지한다.
    std::unordered_map<std::uint64_t, PositionHistory> histories_;
    std::unordered_map<std::uint64_t, RttState> rtt_;  // 키는 player_id
};

}  // namespace game
