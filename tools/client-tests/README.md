# client-tests

Unity 에디터 없이 클라이언트 로직을 검증하는 .NET 8 프로젝트입니다. `client-unity/Assets/Scripts`의 소스를 복사하지 않고 그대로 컴파일합니다.

```bash
# 보간기, 입력 전송, 예측의 단위 테스트 (서버 불필요). 경로를 주면 서버 이동 계산과의 골든 벡터 검증도 한다
dotnet run --project tools/client-tests -c Release -- unit server/tests/movement_vectors.txt

# 실행 중인 서버에 클라이언트 2개를 붙인 통합 테스트
./build/cppgameserver 7777 10 &
dotnet run --project tools/client-tests -c Release -- e2e 7777

# 클라이언트 예측: 서버 앞에 지연 프록시를 두고 프록시 포트로 접속
python3 tools/latency_proxy.py --listen 7778 --target 7777 --delay-ms 60 --jitter-ms 10 &
dotnet run --project tools/client-tests -c Release -- e2e-predict 7778

# 스킬: 요청·쿨타임 모델, 이벤트 시점, 지연 보상(view_tick 유무 비교), 사망 시 예측 정지. 프록시 포트로 접속한다
dotnet run --project tools/client-tests -c Release -- e2e-skill 7778

# UDP 스냅샷: 직접 연결, 손실과 순서 뒤바뀜이 있는 UDP 중계, 전환 뒤 끊김(TCP 복귀), 처음부터 막힘, 입장/퇴장 알림.
# <서버 포트> <프록시 포트>: 프록시 포트에서 TCP 는 지연 0 프록시가 서버에 이어 주고, 같은 번호의 UDP 포트는 테스트가 연 중계기가 맡는다
python3 tools/latency_proxy.py --listen 7779 --target 7777 --delay-ms 0 &
dotnet run --project tools/client-tests -c Release -- e2e-udp 7777 7779

# UDP 를 켠 클라이언트가 UDP 를 끈 서버(네 번째 인자 0)에서도 TCP 로 잘 동작하는지
./build/cppgameserver 7780 10 4 0 &
dotnet run --project tools/client-tests -c Release -- e2e-udp-off 7780

# 스냅샷을 TCP 로 받을 때와 UDP 로 받을 때의 숫자 (보통 tools/measure_transport.py 가 조건마다 서버와 프록시를 띄우고 부른다)
python3 tools/latency_proxy.py --listen 7781 --target 7777 --delay-ms 50 --jitter-ms 10 --loss-percent 5 --udp &
dotnet run --project tools/client-tests -c Release -- measure-transport 7781 udp 15
```

## 검증하는 것과 못 하는 것

- 검증함: `SnapshotInterpolator`(보간, 외삽, 시계 추정, HP, `view_tick`), `MoveInputSender`, `PredictedPlayer`(예측과 서버 보정, 사망 시 정지, 스냅샷 유실·순서 뒤바뀜·중복), `UdpSnapshotTransport`(연결 절차, 3초 포기, 1초 침묵 복귀, 가짜 소켓과 시계), `LobbyClient`(TCP·UDP 스냅샷 합치기, 나간 플레이어 걸러내기), `PlayerMovement`(서버와의 일치), `SkillController`(요청 번호, 쿨타임 모델, 거부 시 되돌리기), `SkillEventTimeline`, `GameClient`/`LobbyClient`와 C++ 서버 사이의 실제 통신, RTT 프로브 응답(수신 스레드에서 payload 그대로, 메인 스레드가 Tick을 부르지 않아도)과 로그인의 `supports_rtt_probe`
- 컴파일만 함: `GameNetworkManager`, `SyncDemoController`. `UnityStubs.cs`의 최소 `UnityEngine` 스텁으로 문법과 타입만 검사하며, 실제 Unity API와 시그니처가 다를 수 있습니다. Unity 에디터에서의 동작은 검증하지 않습니다.
