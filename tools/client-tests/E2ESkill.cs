using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using CppGameServer.Combat;
using CppGameServer.Protocol;
using CppGameServer.Sync;

// 실제 서버 앞에 지연 프록시(tools/latency_proxy.py)를 두고 스킬 클라이언트를 확인한다.
//  1) 요청과 응답, 쿨타임 모델, 이벤트가 화면 시각에 맞춰 나오는지
//  2) 지연 보상: 클라이언트가 계산한 view_tick 을 보내면 화면에서 사거리 안이던 공격이 승인되는지 (보내지 않으면 거부)
//  3) 사망한 내 캐릭터가 예측 이동을 멈추고 부활 뒤 다시 움직이는지
public static partial class Program
{
    private sealed class CombatPeer
    {
        public readonly Peer Net;
        public readonly SnapshotInterpolator Interp = new SnapshotInterpolator();
        public readonly SkillController Skills;
        public readonly SkillEventTimeline Timeline = new SkillEventTimeline(SnapshotInterpolator.TickSeconds);
        public readonly List<SkillResult> Results = new List<SkillResult>();
        public readonly List<SkillEvent> Shown = new List<SkillEvent>();
        public readonly List<uint> HpWhenShown = new List<uint>();   // 이벤트를 보여 줄 때 화면에 있던 대상 HP (대상이 하나일 때)
        public readonly List<PlayerSample> Samples = new List<PlayerSample>();
        public PredictedPlayer Predicted;
        public int NextMoveSeq = 1;
        public float LastDirX, LastDirZ;
        private readonly Func<double> _clock;

        public CombatPeer(int port, Func<double> clock, bool udp = false)
        {
            _clock = clock;
            Net = new Peer(port, udp);
            Net.Interpolator = Interp;
            Net.Clock = clock;
            Skills = new SkillController((seq, skill, target, view) => Net.Lobby.SendSkillRequest(seq, skill, target, view));
            Net.Lobby.SkillResultReceived += r => { Results.Add(r); Skills.OnResult(r); };
            Net.Lobby.SkillEventReceived += Timeline.Enqueue;
            Net.Lobby.SnapshotReceived += snap =>
            {
                if (Predicted == null) return;
                foreach (PlayerSnapshot p in snap.Players)
                {
                    if (p.PlayerId == Net.PlayerId) Predicted.OnSnapshot(snap.Tick, p.X, p.Z, p.LastInputSeq, p.Hp > 0);
                }
            };
        }

        public ulong Id { get { return Net.PlayerId; } }

        public void Frame()
        {
            Net.Client.Tick();
            double now = _clock();
            if (Interp.TrySample(now, Samples))
            {
                var due = new List<SkillEvent>();
                Timeline.Drain(Interp.RenderTime, due);
                foreach (SkillEvent e in due)
                {
                    Shown.Add(e);
                    uint hp = 0;
                    if (e.Hits.Count == 1)
                    {
                        foreach (PlayerSample s in Samples) if (s.Id == e.Hits[0].TargetId) hp = s.Hp;
                    }
                    HpWhenShown.Add(hp);
                }
            }
        }

        public SkillContext Context(ulong target, bool compensate)
        {
            double now = _clock();
            return new SkillContext
            {
                TargetId = target,
                ViewTick = compensate ? Interp.ViewTick : 0,
                EstimatedServerTick = Interp.EstimateServerTick(now),
                CasterAlive = true,
            };
        }

        public PlayerSnapshot Latest(ulong id)
        {
            foreach (PlayerSnapshot p in Net.Latest.Players) if (p.PlayerId == id) return p;
            throw new InvalidOperationException("player " + id + " not in the latest snapshot");
        }

        /// <summary>예측 없이 방향 입력만 보낸다 (바뀔 때만).</summary>
        public void Steer(float dx, float dz)
        {
            if (Math.Abs(dx - LastDirX) < 1e-3f && Math.Abs(dz - LastDirZ) < 1e-3f) return;
            if (Net.Lobby.SendMoveInput((uint)NextMoveSeq, dx, dz))
            {
                NextMoveSeq++;
                LastDirX = dx;
                LastDirZ = dz;
            }
        }
    }

