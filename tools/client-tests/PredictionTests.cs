using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using CppGameServer.Sync;

// 클라이언트 예측(PredictedPlayer) 단위 테스트. 지연과 지터가 있는 가상 서버로 검증한다 (Unity, 실제 서버 불필요).
public static partial class Program
{
    private const double FrameDt = 1.0 / 60.0;

    private struct SimInput
    {
        public double Due;
        public uint Seq;
        public float DirX, DirZ;
    }

    private struct SimSnapshot
    {
        public double Due;
        public uint Tick;
        public float X, Z;
        public uint Seq;
        public bool Alive;
    }

    /// <summary>
    /// 가상 서버와 네트워크. 서버는 50ms 고정 틱으로 시뮬레이션하고, 입력은 도착한 뒤 첫 틱부터 적용하며(실제 서버와 같음),
    /// 그 틱의 스냅샷에 마지막으로 처리한 입력 번호를 담는다. 양방향 지연과 지터가 있고 기본은 TCP 처럼 순서가 유지된다.
    /// UDP 스냅샷을 흉내 내려면 DownLoss(유실 확률), DownReorder(순서 뒤바뀜), DownDuplicate(중복 도착)를 켠다.
    /// </summary>
    private sealed class SimWorld
    {
        public double UpDelay = 0.04;
        public double DownDelay = 0.04;
        public double Jitter = 0.0;  // 지연에 0 ~ Jitter 초가 더해진다
        public double DownJitter = -1.0;  // 하행만 따로 정할 때 (음수면 Jitter). 상행 지터는 서버의 움직임을 바꾸므로 비교 실험에서는 하행만 바꾼다
        public double DownLoss;       // 서버 -> 클라이언트 스냅샷이 사라질 확률 (UDP)
        public bool DownReorder;      // true 면 지연이 각자 정해져서 뒤에 보낸 것이 먼저 도착할 수 있다 (UDP)
        public double DownDuplicate;  // 같은 스냅샷이 한 번 더 도착할 확률
        public Func<uint, bool> DropTick;  // 지정한 틱의 스냅샷을 잃는다 (확률 대신 정확한 위치에서 유실을 만들 때)
        public int Lost, Duplicated;
        public bool Alive = true;
        public Func<MoveVector, MoveVector, MoveVector> Step = PlayerMovement.Step;
        public float X = -5f;
        public float Z = -5f;
        public uint Tick;
        public uint LastSeq;

        private float _dirX, _dirZ;
        private double _nextTick;
        private double _lastUpDue, _lastDownDue;
        private readonly Random _rng;      // 상행(입력) 지연
        private readonly Random _downRng;  // 하행(스냅샷) 지연과 유실: 상행과 분리해야 유실을 켜도 서버의 움직임이 같다
        private readonly List<SimInput> _toServer = new List<SimInput>();
        private readonly List<SimSnapshot> _toClient = new List<SimSnapshot>();

        public SimWorld(double firstTickTime, int seed = 1)
        {
            _nextTick = firstTickTime;
            _rng = new Random(seed);
            _downRng = new Random(seed + 1000);
        }

        private double Delay(Random rng, double baseDelay, double jitter)
        {
            return baseDelay + (jitter > 0 ? rng.NextDouble() * jitter : 0.0);
        }

        public void Send(double now, uint seq, float dirX, float dirZ)
        {
            double due = Math.Max(now + Delay(_rng, UpDelay, Jitter), _lastUpDue);
            _lastUpDue = due;
            _toServer.Add(new SimInput { Due = due, Seq = seq, DirX = dirX, DirZ = dirZ });
        }

        public void Teleport(float dx, float dz)
        {
            X += dx;
            Z += dz;
        }

        public void Kill()
        {
            Alive = false;
        }

        public void Respawn(float x, float z)
        {
            Alive = true;
            X = x;
            Z = z;
        }

        public void Advance(double now)
        {
            while (true)
            {
                double arrival = _toServer.Count > 0 ? _toServer[0].Due : double.MaxValue;
                if (arrival <= now && arrival <= _nextTick)
                {
                    ApplyInput(_toServer[0]);
                    _toServer.RemoveAt(0);
                    continue;
                }
                if (_nextTick <= now)
                {
                    DoTick(_nextTick);
                    _nextTick += SnapshotInterpolator.TickSeconds;
                    continue;
                }
                break;
            }
        }

