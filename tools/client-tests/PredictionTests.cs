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
    }

    /// <summary>
    /// 가상 서버와 네트워크. 서버는 50ms 고정 틱으로 시뮬레이션하고, 입력은 도착한 뒤 첫 틱부터 적용하며(실제 서버와 같음),
    /// 그 틱의 스냅샷에 마지막으로 처리한 입력 번호를 담는다. 양방향 지연과 지터가 있고 TCP 처럼 순서는 유지된다.
    /// </summary>
    private sealed class SimWorld
    {
        public double UpDelay = 0.04;
        public double DownDelay = 0.04;
        public double Jitter = 0.0;  // 지연에 0 ~ Jitter 초가 더해진다
        public Func<MoveVector, MoveVector, MoveVector> Step = PlayerMovement.Step;
        public float X = -5f;
        public float Z = -5f;
        public uint Tick;
        public uint LastSeq;

        private float _dirX, _dirZ;
        private double _nextTick;
        private double _lastUpDue, _lastDownDue;
        private readonly Random _rng;
        private readonly List<SimInput> _toServer = new List<SimInput>();
        private readonly List<SimSnapshot> _toClient = new List<SimSnapshot>();

        public SimWorld(double firstTickTime, int seed = 1)
        {
            _nextTick = firstTickTime;
            _rng = new Random(seed);
        }

        private double Delay(double baseDelay)
        {
            return baseDelay + (Jitter > 0 ? _rng.NextDouble() * Jitter : 0.0);
        }

        public void Send(double now, uint seq, float dirX, float dirZ)
        {
            double due = Math.Max(now + Delay(UpDelay), _lastUpDue);
            _lastUpDue = due;
            _toServer.Add(new SimInput { Due = due, Seq = seq, DirX = dirX, DirZ = dirZ });
        }

        public void Teleport(float dx, float dz)
        {
            X += dx;
            Z += dz;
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
            while (_toClient.Count > 0 && _toClient[0].Due <= now)
            {
                due.Add(_toClient[0]);
                _toClient.RemoveAt(0);
            }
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
            MoveVector p = Step(new MoveVector(X, Z), new MoveVector(_dirX, _dirZ));
            X = p.X;
            Z = p.Z;
            Tick++;
            double due = Math.Max(time + Delay(DownDelay), _lastDownDue);
            _lastDownDue = due;
            _toClient.Add(new SimSnapshot { Due = due, Tick = Tick, X = X, Z = Z, Seq = LastSeq });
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
                    Player.OnSnapshot(s.Tick, s.X, s.Z, s.Seq);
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
