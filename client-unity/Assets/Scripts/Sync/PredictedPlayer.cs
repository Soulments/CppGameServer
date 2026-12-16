using System;
using System.Collections.Generic;

namespace CppGameServer.Sync
{
    /// <summary>
    /// 내 캐릭터의 클라이언트 예측과 서버 보정. Unity API 에 의존하지 않는 순수 C# 이다.
    ///
    /// 동작
    ///  1. 입력(방향)을 즉시 반영한다: 로컬에서 서버와 같은 20Hz 틱으로 이동을 미리 계산한다 (PlayerMovement).
    ///     입력은 MoveInputSender 로 서버에 보내고, 틱마다 (방향, 위치)를 기록해 둔다.
    ///  2. 서버 스냅샷이 오면 "서버가 이 스냅샷에 반영한 내 입력"에 해당하는 로컬 틱을 역산해서 그 틱의 예측 위치와 비교한다.
    ///     같으면 그대로 두고, 다르면 서버 위치에서 출발해 그 뒤의 입력을 다시 적용(replay)해서 현재 위치를 바로잡는다.
    ///  3. 화면 위치는 보정으로 갑자기 튀지 않게, 보정량을 잠시 남겨 두었다가 약 100ms 시간 상수로 줄인다.
    ///     너무 크게(2유닛 초과) 어긋나면 부드럽게 보정하지 않고 바로 맞춘다.
    ///
    /// 서버 틱과 로컬 틱의 대응
    ///  서버는 입력이 도착한 뒤 첫 틱부터 그 방향을 적용하고, 그 틱의 스냅샷에 last_input_seq 를 담는다.
    ///  따라서 어떤 seq 가 처음 보인 스냅샷의 서버 틱 T_s 는 "그 입력의 첫 이동이 적용된 틱"이고, 로컬에서 그 입력의 첫 이동이
    ///  적용된 틱 c_s 와 같은 이동이다. 이후 서버 틱 T 는 로컬 틱 c_s + (T - T_s) 에 대응한다 (방향이 유지되는 동안).
    ///  이 방식은 왕복 지연 추정이 필요 없다. 지연이 바뀌어도 입력을 바꿀 때마다 대응이 다시 맞춰진다.
    ///  지연이 아주 작으면(LAN, 루프백) 스냅샷이 대응하는 로컬 틱이 실행되기 전에 도착할 수 있다. 이때는 스냅으로 맞추지 않고
    ///  보관했다가 그 틱이 지난 뒤에 비교한다 (DeferredCount).
    ///  한계: 같은 방향을 오래 유지하는 동안 지연이 크게 바뀌면 다음 입력 전까지 대응이 어긋나 작은 보정이 생길 수 있다.
    ///
    /// 사망 (docs/protocol.md 8장)
    ///  서버는 HP 가 0 인 플레이어를 움직이지 않고(입력은 방향으로 저장했다가 부활한 뒤부터 적용), 부활하면 스폰 위치로 옮긴다.
    ///  그래서 스냅샷의 HP 가 0 이면 예측 이동을 멈추고 서버가 알려 준 위치에 맞춘 채 따라간다.
    ///  죽은 사실을 알기까지 걸린 지연(왕복) 동안 앞서 예측해 둔 이동은 한 번 되돌려진다 (사망 순간의 작은 보정).
    ///  HP 가 다시 0 보다 커지면(부활) 일반 보정으로 돌아가고, 스폰 위치까지의 큰 차이는 한 번에 맞춘다.
    ///
    /// 스냅샷 유실과 순서 뒤바뀜 (UDP 스냅샷, docs/protocol.md 11장)
    ///  - 틱이 앞서지 않은 스냅샷(옛 것, 중복)은 버린다 (StaleDropped). 틱이 크게(RestartTickGap 초과) 줄면 서버 재시작으로 보고 Reset 한다.
    ///  - 틱이 건너뛰었는데(GapCount) 그 사이에 seq 가 바뀌었다면, 바뀐 스냅샷을 잃어서 "첫 이동이 적용된 서버 틱"을 알 수 없다.
    ///    그러면 후보(건너뛴 구간의 각 틱)마다 대응하는 로컬 틱의 예측 위치를 서버 위치와 비교해서, 일치하는 후보를 대응으로 정한다.
    ///    서버와 클라이언트의 이동 계산이 같고 입력이 같은 틱에 적용됐다면 정답 후보에서는 정확히 일치한다 (AgreementCount).
    ///    후보 중 아직 로컬 틱이 오지 않은 것이 있으면 그 틱이 지난 뒤로 미룬다 (AnchorDeferred, 지연이 작을 때의 DeferredCount 와 같은 이유).
    ///    일치하는 후보가 없으면 실제로 어긋난 것이므로(서버가 입력을 로컬과 다른 틱에 적용했다, 이동 계산이 다르다 등) 서버 위치에
    ///    가장 가까운 후보를 대응으로 삼아 보정한다 (AnchorGuessed). 정답을 모르므로 이 보정은 최대 후보 구간만큼의 오차를 가질 수 있으나,
    ///    대응을 가장 늦은 후보(스냅샷을 잃지 않았을 때와 같은 가정)로 두었을 때보다 보정량이 작다.
    ///
    /// 호출 규칙: 프레임마다 Update(now, 입력)을, 내 스냅샷 항목이 올 때마다(순서나 연속 여부는 상관없다) OnSnapshot 을 부른다.
    /// 시각(now)은 단조 증가하는 초 단위 시계면 된다.
    /// </summary>
    public sealed class PredictedPlayer
    {
        private const int HistorySize = 256;          // 보관할 로컬 틱 수 (12.8초)
        private const int MaxCatchUpTicks = 5;        // 한 프레임에 따라잡을 최대 틱 수
        private const int MaxSeqEntries = 512;
        private const float AgreeEpsilon = 1e-3f;     // 이 안이면 서버와 일치한 것으로 본다
        private const float SnapDistance = 2.0f;      // 이보다 크게 어긋나면 부드럽게 보정하지 않고 바로 맞춘다
        private const double SmoothingSeconds = 0.1;  // 보정량이 줄어드는 시간 상수
        private const double Dt = PlayerMovement.TickSeconds;
        private const uint RestartTickGap = 100;      // 서버 틱이 이보다 크게 줄면 서버가 다시 시작한 것으로 본다 (SnapshotInterpolator 와 같은 값)
        private const uint MaxAnchorRange = 40;       // 대응을 이만큼(2초) 못 정하면 가장 가까운 후보로 보정한다