    private static CombatPeer JoinCombat(int port, uint room, string name, Func<double> clock, int expectedPlayers, bool udp = false)
    {
        var peer = new CombatPeer(port, clock, udp);
        Check(PumpUntil(() => peer.Net.Connected, 5, peer.Net), name + " connected");
        peer.Net.Lobby.Login(name + (DateTime.UtcNow.Ticks % 1000000));
        Check(PumpUntil(() => peer.Net.LoginResult.HasValue, 5, peer.Net) && peer.Net.LoginResult == ResultCode.ResultOk, name + " logged in");
        peer.Net.Lobby.JoinRoom(room);
        Check(PumpUntil(() => peer.Net.Room != null, 5, peer.Net) && peer.Net.Room.Result == ResultCode.ResultOk, name + " joined room " + room);
        return peer;
    }

    private static bool PumpCombat(Func<bool> done, double seconds, Func<double> clock, params CombatPeer[] peers)
    {
        double end = clock() + seconds;
        while (clock() < end)
        {
            foreach (CombatPeer p in peers) p.Frame();
            if (done()) return true;
            Thread.Sleep(5);
        }
        return false;
    }

    private static bool SnapshotHas(CombatPeer peer, int players)
    {
        return peer.Net.Latest != null && peer.Net.Latest.Players.Count == players;
    }

    private static void RunE2ESkill(int port)
    {
        var watch = Stopwatch.StartNew();
        Func<double> clock = () => watch.Elapsed.TotalSeconds;
        uint baseRoom = 700 + (uint)new Random().Next(0, 90);
        E2ESkillBasics(port, clock, baseRoom);
        E2ESkillLagCompensation(port, clock, baseRoom + 100);
        E2ESkillDeath(port, clock, baseRoom + 200);
    }

    // --- 1) 요청, 응답, 쿨타임, 이벤트 시점 ----------------------------------------------------------

    private static void E2ESkillBasics(int port, Func<double> clock, uint room)
    {
        CombatPeer a = JoinCombat(port, room, "sa", clock, 2);
        CombatPeer b = JoinCombat(port, room, "sb", clock, 2);
        Check(PumpCombat(() => SnapshotHas(a, 2) && SnapshotHas(b, 2) && a.Interp.ViewTick > 0, 5, clock, a, b), "both see two players");
        PumpCombat(() => false, 0.5, clock, a, b);
        double rtt = a.Net.Client.LastRttMs;
        Console.WriteLine("  e2e-skill: round trip " + rtt.ToString("F0") + " ms");
        Check(rtt > 80, "the proxy really delays traffic (round trip " + rtt.ToString("F0") + " ms)");
        Check(a.Latest(b.Id).Hp == CombatRules.MaxHp, "everyone starts with full HP");

        // 원거리: 거리 10 <= 사거리 12
        Check(a.Skills.GetCommand(2).Execute(a.Context(b.Id, compensate: true)), "ranged sent");
        Check(!a.Skills.GetCommand(2).CanExecute(a.Context(b.Id, true)), "the client hint blocks an immediate repeat (optimistic cooldown)");
        Check(PumpCombat(() => a.Results.Count == 1, 5, clock, a, b), "got a SkillResult");
        SkillResult ok = a.Results[0];
        Check(ok.Result == SkillResultCode.SkillOk && ok.RequestSeq == 1 && ok.SkillId == 2, "ranged accepted: " + ok.Result);
        Check(ok.Tick > 0 && ok.UsedViewTick > 0 && ok.UsedViewTick <= ok.Tick && ok.Tick - ok.UsedViewTick <= CombatRules.MaxRewindTicks,
              "result reports the processed tick " + ok.Tick + " and the view tick " + ok.UsedViewTick);
        Check(a.Skills.ReadyTick(2) == ok.ReadyTick, "the cooldown model adopted the server's ready tick " + ok.ReadyTick);

        Check(PumpCombat(() => a.Shown.Count == 1 && b.Shown.Count == 1, 5, clock, a, b), "the event is shown to both players");
        SkillEvent e = a.Shown[0];
        Check(e.CasterId == a.Id && e.Hits.Count == 1 && e.Hits[0].TargetId == b.Id && e.Hits[0].Damage == 25 && e.Hits[0].HpAfter == 75, "event content");
        Check(ok.ReadyTick == e.Tick + 60, "ready tick = event tick + cooldown ticks");
        Check(a.HpWhenShown[0] == 75 && b.HpWhenShown[0] == 75,
              "when the hit effect appears the target's HP on screen is already 75 (same timeline): " + a.HpWhenShown[0] + "/" + b.HpWhenShown[0]);
        Check(a.Latest(b.Id).Hp == 75 && a.Latest(a.Id).Hp == 100, "snapshots carry HP");

        // 근접: 사거리 밖. 서버가 거부하고, 클라이언트는 낙관적 쿨타임을 되돌린다
        Check(a.Skills.GetCommand(1).Execute(a.Context(b.Id, true)), "melee sent (the hint cannot know the range was exceeded on the server)");
        Check(PumpCombat(() => a.Results.Count == 2, 5, clock, a, b), "got the melee result");
        Check(a.Results[1].Result == SkillResultCode.SkillOutOfRange && a.Results[1].RequestSeq == 2, "melee rejected: out of range");
        Check(a.Skills.ReadyTick(1) == 0 && a.Skills.GetCommand(1).CanExecute(a.Context(b.Id, true)), "a rejection does not leave a cooldown behind");

        // 범위: 대상 없이 보내고, 반경 밖이라 아무도 맞지 않는다
        Check(a.Skills.GetCommand(3).Execute(a.Context(0, true)), "burst sent without a target");
        Check(PumpCombat(() => a.Results.Count == 3 && a.Shown.Count == 2, 5, clock, a, b), "burst result and event");
        Check(a.Results[2].Result == SkillResultCode.SkillOk && a.Shown[1].Hits.Count == 0, "burst succeeded and hit nobody");
        Check(a.Net.Disconnects.Count == 0 && b.Net.Disconnects.Count == 0, "no disconnects (SkillResult/SkillEvent are handled)");
        a.Net.Client.Dispose();
        b.Net.Client.Dispose();
    }