        public List<SimSnapshot> TakeDue(double now)
        {
            var due = new List<SimSnapshot>();
            for (int i = 0; i < _toClient.Count;)
            {
                if (_toClient[i].Due <= now)
                {
                    due.Add(_toClient[i]);
                    _toClient.RemoveAt(i);
                }
                else
                {
                    i++;
                }
            }
            due.Sort((a, b) => a.Due.CompareTo(b.Due));  // 도착 순서
            return due;
        }

        private void ApplyInput(SimInput input)
        {
            MoveVector dir;
            if (!PlayerMovement.SanitizeDirection(input.DirX, input.DirZ, out dir)) return;
            if (input.Seq <= LastSeq) return;
            _dirX = dir.X;
            _dirZ = dir.Z;
            LastSeq = input.Seq;
        }

        private void DoTick(double time)
        {
            if (Alive)  // 죽어 있는 동안 서버는 움직이지 않는다 (입력은 방향으로 저장해 둔다)
            {
                MoveVector p = Step(new MoveVector(X, Z), new MoveVector(_dirX, _dirZ));
                X = p.X;
                Z = p.Z;
            }
            Tick++;
            if (_downRng.NextDouble() < DownLoss || (DropTick != null && DropTick(Tick)))
            {
                Lost++;
                return;
            }
            double down = DownJitter >= 0 ? DownJitter : Jitter;
            double due = time + Delay(_downRng, DownDelay, down);
            if (!DownReorder) due = Math.Max(due, _lastDownDue);
            _lastDownDue = Math.Max(_lastDownDue, due);
            var snapshot = new SimSnapshot { Due = due, Tick = Tick, X = X, Z = Z, Seq = LastSeq, Alive = Alive };
            _toClient.Add(snapshot);
            if (DownDuplicate > 0 && _downRng.NextDouble() < DownDuplicate)
            {
                snapshot.Due = time + Delay(_downRng, DownDelay, down);
                _toClient.Add(snapshot);
                Duplicated++;
            }
        }
    }

    /// <summary>가상 서버, 예측, 비교용 보간기(예측 없이 서버 스냅샷만 보여 주는 경우)를 60fps 로 함께 돌린다.</summary>
    private sealed class Scenario
    {
        public readonly SimWorld World;
        public readonly PredictedPlayer Player;
        public readonly SnapshotInterpolator Baseline = new SnapshotInterpolator();
        public double Now;
        public float BaselineX;
        private readonly List<PlayerSample> _samples = new List<PlayerSample>();

        public Scenario(SimWorld world, Func<MoveVector, MoveVector, MoveVector> clientStep = null)
        {
            World = world;
            Player = new PredictedPlayer((seq, x, z) =>
            {
                World.Send(Now, seq, x, z);
                return true;
            }, clientStep);
        }

        public void Run(double until, Func<double, MoveVector> input, Action<double> onFrame = null)
        {
            while (Now < until)
            {
                Now += FrameDt;
                World.Advance(Now);
                foreach (SimSnapshot s in World.TakeDue(Now))
                {
                    Player.OnSnapshot(s.Tick, s.X, s.Z, s.Seq, s.Alive);
                    Baseline.AddSnapshot(s.Tick, new[] { new SnapshotPlayer(1, s.X, s.Z, s.Seq) }, Now);
                }

                MoveVector dir = input(Now);
                Player.Update(Now, dir.X, dir.Z);
                if (Baseline.TrySample(Now, _samples)) BaselineX = _samples[0].X;
                if (onFrame != null) onFrame(Now);
            }
        }
    }

    private static Func<double, MoveVector> Script(params (double start, float x, float z)[] steps)
    {
        return t =>
        {
            var current = new MoveVector(0f, 0f);
            foreach (var s in steps)
            {
                if (t >= s.start) current = new MoveVector(s.x, s.z);
                else break;
            }
            return current;
        };
    }

    private static bool Converged(Scenario sc, float eps = 1e-3f)
    {
        return Math.Abs(sc.Player.DisplayX - sc.World.X) < eps && Math.Abs(sc.Player.DisplayZ - sc.World.Z) < eps;
    }

    private static float ParseFloat(string text)
    {
        string lower = text.ToLowerInvariant();
        if (lower.Contains("nan")) return float.NaN;
        if (lower == "inf") return float.PositiveInfinity;
        if (lower == "-inf") return float.NegativeInfinity;
        return float.Parse(text, CultureInfo.InvariantCulture);
    }