        private struct Entry
        {
            public bool Used;
            public uint Tick;
            public float DirX, DirZ;  // 이 틱에 적용한 (정규화된) 방향
            public float X, Z;        // 이 틱의 이동 후 위치
        }

        private readonly Entry[] _history = new Entry[HistorySize];
        private readonly Dictionary<uint, uint> _seqTick = new Dictionary<uint, uint>();  // seq -> 첫 이동이 적용되는 로컬 틱
        private struct Deferred
        {
            public uint ReadyTick;   // 로컬 틱이 이 값 이상이 되면 비교한다
            public uint ClientTick;  // 비교할 로컬 틱 (NeedsAnchor 가 아닐 때)
            public bool NeedsAnchor; // 서버 틱 대응을 몰라서 후보를 평가해야 한다
            public uint ServerTick, Seq, AnchorLow;
            public float X, Z;
        }

        private const int MaxDeferred = 16;
        private readonly List<Deferred> _deferred = new List<Deferred>();
        private readonly MoveInputSender _sender;
        private readonly Func<MoveVector, MoveVector, MoveVector> _step;

        private bool _initialized;
        private bool _started;
        private uint _tick;
        private float _x, _z, _prevX, _prevZ;
        private float _heldX, _heldZ;
        private float _offsetX, _offsetZ;  // 화면 위치에 더해 두었다가 줄여 가는 보정량
        private double _accum;
        private double _lastNow;
        private uint _lastSeq;
        private uint _anchorServerTick;
        private bool _anchorKnown = true;   // false 면 seq 가 바뀐 스냅샷을 잃어서 _anchorServerTick 을 알 수 없다
        private uint _anchorLow;            // 알 수 없을 때, 첫 이동이 적용된 서버 틱이 이 값 이상이다 (마지막으로 받은 틱 + 1)
        private uint _lastServerTick;
        private bool _dead;

