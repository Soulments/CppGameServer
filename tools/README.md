# tools

- `gen_skills.py`: `proto/skills.csv`에서 서버(C++)와 클라이언트(C#)의 스킬 테이블을 생성 (`--check`는 최신 여부만 검사)
- `test_m1.py`, `test_m2.py`, `test_m3.py`, `test_m4.py`, `test_m4_lag.py`: 서버를 직접 띄워 TCP로 검증하는 통합 테스트 (`testlib.py`가 공용 헬퍼)
- `test_udp.py`: UDP 스냅샷의 서버 쪽 검증 (토큰, 잘못된 데이터그램, 전환, 폴백, 주소 확인, UDP를 끈 서버)
- `test_rtt.py`: 서버가 직접 재는 RTT의 검증 (프로브 주기와 내용, 시각 불일치·중복·id 재사용·늦은 응답 거부, 응답을 늦추는 부정 사용, 응답하지 않는 클라이언트, 프로토콜 위반, 프로브를 받지 않는 클라이언트)
- `test_adaptive.py`: 적응형 지연 보상 상한의 검증. `SkillResult.tick - used_view_tick`으로 서버 밖에서 상한을 읽어, 낮은 RTT에서 낮아짐, 모든 응답을 늦춰도 전체 상한과 3초당 1틱을 넘지 못함, 응답을 끊으면 기본 상한으로 복귀, 응답 없음·위조·기한 초과·옵트인 안 함은 기본 상한, 적응형을 끈 서버와 옵션 없는 서버는 이전과 같음 (약 1분)
- `measure.py`: 네트워크 조건별(지연·지터·손실) 클라이언트 측정을 돌려 표로 정리 (`client-tests`의 `measure` 모드를 조건마다 부름)
- `measure_transport.py`: 스냅샷을 TCP로 받을 때와 UDP로 받을 때를 같은 조건(직접, 왕복 100ms, 손실 2%·5%)에서 나란히 재서 표로 정리. `--method sim`은 프록시가 손실을 흉내(UDP는 실제 폐기, TCP는 재전송 대기 지연), `--method nft`는 nftables가 패킷을 실제로 버림(리눅스, root). TCP 쪽 서버는 UDP를 끈 상태(`udp 0`)로 띄움
- `measure_load.py`: 동시 접속자 수에 따른 서버 틱 처리 시간, 스냅샷 도착 간격, CPU
- `test_proxy.py`: 지연·손실 프록시 자체의 검증 (측정 도구가 정확한지)
- `client-tests/`: Unity 없이 클라이언트 로직을 검증하는 .NET 프로젝트 ([README](client-tests/README.md))
- `latency_proxy.py`: 클라이언트와 서버 사이에 지연, 지터, 손실(TCP는 재전송 대기와 뒤따르는 데이터 지연으로 흉내)을 넣는 프록시. `--udp`를 주면 같은 번호의 UDP 포트도 열어 데이터그램에 지연·지터(순서가 바뀔 수 있음)와 실제 폐기를 적용한다. 클라이언트 예측처럼 지연이 있어야 의미가 보이는 기능을 시험하거나 Unity 클라이언트의 접속 주소를 프록시 포트로 바꿔서 쓴다
