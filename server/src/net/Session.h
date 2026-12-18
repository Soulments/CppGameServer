#pragma once

#include <array>
#include <chrono>
#include <cstdint>
#include <deque>
#include <functional>
#include <memory>
#include <string>
#include <vector>

#include <asio.hpp>

#include "net/Packet.h"
#include "net/PacketHandler.h"

namespace google {
namespace protobuf {
class MessageLite;
}
}  // namespace google

namespace net {

class UdpServer;

// 세션에 붙는 플레이어 상태. 게임 로직(GameHandler)이 채우고 읽는다.
struct PlayerState {
    bool loggedIn = false;
    std::uint64_t playerId = 0;
    std::string nickname;
    std::uint32_t roomId = 0;  // 0 = 어느 방에도 없음
    bool rttProbeOptIn = false;  // 로그인 요청에서 RTT 프로브에 응답할 수 있다고 알렸다 (켜지 않은 클라이언트에는 프로브를 보내지 않는다)
    std::uint32_t rewindTicks = 0;  // 이 플레이어의 스킬 판정에 적용하는 지연 보상 상한(틱). 방에 입장할 때 정하고, 적응형이 켜져 있으면 매 틱 갱신한다

    // 이동 시뮬레이션 상태 (GameHandler 가 관리한다)
    float x = 0.0f;
    float z = 0.0f;
    float dirX = 0.0f;  // 마지막으로 받은 유효한 입력 방향 (이미 정규화/제한됨)
    float dirZ = 0.0f;
    std::uint32_t lastInputSeq = 0;
    std::size_t spawnSlot = 0;
    std::uint32_t inputTick = 0;   // inputsInTick 을 센 틱 번호
    int inputsInTick = 0;          // 그 틱 동안 받은 MoveInput 수 (폭주 감지)

    // 전투 상태 (GameHandler 가 관리한다)
    int hp = 100;
    std::uint32_t respawnTick = 0;                  // 사망 상태일 때 부활할 틱 (0 = 사망 상태 아님)
    std::array<std::uint32_t, 8> skillReadyTick{};  // 스킬 번호별로 다시 쓸 수 있는 틱
    std::uint32_t lastSkillSeq = 0;                 // 마지막으로 처리한 스킬 요청 번호
    std::uint32_t skillTick = 0;                    // skillsInTick 을 센 틱 번호
    int skillsInTick = 0;                           // 그 틱 동안 받은 SkillRequest 수 (폭주 감지)
};

// 클라이언트 연결 1개. Proactor 방식(async_read / async_write 완료 핸들러)으로 동작한다.
// 현재는 io_context 스레드가 1개라서 strand 없이 안전하다. 스레드를 늘릴 때는 strand 로 감싼다.
class Session : public std::enable_shared_from_this<Session> {
public:
    using CloseCallback = std::function<void(std::uint64_t sessionId)>;

    Session(asio::ip::tcp::socket socket, std::uint64_t id, std::chrono::seconds idleTimeout,
            PacketHandler& handler, CloseCallback onClose);

    void Start();
    void Close(const char* reason);  // 여러 번 불러도 한 번만 처리한다.

    // protobuf 메시지를 직렬화해서 [헤더 + payload] 패킷으로 보낸다.
    void SendMessage(PacketType type, const google::protobuf::MessageLite& message);

    // 이 세션이 쓸 UDP 토큰을 만든다 (서버가 UDP 를 켠 때만 부른다). 토큰은 로그인 응답으로 클라이언트에 전달된다.
    // 세션을 shared_ptr 로 만든 뒤에 불러야 한다.
    void EnableUdp(UdpServer& udp);
    std::uint64_t udp_token() const { return udpToken_; }  // 0 = UDP 를 쓰지 않는다

    // UDP 서버가 유효한 UdpHello 를 받았다: 보낸 주소를 이 세션의 UDP 주소로 기억한다 (같은 토큰의 새 주소가 오면 바꾼다).
    // 보낸 주소의 IP 가 이 세션의 TCP 상대 IP 와 다르면 받아들이지 않고 false 를 돌려준다 (포트는 달라도 된다: NAT 가 포트를 바꾼다).
    // 출발지를 위조한 Hello 로 스냅샷 스트림을 남의 주소로 돌리지 못하게 하는 검사다.
    bool OnUdpHello(const asio::ip::udp::endpoint& from);
    bool HasUdpEndpoint() const { return udpBound_; }

    // 클라이언트의 UdpReady / UdpFallbackRequest. 활성이면 스냅샷이 UDP 로 가고 아니면 TCP 로 간다.
    // 주소를 아직 모르면 활성화하지 않고 false 를 돌려준다 (TCP 유지).
    bool ActivateUdp();
    void DeactivateUdp();
    bool udp_active() const { return udpActive_; }

    // WorldSnapshot 을 보낸다. UDP 가 활성이면 데이터그램으로(유실되어도 다시 보내지 않는다), 아니면 TCP 로 보낸다.
    // 데이터그램 크기 제한(1200바이트)을 넘는 스냅샷은 TCP 로 보낸다.
    void SendSnapshot(const google::protobuf::MessageLite& snapshot);

    std::uint64_t id() const { return id_; }
    bool IsClosed() const { return closed_; }
    PlayerState& player() { return player_; }
    const PlayerState& player() const { return player_; }

private:
    void ReadHeader();
    void ReadPayload();
    void HandlePacket();

    void Send(PacketType type, const std::uint8_t* data, std::size_t size);
    void DoWrite();

    void ArmIdleTimer();

    asio::ip::tcp::socket socket_;
    asio::steady_timer idleTimer_;
    std::uint64_t id_;
    std::chrono::seconds idleTimeout_;
    PacketHandler& handler_;
    CloseCallback onClose_;
    std::string peer_;
    asio::ip::address tcpPeerAddress_;  // TCP 상대의 IP (UDP Hello 의 출발지 검사용)
    bool tcpPeerKnown_ = false;
    std::chrono::steady_clock::time_point lastUdpLog_{};  // 주소가 바뀐 Hello 의 로그를 초당 한 번으로 제한한다
    bool closed_ = false;
    PlayerState player_;

    std::array<std::uint8_t, kHeaderSize> headerBuf_{};
    PacketHeader header_{};
    std::vector<std::uint8_t> payload_;

    std::deque<std::vector<std::uint8_t>> writeQueue_;

    // UDP 스냅샷 (서버가 UDP 를 켠 때만 의미가 있다)
    UdpServer* udp_ = nullptr;
    std::uint64_t udpToken_ = 0;
    bool udpBound_ = false;   // UdpHello 로 주소를 알고 있다
    bool udpActive_ = false;  // UdpReady 를 받아서 스냅샷을 UDP 로 보내는 중
    asio::ip::udp::endpoint udpEndpoint_;
};

}  // namespace net