    // --- 2) 지연 보상 비교 --------------------------------------------------------------------------

    private sealed class LagOutcome
    {
        public int CompensatedHits, PlainHits, TrialsPerMode;
        public readonly List<int> Lags = new List<int>();   // 보낸 view_tick 부터 서버가 처리한 틱까지 (상한으로 자르기 전의 필요한 되감기 틱 수)
        public int Clamped;                                  // 서버 상한(4틱)에 걸린 시도 수
        public int Failures;                                 // 상황을 만들지 못한 시도 수
        public uint FirstTrialTick;                          // 첫 시도를 시작할 때 받은 마지막 스냅샷의 서버 틱 (적응형 상한이 자리 잡은 뒤인지 확인하는 데 쓴다)
    }

    /// <summary>
    /// 지연 보상 비교 시도. 대상이 시전자 곁에서 +x 로 달려 멀어지고, 시전자는 화면에서 본 거리가 사거리 직전(range - margin)이
    /// 되는 순간 근접 스킬을 쓴다. view_tick 을 보내는 시도와 보내지 않는 시도를 번갈아 하고 승인 횟수를 센다.
    /// 한 쌍의 플레이어가 맞는 횟수는 HP 때문에 최대 4번이라 trialsPerMode 는 4 이하여야 한다.
    /// </summary>
    private static LagOutcome LagTrials(int port, Func<double> clock, uint room, int trialsPerMode, float margin, bool verbose, double warmupSeconds = 0)
    {
        CombatPeer a = JoinCombat(port, room, "la", clock, 2);  // 시전자: 제자리
        CombatPeer b = JoinCombat(port, room, "lb", clock, 2);  // 대상: 달려서 멀어진다
        Check(PumpCombat(() => SnapshotHas(a, 2) && SnapshotHas(b, 2), 5, clock, a, b), "both see two players");
        PumpCombat(() => false, 0.4, clock, a, b);
        // 서버가 적응형이면 상한이 자리 잡을 때까지 기다린다 (프로브 응답은 받기 스레드가 하므로 기다리는 동안에도 계속된다)
        if (warmupSeconds > 0) PumpCombat(() => false, warmupSeconds, clock, a, b);

        float range = SkillTable.All[0].Range;  // melee 2.0
        PlayerSnapshot me = a.Latest(a.Id);
        float ax = me.X, az = me.Z;
        var outcome = new LagOutcome { TrialsPerMode = trialsPerMode, FirstTrialTick = a.Net.Latest.Tick };

        for (int trial = 0; trial < trialsPerMode * 2; trial++)
        {
            bool compensate = trial % 2 == 0;

            // 대상을 시전자 옆 1유닛 근처로 가져와 멈춘다
            bool placed = PumpCombat(() =>
            {
                PlayerSnapshot t = b.Latest(b.Id);
                float dx = ax + 1f - t.X, dz = az - t.Z;
                float d = (float)Math.Sqrt(dx * dx + dz * dz);
                if (d < 0.35f) { b.Steer(0, 0); return true; }
                b.Steer(dx / d, dz / d);
                return false;
            }, 8, clock, a, b);
            PumpCombat(() => false, 0.5, clock, a, b);  // 멈춘 상태가 화면에도 반영될 때까지

            // 대상이 +x 로 달려 멀어진다. 화면에서 보이는 거리가 사거리 직전(range - margin)이 되면 쏜다.
            b.Steer(1f, 0f);
            int before = a.Results.Count;
            uint sentView = 0;
            bool fired = placed && PumpCombat(() =>
            {
                foreach (PlayerSample smp in a.Samples)
                {
                    if (smp.Id != b.Id) continue;
                    float dx = smp.X - ax, dz = smp.Z - az;
                    if (Math.Sqrt(dx * dx + dz * dz) >= range - margin)
                    {
                        SkillContext ctx = a.Context(b.Id, compensate);
                        sentView = ctx.ViewTick;
                        return a.Skills.GetCommand(1).Execute(ctx);
                    }
                }
                return false;
            }, 4, clock, a, b);
            if (!fired || !PumpCombat(() => a.Results.Count > before, 5, clock, a, b))
            {
                outcome.Failures++;
                if (verbose) Console.WriteLine("    trial " + trial + ": could not set up (placed " + placed + ", fired " + fired + ")");
                continue;
            }

            SkillResult r = a.Results[a.Results.Count - 1];
            bool hit = r.Result == SkillResultCode.SkillOk;
            if (compensate)
            {
                if (hit) outcome.CompensatedHits++;
                int lag = (int)r.Tick - (int)sentView;
                outcome.Lags.Add(lag);
                if (lag >= (int)CombatRules.MaxRewindTicks) outcome.Clamped++;
            }
            else if (hit)
            {
                outcome.PlainHits++;
            }
            if (verbose)
            {
                Console.WriteLine("    trial " + trial + (compensate ? " view_tick sent " : " no view_tick   ") + " -> " + r.Result
                                  + " (processed tick " + r.Tick + ", used " + r.UsedViewTick + ")");
            }

            b.Steer(-1f, 0f);  // 돌아온다 (다음 시도는 위에서 다시 맞춘다)
            PumpCombat(() => false, 0.7, clock, a, b);
        }

        Check(a.Net.Disconnects.Count == 0 && b.Net.Disconnects.Count == 0, "no disconnects");
        a.Net.Client.Dispose();
        b.Net.Client.Dispose();
        return outcome;
    }

