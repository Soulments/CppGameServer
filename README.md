# CppGameServer

C++ authoritative game server with Unity client (movement sync, server-side skill validation)

C++ 서버 권위(server-authoritative) 구조의 게임 서버와 Unity 클라이언트입니다. 클라이언트를 신뢰하지 않고 서버가 이동과 스킬 결과를 판정하는 구조를 직접 구현해 보는 프로젝트입니다.

## 진행 상황

| 마일스톤 | 상태 |
| --- | --- |
| M1 접속 기반 | 서버와 테스트 완료 (Linux/Windows CI 통과). **Unity 에디터에서의 실제 접속 확인이 남음** |
| M2 프로토콜 | 서버, 패킷 정의서, 테스트 완료. C# 클라이언트는 .NET에서 서버와의 통신을 확인함. **Unity 에디터 확인이 남음** |
| M3 동기화 | 서버 시뮬레이션(20Hz 틱, 입력 기반 이동, 방별 스냅샷), 클라이언트 보간, 클라이언트 예측과 서버 보정, 데모 컴포넌트 구현·테스트 완료. **Unity 에디터에서의 확인이 남음** |
| M4 스킬 검증 | **서버 검증, 지연 보상, 클라이언트 연동 구현·테스트 완료** (쿨타임, 사거리, 대상, 요청 번호, 조작된 요청 거부, HP·사망·부활, 이벤트, 제한된 되감기 200ms, 스킬 요청과 쿨타임 모델, 화면 시각에 맞춘 이벤트 표시, 사망 시 예측 정지). **Unity 에디터 확인이 남음** |
| M5 마무리 | 지연·손실 측정 도구와 결과([docs/measurements.md](docs/measurements.md)), 아키텍처 문서, 트러블슈팅 로그, 데모 안내 완료 (`v0.1.0`). **데모 영상은 Unity 에디터 확인 뒤 추가 예정** |
| M6 UDP 스냅샷 | **스냅샷(`WorldSnapshot`)만 UDP로 분리, 나머지는 TCP 유지.** 토큰 연결, TCP 폴백, 오래된 틱 폐기, 스냅샷 유실에 대한 예측 보정과 TCP/UDP 비교 측정까지 구현·테스트 완료 (Linux/Windows CI). **Unity 에디터와 실제 인터넷에서의 확인이 남음** |
| 적응형 지연 보상 상한 (선택 기능, 기본 끔) | 서버가 직접 잰 RTT로 플레이어마다 되감기 상한을 정하는 옵션(`adaptive 1`) 구현·테스트 완료 (Linux/Windows CI). **측정 결과는 [docs/measurements.md](docs/measurements.md) 5장: 높은 지연 구제는 확인했지만 낮은 지연 쪽 이득은 loopback에서만 확인했고 판정 기준 일부(R2, R3)는 통과하지 못해서 기본값은 끈 채로 둠.** TCP 프로브와 UDP 스냅샷의 RTT 차이, Unity에서의 확인은 남음 |

## 목표

- 비동기 IO 기반 C++ TCP 서버 구현 (이동 스냅샷만 UDP로 분리할 수 있음)
- protobuf 패킷 프로토콜 설계
- 룸 단위(2~4인) 이동 동기화와 클라이언트 보간
- 스킬 요청을 서버가 검증(쿨타임, 거리)하고 결과만 클라이언트에 반영

## 마일스톤

| 마일스톤 | 내용 | 완료 기준 |
| --- | --- | --- |
| M1 접속 기반 | C++ TCP 서버(비동기 IO)와 Unity 클라 접속, 하트비트, 연결 종료 처리 | 클라 2개가 동시에 접속을 유지 |
| M2 프로토콜 | protobuf 패킷 정의, 직렬화, 로그인·방 입장 | 패킷 정의서 작성, 잘못된 패킷 처리 확인 |
| M3 동기화 | 룸 단위 2~4인 이동 동기화, 서버 권위, 클라 보간 | 두 클라에서 서로의 이동이 끊김 없이 보임 |
| M4 스킬 검증 | 스킬 요청을 서버가 검증(쿨타임·거리), 결과만 클라에 반영 | 조작된 요청을 서버가 거부하는 테스트 통과 |
| M5 마무리 | 지연·패킷 손실 시뮬레이션 측정, 아키텍처 문서, 트러블슈팅 로그, 데모 영상 | 문서 + 영상 + Git 태그 |

