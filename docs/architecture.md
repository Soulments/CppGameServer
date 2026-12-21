# 아키텍처

서버 권위(server-authoritative) 구조입니다. **클라이언트는 입력과 요청만 보내고, 위치·HP·스킬 성공 여부는 서버가 정해서 알려 줍니다.** 이 문서는 구성 요소와 데이터 흐름을 설명하고, 선택한 이유는 [decisions.md](decisions.md), 패킷 형식은 [protocol.md](protocol.md), 측정 결과는 [measurements.md](measurements.md)에 있습니다.

## 한눈에 보기

```mermaid
flowchart LR
  subgraph Client["Unity 클라이언트 (순수 C# 로직 + 얇은 Unity 래퍼)"]
    Input["입력 (WASD, 1/2/3)"] --> MIS["MoveInputSender"]
    Input --> SC["SkillController"]
    PP["PredictedPlayer<br/>예측 + 서버 보정"]
    SI["SnapshotInterpolator<br/>보간, 서버 시각 추정"]
    TL["SkillEventTimeline"]
  end
  subgraph Server["C++ 서버 (스레드 1개, Asio)"]
    Acc["Server<br/>accept"] --> Ses["Session ×N<br/>프레이밍, 쓰기 큐, 유휴 타이머"]
    Ses --> GH["GameHandler<br/>로그인 · 방 · 입력 · 스킬 검증"]
    Loop["GameLoop 20Hz"] --> GH
    GH --> Sim["Simulation<br/>이동 계산"]
    GH --> Cmb["Combat<br/>쿨타임·사거리·대상 판정"]
    GH --> Hist["PositionHistory<br/>지연 보상용 위치 기록"]
  end
  MIS -- "MoveInput (바뀔 때만)" --> Ses
  SC -- "SkillRequest (view_tick 포함)" --> Ses
  GH -- "WorldSnapshot (매 틱)" --> SI
  GH -- "SkillResult / SkillEvent" --> SC
  SI --> PP
  SC --> TL
```

- 전송은 **TCP가 기본이고, 이동 스냅샷(`WorldSnapshot`)만 UDP로 보낼 수 있습니다.** 패킷은 TCP, UDP 모두 `[payloadSize u16][type u16][protobuf payload]`이고 UDP는 데이터그램 하나에 패킷 하나(최대 1200바이트)입니다. UDP 포트 번호는 TCP와 같고, 서버 시작 옵션(`udp 0`)으로 끌 수 있습니다. 아래 "UDP 스냅샷 전송"과 [protocol.md](protocol.md) 11장.
- 서버 코드는 `net`(연결, 프레이밍, 세션)과 `game`(규칙, 시뮬레이션)으로 나뉩니다. `game`의 규칙 계산(`Simulation`, `Combat`, `PositionHistory`, `TickStats`)은 소켓과 protobuf에 의존하지 않는 순수 함수와 자료구조라서 단위 테스트로 경계 값까지 검증합니다.

## 서버

### 스레드 모델

`io_context` 스레드 1개가 모든 완료 핸들러(읽기, 쓰기, 타이머)를 순차 실행합니다 (Proactor 방식: `async_read`/`async_write` 완료 핸들러). 그래서 `GameHandler`의 방, 플레이어, 위치 기록은 **잠금 없이** 안전합니다. 이 선택의 이유와 한계(코어 1개의 처리량, 스레드를 늘릴 때는 방 단위로 샤딩하거나 strand가 필요)는 [decisions.md](decisions.md) 1장과 [measurements.md](measurements.md)의 부하 측정에 있습니다.

### 연결: `Server`, `Session`

- `Server`: 접속을 받아 `Session`을 만들고, 종료 신호에서 정리합니다.
- `Session`: 헤더(4바이트)를 읽고 payload를 읽는 2단계 수신으로 TCP의 쪼개짐과 붙음을 처리합니다. 크기 상한(4096)을 넘으면 연결을 끊습니다. 쓰기는 큐에 쌓고 한 번에 하나씩 `async_write`합니다. 큐가 1024개를 넘으면(느린 클라이언트) 연결을 끊어서 서버 메모리가 무한히 늘지 않게 합니다. 유휴 타이머가 일정 시간 아무 패킷이 없는 연결을 닫습니다 (하트비트: Ping/Pong).
- 잘못된 패킷 정책: **해석할 수 없거나 방향이 틀린 패킷은 연결을 끊고, 해석은 되지만 값이 틀린 요청은 응답한다** (이동 입력처럼 연속으로 흐르는 스트림은 조용히 무시). 자세한 표는 [protocol.md](protocol.md) 6장.