    private static void RunPredictionTests(string vectorsPath)
    {
        if (vectorsPath != null)
        {
            Run("PlayerMovement matches the server's golden vectors (server/tests/movement_vectors.txt)", () => GoldenVectors(vectorsPath));
        }

        Run("prediction: no movement before the first snapshot, then starts at the server's position", () =>
        {
            var sent = new List<uint>();
            var player = new PredictedPlayer((seq, x, z) => { sent.Add(seq); return true; });
            player.Update(0.0, 1f, 0f);
            player.Update(0.5, 1f, 0f);
            Check(!player.IsInitialized && player.DisplayX == 0f, "not initialized, nothing drawn");
            Check(sent.Count == 1 && sent[0] == 1, "the input is still sent right away");
            player.OnSnapshot(1, -5f, -5f, 0);
            Check(player.IsInitialized && player.DisplayX == -5f && player.DisplayZ == -5f, "starts at the server position");
        });

        Run("prediction responds within a tick; interpolating server snapshots waits for the round trip", () =>
        {
            var sc = new Scenario(new SimWorld(0.013) { UpDelay = 0.06, DownDelay = 0.06 });  // 왕복 120ms, 서버 틱 위상은 프레임과 맞지 않는다
            double pressTime = -1, predLatency = -1, baseLatency = -1;
            float prevPred = 0, prevBase = 0, refPred = 0, refBase = 0;
            sc.Run(8.0, Script((0, 0f, 0f), (2.0, 1f, 0f), (5.0, 0f, 0f)), now =>
            {
                if (pressTime < 0 && now >= 2.0)
                {
                    pressTime = now;
                    refPred = prevPred;
                    refBase = prevBase;
                }
                if (pressTime >= 0)
                {
                    if (predLatency < 0 && Math.Abs(sc.Player.DisplayX - refPred) > 0.02f) predLatency = now - pressTime;
                    if (baseLatency < 0 && Math.Abs(sc.BaselineX - refBase) > 0.02f) baseLatency = now - pressTime;
                }
                prevPred = sc.Player.DisplayX;
                prevBase = sc.BaselineX;
            });
            Console.WriteLine("  latency (120ms round trip): prediction " + (predLatency * 1000).ToString("F0") + " ms, interpolation only "
                              + (baseLatency * 1000).ToString("F0") + " ms");
            Check(predLatency >= 0 && predLatency <= 0.12, "prediction reacts within 120ms: " + predLatency);
            // 보간만 쓰면 (상행 60 + 틱 대기 0~50 + 하행 60 + 보간 지연 100 - 보간이 한 틱 앞 구간부터 움직이기 시작하는 50)ms = 170~220ms
            Check(baseLatency >= 0.15, "without prediction the reaction takes the round trip plus interpolation delay: " + baseLatency);
            Check(baseLatency - predLatency >= 0.10, "prediction is at least 100ms faster");
            Check(Converged(sc), "display converged on the server's final position");
            Check(sc.Player.SnapCount == 0, "no snaps");
            Check(sc.Player.MaxCorrection <= 0.26f, "corrections stay within one tick of movement: " + sc.Player.MaxCorrection);
            Check(sc.Player.CorrectionCount <= 4, "few corrections: " + sc.Player.CorrectionCount);
            Check(sc.Player.AgreementCount > 100, "snapshots agreed with the prediction: " + sc.Player.AgreementCount);
        });

        Run("steady movement: display is smooth between ticks", () =>
        {
            var sc = new Scenario(new SimWorld(0.02));
            float previous = float.NaN;
            float minDelta = float.MaxValue, maxDelta = 0;
            int frames = 0;
            sc.Run(5.0, Script((0, 0f, 0f), (1.0, 1f, 0f)), now =>
            {
                float x = sc.Player.DisplayX;
                if (now > 2.5 && now < 4.5 && !float.IsNaN(previous))
                {
                    float delta = x - previous;
                    minDelta = Math.Min(minDelta, delta);
                    maxDelta = Math.Max(maxDelta, delta);
                    frames++;
                }
                previous = x;
            });
            float expected = (float)(PlayerMovement.MoveSpeed * FrameDt);  // 프레임당 약 0.083
            Check(frames > 100, "measured frames: " + frames);
            Check(minDelta > expected * 0.5f, "never stalls between ticks: min per-frame step " + minDelta);
            Check(maxDelta < expected * 1.5f, "no jumps: max per-frame step " + maxDelta);
        });

        Run("random direction changes with latency jitter: bounded corrections, converges at the end", () =>
        {
            var world = new SimWorld(0.017, 7) { UpDelay = 0.03, DownDelay = 0.03, Jitter = 0.05 };
            var sc = new Scenario(world);
            var rng = new Random(11);
            var dirs = new[] { (1f, 0f), (-1f, 0f), (0f, 1f), (0f, -1f), (1f, 1f), (-1f, 1f), (0f, 0f) };
            var steps = new List<(double, float, float)> { (0.0, 0f, 0f) };
            for (double t = 1.0; t < 20.0; t += 0.3 + rng.NextDouble() * 0.9)
            {
                var d = dirs[rng.Next(dirs.Length)];
                steps.Add((t, d.Item1, d.Item2));
            }
            steps.Add((20.0, 0f, 0f));
            sc.Run(23.0, Script(steps.ToArray()));
            Console.WriteLine("  random walk: " + sc.Player.CorrectionCount + " corrections, max " + sc.Player.MaxCorrection.ToString("F3")
                              + ", " + sc.Player.AgreementCount + " agreements");
            Check(Converged(sc), "converged on the server's final position: display (" + sc.Player.DisplayX + ", " + sc.Player.DisplayZ
                                 + ") server (" + world.X + ", " + world.Z + ")");
            Check(sc.Player.SnapCount == 0, "no snaps");
            Check(sc.Player.MaxCorrection <= 0.6f, "max correction " + sc.Player.MaxCorrection);
        });

        Run("rapid taps faster than the server tick (server skips inputs): still converges, no snaps", () =>
        {
            var world = new SimWorld(0.009, 3) { UpDelay = 0.03, DownDelay = 0.03, Jitter = 0.02 };
            var sc = new Scenario(world);
            var rng = new Random(5);
            var steps = new List<(double, float, float)> { (0.0, 0f, 0f) };
            bool on = false;
            for (double t = 1.0; t < 10.0; t += 0.02 + rng.NextDouble() * 0.05)
            {
                on = !on;
                steps.Add((t, on ? 1f : 0f, 0f));
            }
            steps.Add((10.0, 0f, 0f));
            sc.Run(13.0, Script(steps.ToArray()));
            Check(Converged(sc), "converged: display " + sc.Player.DisplayX + " server " + world.X);
            Check(sc.Player.SnapCount == 0, "no snaps");
            Check(sc.Player.MaxCorrection <= 2.0f, "max correction " + sc.Player.MaxCorrection);
        });

        Run("very low latency (LAN / loopback): the snapshot can arrive before the local tick has run, which must not snap the display", () =>
        {
            foreach (double oneWay in new[] { 0.0005, 0.002, 0.01 })
            {
                var world = new SimWorld(0.017, 9) { UpDelay = oneWay, DownDelay = oneWay };
                var sc = new Scenario(world);
                var steps = new List<(double, float, float)> { (0.0, 0f, 0f) };
                var rng = new Random(2);
                for (double t = 1.0; t < 9.0; t += 0.4)
                {
                    steps.Add((t, rng.Next(4) == 0 ? 0f : (float)Math.Cos(t * 3), (float)Math.Sin(t * 3)));
                }
                steps.Add((9.0, 0f, 0f));
                float maxJump = 0f, lastX = float.NaN, lastZ = float.NaN;
                sc.Run(12.0, Script(steps.ToArray()), t =>
                {
                    if (!sc.Player.IsInitialized) return;  // 초기화 전의 표시 위치(0, 0)는 재지 않는다
                    if (!float.IsNaN(lastX))
                    {
                        float jx = sc.Player.DisplayX - lastX, jz = sc.Player.DisplayZ - lastZ;
                        maxJump = Math.Max(maxJump, (float)Math.Sqrt(jx * jx + jz * jz));
                    }
                    lastX = sc.Player.DisplayX;
                    lastZ = sc.Player.DisplayZ;
                });
                string label = "one-way " + (oneWay * 1000) + "ms: ";
                Check(sc.Player.SnapCount == 0, label + "no snaps (" + sc.Player.SnapCount + ")");
                Check(sc.Player.DeferredCount > 0, label + "the snapshot really arrived before its local tick (" + sc.Player.DeferredCount + " deferred)");
                Check(maxJump <= 0.2f, label + "display never jumps (one frame of movement is 0.083; max " + maxJump + ")");
                Check(Converged(sc), label + "converged: display " + sc.Player.DisplayX + " server " + world.X);
            }
        });

        Run("arena boundary: client and server clamp identically, so nothing needs correcting", () =>
        {
            var world = new SimWorld(0.011);
            var sc = new Scenario(world);
            float minX = float.MaxValue;
            sc.Run(10.0, Script((0, 0f, 0f), (1.0, -1f, 0f), (7.0, 0f, 0f)), now => minX = Math.Min(minX, sc.Player.DisplayX));
            Check(minX >= -PlayerMovement.ArenaHalfSize - 1e-3f, "display never leaves the arena: min x " + minX);
            Check(Math.Abs(world.X - (-PlayerMovement.ArenaHalfSize)) < 1e-4f, "server stopped at the boundary: " + world.X);
            Check(sc.Player.CorrectionCount <= 2, "corrections: " + sc.Player.CorrectionCount);
            Check(Converged(sc), "converged");
        });

        Run("client model disagrees with the server (twice the speed): corrections keep it close, converges when it stops", () =>
        {
            Func<MoveVector, MoveVector, MoveVector> fast = (p, d) => new MoveVector(
                Math.Max(-PlayerMovement.ArenaHalfSize, Math.Min(PlayerMovement.ArenaHalfSize, p.X + d.X * 10f * PlayerMovement.TickSeconds)),
                Math.Max(-PlayerMovement.ArenaHalfSize, Math.Min(PlayerMovement.ArenaHalfSize, p.Z + d.Z * 10f * PlayerMovement.TickSeconds)));
            var world = new SimWorld(0.02);
            var sc = new Scenario(world, fast);
            float maxAhead = 0, previousDisplay = float.NaN, minStep = float.MaxValue;
            sc.Run(6.0, Script((0, 0f, 0f), (1.0, 1f, 0f), (3.0, 0f, 0f)), now =>
            {
                if (!sc.Player.IsInitialized) return;
                maxAhead = Math.Max(maxAhead, sc.Player.DisplayX - world.X);
                // 이동 중(보정이 계속 일어나는 구간)에 화면이 뒤로 튀면 안 된다: 보정량은 서서히 줄어든다
                if (now > 1.5 && now < 2.9 && !float.IsNaN(previousDisplay)) minStep = Math.Min(minStep, sc.Player.DisplayX - previousDisplay);
                previousDisplay = sc.Player.DisplayX;
            });
            Check(minStep >= 0f, "corrections are smoothed: the display never jumps backward while moving (min step " + minStep + ")");
            Check(sc.Player.CorrectionCount >= 5, "the server keeps correcting the wrong model: " + sc.Player.CorrectionCount);
            Check(maxAhead > 0.5f && maxAhead <= 2.0f, "display runs ahead of the server by about the pending ticks, but stays bounded: " + maxAhead);
            Check(Converged(sc), "converged on the server's position after stopping");
        });

        Run("large disagreement (server moved the player 10 units) snaps instead of smoothing", () =>
        {
            var world = new SimWorld(0.02);
            var sc = new Scenario(world);
            sc.Run(3.0, Script((0, 0f, 0f)));
            world.Teleport(10f, 0f);
            double teleportTime = sc.Now;
            bool snappedQuickly = false;
            sc.Run(3.6, Script((0, 0f, 0f)), now =>
            {
                if (now > teleportTime + 0.2 && !snappedQuickly) snappedQuickly = Converged(sc);
            });
            Check(sc.Player.SnapCount >= 1, "snap counted: " + sc.Player.SnapCount);
            Check(snappedQuickly, "display matched the server within 200ms (smoothing would still be off by more than a unit)");
        });
        RunUdpPredictionTests();
    }