## 범위 밖

- DB 영속화 (선택 확장)
- 매치메이킹, 라이브 운영, 배포 자동화
- 인증·보안 심화, 대규모 부하 테스트

## 기술 결정

- [x] 비동기 IO: **standalone Asio**. IOCP는 학습용 샘플(`samples/iocp-echo`)로 별도 구현해 비교
- [x] 직렬화: **protobuf 3.21.12** (C++은 lite 런타임, Unity는 Google.Protobuf)
- [x] 클라: 전용 샌드박스 씬 (필요한 코드만 이식)
- [x] 스킬: 서버가 쿨타임(서버 틱 기준)·사거리·대상을 검증하고 결과만 반영. 스킬 수치는 `proto/skills.csv` 한 곳에서 C++/C# 코드를 생성
- [x] 이동 동기화: 위치가 아니라 **입력**을 보내고 서버가 **20Hz 틱**으로 시뮬레이션. 클라이언트는 다른 플레이어를 **보간**하고 내 캐릭터는 **예측 + 서버 보정**
- [x] 전송: **TCP가 기본, 스냅샷만 UDP로 분리 가능** (서버 시작 옵션으로 끌 수 있고, UDP가 안 되면 TCP로 계속). 로그인 응답의 토큰으로 UDP 주소를 확인하고, 1초간 스냅샷이 없으면 TCP로 돌아감. 측정에서 UDP가 더 나쁜 항목도 [decisions.md](docs/decisions.md) 7.6에 그대로 적음

선택한 이유와 포기한 것은 [docs/decisions.md](docs/decisions.md)에 정리했습니다.

## 폴더 구조

```
server/          C++ 서버 (CMake)
proto/           패킷 정의(.proto)와 스킬 데이터(skills.csv) 원본
client-unity/    Unity 샌드박스 클라이언트
samples/         학습용 독립 샘플 (iocp-echo: Windows IOCP 에코 서버)
docs/            아키텍처, 패킷 프로토콜, 기술 결정, 측정 결과, 트러블슈팅 로그, 데모 안내
tools/           통합 테스트, 클라이언트 로직 테스트(.NET), 지연·손실 프록시, 측정 도구
```

## 빌드와 실행 (서버)

C++17 컴파일러와 CMake 3.20 이상이 필요합니다. Asio와 protobuf는 CMake 설정 단계에서 GitHub에서 자동으로 받아 빌드합니다
(처음에는 protobuf 컴파일 때문에 몇 분 걸립니다).

```bash
cmake -S server -B build
cmake --build build --config Release
./build/cppgameserver [port] [idleTimeoutSeconds] [maxRewindTicks] [udp] [adaptive]    # 기본: 7777, 10초, 4틱, udp 1 (0이면 UDP를 끄고 스냅샷이 항상 TCP로 감), adaptive 0 (1이면 RTT 프로브로 플레이어별 RTT를 재서 지연 보상 상한을 플레이어마다 정함. 이때 maxRewindTicks가 전체 상한)
```

Windows(Visual Studio)에서는 실행 파일이 `build/Release/cppgameserver.exe`에 만들어집니다.

## 테스트

서버를 직접 띄우고 TCP 클라이언트로 검증하는 통합 테스트입니다 (Python 3 필요, 추가 패키지 없음).