    private static void E2ESkillLagCompensation(int port, Func<double> clock, uint room)
    {
        const int TrialsPerMode = 4;
        LagOutcome o = LagTrials(port, clock, room, TrialsPerMode, 0.4f, verbose: true);
        Console.WriteLine("  lag compensation: accepted " + o.CompensatedHits + "/" + TrialsPerMode + " with view_tick, "
                          + o.PlainHits + "/" + TrialsPerMode + " without; ticks between the viewed tick and the processing tick: "
                          + string.Join(",", o.Lags) + " (" + o.Clamped + " reached the " + CombatRules.MaxRewindTicks + "-tick cap)");
        Check(o.Failures == 0, "every trial could be set up");
        Check(o.PlainHits <= 1, "without view_tick the cast at the edge of the screen range is mostly rejected: " + o.PlainHits + "/" + TrialsPerMode);
        Check(o.CompensatedHits >= TrialsPerMode - 1, "with view_tick it is mostly accepted: " + o.CompensatedHits + "/" + TrialsPerMode);
        Check(o.CompensatedHits >= o.PlainHits + 2, "compensation clearly helps: " + o.CompensatedHits + " vs " + o.PlainHits);
    }

    // --- 3) 사망한 내 캐릭터의 예측 ---------------------------------------------------------------------

