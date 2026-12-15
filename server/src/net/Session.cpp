#include "net/Session.h"

#include <cstring>
#include <utility>

#include <google/protobuf/message_lite.h>

#include "net/Log.h"
#include "net/UdpServer.h"

namespace net {

namespace {
// 느린 클라이언트가 송신 큐를 무한히 키우지 못하게 하는 상한.
constexpr std::size_t kMaxQueuedPackets = 1024;
}  // namespace

Session::Session(asio::ip::tcp::socket socket, std::uint64_t id,
                 std::chrono::seconds idleTimeout, PacketHandler& handler, CloseCallback onClose)
    : socket_(std::move(socket)),
      idleTimer_(socket_.get_executor()),
      id_(id),
      idleTimeout_(idleTimeout),
      handler_(handler),
      onClose_(std::move(onClose)) {
    std::error_code ec;
    const auto endpoint = socket_.remote_endpoint(ec);
    peer_ = ec ? "unknown" : endpoint.address().to_string() + ":" + std::to_string(endpoint.port());
    if (!ec) {
        tcpPeerAddress_ = endpoint.address();
        tcpPeerKnown_ = true;
    }
}

void Session::Start() {
    ArmIdleTimer();
    ReadHeader();
}

void Session::Close(const char* reason) {
    if (closed_) return;
    closed_ = true;

    Log("[session %llu] closed (%s) peer=%s", static_cast<unsigned long long>(id_), reason,
        peer_.c_str());

    if (udp_ != nullptr && udpToken_ != 0) udp_->UnregisterSession(udpToken_);
    udpActive_ = false;
    udpBound_ = false;

    std::error_code ec;
    idleTimer_.cancel();
    socket_.shutdown(asio::ip::tcp::socket::shutdown_both, ec);
    socket_.close(ec);
    // writeQueue_ 는 여기서 비우지 않는다. 진행 중인 async_write 가 front() 버퍼를 가리키고 있어서,
    // 취소가 완료되기 전에 해제하면 안 된다 (특히 IOCP). 핸들러가 self 를 잡고 있으므로
    // 모든 비동기 작업이 끝난 뒤 세션이 소멸될 때 함께 해제된다.

    handler_.OnSessionClosed(*this);  // 방 퇴장, 닉네임 해제 등 게임 상태 정리
    if (onClose_) onClose_(id_);
}

void Session::ReadHeader() {
    auto self = shared_from_this();
    asio::async_read(socket_, asio::buffer(headerBuf_),
                     [this, self](std::error_code ec, std::size_t /*bytes*/) {
                         if (ec) {
                             Close(ec == asio::error::eof ? "peer closed" : "read error");
                             return;
                         }

                         header_ = DecodeHeader(headerBuf_.data());
                         if (header_.payloadSize > kMaxPayloadSize) {
                             Close("payload too large");
                             return;
                         }

                         payload_.resize(header_.payloadSize);
                         if (payload_.empty()) {
                             HandlePacket();
                         } else {
                             ReadPayload();
                         }
                     });
}

void Session::ReadPayload() {
    auto self = shared_from_this();
    asio::async_read(socket_, asio::buffer(payload_),
                     [this, self](std::error_code ec, std::size_t /*bytes*/) {
                         if (ec) {
                             Close("read error");
                             return;
                         }
                         HandlePacket();
                     });
}

void Session::HandlePacket() {
    // 어떤 패킷이든 받으면 살아 있는 연결로 보고 타이머를 다시 건다.
    ArmIdleTimer();

    switch (static_cast<PacketType>(header_.type)) {
        case PacketType::Ping:
            // 연결 계층이 직접 처리한다 (게임 로직과 무관).
            Send(PacketType::Pong, payload_.data(), payload_.size());
            break;
        default:
            // 나머지는 게임 로직에 넘기고, 잘못된 패킷이면 연결을 끊는다.
            if (!handler_.OnPacket(*this, header_.type, payload_.data(), payload_.size())) {
                Close("rejected packet");
                return;
            }
            break;
    }

    if (!closed_) ReadHeader();
}

void Session::EnableUdp(UdpServer& udp) {
    udp_ = &udp;
    udpToken_ = udp.RegisterSession(shared_from_this());
}

bool Session::OnUdpHello(const asio::ip::udp::endpoint& from) {
    if (closed_) return false;
    // 토큰을 아는 쪽이어도 TCP 로 접속한 IP 가 아닌 곳에서 온 Hello 는 따르지 않는다. 토큰은 UDP Hello 로 평문 전송되고,
    // 로그인한 클라이언트가 출발지를 피해자 주소로 위조한 Hello 와 UdpReady 만으로 스냅샷을 피해자에게 보내게 할 수 있기 때문이다.
    if (!tcpPeerKnown_ || from.address() != tcpPeerAddress_) return false;

    if (!udpBound_ || udpEndpoint_ != from) {
        const auto now = std::chrono::steady_clock::now();
        if (!udpBound_ || now - lastUdpLog_ >= std::chrono::seconds(1)) {
            lastUdpLog_ = now;
            Log("[session %llu] udp hello from %s:%u%s", static_cast<unsigned long long>(id_), from.address().to_string().c_str(),
                static_cast<unsigned>(from.port()), udpBound_ ? " (address changed)" : "");
        }
    }
    udpEndpoint_ = from;
    udpBound_ = true;
    return true;
}

bool Session::ActivateUdp() {
    if (closed_ || !udpBound_) return false;
    if (!udpActive_) Log("[session %llu] snapshots now sent over udp", static_cast<unsigned long long>(id_));
    udpActive_ = true;
    return true;
}

void Session::DeactivateUdp() {
    if (udpActive_) Log("[session %llu] snapshots back on tcp", static_cast<unsigned long long>(id_));
    udpActive_ = false;
}

void Session::SendSnapshot(const google::protobuf::MessageLite& snapshot) {
    if (closed_) return;
    if (udpActive_ && udp_ != nullptr) {
        if (udp_->Send(udpEndpoint_, PacketType::WorldSnapshot, snapshot) != UdpServer::SendResult::TooLarge) {
            return;  // 보냈거나, 송신 버퍼가 가득 차서 버렸다 (UDP 는 재시도하지 않는다)
        }
    }
    SendMessage(PacketType::WorldSnapshot, snapshot);
}

void Session::SendMessage(PacketType type, const google::protobuf::MessageLite& message) {
    const std::size_t size = message.ByteSizeLong();
    if (size > kMaxPayloadSize) {
        Log("[session %llu] message too large to send (%zu bytes)",
            static_cast<unsigned long long>(id_), size);
        return;
    }

    std::vector<std::uint8_t> payload(size);
    if (size > 0 && !message.SerializeToArray(payload.data(), static_cast<int>(size))) {
        Log("[session %llu] failed to serialize message", static_cast<unsigned long long>(id_));
        return;
    }
    Send(type, payload.data(), size);
}

void Session::Send(PacketType type, const std::uint8_t* data, std::size_t size) {
    if (closed_) return;
    if (writeQueue_.size() >= kMaxQueuedPackets) {
        Close("send queue overflow");
        return;
    }

    std::vector<std::uint8_t> buffer(kHeaderSize + size);
    PacketHeader header;
    header.payloadSize = static_cast<std::uint16_t>(size);
    header.type = static_cast<std::uint16_t>(type);
    EncodeHeader(header, buffer.data());
    if (size > 0) std::memcpy(buffer.data() + kHeaderSize, data, size);

    const bool writing = !writeQueue_.empty();
    writeQueue_.push_back(std::move(buffer));
    if (!writing) DoWrite();  // 진행 중인 쓰기가 없을 때만 시작해서 순서를 보장한다.
}

void Session::DoWrite() {
    auto self = shared_from_this();
    asio::async_write(socket_, asio::buffer(writeQueue_.front()),
                      [this, self](std::error_code ec, std::size_t /*bytes*/) {
                          if (ec) {
                              Close("write error");
                              return;
                          }
                          if (closed_) return;
                          writeQueue_.pop_front();
                          if (!writeQueue_.empty()) DoWrite();
                      });
}

void Session::ArmIdleTimer() {
    // expires_after 는 대기 중이던 타이머를 취소하고 새로 건다.
    idleTimer_.expires_after(idleTimeout_);
    auto self = shared_from_this();
    idleTimer_.async_wait([this, self](std::error_code ec) {
        if (ec) return;  // operation_aborted: 타이머가 다시 걸렸거나 세션이 닫힘
        Close("idle timeout");
    });
}

}  // namespace net
