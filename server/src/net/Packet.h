#pragma once

#include <cstddef>
#include <cstdint>

namespace net {

// Wire format (little-endian, 구조체를 그대로 보내지 않고 바이트 단위로 직렬화한다):
//
//   +----------------+-----------+------------------+
//   | payloadSize u16| type u16  | payload (N bytes)|
//   +----------------+-----------+------------------+
//
// payloadSize 는 헤더를 제외한 payload 길이다.
// Ping/Pong 의 payload 는 임의 바이트이고, 나머지는 proto/game.proto 의 protobuf 메시지다.
constexpr std::size_t kHeaderSize = 4;
constexpr std::size_t kMaxPayloadSize = 4096;

// UDP 데이터그램 하나 = 패킷 하나이고 [헤더 + payload] 전체가 이 크기 이하다 (이더넷 MTU 1500 에서 IP/UDP 헤더와 터널 여유를 뺀 값).
// 이보다 크면 IP 단편화로 하나만 사라져도 전체가 사라지므로 보내지도 받지도 않는다.
constexpr std::size_t kMaxDatagramSize = 1200;

// 값은 docs/protocol.md 와 client-unity/Assets/Scripts/Network/PacketProtocol.cs 와 같아야 한다.
enum class PacketType : std::uint16_t {
    Ping = 1,  // 클라 -> 서버 (하트비트). payload 는 임의 바이트, Pong 이 그대로 되돌려 준다.
    Pong = 2,  // 서버 -> 클라

    LoginRequest = 3,       // 클라 -> 서버
    LoginResponse = 4,      // 서버 -> 클라
    JoinRoomRequest = 5,    // 클라 -> 서버
    JoinRoomResponse = 6,   // 서버 -> 클라
    PlayerJoined = 7,       // 서버 -> 같은 방의 다른 클라
    PlayerLeft = 8,         // 서버 -> 같은 방의 다른 클라

    MoveInput = 9,          // 클라 -> 서버 (이동 입력)
    WorldSnapshot = 10,     // 서버 -> 같은 방의 모든 클라 (매 틱)

    SkillRequest = 11,      // 클라 -> 서버
    SkillResult = 12,       // 서버 -> 요청한 클라
    SkillEvent = 13,        // 서버 -> 같은 방의 모든 클라

    // UDP 스냅샷 (docs/protocol.md 11장)
    UdpReady = 14,            // 클라 -> 서버 (TCP): UDP 가 연결됐으니 스냅샷을 UDP 로 보내 달라
    UdpFallbackRequest = 15,  // 클라 -> 서버 (TCP): UDP 스냅샷이 안 오니 TCP 로 돌아가 달라
    UdpHello = 16,            // 클라 -> 서버 (UDP 데이터그램): 토큰으로 세션과 주소를 잇는다
    UdpHelloAck = 17,         // 서버 -> 클라 (UDP 데이터그램): UdpHello 응답

    // 서버가 직접 재는 RTT (docs/protocol.md 12장). 둘 다 TCP.
    RttProbe = 18,       // 서버 -> 클라: 프로브 id 와 서버 시각. 클라이언트는 payload 를 그대로 되돌린다
    RttProbeReply = 19,  // 클라 -> 서버
};

struct PacketHeader {
    std::uint16_t payloadSize = 0;
    std::uint16_t type = 0;
};

inline void EncodeHeader(const PacketHeader& header, std::uint8_t* out) {
    out[0] = static_cast<std::uint8_t>(header.payloadSize & 0xFF);
    out[1] = static_cast<std::uint8_t>((header.payloadSize >> 8) & 0xFF);
    out[2] = static_cast<std::uint8_t>(header.type & 0xFF);
    out[3] = static_cast<std::uint8_t>((header.type >> 8) & 0xFF);
}

inline PacketHeader DecodeHeader(const std::uint8_t* in) {
    PacketHeader header;
    header.payloadSize = static_cast<std::uint16_t>(in[0] | (in[1] << 8));
    header.type = static_cast<std::uint16_t>(in[2] | (in[3] << 8));
    return header;
}

// 수신한 데이터그램이 형식에 맞는지 확인하고 헤더를 돌려준다. 형식이 틀리면 false (서버는 아무 응답 없이 버린다).
// 형식: 크기가 헤더(4) 이상 1200 이하이고, 헤더의 payloadSize 가 나머지 바이트 수와 정확히 같다 (TCP 와 달리 이어 붙은 패킷이 없다).
inline bool ParseDatagramHeader(const std::uint8_t* data, std::size_t size, PacketHeader& header) {
    if (data == nullptr || size < kHeaderSize || size > kMaxDatagramSize) return false;
    header = DecodeHeader(data);
    return static_cast<std::size_t>(header.payloadSize) == size - kHeaderSize;
}

}  // namespace net