    // ----- UDP 스냅샷: 유실, 순서 뒤바뀜, 중복 (docs/protocol.md 11장) -----

    private static Scenario RandomWalk(SimWorld world, double seconds, int seed, Func<MoveVector, MoveVector, MoveVector> clientStep = null)
    {
        var sc = new Scenario(world, clientStep);
        var rng = new Random(seed);
        var dirs = new[] { (1f, 0f), (-1f, 0f), (0f, 1f), (0f, -1f), (1f, 1f), (-1f, 1f), (0f, 0f) };
        var steps = new List<(double, float, float)> { (0.0, 0f, 0f) };
        for (double t = 1.0; t < seconds - 3.0; t += 0.3 + rng.NextDouble() * 0.9)
        {
            var d = dirs[rng.Next(dirs.Length)];
            steps.Add((t, d.Item1, d.Item2));
        }
        steps.Add((seconds - 3.0, 0f, 0f));
        sc.Run(seconds, Script(steps.ToArray()));
        return sc;
    }

    private static void RunUdpPredictionTests()
    {
        Run("snapshot loss: the first snapshot with a new input number may be the one lost; corrections must not appear (identical models)", () =>
        {
            // 손실 없는 같은 입력의 보정 수를 기준으로 삼는다. 손실이 있어도 그보다 늘어나면 안 된다.
            var clean = RandomWalk(new SimWorld(0.017, 7) { UpDelay = 0.03, DownDelay = 0.03, Jitter = 0.02 }, 25.0, 11);
            foreach (double loss in new[] { 0.1, 0.3, 0.5 })
            {
                var world = new SimWorld(0.017, 7) { UpDelay = 0.03, DownDelay = 0.03, Jitter = 0.02, DownLoss = loss };
                var sc = RandomWalk(world, 25.0, 11);
                string label = "loss " + (loss * 100) + "%: ";
                Console.WriteLine("  " + label + world.Lost + " lost, " + sc.Player.CorrectionCount + " corrections (lossless " + clean.Player.CorrectionCount
                                  + "), max " + sc.Player.MaxCorrection.ToString("F3") + ", gaps " + sc.Player.GapCount + ", guessed " + sc.Player.AnchorGuessed);
                Check(world.Lost > 10, label + "snapshots really were lost (" + world.Lost + ")");
                Check(sc.Player.CorrectionCount <= clean.Player.CorrectionCount, label + "no extra corrections: " + sc.Player.CorrectionCount + " vs " + clean.Player.CorrectionCount);
                Check(sc.Player.MaxCorrection <= clean.Player.MaxCorrection + 1e-3f, label + "max correction " + sc.Player.MaxCorrection);
                Check(sc.Player.SnapCount == 0, label + "no snaps");
                Check(Converged(sc), label + "converged: display (" + sc.Player.DisplayX + ", " + sc.Player.DisplayZ + ") server (" + world.X + ", " + world.Z + ")");
            }
        });

        Run("snapshot loss exactly at the input-number transition (every transition snapshot is dropped)", () =>
        {
            // seq 가 바뀐 첫 스냅샷을 일부러 모두 잃는다: 대응을 알 수 없는 가장 나쁜 경우. 같은 입력의 손실 없는 실행과 비교한다.
            var rng = new Random(4);
            var steps = new List<(double, float, float)> { (0.0, 0f, 0f) };
            var dirs = new[] { (1f, 0f), (-1f, 0f), (0f, 1f), (0f, -1f), (1f, 1f) };
            for (double t = 1.0; t < 20.0; t += 0.4 + rng.NextDouble() * 0.8)
            {
                var d = dirs[rng.Next(dirs.Length)];
                steps.Add((t, d.Item1, d.Item2));
            }
            steps.Add((20.0, 0f, 0f));

            var cleanWorld = new SimWorld(0.017, 3) { UpDelay = 0.03, DownDelay = 0.03 };
            var clean = new Scenario(cleanWorld);
            clean.Run(23.0, Script(steps.ToArray()));

            var world = new SimWorld(0.017, 3) { UpDelay = 0.03, DownDelay = 0.03 };
            uint lastSeqSeen = 0;
            // 서버가 그 틱에 바뀐 seq 를 담는 순간(DoTick 안, 입력 적용 뒤)을 보고 그 스냅샷만 잃는다
            world.DropTick = tick =>
            {
                bool changed = world.LastSeq != lastSeqSeen;
                lastSeqSeen = world.LastSeq;
                return changed;
            };
            var sc = new Scenario(world);
            sc.Run(23.0, Script(steps.ToArray()));
            Console.WriteLine("  " + world.Lost + " transition snapshots lost, " + sc.Player.CorrectionCount + " corrections (lossless "
                              + clean.Player.CorrectionCount + "), max " + sc.Player.MaxCorrection.ToString("F3") + " (lossless "
                              + clean.Player.MaxCorrection.ToString("F3") + "), guessed " + sc.Player.AnchorGuessed + ", agreements " + sc.Player.AgreementCount);
            Check(world.Lost >= 10, "transition snapshots were lost: " + world.Lost);
            Check(sc.Player.CorrectionCount <= clean.Player.CorrectionCount + 2, "about as many corrections as without loss: " + sc.Player.CorrectionCount);
            Check(sc.Player.MaxCorrection <= clean.Player.MaxCorrection + 0.26f, "max correction " + sc.Player.MaxCorrection);
            Check(sc.Player.SnapCount == 0, "no snaps");
            Check(Converged(sc), "converged");
        });

        Run("snapshot reordering and duplicates (UDP): stale snapshots are dropped, nothing moves backward, no extra corrections", () =>
        {
            var clean = RandomWalk(new SimWorld(0.017, 7) { UpDelay = 0.03, DownDelay = 0.03, Jitter = 0.02 }, 25.0, 11);
            var world = new SimWorld(0.017, 7) { UpDelay = 0.03, DownDelay = 0.03, Jitter = 0.02, DownJitter = 0.12, DownReorder = true, DownDuplicate = 0.2, DownLoss = 0.1 };
            var sc = RandomWalk(world, 25.0, 11);
            Console.WriteLine("  " + world.Lost + " lost, " + world.Duplicated + " duplicated, " + sc.Player.StaleDropped + " stale dropped, "
                              + sc.Player.CorrectionCount + " corrections (lossless " + clean.Player.CorrectionCount + "), guessed " + sc.Player.AnchorGuessed
                              + ", gaps " + sc.Player.GapCount + ", anchorDeferred " + sc.Player.AnchorDeferred + ", max " + sc.Player.MaxCorrection);
            Check(sc.Player.StaleDropped > 5, "stale snapshots reached the player and were dropped: " + sc.Player.StaleDropped);
            // 늦게 온 스냅샷은 버려지므로 손실이 늘어난 것과 같다 (이 설정은 약 20%). 변환 틱의 스냅샷을 잃으면 대응을 후보로 추정하므로
            // 손실 없는 실행보다 보정이 몇 번 늘 수 있지만, 크기는 한 틱 이동량 정도로 묶인다 (원래 코드는 이 설정에서 5유닛 넘게 틀어졌다).
            Check(sc.Player.CorrectionCount <= clean.Player.CorrectionCount * 2, "corrections stay within twice the lossless count: " + sc.Player.CorrectionCount);
            Check(sc.Player.MaxCorrection <= 0.51f, "max correction stays within two ticks of movement: " + sc.Player.MaxCorrection);
            Check(sc.Player.SnapCount == 0, "no snaps");
            Check(Converged(sc), "converged");
        });

        Run("an old snapshot arriving after a newer one does not pull the player back", () =>
        {
            var sent = new List<uint>();
            var player = new PredictedPlayer((seq, x, z) => { sent.Add(seq); return true; });
            player.OnSnapshot(10, 0f, 0f, 0);
            player.OnSnapshot(12, 1f, 0f, 0);
            int agreements = player.AgreementCount, corrections = player.CorrectionCount, snaps = player.SnapCount;
            player.OnSnapshot(11, 50f, 50f, 0);  // 늦게 도착한 옛 스냅샷 (값이 엉뚱해도 반영하지 않는다)
            player.OnSnapshot(12, 50f, 50f, 0);  // 중복
            Check(player.StaleDropped == 2, "both dropped: " + player.StaleDropped);
            Check(player.AgreementCount == agreements && player.CorrectionCount == corrections && player.SnapCount == snaps, "nothing was compared or corrected");
            Check(player.X == 1f, "position untouched by the old snapshots: " + player.X);
        });

        Run("server restart (tick jumps back by more than 100): starts over instead of dropping everything as stale", () =>
        {
            var player = new PredictedPlayer((seq, x, z) => true);
            player.OnSnapshot(5000, 3f, 3f, 0);
            player.OnSnapshot(5001, 3f, 3f, 0);
            player.OnSnapshot(2, 7f, -2f, 0);
            Check(player.StaleDropped == 0, "not dropped as stale");
            Check(player.X == 7f && player.Z == -2f, "restarted at the new server position: " + player.X + "," + player.Z);
        });

        Run("a snapshot with an absurd tick after a gap cannot stall the client (candidate search is bounded)", () =>
        {
            var player = new PredictedPlayer((seq, x, z) => true);
            player.OnSnapshot(10, 0f, 0f, 0);
            player.Update(0.0, 1f, 0f);  // 입력 번호 1
            player.Update(0.1, 1f, 0f);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            player.OnSnapshot(4000000000u, 5f, 5f, 1);
            player.OnSnapshot(4000000001u, 5f, 5f, 1);
            Check(watch.ElapsedMilliseconds < 200, "returned quickly: " + watch.ElapsedMilliseconds + " ms");
        });

        Run("teleport (large disagreement) still snaps and converges while snapshots are being lost", () =>
        {
            var world = new SimWorld(0.02, 5) { DownLoss = 0.4 };
            var sc = new Scenario(world);
            sc.Run(3.0, Script((0, 0f, 0f), (1.0, 1f, 0f)));
            world.Teleport(0f, 8f);
            sc.Run(5.0, Script((0, 0f, 0f), (1.0, 1f, 0f), (3.2, 0f, 0f)));
            Check(sc.Player.SnapCount >= 1, "snap counted: " + sc.Player.SnapCount);
            Check(Converged(sc), "converged: display (" + sc.Player.DisplayX + ", " + sc.Player.DisplayZ + ") server (" + world.X + ", " + world.Z + ")");
        });

        Run("death and respawn while snapshots are lost: stops, follows the server, then converges after the spawn teleport", () =>
        {
            var world = new SimWorld(0.02, 8) { DownLoss = 0.4, DownReorder = true, Jitter = 0.05 };
            var sc = new Scenario(world);
            var input = Script((0, 0f, 0f), (1.0, 1f, 0f), (6.0, 0f, 0f));
            sc.Run(3.0, input);
            world.Kill();
            sc.Run(5.0, input);
            Check(sc.Player.IsDead, "client knows it is dead (despite losses)");
            float deadX = world.X;
            Check(Math.Abs(sc.Player.X - deadX) < 1e-3f, "stopped at the server's position: " + sc.Player.X + " vs " + deadX);
            world.Respawn(-6f, 4f);
            sc.Run(9.0, input);
            Check(!sc.Player.IsDead, "alive again");
            Check(Converged(sc), "converged after respawn: display (" + sc.Player.DisplayX + ", " + sc.Player.DisplayZ + ") server (" + world.X + ", " + world.Z + ")");
        });

        Run("lost snapshots and a client model that disagrees: still corrected (the anchor is found by the closest candidate or later snapshots)", () =>
        {
            Func<MoveVector, MoveVector, MoveVector> fast = (p, d) => new MoveVector(
                Math.Max(-PlayerMovement.ArenaHalfSize, Math.Min(PlayerMovement.ArenaHalfSize, p.X + d.X * 10f * PlayerMovement.TickSeconds)),
                Math.Max(-PlayerMovement.ArenaHalfSize, Math.Min(PlayerMovement.ArenaHalfSize, p.Z + d.Z * 10f * PlayerMovement.TickSeconds)));
            var world = new SimWorld(0.02, 2) { DownLoss = 0.3 };
            var sc = new Scenario(world, fast);
            sc.Run(8.0, Script((0, 0f, 0f), (1.0, 1f, 0f), (4.0, 0f, 0f)));
            Check(sc.Player.CorrectionCount >= 1, "corrected at least once: " + sc.Player.CorrectionCount);
            Check(Converged(sc), "converged after stopping: display " + sc.Player.DisplayX + " server " + world.X);
        });
    }

