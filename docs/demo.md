# 데모 실행과 영상 촬영 안내

Unity 에디터에서 클라이언트 2개를 띄워 서버 권위 구조의 핵심(보간, 예측, 스킬 검증, 지연 보상)을 보여 주는 방법입니다. 이 문서의 Unity 쪽 절차는 **아직 Unity 에디터에서 확인하지 못했습니다** (`SyncDemoController`는 `UnityEngine` 스텁으로 컴파일만 검사). 처음 실행할 때 막히는 곳이 있으면 이 문서를 고쳐 주세요.

## 준비

1. 서버 빌드: [README](../README.md)의 "빌드와 실행"
2. Unity 프로젝트 만들기: Unity Hub로 임시 위치에 새 프로젝트를 만든 뒤 `ProjectSettings/`와 `Packages/`를 `client-unity/`로 복사하고 Hub의 "Add project from disk"로 `client-unity/`를 엽니다 (README "Unity 클라이언트" 참고).
3. 씬 구성 (빈 씬 하나로 충분합니다)
   - 빈 GameObject 1개에 `GameNetworkManager`와 `SyncDemoController`를 붙입니다 (같은 GameObject).
   - 카메라를 위에서 아래로 향하게 둡니다: 위치 (0, 40, 0), 회전 (90, 0, 0). 아레나([-20, 20])가 화면에 들어옵니다.
   - Player Settings에서 레거시 Input Manager가 켜져 있어야 키 입력(WASD, P, 1/2/3)이 동작합니다 (Active Input Handling: "Input Manager (Old)" 또는 "Both"). 꺼져 있으면 `SyncDemoController`의 `debugInput`으로 이동만 시험할 수 있고 스킬 키는 동작하지 않습니다.
4. 클라이언트 2개: 에디터 + 빌드 1개를 같이 실행합니다 (닉네임은 자동으로 다르게 붙습니다).

## 시나리오 (2~3분)

| 순서 | 보여 줄 것 | 방법 | 확인 포인트 |
| --- | --- | --- | --- |
| 1 | 접속과 이동 동기화 | 서버 실행 → 클라이언트 2개 실행 → WASD | 서버 로그에 접속·입장, 두 화면에서 서로의 큐브가 부드럽게 움직임 |
| 2 | 클라이언트 예측 | 지연 프록시 `python3 tools/latency_proxy.py --listen 7778 --target 7777 --delay-ms 60 --jitter-ms 10`, `GameNetworkManager`의 포트를 7778로 | P 키로 예측 켜기/끄기: 끄면 입력 후 약 0.25초 뒤에 움직이고, 켜면 즉시 움직임. 화면의 "Corrections"가 작게 유지됨 |
| 3 | 스킬 | 가까이 가서 1(근접), 멀리서 2(원거리), 3(범위) | 응답 코드, 쿨타임 글자, 이벤트 로그, HP 목록 |
| 4 | 쿨타임·사거리 검증 | 쿨타임 중 연타, 사거리 밖에서 근접 | 클라이언트가 막거나 서버가 거부 (`OUT_OF_RANGE`), 거부 뒤 쿨타임이 되돌아옴 |
| 5 | 사망과 부활 | 근접으로 5번 | HP 0 → 이동 불가 → 3초 뒤 스폰 위치에서 부활. 죽은 쪽이 방향키를 누르고 있어도 움직이지 않음 |
| 6 | 조작된 요청 거부 | 터미널: `python3 tools/test_m4.py --server build/cppgameserver` | 조작 요청 12가지 표가 모두 거부됨 |
| 7 | 지연 보상 | 터미널: `python3 tools/test_m4_lag.py --server build/cppgameserver` | 보상 없으면 거부, 있으면 승인. 위조한 오래된 틱은 상한에 잘림 |
| 8 | 측정 결과 | [measurements.md](measurements.md) 화면 | 조건별 입력 반응, 스냅샷 간격, 지연 보상 승인률, 서버 부하 |

## 촬영 체크리스트

- [ ] 서버 로그 창과 두 클라이언트 창이 한 화면에 보이게 배치
- [ ] 2번에서 지연이 실제로 들어갔는지 확인 (`GameNetworkManager`의 RTT 표시가 약 120ms)
- [ ] 3번에서 글자(응답, 이벤트, HP)가 읽히는 해상도
- [ ] 6~7번은 터미널 글자 크기를 키워서 PASS 줄이 보이게
- [ ] 화면에 개인 정보(경로, 계정)가 나오지 않는지 확인