```bash
python3 tools/test_m1.py --server build/cppgameserver    # 연결 계층
python3 tools/test_m2.py --server build/cppgameserver    # 로그인, 방, 잘못된 패킷
python3 tools/test_m3.py --server build/cppgameserver    # 틱, 이동 입력, 스냅샷
python3 tools/test_m4.py --server build/cppgameserver    # 스킬 검증, 조작된 요청 거부, 사망·부활
python3 tools/test_m4_lag.py --server build/cppgameserver  # 지연 보상: 보상 없음/있음 비교, 위조한 틱, 상한 옵션
python3 tools/test_udp.py --server build/cppgameserver     # UDP 스냅샷 서버 쪽: 토큰, 잘못된 데이터그램, 전환, 폴백, 주소 확인
python3 tools/test_rtt.py --server build/cppgameserver     # RTT 프로브: 주기와 내용, 응답 검증, 부정 응답, 프로브를 받지 않는 클라이언트
python3 tools/test_adaptive.py --server build/cppgameserver  # 적응형 상한: 낮은 RTT, 응답 지연으로 부풀리기(전체 상한과 상승 속도), 응답 없음, 적응형 끔 (약 1분)
python3 tools/test_proxy.py --server build/cppgameserver   # 측정에 쓰는 지연·손실 프록시(TCP, UDP 중계) 자체의 검증
python3 tools/gen_skills.py --check                      # 생성된 스킬 테이블이 proto/skills.csv 와 일치하는지
dotnet run --project tools/client-tests -c Release -- unit server/tests/movement_vectors.txt    # 클라이언트 보간, 입력 전송, 예측 (.NET 8, Unity 불필요)
ctest --test-dir build --output-on-failure               # 이동 계산 단위 테스트 (Windows는 -C Release 추가)
```

- M1: 클라이언트 2개의 동시 접속 유지(하트비트), 유휴 연결 종료, 크기 제한, 쪼개져 오거나 붙어서 오는 패킷, 비정상 종료 후 복구, 50개 동시 접속, 정상 종료
- M2: 로그인과 닉네임 규칙·중복, 방 입장/퇴장과 알림, 정원 초과, 방 격리, 잘못된 protobuf·잘못된 방향의 패킷 처리, 강제 종료 후 상태 정리
- 클라이언트(`tools/client-tests`): 보간기의 정확도, 도착 지터, 정체 후 복구, 지연 변화, 입장·퇴장, 입력 전송 규칙, 클라이언트 예측(지연 가상 서버: 입력 반응 속도, 지터, 연타, 경계, 어긋난 모델, 즉시 맞춤), 서버와의 이동 계산 일치(골든 벡터), 실제 서버와의 end-to-end, 지연 프록시를 둔 예측 end-to-end. Unity에 의존하는 스크립트는 스텁으로 컴파일만 확인
- UDP 스냅샷(`test_udp.py`, 클라이언트 `e2e-udp`): 토큰 발급과 고유성, 모르는 토큰·잘못된 데이터그램 23종에 무응답, 다른 IP에서 온 Hello 무시, 전환 순간 틱 중복·누락 없음, 폴백, 입장·퇴장·스킬 이벤트는 TCP 유지(스냅샷과의 도착 순서가 어긋나도 동작), 손실·순서 뒤바뀜·중복 하의 클라이언트 예측과 보정, UDP를 끈 서버
- M3: 스냅샷 주기(20Hz), 한 틱 이동량 0.25, 속도 제한(방향 벡터를 부풀려도 속도 불변), 아레나 경계, 오래된·중복·NaN 입력 무시, 스폰 슬롯, 방 격리, 입력 폭주 차단, 5개 방 20명 동시 이동

Linux와 Windows(MSVC)에서 GitHub Actions로 자동 실행합니다.

## Unity 클라이언트

`client-unity/Assets/Scripts/Network/`에 접속 코드가 있습니다.