    private static void E2ESkillDeath(int port, Func<double> clock, uint room)
    {
        CombatPeer a = JoinCombat(port, room, "da", clock, 2);  // 공격자
        CombatPeer b = JoinCombat(port, room, "db", clock, 2);  // 죽는 쪽 (예측을 쓴다)
        b.Predicted = new PredictedPlayer((seq, x, z) => b.Net.Lobby.SendMoveInput(seq, x, z));
        Check(PumpCombat(() => SnapshotHas(a, 2) && SnapshotHas(b, 2) && b.Predicted.IsInitialized, 5, clock, a, b), "ready");
        PumpCombat(() => false, 0.4, clock, a, b);

        PlayerSnapshot target = a.Latest(a.Id);
        float tx = target.X + 1f, tz = target.Z;
        Action<float, float> driveB = (dx, dz) => { b.Predicted.Update(clock(), dx, dz); };

        // B 가 A 옆(사거리 2 이내)으로 간다
        Check(PumpCombat(() =>
        {
            float dx = tx - b.Predicted.X, dz = tz - b.Predicted.Z;
            float d = (float)Math.Sqrt(dx * dx + dz * dz);
            if (d < 0.35f) { driveB(0, 0); return true; }
            driveB(dx / d, dz / d);
            return false;
        }, 10, clock, a, b), "target moved next to the attacker");
        PumpCombat(() => { driveB(0, 0); return false; }, 0.5, clock, a, b);
        PlayerSnapshot serverB = a.Latest(b.Id);
        Check(Math.Abs(serverB.X - tx) < 0.8f, "target is within melee range");

        // A 가 근접(20 피해)을 쿨타임마다 반복해서 B 를 쓰러뜨린다 (HP 100 → 5번)
        int casts = 0;
        double nextCast = 0;
        bool dead = PumpCombat(() =>
        {
            driveB(0, 0);
            if (clock() >= nextCast && casts < 12)
            {
                if (a.Skills.GetCommand(1).Execute(a.Context(b.Id, true))) { casts++; nextCast = clock() + 0.65; }
            }
            return b.Predicted.IsDead;
        }, 15, clock, a, b);
        Check(dead, "the predicted player noticed the death (after " + casts + " casts)");
        Check(PumpCombat(() => a.Latest(b.Id).Hp == 0, 2, clock, a, b), "the attacker's snapshot shows HP 0 as well");
        Check(b.Predicted.IsDead && Math.Abs(b.Predicted.X - a.Latest(b.Id).X) < 0.5f, "frozen at the server position");

        // 입력을 계속 누른 채로 1초: 서버도 클라이언트 예측도 움직이지 않는다
        float deadX = a.Latest(b.Id).X;
        float minX = float.MaxValue, maxX = float.MinValue;
        double until = clock() + 1.0;
        PumpCombat(() =>
        {
            driveB(1f, 0f);
            minX = Math.Min(minX, b.Predicted.DisplayX);
            maxX = Math.Max(maxX, b.Predicted.DisplayX);
            return clock() >= until;
        }, 3, clock, a, b);
        Check(maxX - minX < 0.05f, "no predicted movement while dead (display moved " + (maxX - minX).ToString("F3") + ")");
        Check(Math.Abs(a.Latest(b.Id).X - deadX) < 1e-4f, "the server did not move the dead player either");

        // 부활(사망 후 60틱 = 3초)을 기다린다: 스폰 위치로 돌아오고, 누르고 있던 방향으로 다시 움직인다
        bool respawned = PumpCombat(() => { driveB(1f, 0f); return !b.Predicted.IsDead && a.Latest(b.Id).Hp == CombatRules.MaxHp; }, 8, clock, a, b);
        Check(respawned, "respawned with full HP");
        float respawnX = b.Predicted.X;
        PumpCombat(() => { driveB(1f, 0f); return false; }, 1.0, clock, a, b);
        Check(b.Predicted.X > respawnX + 2.0f, "movement resumes after the respawn: " + respawnX + " -> " + b.Predicted.X);
        Check(Math.Abs(b.Predicted.X - a.Latest(b.Id).X) < 1.5f, "display follows the server again: " + b.Predicted.X + " vs " + a.Latest(b.Id).X);
        Check(a.Net.Disconnects.Count == 0 && b.Net.Disconnects.Count == 0, "no disconnects");
        a.Net.Client.Dispose();
        b.Net.Client.Dispose();
    }
}
