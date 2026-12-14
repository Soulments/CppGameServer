// UDP 데이터그램 형식 검사(net::ParseDatagramHeader)의 단위 테스트. 소켓 없이 경계 값만 확인한다.
#include <cstdint>
#include <cstdio>
#include <vector>

#include "net/Packet.h"

namespace {

int g_failures = 0;

void Check(bool condition, const char* message) {
    if (!condition) {
        ++g_failures;
        std::printf("FAIL  %s\n", message);
    }
}

// [payloadSize][type] 헤더에 payload 바이트를 붙인 데이터그램. declaredSize 가 -1 이면 실제 payload 길이를 쓴다.
std::vector<std::uint8_t> Make(std::size_t payloadBytes, int declaredSize = -1, std::uint16_t type = 16) {
    std::vector<std::uint8_t> out(net::kHeaderSize + payloadBytes, 0xAB);
    net::PacketHeader header;
    header.payloadSize = static_cast<std::uint16_t>(declaredSize < 0 ? payloadBytes : static_cast<std::size_t>(declaredSize));
    header.type = type;
    net::EncodeHeader(header, out.data());
    return out;
}

bool Valid(const std::vector<std::uint8_t>& datagram) {
    net::PacketHeader header;
    return net::ParseDatagramHeader(datagram.data(), datagram.size(), header);
}

}  // namespace

int main() {
    net::PacketHeader header;

    Check(Valid(Make(0)), "header only (empty payload) is valid");
    Check(Valid(Make(9)), "typical hello is valid");
    Check(Valid(Make(net::kMaxDatagramSize - net::kHeaderSize)), "exactly 1200 bytes is valid");
    Check(!Valid(Make(net::kMaxDatagramSize - net::kHeaderSize + 1)), "1201 bytes is rejected");
    Check(!Valid(Make(4000)), "much larger than the limit is rejected");

    Check(!net::ParseDatagramHeader(nullptr, 0, header), "null is rejected");
    const std::vector<std::uint8_t> bytes(8, 0);
    Check(!net::ParseDatagramHeader(bytes.data(), 0, header), "empty datagram is rejected");
    Check(!net::ParseDatagramHeader(bytes.data(), 1, header), "1 byte is rejected");
    Check(!net::ParseDatagramHeader(bytes.data(), 3, header), "3 bytes (truncated header) is rejected");

    Check(!Valid(Make(9, 8)), "payloadSize smaller than the remaining bytes is rejected (trailing garbage)");
    Check(!Valid(Make(9, 10)), "payloadSize larger than the remaining bytes is rejected (truncated)");
    Check(!Valid(Make(0, 1)), "payloadSize 1 with no payload is rejected");
    Check(!Valid(Make(9, 65535)), "payloadSize 65535 is rejected");

    // 헤더 필드가 그대로 돌려진다 (리틀엔디안)
    const std::vector<std::uint8_t> hello = Make(300, -1, 0x1234);
    Check(net::ParseDatagramHeader(hello.data(), hello.size(), header) && header.payloadSize == 300 && header.type == 0x1234,
          "header fields are decoded little-endian");

    // 새 패킷 타입 값 (docs/protocol.md 와 같아야 한다)
    Check(static_cast<int>(net::PacketType::UdpReady) == 14 && static_cast<int>(net::PacketType::UdpFallbackRequest) == 15 &&
              static_cast<int>(net::PacketType::UdpHello) == 16 && static_cast<int>(net::PacketType::UdpHelloAck) == 17,
          "udp packet type values");

    if (g_failures == 0) std::printf("datagram_test passed\n");
    return g_failures == 0 ? 0 : 1;
}
