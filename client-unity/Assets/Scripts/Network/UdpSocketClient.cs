using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace CppGameServer.Network
{
    /// <summary>UDP 데이터그램 송수신. UdpSnapshotTransport 가 쓰고, 테스트에서는 가짜 구현으로 바꾼다.</summary>
    public interface IUdpSocket : IDisposable
    {
        /// <summary>데이터그램 1개를 보낸다. 실패하면 false (UDP 라서 도착은 보장하지 않는다).</summary>
        bool Send(byte[] datagram);

        /// <summary>받은 데이터그램을 도착한 순서대로 하나 꺼낸다. 없으면 false. 기다리지 않는다.</summary>
        bool TryReceive(out byte[] datagram);
    }

    /// <summary>
    /// 서버의 UDP 포트에 연결한 소켓. Unity API 에 의존하지 않는 순수 C# 이다.
    /// 수신은 백그라운드 스레드에서 하고 큐에 쌓아 두면 메인 스레드가 TryReceive 로 꺼낸다 (GameClient 와 같은 방식).
    /// 연결된 UDP 소켓이라서 서버 주소가 아닌 곳에서 온 데이터그램은 운영체제가 버린다.
    /// </summary>
    public sealed class UdpSocketClient : IUdpSocket
    {
        private readonly Socket _socket;
        private readonly ConcurrentQueue<byte[]> _received = new ConcurrentQueue<byte[]>();
        private int _closed;

        public UdpSocketClient(string host, int port)
        {
            IPAddress address;
            if (!IPAddress.TryParse(host, out address))
            {
                address = null;
                foreach (IPAddress candidate in Dns.GetHostAddresses(host))
                {
                    if (candidate.AddressFamily == AddressFamily.InterNetwork)  // 서버는 IPv4 만 연다
                    {
                        address = candidate;
                        break;
                    }
                }
                if (address == null) throw new SocketException((int)SocketError.HostNotFound);
            }

            _socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                _socket.Connect(new IPEndPoint(address, port));
            }
            catch (Exception)
            {
                _socket.Close();
                throw;
            }

            var thread = new Thread(ReceiveLoop) { IsBackground = true, Name = "udp-receive" };
            thread.Start();
        }

        public bool Send(byte[] datagram)
        {
            if (Volatile.Read(ref _closed) != 0) return false;
            try
            {
                _socket.Send(datagram);
                return true;
            }
            catch (SocketException)
            {
                return false;  // 서버 포트가 닫혀 있으면 ICMP 오류가 다음 송수신에서 예외로 보인다
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
        }

        public bool TryReceive(out byte[] datagram)
        {
            return _received.TryDequeue(out datagram);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _closed, 1) == 0)
            {
                try
                {
                    _socket.Close();  // 수신 스레드의 Receive 가 예외로 깨어나 끝난다
                }
                catch (Exception)
                {
                    // 이미 닫힌 소켓은 무시한다.
                }
            }
        }

        private void ReceiveLoop()
        {
            var buffer = new byte[2048];  // 1200바이트를 넘는 데이터그램이 정상 크기로 잘려 보이지 않게 넉넉하게 받는다
            while (Volatile.Read(ref _closed) == 0)
            {
                try
                {
                    int count = _socket.Receive(buffer);
                    var copy = new byte[count];
                    Buffer.BlockCopy(buffer, 0, copy, 0, count);
                    _received.Enqueue(copy);
                }
                catch (SocketException e)
                {
                    if (Volatile.Read(ref _closed) != 0) return;
                    if (e.SocketErrorCode == SocketError.ConnectionReset || e.SocketErrorCode == SocketError.ConnectionRefused)
                    {
                        continue;  // 보낸 데이터그램의 ICMP "포트 닿지 않음"이 수신 오류로 보이는 경우: 한 번뿐이라 계속 받는다
                    }
                    return;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
            }
        }
    }
}