        /// <param name="send">(seq, dirX, dirZ) 를 서버로 보내고 성공 여부를 돌려준다.</param>
        /// <param name="step">서버와 같은 이동 계산. 생략하면 PlayerMovement.Step (테스트에서 어긋난 모델을 넣을 때만 쓴다).</param>
        public PredictedPlayer(Func<uint, float, float, bool> send, Func<MoveVector, MoveVector, MoveVector> step = null)
        {
            _sender = new MoveInputSender(send);
            _step = step ?? PlayerMovement.Step;
        }

        public bool IsInitialized { get { return _initialized; } }

        /// <summary>마지막으로 받은 스냅샷에서 내 HP 가 0 이었는가 (그동안은 예측 이동을 하지 않는다).</summary>
        public bool IsDead { get { return _dead; } }

        /// <summary>예측한 현재 위치 (틱 단위로 갱신되는 논리 위치).</summary>
        public float X { get { return _x; } }
        public float Z { get { return _z; } }

        /// <summary>화면에 그릴 위치: 마지막 두 틱 사이를 보간하고 보정량을 더한 값.</summary>
        public float DisplayX { get { return _initialized ? _prevX + (_x - _prevX) * Alpha + _offsetX : 0f; } }
        public float DisplayZ { get { return _initialized ? _prevZ + (_z - _prevZ) * Alpha + _offsetZ : 0f; } }

        public uint LocalTick { get { return _tick; } }
        public uint LastSentSeq { get { return _sender.LastSeq; } }

        // 지표 (테스트와 화면 표시용)
        public int CorrectionCount { get; private set; }
        public int AgreementCount { get; private set; }
        public int SnapCount { get; private set; }

        /// <summary>틱이 앞서지 않아서(옛 것이거나 중복) 버린 스냅샷 수.</summary>
        public int StaleDropped { get; private set; }

        /// <summary>틱이 건너뛴 횟수 (스냅샷 유실 또는 늦게 도착해서 순서가 바뀐 것).</summary>
        public int GapCount { get; private set; }

        /// <summary>서버 틱 대응을 모르는데 후보의 로컬 틱이 아직 오지 않아서 나중으로 미룬 스냅샷 수.</summary>
        public int AnchorDeferred { get; private set; }

        /// <summary>서버 틱 대응을 모르고 일치하는 후보도 없어서, 서버 위치에 가장 가까운 후보로 보정한 횟수.</summary>
        public int AnchorGuessed { get; private set; }

        /// <summary>대응하는 로컬 틱이 아직 없어서 나중에 비교하려고 보관한 스냅샷 수 (지연이 아주 작을 때만 생긴다).</summary>
        public int DeferredCount { get; private set; }
        public float LastCorrection { get; private set; }
        public float MaxCorrection { get; private set; }

        private float Alpha { get { return (float)Math.Min(1.0, _accum / Dt); } }

