#include "net/UdpServer.h"

#include <random>

#include <google/protobuf/message_lite.h>

#include "game.pb.h"
#include "net/Log.h"
#include "net/Session.h"

namespace net {

namespace {

// 이 횟수만큼 연달아 오류가 나면 소켓이 망가진 것으로 보고 수신을 멈춘다 (오류 -> 재수신을 무한히 도는 것을 막는다).
constexpr int kMaxConsecutiveReceiveErrors = 1000;

std::uint64_t RandomToken() {
    // 예측할 수 없는 값이어야 한다: 토큰을 아는 사람이 그 세션의 UDP 주소를 정할 수 있다.
    static std::random_device device;
    return (static_cast<std::uint64_t>(device()) << 32) | static_cast<std::uint64_t>(device());
}

}  // namespace

UdpServer::UdpServer(asio::io_context& io, std::uint16_t port) : socket_(io) {
    const asio::ip::udp::endpoint endpoint(asio::ip::udp::v4(), port);
    socket_.open(endpoint.protocol());
    // UDP 에는 SO_REUSEADDR 를 쓰지 않는다: 같은 포트를 다른 프로세스가 함께 열어서 데이터그램을 나눠 갖는 일을 막는다.
    socket_.bind(endpoint);
    socket_.non_blocking(true);  // 송신이 막히면 기다리지 않고 버린다 (io_context 스레드를 멈추지 않는다)
    port_ = socket_.local_endpoint().port();
}

void UdpServer::Start() {
    Log("udp listening on port %u (datagram limit %zu bytes)", static_cast<unsigned>(port_), kMaxDatagramSize);
    Receive();
}

void UdpServer::Stop() {
    if (stopped_) return;
    stopped_ = true;
    std::error_code ec;
    socket_.close(ec);
    sessions_.clear();
    Log("udp stats: received %llu, invalid %llu, unknown token %llu, wrong address %llu, hello %llu, sent %llu, send dropped %llu, receive errors %llu",
        static_cast<unsigned long long>(stats_.received), static_cast<unsigned long long>(stats_.invalid),
        static_cast<unsigned long long>(stats_.unknownToken), static_cast<unsigned long long>(stats_.wrongAddress),
        static_cast<unsigned long long>(stats_.hellos),
        static_cast<unsigned long long>(stats_.sent), static_cast<unsigned long long>(stats_.sendDropped),
        static_cast<unsigned long long>(stats_.receiveErrors));
}

std::uint64_t UdpServer::RegisterSession(const std::shared_ptr<Session>& session) {
    std::uint64_t token = 0;
    do {
        token = RandomToken();
    } while (token == 0 || sessions_.count(token) > 0);
    sessions_[token] = session;
    return token;
}

void UdpServer::UnregisterSession(std::uint64_t token) {
    sessions_.erase(token);
}

UdpServer::SendResult UdpServer::Send(const asio::ip::udp::endpoint& to, PacketType type,
                                      const google::protobuf::MessageLite& message) {
    if (stopped_) return SendResult::Dropped;

    const std::size_t size = message.ByteSizeLong();
    if (kHeaderSize + size > kMaxDatagramSize) return SendResult::TooLarge;

    std::array<std::uint8_t, kMaxDatagramSize> datagram;
    PacketHeader header;
    header.payloadSize = static_cast<std::uint16_t>(size);
    header.type = static_cast<std::uint16_t>(type);
    EncodeHeader(header, datagram.data());
    if (size > 0 && !message.SerializeToArray(datagram.data() + kHeaderSize, static_cast<int>(size))) {
        return SendResult::Dropped;
    }

    std::error_code ec;
    socket_.send_to(asio::buffer(datagram.data(), kHeaderSize + size), to, 0, ec);
    if (ec) {
        ++stats_.sendDropped;  // would_block(송신 버퍼 가득) 포함: UDP 는 재시도하지 않고 다음 틱의 최신 값을 보낸다
        return SendResult::Dropped;
    }
    ++stats_.sent;
    return SendResult::Sent;
}

void UdpServer::Receive() {
    socket_.async_receive_from(asio::buffer(buffer_), sender_, [this](std::error_code ec, std::size_t bytes) {
        if (ec == asio::error::operation_aborted || stopped_) return;  // Stop() 으로 닫힘

        if (!ec) {
            consecutiveErrors_ = 0;
            OnDatagram(sender_, buffer_.data(), bytes);
        } else {
            // 보낸 쪽이 사라져서 생기는 오류가 대부분이다 (Windows 는 닫힌 포트로 보낸 데이터그램의 ICMP "포트 닿지 않음"을
            // 다음 수신 오류로 알려 준다). 이 오류들은 한 번뿐이라 무시하고 계속 받는다.
            ++stats_.receiveErrors;
            // 보낸 쪽이 사라져서 생기는 오류는 세지 않는다: 닫힌 클라이언트 포트로 스냅샷을 보낼 때마다 하나씩 생기는데,
            // 성공한 수신이 없는 한산한 서버에서는 이것만으로 한도에 닿아 새 클라이언트의 Hello 까지 영원히 못 받게 된다.
            // 이 오류는 한 번에 한 데이터그램에만 해당하므로 계속 받아도 무한 반복하지 않는다.
            const bool peerGone = ec == asio::error::connection_reset || ec == asio::error::connection_refused ||
                                  ec == asio::error::network_reset || ec == asio::error::connection_aborted;
            if (!peerGone && ++consecutiveErrors_ >= kMaxConsecutiveReceiveErrors) {
                Log("udp receive stopped after %d consecutive errors (last: %s)", consecutiveErrors_, ec.message().c_str());
                return;
            }
        }
        Receive();
    });
}

void UdpServer::OnDatagram(const asio::ip::udp::endpoint& from, const std::uint8_t* data, std::size_t size) {
    ++stats_.received;

    // 형식이 틀린 데이터그램은 이유를 알려 주지 않고 버린다 (응답하면 스캔과 반사 공격에 쓰인다).
    PacketHeader header;
    if (!ParseDatagramHeader(data, size, header) || header.type != static_cast<std::uint16_t>(PacketType::UdpHello)) {
        ++stats_.invalid;
        return;
    }

    static const std::uint8_t kEmpty = 0;  // 빈 payload 의 data() 가 nullptr 일 수 있어서 항상 유효한 주소를 준다
    cppgs::UdpHello hello;
    if (!hello.ParseFromArray(header.payloadSize == 0 ? &kEmpty : data + kHeaderSize, static_cast<int>(header.payloadSize)) ||
        hello.token() == 0) {
        ++stats_.invalid;
        return;
    }

    const auto found = sessions_.find(hello.token());
    std::shared_ptr<Session> session = found == sessions_.end() ? nullptr : found->second.lock();
    if (!session || session->IsClosed()) {
        ++stats_.unknownToken;
        return;
    }

    if (!session->OnUdpHello(from)) {
        ++stats_.wrongAddress;  // 응답하지 않는다: 위조된 출발지로 Ack 를 보내지 않는다
        return;
    }

    cppgs::UdpHelloAck ack;
    ack.set_token(hello.token());
    if (Send(from, PacketType::UdpHelloAck, ack) == SendResult::Sent) ++stats_.hellos;
}

}  // namespace net
