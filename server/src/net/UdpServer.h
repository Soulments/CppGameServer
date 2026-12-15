#pragma once

#include <array>
#include <cstdint>
#include <memory>
#include <unordered_map>

#include <asio.hpp>

#include "net/Packet.h"

namespace google {
namespace protobuf {
class MessageLite;
}
}  // namespace google

namespace net {

class Session;

// TCP 와 같은 번호의 UDP 포트에서 데이터그램을 받고 보낸다. io_context 스레드 1개에서 동작한다 (잠금 없음).
//
// 하는 일은 둘뿐이다.
//  1. 수신: UdpHello(토큰)를 받으면 토큰으로 세션을 찾아 그 세션의 UDP 주소로 기억시키고 UdpHelloAck 로 응답한다.
//     모르는 토큰이거나 형식이 틀린 데이터그램은 아무 응답 없이 버린다 (스캔이나 반사 공격에 쓰이지 않게).
//  2. 송신: 세션이 보내려는 패킷 1개를 데이터그램 1개로 보낸다. 한 번에 보내지 못하면(송신 버퍼가 가득) 기다리지 않고 버린다.
//     UDP 는 원래 유실될 수 있는 전송이고, 스냅샷은 다음 틱에 최신 값이 다시 오기 때문이다.
//
// 토큰은 로그인 응답(TCP)으로만 전달되는 임의 64비트 값이다. 토큰을 아는 것이 이 연결의 주인이라는 증거다.
class UdpServer {
public:
    enum class SendResult {
        Sent,
        TooLarge,  // 1200바이트를 넘는다: 호출자가 TCP 로 보내야 한다
        Dropped,   // 송신 버퍼가 가득 차거나 오류: 버렸다
    };

    struct Stats {
        std::uint64_t received = 0;       // 받은 데이터그램 수
        std::uint64_t invalid = 0;        // 형식이 틀려서 버린 수 (크기, 헤더, 타입, protobuf)
        std::uint64_t unknownToken = 0;   // 모르는 토큰이라 버린 수
        std::uint64_t wrongAddress = 0;   // 토큰은 맞지만 출발지 IP 가 세션의 TCP 상대 IP 와 달라서 버린 수
        std::uint64_t hellos = 0;         // 응답한 UdpHello 수
        std::uint64_t sent = 0;           // 보낸 데이터그램 수
        std::uint64_t sendDropped = 0;    // 송신 버퍼가 가득 차서 버린 수
        std::uint64_t receiveErrors = 0;  // 수신 오류 수 (Windows 의 ICMP 포트 닿지 않음 포함)
    };

    // 포트를 연다. 이미 쓰는 중이면 예외를 던진다 (서버를 시작하지 못한다).
    UdpServer(asio::io_context& io, std::uint16_t port);

    void Start();
    void Stop();  // 소켓을 닫고 등록된 토큰을 모두 지운다.

    // 세션에 쓸 새 토큰을 만든다 (0 이 아니고 현재 쓰는 토큰과 겹치지 않는다). 세션이 닫히면 UnregisterSession 으로 지운다.
    std::uint64_t RegisterSession(const std::shared_ptr<Session>& session);
    void UnregisterSession(std::uint64_t token);

    // 패킷 1개를 [헤더 + payload] 데이터그램 1개로 보낸다.
    SendResult Send(const asio::ip::udp::endpoint& to, PacketType type, const google::protobuf::MessageLite& message);

    const Stats& stats() const { return stats_; }
    std::uint16_t port() const { return port_; }
    std::size_t TokenCount() const { return sessions_.size(); }

private:
    void Receive();
    void OnDatagram(const asio::ip::udp::endpoint& from, const std::uint8_t* data, std::size_t size);

    asio::ip::udp::socket socket_;
    std::uint16_t port_ = 0;
    asio::ip::udp::endpoint sender_;
    // 수신 버퍼는 허용 크기(1200)보다 크게 잡아서, 더 큰 데이터그램이 잘려서 정상 크기로 보이지 않게 한다.
    std::array<std::uint8_t, 2048> buffer_{};
    std::unordered_map<std::uint64_t, std::weak_ptr<Session>> sessions_;
    int consecutiveErrors_ = 0;
    bool stopped_ = false;
    Stats stats_;
};

}  // namespace net