        /// <summary>프레임마다 호출한다. 입력을 서버에 보내고(바뀔 때만) 로컬 틱을 진행한다.</summary>
        public void Update(double now, float dirX, float dirZ)
        {
            double elapsed = _started ? Math.Max(0.0, now - _lastNow) : 0.0;
            _started = true;
            _lastNow = now;

            _heldX = dirX;
            _heldZ = dirZ;
            if (_sender.Update(dirX, dirZ))
            {
                _seqTick[_sender.LastSeq] = _tick + 1;  // 이 입력은 다음 로컬 틱부터 쓰인다
                PruneSeqTicks();
            }

            if (!_initialized) return;  // 서버가 알려 준 시작 위치를 받기 전에는 움직이지 않는다

            _accum += elapsed;
            int steps = 0;
            while (_accum >= Dt && steps < MaxCatchUpTicks)
            {
                _accum -= Dt;
                StepTick();
                steps++;
            }
            if (_accum >= Dt) _accum = 0;  // 따라잡을 수 없을 만큼 밀렸다: 밀린 틱은 포기한다
            if (steps > 0) ProcessDeferred();

            double decay = Math.Exp(-elapsed / SmoothingSeconds);
            _offsetX = (float)(_offsetX * decay);
            _offsetZ = (float)(_offsetZ * decay);
        }

        /// <summary>내 플레이어의 스냅샷 항목을 받았다. serverTick 은 WorldSnapshot.tick. alive 는 스냅샷의 HP 가 0 보다 큰지.</summary>
        public void OnSnapshot(uint serverTick, float x, float z, uint lastInputSeq, bool alive = true)
        {
            if (!_initialized)
            {
                _initialized = true;
                _dead = !alive;
                _x = _prevX = x;
                _z = _prevZ = z;
                _lastSeq = lastInputSeq;
                _anchorServerTick = serverTick;
                _anchorKnown = true;
                _lastServerTick = serverTick;
                Store(_tick, 0f, 0f, x, z);
                return;
            }

            if (serverTick <= _lastServerTick)
            {
                if (_lastServerTick - serverTick <= RestartTickGap)
                {
                    StaleDropped++;  // 옛 스냅샷이거나 중복: 이미 반영한 것보다 앞선 상태가 아니다
                    return;
                }
                // 서버가 다시 시작했다: 지금까지의 대응과 기록은 의미가 없다.
                Reset();
                OnSnapshot(serverTick, x, z, lastInputSeq, alive);
                return;
            }

            uint previousTick = _lastServerTick;
            bool gap = serverTick > previousTick + 1;
            if (gap) GapCount++;
            _lastServerTick = serverTick;

            if (lastInputSeq != _lastSeq)
            {
                _lastSeq = lastInputSeq;
                if (gap)
                {
                    // 바뀐 순간의 스냅샷을 잃었을 수 있다: 첫 이동은 건너뛴 구간 어딘가에서 적용됐다.
                    _anchorKnown = false;
                    _anchorLow = previousTick + 1;
                }
                else
                {
                    _anchorKnown = true;
                    _anchorServerTick = serverTick;  // 이 seq 가 처음 보인 스냅샷 = 첫 이동이 적용된 서버 틱
                }
            }

            if (!alive)
            {
                // 사망: 서버는 움직이지 않으므로 서버 위치에 맞추고 멈춰 있는다. 기록은 지우지 않아서 부활 뒤 입력 대응이 유지된다.
                _dead = true;
                _x = _prevX = x;
                _z = _prevZ = z;
                _offsetX = _offsetZ = 0f;
                Store(_tick, 0f, 0f, x, z);
                return;
            }
            _dead = false;

            if (!_anchorKnown && lastInputSeq != 0)
            {
                ResolveAnchor(serverTick, lastInputSeq, x, z, _anchorLow, true);
                return;
            }

            uint clientTick;
            switch (TryMapTick(serverTick, lastInputSeq, out clientTick))
            {
                case MapResult.LocalBehind:
                    // 지연이 아주 작으면(LAN, 루프백) 서버가 처리한 입력을 로컬 틱이 아직 실행하기 전에 스냅샷이 온다.
                    // 틀린 것이 아니라 비교할 로컬 기록이 아직 없는 것이다. 스냅으로 맞추면 화면이 튀고, 그냥 버리면 오차가
                    // 영원히 보정되지 않으므로(스냅샷이 매번 로컬 틱보다 먼저 오는 위상일 수 있다) 보관했다가 그 틱이 지난 뒤 비교한다.
                    DeferredCount++;
                    AddDeferred(new Deferred { ReadyTick = clientTick, ClientTick = clientTick, X = x, Z = z });
                    return;
                case MapResult.Unknown:
                    SnapTo(x, z);
                    return;
            }

            Compare(clientTick, x, z);
        }