### UDP 스냅샷 전송: `UdpServer`

같은 `io_context`(스레드 1개)에서 TCP 포트와 같은 번호의 UDP 소켓 하나를 비동기로 받습니다.

- **연결**: `LoginResponse`로 세션마다 임의 64비트 `udp_token`을 줍니다. 클라이언트가 UDP로 `UdpHello{token}`을 반복해서 보내면 서버가 토큰으로 세션을 찾아 보낸 주소를 기억하고 `UdpHelloAck`를 UDP로 돌려줍니다. 클라이언트가 이 Ack를 받으면 TCP로 `UdpReady`를 보내고, 그때부터 서버는 그 세션의 스냅샷을 UDP로 보냅니다.
- **한 틱에 한 경로**: 세션마다 스냅샷을 TCP 또는 UDP 중 정확히 한 곳으로만 보내서 전환 순간에도 중복이나 빠진 틱이 없습니다. 클라이언트가 `UdpFallbackRequest`를 보내거나 UDP가 연결되지 않으면 TCP입니다.
- **방어**: 모르는 토큰, 잘못된 크기·형식, 서버가 받지 않는 타입의 데이터그램에는 **응답하지 않습니다** (포트 스캔에 정보를 주지 않고, 증폭에 쓰이지 않음). 토큰이 없는 제3자는 토큰이 막고, `UdpHello`는 보낸 IP가 그 세션의 TCP 접속 IP와 같을 때만 받아서 토큰을 아는 로그인한 클라이언트가 출발지를 남의 주소로 위조해 스냅샷 흐름을 그쪽으로 돌리는 것을 막습니다 (포트는 NAT 때문에 달라도 됩니다). 같은 IP에서 포트만 다른 곳으로 돌리는 것은 막지 못하고, 그 경우 결과는 1초 뒤 TCP 복귀입니다.
- **송신**: 비동기가 아니라 논블로킹 `send_to`이고, 소켓 버퍼가 가득 차면 그 데이터그램을 버립니다. 틱을 막지 않고, 어차피 다음 틱의 스냅샷이 대신합니다.
- **수신 오류**: 받기 오류가 1000번 연속이면 수신을 멈추지만, 상대가 사라져서 생기는 오류(Windows의 ICMP 포트 도달 불가가 다음 수신 오류로 나타나는 경우)는 세지 않습니다.

### 게임 규칙: `GameHandler`, `GameLoop`

`PacketHandler` 인터페이스로 `net`과 분리된 `GameHandler`가 로그인, 방 입장·퇴장, 이동 입력, 스킬 요청을 처리합니다.

`GameLoop`가 **20Hz 고정 틱**으로 `GameHandler::Tick`을 부릅니다. 만료 시각을 "이전 만료 시각 + 50ms"로 정해서 처리 시간이 누적 오차가 되지 않고, 밀리면 최대 5틱까지만 따라잡은 뒤 시계를 다시 맞춥니다. 한 틱에 하는 일:

1. 사망한 플레이어 중 부활할 틱이 된 사람을 스폰 위치로 부활시킴
2. 살아 있는 플레이어를 마지막 입력 방향으로 한 틱 이동 (`Simulation::Step`: 방향 크기를 1로 제한, 아레나 ±20 경계)
3. 플레이어별 위치를 `PositionHistory`에 기록 (지연 보상용 16틱 링 버퍼)
4. 방마다 `WorldSnapshot`(틱 번호, 모든 플레이어의 위치·HP·마지막 처리 입력 번호)을 만들어 방 전원에게 전송

틱 처리 시간은 `TickStats`로 누적해서 종료 때 `tick stats: ...` 로그로 남깁니다.

### 스킬 검증: `Combat`, 지연 보상

요청은 아래를 **순서대로** 확인하고 처음 걸린 사유로 거부합니다 (거부된 요청은 쿨타임·이벤트·피해 같은 부작용이 없습니다).

```
방 → 요청 번호(재전송 차단) → 시전자 생존 → 스킬 번호 → 쿨타임(서버 틱) → 대상 → 거리
```

