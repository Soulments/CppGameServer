#include <chrono>
#include <csignal>
#include <cstdio>
#include <cstdlib>
#include <exception>

#include <asio.hpp>

#include "game/GameHandler.h"
#include "game/Combat.h"
#include "game/GameLoop.h"
#include "game/Simulation.h"
#include "net/Log.h"
#include "net/Server.h"

namespace {

constexpr long kDefaultPort = 7777;
constexpr long kDefaultIdleSeconds = 10;
constexpr long kMaxRewindOption = 15;  // PositionHistory 용량(16)보다 작아야 한다

bool ParseNumber(const char* text, long min, long max, long& out) {
    char* end = nullptr;
    const long value = std::strtol(text, &end, 10);
    if (end == text || *end != '\0' || value < min || value > max) return false;
    out = value;
    return true;
}

}  // namespace

int main(int argc, char** argv) {
    long port = kDefaultPort;
    long idleSeconds = kDefaultIdleSeconds;
    long rewindTicks = static_cast<long>(game::kMaxRewindTicks);
    long udpEnabled = 1;  // 0 이면 UDP 소켓을 열지 않고 스냅샷을 항상 TCP 로 보낸다 (같은 빌드로 TCP 와 UDP 를 비교하는 용도)
    long adaptive = 0;    // 1 이면 RTT 프로브를 보내 플레이어별 RTT 를 잰다 (기본 0: 프로브 없음, 동작은 이전과 같다)

    if ((argc >= 2 && !ParseNumber(argv[1], 1, 65535, port)) ||
        (argc >= 3 && !ParseNumber(argv[2], 1, 3600, idleSeconds)) ||
        (argc >= 4 && !ParseNumber(argv[3], 0, kMaxRewindOption, rewindTicks)) ||
        (argc >= 5 && !ParseNumber(argv[4], 0, 1, udpEnabled)) || (argc >= 6 && !ParseNumber(argv[5], 0, 1, adaptive)) ||
        argc > 6) {
        std::fprintf(stderr, "usage: %s [port 1-65535] [idleTimeoutSeconds 1-3600] [maxRewindTicks 0-%ld] [udp 0|1] [adaptive 0|1]\n",
                     argv[0], kMaxRewindOption);
        return 1;
    }

    try {
        asio::io_context io;
        game::GameHandler handler;  // Server 보다 먼저 만들어서 나중에 소멸한다
        handler.SetMaxRewindTicks(static_cast<std::uint32_t>(rewindTicks));
        net::Log("lag compensation: rewind up to %u ticks (%u ms)", static_cast<unsigned>(handler.max_rewind_ticks()),
                 static_cast<unsigned>(handler.max_rewind_ticks() * 1000 / game::kTickRate));
        handler.SetAdaptiveRewind(adaptive != 0);
        if (adaptive != 0) {
            net::Log("adaptive rewind: on (rtt probes to clients that opted in; per-player cap from rtt, hard cap %u ticks, default %u ticks)",
                     static_cast<unsigned>(handler.max_rewind_ticks()),
                     static_cast<unsigned>(game::DefaultRewindTicks(handler.max_rewind_ticks(), game::RewindCapPolicy{})));
        }
        net::Server server(io, static_cast<std::uint16_t>(port),
                           std::chrono::seconds(idleSeconds), handler, udpEnabled != 0);
        if (udpEnabled == 0) net::Log("udp snapshots disabled (tcp only)");

        game::GameLoop loop(io, handler);  // 20Hz 틱: 이동 시뮬레이션과 스냅샷 전송

        asio::signal_set signals(io, SIGINT, SIGTERM);
        signals.async_wait([&server, &loop](std::error_code ec, int /*signal*/) {
            if (ec) return;
            net::Log("shutdown requested");
            loop.Stop();  // 타이머가 남아 있으면 io.run() 이 끝나지 않는다
            server.Stop();
        });

        server.Start();
        loop.Start();
        io.run();  // 스레드 1개. 모든 완료 핸들러가 이 스레드에서 순차 실행된다.
        net::Log("server stopped");
    } catch (const std::exception& e) {
        std::fprintf(stderr, "fatal: %s\n", e.what());
        return 1;
    }
    return 0;
}
