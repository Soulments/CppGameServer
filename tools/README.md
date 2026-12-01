# tools

- `gen_skills.py`: `proto/skills.csv`에서 서버(C++)와 클라이언트(C#)의 스킬 테이블을 생성 (`--check`는 최신 여부만 검사)
- `test_m1.py`, `test_m2.py`, `test_m3.py`, `test_m4.py`, `test_m4_lag.py`: 서버를 직접 띄워 TCP로 검증하는 통합 테스트 (`testlib.py`가 공용 헬퍼)
- `client-tests/`: Unity 없이 클라이언트 로직을 검증하는 .NET 프로젝트 ([README](client-tests/README.md))
- `latency_proxy.py`: 클라이언트와 서버 사이에 지연과 지터를 넣는 TCP 프록시. 클라이언트 예측처럼 지연이 있어야 의미가 보이는 기능을 시험하거나 Unity 클라이언트의 접속 주소를 프록시 포트로 바꿔서 쓴다
- 이후 M5: 지연·패킷 손실 시뮬레이션과 측정 도구