- `GameClient`: 접속, 수신, 하트비트. Unity API에 의존하지 않는 순수 C#
- `UdpSnapshotTransport`, `UdpSocketClient`: 스냅샷용 UDP 연결(토큰을 담은 Hello 반복 → Ack → TCP로 `UdpReady`), 3초 안에 안 되면 TCP 유지, 전환 뒤 1초간 스냅샷이 없으면 TCP 복귀 요청. `LobbyClient.UdpEnabled`로 켜고, 데모에서는 `GameNetworkManager`의 `useUdp`. 순수 C#
- `LobbyClient`: 로그인, 방 입장, 이동 입력 전송(`SendMoveInput`), 월드 스냅샷 수신(`SnapshotReceived`) (`GameClient` 위에서 동작)
- `Sync/SnapshotInterpolator`: 스냅샷 보간(100ms 지연, 끊기면 최대 250ms 외삽), 서버 시각 추정. 순수 C#
- `Sync/MoveInputSender`: 입력이 바뀔 때만 전송, 실패 시 재시도. 순수 C#
- `Sync/PredictedPlayer`: 내 캐릭터의 클라이언트 예측과 서버 보정(어긋나면 서버 위치에서 입력을 다시 적용, 화면은 부드럽게 수렴). 순수 C#
- `Sync/PlayerMovement`: 서버 이동 계산의 C# 복제. `server/tests/movement_vectors.txt`로 서버와의 일치를 검증
- `Sync/SyncDemoController`: `GameNetworkManager`와 같은 GameObject에 붙이면 WASD 입력을 보내고 플레이어마다 큐브를 보간해서 움직임 (씬 없이 동작. 위에서 내려다보는 카메라가 필요). 내 캐릭터를 예측으로 그릴지 서버 스냅샷만으로 그릴지 `usePrediction`(P 키)로 바꿔 가며 비교할 수 있고, 로컬에서는 차이가 거의 안 보이므로 `tools/latency_proxy.py`로 지연을 넣고 접속 포트를 프록시로 바꿔서 확인합니다
- `GameNetworkManager`: 씬의 빈 GameObject에 붙이면 접속, 로그인, 방 입장을 자동으로 진행

`Assets/Plugins/Google.Protobuf/`에 protobuf C# 런타임 DLL이 들어 있고, `Assets/Scripts/Generated/Game.cs`는 `proto/game.proto`에서 생성한 코드입니다
(다시 생성하려면 `cmake --build build --target gen_proto_csharp`).

Unity 프로젝트 파일(`ProjectSettings/`, `Packages/`)은 아직 없습니다. Unity Hub로 임시 위치에 새 프로젝트를 만든 뒤
`ProjectSettings/`와 `Packages/`를 `client-unity/`로 복사하고, Unity Hub의 "Add project from disk"로 `client-unity/`를 열면 됩니다.
접속 확인은 서버를 먼저 실행한 뒤 플레이하고, 클라이언트 2개는 에디터와 빌드를 함께 실행해서 확인합니다.

## 측정

네트워크 조건(지연, 지터, 손실)에서의 입력 반응, 예측 보정, 지연 보상 승인률과 서버 부하를 숫자로 재현할 수 있습니다. 결과와 해석은 [docs/measurements.md](docs/measurements.md)에 있습니다.

```bash
dotnet build tools/client-tests -c Release
python3 tools/measure.py --server build/cppgameserver [--only direct,rtt100]     # 조건별 클라이언트 측정 (조건당 1분 안팎)
python3 tools/measure_load.py --server build/cppgameserver --clients 8,40,100,200   # 동시 접속자 수에 따른 틱 처리 시간과 CPU
python3 tools/measure_transport.py --server build/cppgameserver --method sim          # 스냅샷을 TCP로 받을 때와 UDP로 받을 때를 같은 조건에서 비교 (조건·전송마다 약 1.5분: 3회 반복)
sudo python3 tools/measure_transport.py --server build/cppgameserver --method nft     # 같은 비교를 nftables 실제 패킷 폐기로 (리눅스, root)
```

## 문서

- [docs/architecture.md](docs/architecture.md): 구성 요소, 스레드 모델, 틱 흐름, 이동·스킬 데이터 흐름, 검증 체계
- [docs/protocol.md](docs/protocol.md): 패킷 형식, 메시지, 상태 규칙, 잘못된 패킷 처리 정책
- [docs/decisions.md](docs/decisions.md): 기술 결정과 그 이유
- [docs/measurements.md](docs/measurements.md): 지연·손실 조건별 측정, TCP와 UDP 스냅샷 비교, 서버 부하 측정
- [docs/troubleshooting.md](docs/troubleshooting.md): 개발 중 만난 문제와 해결
- [docs/demo.md](docs/demo.md): 데모 실행 방법과 촬영 체크리스트
