using System;

namespace CppGameServer.Network
{
    /// <summary>
    /// 서버와 같은 패킷 형식 (docs/protocol.md 참고).
    /// [payloadSize u16][type u16][payload], little-endian.
    /// </summary>
    public static class PacketProtocol
    {
        public const int HeaderSize = 4;
        public const int MaxPayloadSize = 4096;

        // 값은 docs/protocol.md 와 server/src/net/Packet.h 와 같아야 한다.
        public const ushort Ping = 1;
        public const ushort Pong = 2;

        public const ushort LoginRequest = 3;
        public const ushort LoginResponse = 4;
        public const ushort JoinRoomRequest = 5;
        public const ushort JoinRoomResponse = 6;
        public const ushort PlayerJoined = 7;
        public const ushort PlayerLeft = 8;

        public const ushort MoveInput = 9;
        public const ushort WorldSnapshot = 10;

        public const ushort SkillRequest = 11;
        public const ushort SkillResult = 12;
        public const ushort SkillEvent = 13;

        // UDP 스냅샷 (docs/protocol.md 11장). UdpReady, UdpFallbackRequest 는 TCP 로, UdpHello, UdpHelloAck 는 UDP 데이터그램으로 보낸다.
        public const ushort UdpReady = 14;
        public const ushort UdpFallbackRequest = 15;
        public const ushort UdpHello = 16;
        public const ushort UdpHelloAck = 17;

        // 서버가 직접 재는 RTT (docs/protocol.md 12장). 둘 다 TCP. 클라이언트는 받은 RttProbe 의 payload 를 그대로 RttProbeReply 로 되돌린다.
        public const ushort RttProbe = 18;
        public const ushort RttProbeReply = 19;

        /// <summary>UDP 데이터그램 하나(헤더 포함)의 최대 크기. 이보다 크면 보내지도 받지도 않는다.</summary>
        public const int MaxDatagramSize = 1200;

        public static byte[] Encode(ushort type, byte[] payload)
        {
            int size = payload == null ? 0 : payload.Length;
            if (size > MaxPayloadSize)
            {
                throw new ArgumentException("payload too large: " + size);
            }

            var buffer = new byte[HeaderSize + size];
            buffer[0] = (byte)(size & 0xFF);
            buffer[1] = (byte)((size >> 8) & 0xFF);
            buffer[2] = (byte)(type & 0xFF);
            buffer[3] = (byte)((type >> 8) & 0xFF);
            if (size > 0)
            {
                Buffer.BlockCopy(payload, 0, buffer, HeaderSize, size);
            }
            return buffer;
        }

        /// <summary>
        /// 수신한 데이터그램을 검사해서 패킷 종류와 payload 를 꺼낸다. 데이터그램 하나가 패킷 하나이므로 크기가 4 이상 1200 이하이고
        /// 헤더의 payloadSize 가 나머지 바이트 수와 정확히 같아야 한다. 틀리면 false (UDP 는 이런 데이터그램을 조용히 버린다).
        /// </summary>
        public static bool TryDecodeDatagram(byte[] data, int length, out ushort type, out byte[] payload)
        {
            type = 0;
            payload = null;
            if (data == null || length < HeaderSize || length > MaxDatagramSize || length > data.Length)
            {
                return false;
            }

            ushort size;
            DecodeHeader(data, out size, out type);
            if (size != length - HeaderSize)
            {
                return false;
            }

            payload = new byte[size];
            if (size > 0)
            {
                Buffer.BlockCopy(data, HeaderSize, payload, 0, size);
            }
            return true;
        }

        public static void DecodeHeader(byte[] header, out ushort payloadSize, out ushort type)
        {
            payloadSize = (ushort)(header[0] | (header[1] << 8));
            type = (ushort)(header[2] | (header[3] << 8));
        }
    }
}