- **쿨타임은 서버 틱으로 셉니다.** 벽시계가 아니라서 결정적이고, 경계(`ready_tick - 1`은 거부, `ready_tick`은 허용)를 단위 테스트로 보장합니다.
- **범위 스킬은 클라이언트가 대상을 지정하지 않습니다.** 서버가 반경 안의 피해자를 계산하므로 "맞은 사람을 조작"하는 부정이 구조적으로 불가능합니다.
- **지연 보상(제한된 되감기)**: 요청에 담긴 `view_tick`(클라이언트가 대상을 보던 서버 틱)을 `[현재 - 4, 현재]`로 잘라서, 그 틱의 대상 위치로 거리를 판정합니다. 시전자 위치·생존·방 소속은 현재 상태를 씁니다. 부정으로 얻는 사거리는 최대 "대상 속도 × 200ms"입니다. 적응형(`adaptive 1`)을 켜면 상한은 `RewindCap`이 서버가 직접 잰 RTT(`RttEstimator`, 프로브는 `RttProbeTracker`)로 플레이어마다 정하고(`PlayerState.rewindTicks`), `maxRewindTicks`는 전체 상한이 됩니다. 기본값은 끔이고, 측정 결과와 한계는 [decisions.md](decisions.md) 11장과 [measurements.md](measurements.md) 5장에 있습니다.
- 스킬 수치는 `proto/skills.csv` 한 곳에 있고 `tools/gen_skills.py`가 서버(C++)와 클라이언트(C#) 코드를 생성합니다. CI가 생성 결과가 최신인지 검사합니다.

## 클라이언트

Unity에 의존하는 코드는 `GameNetworkManager`와 `SyncDemoController`뿐이고, 나머지는 순수 C#이라 Unity 없이 .NET에서 실제 서버로 검증합니다.

| 구성 요소 | 역할 |
| --- | --- |
| `GameClient`, `LobbyClient` | 접속, 수신 스레드, 하트비트·RTT, 로그인·방·스냅샷·스킬 패킷의 송수신. 이벤트는 메인 스레드에서 발생. `LobbyClient`는 TCP와 UDP로 온 스냅샷을 **하나의 흐름으로 합칩니다**: 이미 본 틱 이하는 버리고(큰 폭으로 되돌아가면 서버 재시작으로 보고 새로 시작), 나간 플레이어는 스냅샷에서 걸러냄 |
| `UdpSnapshotTransport`, `UdpSocketClient` | 스냅샷용 UDP 연결 상태 기계: Hello 반복(0.2초) → Ack → TCP로 `UdpReady` → 사용. 3초 안에 Ack가 없으면 포기하고 TCP 유지, 사용 중 1초간 스냅샷이 없으면 TCP 복귀 요청, 2초마다 Hello를 다시 보내 NAT 매핑 유지 |
| `SnapshotInterpolator` | 다른 플레이어를 서버보다 100ms 늦은 시각으로 보간. 서버 시각 추정(가장 지연이 적었던 스냅샷 기준, ±10% 속도로만 보정), 끊기면 최대 250ms 외삽, 화면에 해당하는 서버 틱(`ViewTick`) 제공 |
| `MoveInputSender` | 입력이 바뀔 때만 전송, 실패하면 같은 번호로 재시도 |
| `PredictedPlayer` | 내 캐릭터 예측. 서버 스냅샷이 반영한 입력 번호로 로컬 틱을 역산해 비교하고, 어긋나면 서버 위치에서 입력을 다시 적용. 사망하면 정지, 아주 작은 지연에서는 비교를 보관했다가 나중에 수행. **스냅샷이 유실되거나 순서가 뒤바뀌어도**: 이미 본 틱 이하는 버리고, 건너뛴 틱 사이의 입력 번호 변화는 후보 틱들을 로컬 예측과 대조해 대응을 정함 (한계는 [decisions.md](decisions.md) 7.6) |
| `PlayerMovement` | 서버 이동 계산의 C# 복제. 서버가 만든 1734개 골든 벡터(`server/tests/movement_vectors.txt`)로 일치를 검증 |
| `SkillController`, `ISkillCommand` | 요청 번호, 낙관적 쿨타임과 서버 값 우선, 거부 시 되돌리기 |
| `SkillEventTimeline` | 이벤트를 렌더 시각이 `event.tick + 1`에 닿았을 때 표시해서 타격 효과와 HP 변화를 같은 시점에 맞춤 |

## 데이터 흐름 예

### 이동

```
클라이언트                         서버
  입력 변경 ─ MoveInput(seq, dir) ─▶ 방향 저장 (이전 seq 이하는 무시)
  로컬 예측 이동                      틱마다 이동 → PositionHistory 기록
  ◀── WorldSnapshot(tick, 위치, hp, last_input_seq) ──  방 전원에게 (UDP가 연결되었으면 UDP, 아니면 TCP)
  내 항목: 예측과 비교, 어긋나면 서버 위치에서 재적용
  다른 플레이어: 100ms 늦은 시각으로 보간
```

### 스냅샷이 UDP일 때 TCP 패킷과의 순서

TCP 패킷(`PlayerJoined/Left`, `SkillEvent`, HP·사망·부활을 담은 `SkillResult`)과 UDP 스냅샷 사이에는 **도착 순서 보장이 없습니다.** 클라이언트는 이렇게 처리합니다.

- `PlayerLeft`보다 늦게 도착한 스냅샷에 이미 나간 플레이어가 들어 있어도 되살리지 않습니다 (나간 ID를 기억해서 걸러냄. 플레이어 번호는 재사용되지 않음).
- `PlayerJoined`보다 스냅샷이 먼저 도착할 수 있어서, 스냅샷에 아직 모르는 플레이어가 있어도 정상으로 취급합니다.
- `SkillEvent`는 이벤트 틱에 맞춰 보여 주는 시간축(보간 시각이 `tick + 1`)에서 대기하고, HP는 스냅샷 틱에 묶여 있어서, 사망·부활까지 도착 순서와 상관없이 같은 화면이 됩니다 (`tools/client-tests`의 UDP 테스트).
- 이미 본 틱 이하의 스냅샷(TCP에서 늦게 도착한 것, 중복)은 버립니다.

### 스킬

```
클라이언트                                  서버
  1키 ─ 힌트 통과 ─ SkillRequest(seq, 스킬, 대상, view_tick) ─▶ 검증 7단계 (대상 위치는 view_tick 의 것)
  쿨타임 UI 낙관적으로 시작                                     통과: 쿨타임·피해 적용
  ◀── SkillResult(결과, ready_tick, tick, used_view_tick) ──   (요청자에게만)
  쿨타임을 서버 값으로 교정 / 거부면 되돌림
  ◀── SkillEvent(tick, 시전자, 피해 목록) ──                  (방 전원)
  렌더 시각이 tick+1 에 닿으면 효과·HP 표시
```

## 검증 체계

| 계층 | 도구 | 보장하는 것 |
| --- | --- | --- |
| 단위 | `ctest` (C++) | 이동 계산(골든 벡터), 쿨타임·사거리·반경 경계, 위치 기록과 틱 보정, 틱 통계 |
| 통합 (서버) | `tools/test_m1~m4.py`, `test_m4_lag.py`, `test_udp.py` | 실제 서버를 띄워 TCP로 검증. 프로토콜 라이브러리 없이 와이어 형식을 직접 인코딩해서 서버의 protobuf 구현과 독립적으로 확인. 조작된 요청 거부, 지연 보상 비교, 위조 틱 |
| 클라이언트 로직 | `tools/client-tests` (.NET) | 보간, 예측, 스킬 모델을 가상 서버와 실제 서버로 검증 |
| 지연 환경 | `tools/latency_proxy.py` (TCP, UDP 중계) + `e2e-*`, `measure`, `measure_transport.py` | 지연·지터·손실 아래에서의 예측, 지연 보상, TCP와 UDP 스냅샷 비교 |
| 변이 테스트 | 직접 망가뜨리기 | 마일스톤마다 서버·클라이언트 로직을 일부러 망가뜨려서 테스트가 잡는지 확인 (M3 22개, M4 서버 17개, 지연 보상 10개, 클라이언트 16개, RTT 프로브 28개, 적응형 상한 26개) |
| 안전성 | ASan/UBSan | M1~M4 전체를 돌려 오류와 누수 없음 확인 |
| CI | GitHub Actions (Linux, Windows MSVC) | 위 대부분을 매 푸시마다 실행 |
