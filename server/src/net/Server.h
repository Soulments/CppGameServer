#pragma once

#include <chrono>
#include <cstdint>
#include <memory>
#include <unordered_map>

#include <asio.hpp>

#include "net/PacketHandler.h"
#include "net/Session.h"
#include "net/UdpServer.h"

namespace net {

// 접속을 받고 세션을 관리한다. 게임 패킷 처리는 handler 에 맡긴다.
class Server {
public:
    // enableUdp 가 true 이면 TCP 와 같은 번호의 UDP 포트도 열고(실패하면 예외), 세션마다 UDP 토큰을 만든다.
    Server(asio::io_context& io, std::uint16_t port, std::chrono::seconds idleTimeout,
           PacketHandler& handler, bool enableUdp = false);

    void Start();
    void Stop();  // 새 접속을 막고 모든 세션을 닫는다.

    std::size_t SessionCount() const { return sessions_.size(); }
    bool udp_enabled() const { return udp_ != nullptr; }

private:
    void Accept();
    void OnSessionClosed(std::uint64_t sessionId);

    asio::io_context& io_;
    asio::ip::tcp::acceptor acceptor_;
    std::chrono::seconds idleTimeout_;
    PacketHandler& handler_;
    std::uint64_t nextSessionId_ = 1;
    std::unordered_map<std::uint64_t, std::shared_ptr<Session>> sessions_;
    std::unique_ptr<UdpServer> udp_;  // UDP 를 끄면 null
};

}  // namespace net
