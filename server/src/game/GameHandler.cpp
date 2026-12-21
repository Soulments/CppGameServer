#include "game/GameHandler.h"

#include <algorithm>
#include <array>
#include <tuple>

#include "game.pb.h"
#include "game/Combat.h"
#include "game/Simulation.h"
#include "net/Log.h"
#include "net/Packet.h"

namespace game {

using net::PacketType;

static_assert(kSkillSlots == std::tuple_size<decltype(net::PlayerState::skillReadyTick)>::value,
              "PlayerState::skillReadyTick 크기와 kSkillSlots 가 같아야 한다");

namespace {

void FillPlayerInfo(cppgs::PlayerInfo* info, const net::Session& session) {
    info->set_player_id(session.player().playerId);
    info->set_nickname(session.player().nickname);
}

unsigned long long Sid(const net::Session& session) {
    return static_cast<unsigned long long>(session.id());
}

// payload 가 비어 있으면(예: 모든 필드가 기본값인 메시지) 빈 vector 의 data() 가 nullptr 일 수 있다.
// protobuf 는 이 포인터를 memcpy 에 그대로 넘기므로, nullptr 대신 항상 유효한 주소를 준다 (UBSan 지적 사항).
bool ParsePayload(google::protobuf::MessageLite& message, const std::uint8_t* data,
                  std::size_t size) {
    static const std::uint8_t kEmpty = 0;
    return message.ParseFromArray(size == 0 ? &kEmpty : data, static_cast<int>(size));
}

}  // namespace

void GameHandler::SetMaxRewindTicks(std::uint32_t ticks) {
    maxRewindTicks_ = std::min<std::uint32_t>(ticks, PositionHistory::kCapacity - 1);
}

bool GameHandler::OnPacket(net::Session& session, std::uint16_t type, const std::uint8_t* data,
                           std::size_t size) {
    switch (static_cast<PacketType>(type)) {
        case PacketType::LoginRequest:
            return HandleLogin(session, data, size);
        case PacketType::JoinRoomRequest:
            return HandleJoinRoom(session, data, size);
        case PacketType::MoveInput:
            return HandleMoveInput(session, data, size);
        case PacketType::SkillRequest:
            return HandleSkillRequest(session, data, size);
        case PacketType::UdpReady:
            return HandleUdpReady(session, data, size);
        case PacketType::UdpFallbackRequest:
            return HandleUdpFallback(session, data, size);
        case PacketType::RttProbeReply:
            return HandleRttProbeReply(session, data, size);
        default:
            // 모르는 타입이거나 서버 -> 클라 방향 전용 타입을 클라이언트가 보낸 경우.
            net::Log("[session %llu] rejected: unexpected packet type %u", Sid(session),
                     static_cast<unsigned>(type));
            return false;
    }
}

bool GameHandler::HandleLogin(net::Session& session, const std::uint8_t* data, std::size_t size) {
    cppgs::LoginRequest request;
    if (!ParsePayload(request, data, size)) {
        net::Log("[session %llu] rejected: malformed LoginRequest", Sid(session));
        return false;
    }

    cppgs::LoginResponse response;
    net::PlayerState& player = session.player();

    if (player.loggedIn) {
        response.set_result(cppgs::RESULT_INVALID_STATE);
    } else if (!IsValidNickname(request.nickname())) {
        response.set_result(cppgs::RESULT_INVALID_NICKNAME);
    } else if (nicknamesInUse_.count(request.nickname()) > 0) {
        response.set_result(cppgs::RESULT_DUPLICATE_NICKNAME);
    } else {
        player.loggedIn = true;
        player.playerId = nextPlayerId_++;
        player.nickname = request.nickname();
        player.rttProbeOptIn = request.supports_rtt_probe();
        nicknamesInUse_.insert(player.nickname);

        response.set_result(cppgs::RESULT_OK);
        FillPlayerInfo(response.mutable_player(), session);
        if (session.udp_token() != 0) response.set_udp_token(session.udp_token());  // 서버가 UDP 를 켠 때만
        net::Log("[session %llu] login: %s (player %llu)", Sid(session), player.nickname.c_str(),
                 static_cast<unsigned long long>(player.playerId));
    }

    session.SendMessage(PacketType::LoginResponse, response);
    return true;
}

bool GameHandler::HandleJoinRoom(net::Session& session, const std::uint8_t* data,
                                 std::size_t size) {
    cppgs::JoinRoomRequest request;
    if (!ParsePayload(request, data, size)) {
        net::Log("[session %llu] rejected: malformed JoinRoomRequest", Sid(session));
        return false;
    }

    cppgs::JoinRoomResponse response;
    net::PlayerState& player = session.player();
    const std::uint32_t roomId = request.room_id();
    response.set_room_id(roomId);

    if (!player.loggedIn || player.roomId != 0) {
        response.set_result(cppgs::RESULT_INVALID_STATE);
        session.SendMessage(PacketType::JoinRoomResponse, response);
        return true;
    }
    if (roomId == 0 || roomId > kMaxRoomId) {
        response.set_result(cppgs::RESULT_INVALID_ROOM);
        session.SendMessage(PacketType::JoinRoomResponse, response);
        return true;
    }

    auto found = rooms_.find(roomId);
    if (found != rooms_.end() && found->second.members.size() >= kMaxRoomPlayers) {
        response.set_result(cppgs::RESULT_ROOM_FULL);
        session.SendMessage(PacketType::JoinRoomResponse, response);
        return true;
    }

    // 방이 없으면 만든다. 이전 멤버 목록(복사본)으로 응답과 알림을 만든다.
    Room& room = rooms_[roomId];
    const std::vector<std::shared_ptr<net::Session>> others = room.members;

    // 방에서 비어 있는 스폰 슬롯 중 가장 앞의 것을 쓴다 (누가 나가도 남은 사람과 겹치지 않는다).
    std::array<bool, kSpawnSlotCount> slotUsed{};
    for (const auto& member : others) {
        const std::size_t used = member->player().spawnSlot;
        if (used < kSpawnSlotCount) slotUsed[used] = true;
    }
    std::size_t slot = 0;
    while (slot < kSpawnSlotCount && slotUsed[slot]) ++slot;
    if (slot == kSpawnSlotCount) slot = 0;  // 정원 검사 때문에 일어나지 않는다

    const Vec2 spawn = SpawnPosition(slot);
    player.spawnSlot = slot;
    player.x = spawn.x;
    player.z = spawn.z;
    player.dirX = 0.0f;
    player.dirZ = 0.0f;
    player.lastInputSeq = 0;
    player.hp = kMaxHp;
    player.respawnTick = 0;
    player.skillReadyTick.fill(0);
    player.lastSkillSeq = 0;

    // 입장한 틱의 스폰 위치부터 기록한다 (이전 방의 기록은 버린다).
    PositionHistory& history = histories_[player.playerId];
    history.Clear();
    history.Record(currentTick_, spawn);

    // 프로브에 응답할 수 있다고 알린 클라이언트만 RTT 를 잰다 (서버가 적응형을 켠 때만). 나머지는 표본이 없는 채로 둔다.
    // 지연 보상 상한: 적응형이 꺼져 있으면 이전과 같이 모두에게 maxRewindTicks_ 이다. 켜져 있으면 추정치가 생기기 전까지 기본 상한이고,
    // 프로브를 받는 플레이어는 이후 매 틱 추정치에 맞춰 갱신된다 (UpdateRewindCap).
    player.rewindTicks = adaptive_ ? DefaultRewindTicks(maxRewindTicks_, rewindPolicy_) : maxRewindTicks_;
    if (adaptive_ && player.rttProbeOptIn) {
        rtt_.erase(player.playerId);
        rtt_.emplace(player.playerId, RttState(maxRewindTicks_, rewindPolicy_, currentTick_));
    }

    room.members.push_back(session.shared_from_this());
    player.roomId = roomId;

    response.set_result(cppgs::RESULT_OK);
    for (const auto& member : others) FillPlayerInfo(response.add_players(), *member);
    FillPlayerInfo(response.add_players(), session);
    net::Log("[session %llu] %s joined room %u (%zu/%zu)", Sid(session), player.nickname.c_str(),
             static_cast<unsigned>(roomId), others.size() + 1, kMaxRoomPlayers);

    // 이 아래에서는 room 참조를 쓰지 않는다: Send 중 세션이 닫히면 방이 지워질 수 있다.
    session.SendMessage(PacketType::JoinRoomResponse, response);
    if (session.IsClosed()) return true;

    cppgs::PlayerJoined joined;
    FillPlayerInfo(joined.mutable_player(), session);
    for (const auto& member : others) {
        member->SendMessage(PacketType::PlayerJoined, joined);
    }
    return true;
}

bool GameHandler::HandleMoveInput(net::Session& session, const std::uint8_t* data,
                                  std::size_t size) {
    cppgs::MoveInput input;
    if (!ParsePayload(input, data, size)) {
        net::Log("[session %llu] rejected: malformed MoveInput", Sid(session));
        return false;
    }

    net::PlayerState& player = session.player();

    // 폭주 감지: 한 틱 동안 받은 입력 수를 센다 (방에 없어도 센다).
    if (player.inputTick != currentTick_) {
        player.inputTick = currentTick_;
        player.inputsInTick = 0;
    }
    if (++player.inputsInTick > kMaxInputsPerTick) {
        net::Log("[session %llu] rejected: MoveInput flood (> %d per tick)", Sid(session),
                 kMaxInputsPerTick);
        return false;
    }

    // 연속으로 흐르는 입력이라 아래 경우에는 오류 응답 없이 조용히 무시한다 (docs/protocol.md 참고).
    if (player.roomId == 0) return true;  // 방에 들어가기 전의 입력

    Vec2 direction;
    if (!SanitizeDirection(input.dir_x(), input.dir_z(), direction)) return true;  // NaN/무한대

    if (input.seq() <= player.lastInputSeq) return true;  // 오래되었거나 중복된 입력

    player.dirX = direction.x;
    player.dirZ = direction.z;
    player.lastInputSeq = input.seq();
    return true;
}

bool GameHandler::HandleSkillRequest(net::Session& session, const std::uint8_t* data,
                                     std::size_t size) {
    cppgs::SkillRequest request;
    if (!ParsePayload(request, data, size)) {
        net::Log("[session %llu] rejected: malformed SkillRequest", Sid(session));
        return false;
    }

    net::PlayerState& player = session.player();

    // 폭주 감지: 한 틱 동안 받은 요청 수를 센다 (방에 없어도 센다).
    if (player.skillTick != currentTick_) {
        player.skillTick = currentTick_;
        player.skillsInTick = 0;
    }
    if (++player.skillsInTick > kMaxSkillRequestsPerTick) {
        net::Log("[session %llu] rejected: SkillRequest flood (> %d per tick)", Sid(session),
                 kMaxSkillRequestsPerTick);
        return false;
    }

    cppgs::SkillResult result;
    result.set_request_seq(request.request_seq());
    result.set_skill_id(request.skill_id());
    result.set_tick(currentTick_);
    // 한 번씩 의미가 있는 요청이라 거부할 때도 이유를 응답한다 (이동 입력과 달리 조용히 무시하지 않는다).
    auto reject = [&](cppgs::SkillResultCode code, std::uint32_t readyTick) {
        result.set_result(code);
        result.set_ready_tick(readyTick);
        session.SendMessage(PacketType::SkillResult, result);
        return true;
    };

    // 검증 순서 (docs/protocol.md): 방 -> 요청 번호 -> 시전자/스킬/쿨타임 -> 대상 -> 거리
    if (!player.loggedIn || player.roomId == 0) return reject(cppgs::SKILL_NOT_IN_ROOM, 0);
    const auto room = rooms_.find(player.roomId);
    if (room == rooms_.end()) return reject(cppgs::SKILL_NOT_IN_ROOM, 0);

    if (request.request_seq() <= player.lastSkillSeq) return reject(cppgs::SKILL_STALE_REQUEST, 0);
    player.lastSkillSeq = request.request_seq();  // 이후 어떤 이유로 거부되어도 이 번호는 쓴 것이다

    const std::uint32_t skillId = request.skill_id();
    const std::uint32_t readyTick = skillId < kSkillSlots ? player.skillReadyTick[skillId] : 0;
    const SkillDef* skill = nullptr;
    switch (CheckCast(skillId, player.hp > 0, currentTick_, readyTick, &skill)) {
        case CastResult::Ok:
            break;
        case CastResult::CasterDead:
            return reject(cppgs::SKILL_CASTER_DEAD, 0);
        case CastResult::UnknownSkill:
            return reject(cppgs::SKILL_UNKNOWN_SKILL, 0);
        case CastResult::OnCooldown:
            return reject(cppgs::SKILL_ON_COOLDOWN, readyTick);
        default:
            return reject(cppgs::SKILL_UNKNOWN_SKILL, 0);  // CheckCast 가 돌려주지 않는 값
    }

    // 지연 보상: 대상은 클라이언트가 화면에서 보던 틱(view_tick)의 위치로 판정한다. view_tick 은 클라이언트의
    // 주장이라 믿지 않고 [지금 - 이 플레이어의 상한, 지금] 으로 자른다. 0 은 "보상 없음"(지금 위치)이다.
    // 상한은 적응형이 꺼져 있으면 모두 같은 값(maxRewindTicks_)이고, 켜져 있으면 플레이어의 RTT 추정치로 정한 값이다.
    // 시전자는 항상 현재 위치, 생존 여부(HP)와 방 소속도 현재 상태를 쓴다 (되감는 것은 대상의 위치뿐).
    const std::uint32_t usedTick = request.view_tick() == 0
                                       ? currentTick_
                                       : ClampViewTick(request.view_tick(), currentTick_, session.player().rewindTicks);
    result.set_used_view_tick(usedTick);

    const std::vector<std::shared_ptr<net::Session>> members = room->second.members;
    auto toCombatant = [&](const net::Session& s, std::uint32_t tick) {
        Combatant c;
        c.id = s.player().playerId;
        c.position = Vec2{s.player().x, s.player().z};
        c.hp = s.player().hp;
        const auto history = histories_.find(c.id);
        if (history != histories_.end()) c.position = history->second.At(tick, c.position);
        return c;
    };
    const Combatant caster = toCombatant(session, currentTick_);

    std::vector<std::shared_ptr<net::Session>> victims;  // 이 시전에 맞는 사람
    if (skill->kind == SkillKind::Target) {
        std::shared_ptr<net::Session> targetSession;
        for (const auto& member : members) {
            if (member->player().playerId == request.target_id()) {
                targetSession = member;
                break;
            }
        }
        Combatant target;
        if (targetSession) target = toCombatant(*targetSession, usedTick);

        switch (CheckTarget(*skill, caster, targetSession ? &target : nullptr)) {
            case CastResult::Ok:
                victims.push_back(targetSession);
                break;
            case CastResult::TargetDead:
                return reject(cppgs::SKILL_TARGET_DEAD, 0);
            case CastResult::OutOfRange:
                return reject(cppgs::SKILL_OUT_OF_RANGE, 0);
            default:
                return reject(cppgs::SKILL_INVALID_TARGET, 0);
        }
    } else {
        // 범위 스킬: 대상은 클라이언트가 정하지 않고 서버가 계산한다 (target_id 는 무시).
        std::vector<Combatant> others;
        std::vector<std::shared_ptr<net::Session>> otherSessions;
        for (const auto& member : members) {
            if (member.get() == &session) continue;
            others.push_back(toCombatant(*member, usedTick));
            otherSessions.push_back(member);
        }
        std::vector<std::size_t> indices;
        CollectAreaVictims(*skill, caster, others, indices);
        for (const std::size_t i : indices) victims.push_back(otherSessions[i]);
    }

    // 시전 성공: 쿨타임을 걸고 피해를 적용한다.
    player.skillReadyTick[skillId] = ReadyTickAfterCast(currentTick_, *skill);

    cppgs::SkillEvent event;
    event.set_tick(currentTick_);
    event.set_caster_id(player.playerId);
    event.set_skill_id(skillId);
    for (const auto& victim : victims) {
        net::PlayerState& target = victim->player();
        target.hp = ApplyDamage(target.hp, skill->damage);
        if (target.hp == 0) {
            target.respawnTick = currentTick_ + kRespawnTicks;
            net::Log("[session %llu] %s was defeated by %s", Sid(*victim), target.nickname.c_str(),
                     player.nickname.c_str());
        }
        cppgs::SkillHit* hit = event.add_hits();
        hit->set_target_id(target.playerId);
        hit->set_damage(static_cast<std::uint32_t>(skill->damage));
        hit->set_hp_after(static_cast<std::uint32_t>(target.hp));
    }
    net::Log("[session %llu] %s cast %s (%zu hit%s)", Sid(session), player.nickname.c_str(), skill->name,
             victims.size(), usedTick != currentTick_ ? ", rewound" : "");

    result.set_result(cppgs::SKILL_OK);
    result.set_ready_tick(player.skillReadyTick[skillId]);
    session.SendMessage(PacketType::SkillResult, result);

    // 전송 중 세션이 닫혀도 안전하도록 미리 복사해 둔 멤버 목록으로 보낸다 (시전자 포함).
    for (const auto& member : members) {
        member->SendMessage(PacketType::SkillEvent, event);
    }
    return true;
}

// UDP 로 전환 요청. 클라이언트가 UdpHelloAck 를 받은 뒤에만 보내는 정상 흐름이라, 조건이 맞지 않으면(UDP 꺼짐, Hello 를 받은 적 없음)
// 이동 입력처럼 조용히 무시하고 TCP 를 유지한다. 해석할 수 없는 payload 만 프로토콜 위반이다.
bool GameHandler::HandleUdpReady(net::Session& session, const std::uint8_t* data, std::size_t size) {
    cppgs::UdpReady request;
    if (!ParsePayload(request, data, size)) {
        net::Log("[session %llu] rejected: malformed UdpReady", Sid(session));
        return false;
    }
    if (!session.ActivateUdp()) {
        net::Log("[session %llu] UdpReady ignored (udp %s)", Sid(session),
                 session.udp_token() == 0 ? "disabled" : "address unknown, staying on tcp");
    }
    return true;
}

// 프로브 응답. 해석할 수 없는 payload 는 프로토콜 위반이고, 해석은 되지만 쓸 수 없는 응답(모르는 id, 중복, 시각 불일치, 늦은 응답)은
// 이동 입력처럼 조용히 무시한다 (정상 클라이언트도 늦거나 겹치는 응답을 보낼 수 있다). 무시한 응답은 세션의 통계로만 센다.
bool GameHandler::HandleRttProbeReply(net::Session& session, const std::uint8_t* data, std::size_t size) {
    cppgs::RttProbeReply reply;
    if (!ParsePayload(reply, data, size)) {
        net::Log("[session %llu] rejected: malformed RttProbeReply", Sid(session));
        return false;
    }

    const auto found = rtt_.find(session.player().playerId);
    if (!session.player().loggedIn || found == rtt_.end()) return true;  // 프로브를 보낸 적이 없는 세션의 응답 (꺼진 서버, 켜지 않은 클라이언트, 방 입장 전)
    RttState& state = found->second;

    if (state.replyTick != currentTick_) {
        state.replyTick = currentTick_;
        state.repliesInTick = 0;
    }
    if (++state.repliesInTick > kMaxRttRepliesPerTick) {
        net::Log("[session %llu] rejected: RttProbeReply flood (> %d per tick)", Sid(session), kMaxRttRepliesPerTick);
        return false;
    }

    // RTT 는 서버가 기록한 보낸 시각과 서버의 지금 시각으로 계산한다. 응답에 담긴 시각은 기록과 같은지 확인하는 데만 쓴다.
    std::int64_t rttUs = 0;
    if (state.tracker.OnReply(reply.probe_id(), reply.server_time_us(), NowUs(), &rttUs) == RttProbeTracker::Reply::Accepted) {
        state.estimator.AddSample(rttUs);
        state.lastSampleTick = currentTick_;
        if (state.estimator.Ready() && !state.readyLogged) {
            state.readyLogged = true;
            net::Log("[session %llu] %s rtt estimate ready: %.1f ms (min of %zu samples)", Sid(session),
                     session.player().nickname.c_str(), static_cast<double>(state.estimator.EstimateUs()) / 1000.0,
                     state.estimator.WindowCount());
        }
    }
    return true;
}

// 이 틱의 RTT 추정치로 플레이어의 지연 보상 상한을 갱신한다. 상한이 바뀐 틱만 로그를 남긴다 (바뀌는 속도는 RewindCap 이 제한한다).
// 프로브를 받지 않는 플레이어(rtt_ 에 없음)는 입장할 때 정한 값 그대로다.
void GameHandler::UpdateRewindCap(net::Session& session, std::uint32_t tick) {
    if (!adaptive_ || session.IsClosed()) return;
    net::PlayerState& player = session.player();
    const auto found = rtt_.find(player.playerId);
    if (found == rtt_.end()) return;
    RttState& state = found->second;

    const std::uint32_t before = state.cap.current();
    state.cap.Update(tick, state.estimator, state.lastSampleTick);
    player.rewindTicks = state.cap.current();
    if (state.cap.current() == before) return;

    if (state.cap.usedEstimate()) {
        net::Log("[session %llu] %s rewind cap %u -> %u ticks (tick %u, rtt estimate %.1f ms, target %u, hard cap %u)", Sid(session),
                 player.nickname.c_str(), static_cast<unsigned>(before), static_cast<unsigned>(state.cap.current()),
                 static_cast<unsigned>(tick), static_cast<double>(state.estimator.EstimateUs()) / 1000.0,
                 static_cast<unsigned>(state.cap.target()), static_cast<unsigned>(state.cap.hard()));
    } else {
        net::Log("[session %llu] %s rewind cap %u -> %u ticks (tick %u, no usable rtt estimate, target %u, hard cap %u)", Sid(session),
                 player.nickname.c_str(), static_cast<unsigned>(before), static_cast<unsigned>(state.cap.current()),
                 static_cast<unsigned>(tick), static_cast<unsigned>(state.cap.target()), static_cast<unsigned>(state.cap.hard()));
    }
}

// 프로브를 보낼 때가 됐으면 보낸다. 전송 중 세션이 닫히면 rtt_ 의 항목이 지워질 수 있어서, 보내기 전에 상태를 다 갱신하고 이후에는 쓰지 않는다.
void GameHandler::MaybeSendRttProbe(net::Session& session, std::uint32_t tick) {
    if (!adaptive_ || session.IsClosed()) return;
    const auto found = rtt_.find(session.player().playerId);
    if (found == rtt_.end()) return;
    RttState& state = found->second;

    if (state.lastProbeTick != 0 && tick - state.lastProbeTick < kRttProbeIntervalTicks) return;
    const std::int64_t now = NowUs();
    if (state.tracker.InFlight(now) >= kMaxRttProbesInFlight) return;  // 응답이 없는 클라이언트에게 프로브를 쌓지 않는다

    state.lastProbeTick = tick;
    const RttProbeTracker::Probe probe = state.tracker.Issue(now);
    cppgs::RttProbe message;
    message.set_probe_id(probe.id);
    message.set_server_time_us(probe.sentUs);
    session.SendMessage(PacketType::RttProbe, message);
}

std::int64_t GameHandler::NowUs() const {
    return std::chrono::duration_cast<std::chrono::microseconds>(std::chrono::steady_clock::now() - epoch_).count();
}

bool GameHandler::HandleUdpFallback(net::Session& session, const std::uint8_t* data, std::size_t size) {
    cppgs::UdpFallbackRequest request;
    if (!ParsePayload(request, data, size)) {
        net::Log("[session %llu] rejected: malformed UdpFallbackRequest", Sid(session));
        return false;
    }
    session.DeactivateUdp();
    return true;
}

void GameHandler::Tick(std::uint32_t tick) {
    currentTick_ = tick;

    // 방 번호를 복사해 둔다: 전송 중 세션이 닫히면 방이 지워질 수 있다.
    std::vector<std::uint32_t> roomIds;
    roomIds.reserve(rooms_.size());
    for (const auto& entry : rooms_) roomIds.push_back(entry.first);

    for (const std::uint32_t roomId : roomIds) {
        const auto found = rooms_.find(roomId);
        if (found == rooms_.end()) continue;
        const std::vector<std::shared_ptr<net::Session>> members = found->second.members;

        cppgs::WorldSnapshot snapshot;
        snapshot.set_tick(tick);
        for (const auto& member : members) {
            net::PlayerState& player = member->player();

            if (player.hp <= 0 && player.respawnTick != 0 && tick >= player.respawnTick) {
                player.hp = kMaxHp;  // 스폰 위치에서 만피로 부활한다
                player.respawnTick = 0;
                const Vec2 spawn = SpawnPosition(player.spawnSlot);
                player.x = spawn.x;
                player.z = spawn.z;
                net::Log("[session %llu] %s respawned (tick %u)", Sid(*member), player.nickname.c_str(),
                         static_cast<unsigned>(tick));
            }

            if (player.hp > 0) {  // 사망 상태에서는 움직이지 않는다
                const Vec2 next = Step({player.x, player.z}, {player.dirX, player.dirZ});
                player.x = next.x;
                player.z = next.z;
            }

            // 이 틱 동안 세션이 닫혀 방을 나갔다면 기록을 되살리지 않는다.
            if (player.roomId != 0) histories_[player.playerId].Record(tick, Vec2{player.x, player.z});

            cppgs::PlayerSnapshot* entry = snapshot.add_players();
            entry->set_player_id(player.playerId);
            entry->set_x(player.x);
            entry->set_z(player.z);
            entry->set_last_input_seq(player.lastInputSeq);
            entry->set_hp(static_cast<std::uint32_t>(player.hp));
        }

        for (const auto& member : members) {
            member->SendSnapshot(snapshot);  // UDP 가 활성인 세션은 데이터그램으로, 나머지는 TCP 로
            UpdateRewindCap(*member, tick);
            MaybeSendRttProbe(*member, tick);  // 세션이 닫힐 수 있어서 상태를 쓰는 일은 이 앞에서 끝낸다
        }
    }
}

void GameHandler::OnSessionClosed(net::Session& session) {
    LeaveRoom(session);

    net::PlayerState& player = session.player();
    if (player.loggedIn) {
        nicknamesInUse_.erase(player.nickname);
        player.loggedIn = false;
    }
}

void GameHandler::LeaveRoom(net::Session& session) {
    net::PlayerState& player = session.player();
    if (player.roomId == 0) return;

    const std::uint32_t roomId = player.roomId;
    player.roomId = 0;
    histories_.erase(player.playerId);  // 위치 기록은 방에 있는 동안만 유지한다

    const auto rtt = rtt_.find(player.playerId);
    if (rtt != rtt_.end()) {
        const RttProbeTracker::Stats& stats = rtt->second.tracker.stats();
        net::Log("[session %llu] %s rtt probes: sent %llu, accepted %llu, unknown %llu, duplicate %llu, mismatch %llu, late %llu, estimate_ms %.1f",
                 Sid(session), player.nickname.c_str(), static_cast<unsigned long long>(stats.sent),
                 static_cast<unsigned long long>(stats.accepted), static_cast<unsigned long long>(stats.unknownId),
                 static_cast<unsigned long long>(stats.duplicate), static_cast<unsigned long long>(stats.timeMismatch),
                 static_cast<unsigned long long>(stats.late),
                 rtt->second.estimator.Ready() ? static_cast<double>(rtt->second.estimator.EstimateUs()) / 1000.0 : -1.0);
        const RewindCap& cap = rtt->second.cap;
        net::Log("[session %llu] %s rewind cap final %u, peak %u, raised %llu, lowered %llu, hard cap %u", Sid(session),
                 player.nickname.c_str(), static_cast<unsigned>(cap.current()), static_cast<unsigned>(cap.peak()),
                 static_cast<unsigned long long>(cap.raises()), static_cast<unsigned long long>(cap.lowers()),
                 static_cast<unsigned>(cap.hard()));
        rtt_.erase(rtt);
    }

    auto found = rooms_.find(roomId);
    if (found == rooms_.end()) return;

    auto& members = found->second.members;
    members.erase(std::remove_if(members.begin(), members.end(),
                                 [&session](const std::shared_ptr<net::Session>& member) {
                                     return member.get() == &session;
                                 }),
                  members.end());

    // 남은 멤버 목록을 복사해 둔다: 알림을 보내다 다른 세션이 닫혀도 안전하게 순회하기 위해서다.
    const std::vector<std::shared_ptr<net::Session>> remaining = members;
    if (remaining.empty()) rooms_.erase(found);

    net::Log("[session %llu] %s left room %u (%zu left)", Sid(session), player.nickname.c_str(),
             static_cast<unsigned>(roomId), remaining.size());

    cppgs::PlayerLeft left;
    left.set_player_id(player.playerId);
    for (const auto& member : remaining) {
        member->SendMessage(PacketType::PlayerLeft, left);
    }
}

bool GameHandler::IsValidNickname(const std::string& nickname) {
    if (nickname.empty() || nickname.size() > kMaxNicknameBytes) return false;
    // 제어 문자(0x00~0x1F, 0x7F)는 허용하지 않는다. 길이는 문자 수가 아니라 바이트 수 기준이다.
    return std::none_of(nickname.begin(), nickname.end(), [](char c) {
        const unsigned char u = static_cast<unsigned char>(c);
        return u < 0x20 || u == 0x7F;
    });
}

}  // namespace game