        private void AddDeferred(Deferred d)
        {
            _deferred.Add(d);
            if (_deferred.Count > MaxDeferred) _deferred.RemoveAt(0);
        }

        // 서버 틱 대응을 모를 때: 후보 틱마다 로컬 예측 위치와 비교해서 일치하는 것을 대응으로 정한다.
        // 후보는 서버 틱 anchorLow ~ serverTick 중 어느 틱에 이 seq 의 첫 이동이 적용됐는가이다.
        private void ResolveAnchor(uint serverTick, uint lastInputSeq, float x, float z, uint anchorLow, bool mayDefer)
        {
            uint inputTick;
            if (!_seqTick.TryGetValue(lastInputSeq, out inputTick))
            {
                SnapTo(x, z);  // 모르는 입력 번호 (TryMapTick 의 Unknown 과 같다)
                _anchorKnown = true;
                _anchorServerTick = serverTick;
                return;
            }

            // 후보가 아주 많아도(틱이 큰 스냅샷) 반복은 MaxAnchorRange + 1 번으로 제한한다.
            uint lowest = serverTick - anchorLow > MaxAnchorRange ? serverTick - MaxAnchorRange : anchorLow;
            bool haveBest = false;
            int behind = 0;
            float bestDistance = 0f;
            uint bestCandidate = 0, bestClientTick = 0;
            for (uint candidate = serverTick; ; candidate--)
            {
                uint clientTick = inputTick + (serverTick - candidate);
                if (clientTick > _tick)
                {
                    behind++;  // 이 후보의 로컬 틱은 아직 오지 않았다
                }
                else if (_tick - clientTick < HistorySize - 1)
                {
                    Entry e = _history[clientTick % HistorySize];
                    if (e.Used && e.Tick == clientTick)
                    {
                        float dx = x - e.X, dz = z - e.Z;
                        if (Math.Abs(dx) <= AgreeEpsilon && Math.Abs(dz) <= AgreeEpsilon)
                        {
                            _anchorKnown = true;
                            _anchorServerTick = candidate;
                            AgreementCount++;
                            return;
                        }
                        float distance = (float)Math.Sqrt(dx * dx + dz * dz);
                        if (!haveBest || distance < bestDistance)  // 같으면 서버 틱에 가까운 후보를 남긴다
                        {
                            haveBest = true;
                            bestDistance = distance;
                            bestCandidate = candidate;
                            bestClientTick = clientTick;
                        }
                    }
                }
                if (candidate <= lowest) break;
            }

            bool gaveUp = serverTick - anchorLow > MaxAnchorRange;
            if (behind > 0 && mayDefer && !gaveUp)
            {
                // 정답 후보가 아직 오지 않은 로컬 틱일 수 있다: 가장 늦은 후보의 틱이 지난 뒤에 평가한다.
                AnchorDeferred++;
                uint ready = inputTick + (serverTick - anchorLow);
                AddDeferred(new Deferred { ReadyTick = ready, NeedsAnchor = true, ServerTick = serverTick, Seq = lastInputSeq, AnchorLow = anchorLow, X = x, Z = z });
                return;
            }

            if (!haveBest)
            {
                SnapTo(x, z);  // 비교할 기록이 하나도 없다
                _anchorKnown = true;
                _anchorServerTick = serverTick;
                return;
            }

            // 일치하는 후보가 없다: 실제로 어긋났다. 서버 위치에 가장 가까운 후보를 대응으로 삼고 보정한다.
            AnchorGuessed++;
            _anchorKnown = true;
            _anchorServerTick = bestCandidate;
            Reconcile(bestClientTick, x, z);
        }

