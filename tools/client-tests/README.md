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
```

## 검증하는 것과 못 하는 것

- 검증함: `SnapshotInterpolator`(보간, 외삽, 시계 추정, HP, `view_tick`), `MoveInputSender`, `PredictedPlayer`(예측과 서버 보정, 사망 시 정지), `PlayerMovement`(서버와의 일치), `SkillController`(요청 번호, 쿨타임 모델, 거부 시 되돌리기), `SkillEventTimeline`, `GameClient`/`LobbyClient`와 C++ 서버 사이의 실제 통신
- 컴파일만 함: `GameNetworkManager`, `SyncDemoController`. `UnityStubs.cs`의 최소 `UnityEngine` 스텁으로 문법과 타입만 검사하며, 실제 Unity API와 시그니처가 다를 수 있습니다. Unity 에디터에서의 동작은 검증하지 않습니다.