    private static void GoldenVectors(string path)
    {
        int rows = 0, mismatches = 0;
        foreach (string line in File.ReadLines(path))
        {
            if (line.Length == 0 || line[0] == '#') continue;
            string[] t = line.Split(' ');
            if (t.Length < 9) { mismatches++; continue; }
            var v = new float[9];
            for (int i = 0; i < 9; i++) v[i] = ParseFloat(t[i]);
            rows++;

            MoveVector dir;
            bool valid = PlayerMovement.SanitizeDirection(v[2], v[3], out dir);
            bool expectedValid = v[4] != 0f;
            bool same = valid == expectedValid;
            if (same && valid)
            {
                MoveVector next = PlayerMovement.Step(new MoveVector(v[0], v[1]), dir);
                same = Math.Abs(dir.X - v[5]) <= 1e-5f && Math.Abs(dir.Z - v[6]) <= 1e-5f
                       && Math.Abs(next.X - v[7]) <= 1e-5f && Math.Abs(next.Z - v[8]) <= 1e-5f;
            }
            if (!same)
            {
                if (mismatches < 5) Console.WriteLine("  vector mismatch: p=(" + v[0] + "," + v[1] + ") d=(" + v[2] + "," + v[3] + ")");
                mismatches++;
            }
        }
        Check(rows > 1000, "rows read: " + rows);
        Check(mismatches == 0, "mismatches: " + mismatches);
    }
}