        // 서버 위치를 같은 로컬 틱의 예측 위치와 비교해서 일치하면 두고, 다르면 다시 계산한다.
        private void Compare(uint clientTick, float x, float z)
        {
            Entry mapped = _history[clientTick % HistorySize];
            if (Math.Abs(x - mapped.X) <= AgreeEpsilon && Math.Abs(z - mapped.Z) <= AgreeEpsilon)
            {
                AgreementCount++;
                return;
            }

            Reconcile(clientTick, x, z);
        }

        // 로컬 틱이 따라온 보관 중인 스냅샷을 비교한다 (순서대로).
        private void ProcessDeferred()
        {
            int ready = 0;
            while (ready < _deferred.Count && _deferred[ready].ReadyTick <= _tick) ready++;
            if (ready == 0) return;
            var due = _deferred.GetRange(0, ready);  // 처리 중에 SnapTo 가 _deferred 를 비울 수 있으므로 먼저 떼어 낸다
            _deferred.RemoveRange(0, ready);

            foreach (Deferred d in due)
            {
                if (d.NeedsAnchor)
                {
                    if (_anchorKnown) CompareByAnchor(d);
                    else ResolveAnchor(d.ServerTick, d.Seq, d.X, d.Z, d.AnchorLow, false);
                    continue;
                }
                Entry e = _history[d.ClientTick % HistorySize];
                if (!e.Used || e.Tick != d.ClientTick) continue;  // 기록이 지워졌다 (스냅 등): 버린다
                Compare(d.ClientTick, d.X, d.Z);
            }
        }

        // 미뤄 둔 스냅샷을, 그 사이에 정해진 서버 틱 대응으로 비교한다.
        private void CompareByAnchor(Deferred d)
        {
            uint inputTick;
            if (!_seqTick.TryGetValue(d.Seq, out inputTick)) return;
            uint clientTick = inputTick + (d.ServerTick - _anchorServerTick);
            if (clientTick > _tick || _tick - clientTick >= HistorySize - 1) return;
            Entry e = _history[clientTick % HistorySize];
            if (e.Used && e.Tick == clientTick) Compare(clientTick, d.X, d.Z);
        }

        /// <summary>모든 상태를 지우고 다음 스냅샷부터 다시 시작한다 (재접속 등).</summary>
        public void Reset()
        {
            Array.Clear(_history, 0, _history.Length);
            _seqTick.Clear();
            _deferred.Clear();
            _initialized = false;
            _tick = 0;
            _accum = 0;
            _offsetX = _offsetZ = 0f;
            _lastSeq = 0;
            _anchorKnown = true;
            _lastServerTick = 0;
            _dead = false;
        }

        private void StepTick()
        {
            MoveVector direction;
            if (_dead || !PlayerMovement.SanitizeDirection(_heldX, _heldZ, out direction))
            {
                direction = new MoveVector(0f, 0f);  // 사망 중에는 서버가 움직이지 않는다
            }

            MoveVector next = _step(new MoveVector(_x, _z), direction);
            _tick++;
            _prevX = _x;
            _prevZ = _z;
            _x = next.X;
            _z = next.Z;
            Store(_tick, direction.X, direction.Z, _x, _z);
        }

        private enum MapResult
        {
            Ok,
            LocalBehind,  // 대응하는 로컬 틱이 아직 오지 않았다
            Unknown,      // 알 수 없는 입력 번호이거나 기록이 남아 있지 않다
        }

        private MapResult TryMapTick(uint serverTick, uint lastInputSeq, out uint clientTick)
        {
            clientTick = 0;
            if (lastInputSeq == 0)
            {
                // 서버가 내 입력을 아직 하나도 반영하지 않았다: 첫 입력의 첫 이동 직전 상태와 비교한다.
                uint first;
                clientTick = _seqTick.TryGetValue(1, out first) ? first - 1 : _tick;
            }
            else
            {
                uint inputTick;
                if (!_seqTick.TryGetValue(lastInputSeq, out inputTick)) return MapResult.Unknown;  // 모르는 입력 번호
                clientTick = inputTick + (serverTick - _anchorServerTick);
            }

            if (clientTick > _tick) return MapResult.LocalBehind;                 // 로컬 틱이 서버보다 뒤처졌다
            if (_tick - clientTick >= HistorySize - 1) return MapResult.Unknown;  // 기록이 남아 있지 않다
            Entry e = _history[clientTick % HistorySize];
            return e.Used && e.Tick == clientTick ? MapResult.Ok : MapResult.Unknown;
        }

        private void Reconcile(uint clientTick, float serverX, float serverZ)
        {
            float displayBeforeX = DisplayX;
            float displayBeforeZ = DisplayZ;
            float oldX = _x;
            float oldZ = _z;

            // 서버 위치에서 출발해서 그 뒤에 로컬에서 적용했던 입력을 다시 적용한다.
            var position = new MoveVector(serverX, serverZ);
            SetEntryPosition(clientTick, position);
            for (uint t = clientTick + 1; t <= _tick; t++)
            {
                Entry e = _history[t % HistorySize];
                position = _step(position, new MoveVector(e.DirX, e.DirZ));
                SetEntryPosition(t, position);
            }
            _x = position.X;
            _z = position.Z;
            RefreshPrevious();

            float dx = _x - oldX;
            float dz = _z - oldZ;
            float correction = (float)Math.Sqrt(dx * dx + dz * dz);
            CorrectionCount++;
            LastCorrection = correction;
            if (correction > MaxCorrection) MaxCorrection = correction;

            if (correction > SnapDistance)
            {
                SnapCount++;
                _offsetX = _offsetZ = 0f;  // 크게 어긋났다: 화면도 바로 맞춘다
            }
            else
            {
                // 화면 위치가 보정 순간에 튀지 않도록 차이를 보정량으로 남겨 두고 서서히 줄인다.
                _offsetX = displayBeforeX - (_prevX + (_x - _prevX) * Alpha);
                _offsetZ = displayBeforeZ - (_prevZ + (_z - _prevZ) * Alpha);
            }
        }

        private void SnapTo(float x, float z)
        {
            _deferred.Clear();
            Array.Clear(_history, 0, _history.Length);
            _x = _prevX = x;
            _z = _prevZ = z;
            _offsetX = _offsetZ = 0f;
            SnapCount++;
            Store(_tick, 0f, 0f, x, z);
        }

        private void RefreshPrevious()
        {
            Entry e = _tick > 0 ? _history[(_tick - 1) % HistorySize] : default(Entry);
            if (e.Used && e.Tick == _tick - 1)
            {
                _prevX = e.X;
                _prevZ = e.Z;
            }
            else
            {
                _prevX = _x;
                _prevZ = _z;
            }
        }

        private void Store(uint tick, float dirX, float dirZ, float x, float z)
        {
            _history[tick % HistorySize] = new Entry { Used = true, Tick = tick, DirX = dirX, DirZ = dirZ, X = x, Z = z };
        }

        private void SetEntryPosition(uint tick, MoveVector position)
        {
            Entry e = _history[tick % HistorySize];
            e.X = position.X;
            e.Z = position.Z;
            _history[tick % HistorySize] = e;
        }

        private void PruneSeqTicks()
        {
            if (_seqTick.Count <= MaxSeqEntries) return;
            uint limit = _sender.LastSeq > 256 ? _sender.LastSeq - 256 : 0;
            var stale = new List<uint>();
            foreach (uint seq in _seqTick.Keys)
            {
                if (seq < limit) stale.Add(seq);
            }
            foreach (uint seq in stale) _seqTick.Remove(seq);
        }
    }
}
