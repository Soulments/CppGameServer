using System;
using System.Collections.Generic;
using CppGameServer.Combat;
using CppGameServer.Protocol;
using CppGameServer.Sync;

// 클라이언트 전투 로직 단위 테스트: 스킬 요청과 쿨타임 모델, 이벤트 타임라인, 스냅샷 HP·view_tick, 사망 시 예측 정지.
public static partial class Program
{
    private sealed class SentSkill
    {
        public uint Seq, Skill, ViewTick;
        public ulong Target;
    }

    private static SkillResult Result(uint seq, SkillResultCode code, uint skill, uint readyTick = 0)
    {
        return new SkillResult { RequestSeq = seq, Result = code, SkillId = skill, ReadyTick = readyTick, Tick = 100, UsedViewTick = 98 };
    }

    private static SkillContext Ctx(ulong target, uint view, uint estimated, bool alive = true)
    {
        return new SkillContext { TargetId = target, ViewTick = view, EstimatedServerTick = estimated, CasterAlive = alive };
    }

    private static void RunSkillTests()
    {
        const uint Melee = 1, Ranged = 2, Burst = 3;

        Run("skills: requests carry a fresh seq, the target and the view tick", () =>
        {
            var sent = new List<SentSkill>();
            var c = new SkillController((seq, skill, target, view) =>
            {
                sent.Add(new SentSkill { Seq = seq, Skill = skill, Target = target, ViewTick = view });
                return true;
            });

            Check(c.GetCommand(Ranged).Execute(Ctx(7, 95, 100)), "ranged sent");
            Check(c.GetCommand(Burst).Execute(Ctx(7, 96, 100)), "burst sent");
            Check(sent.Count == 2 && sent[0].Seq == 1 && sent[1].Seq == 2, "seq 1, 2");
            Check(sent[0].Skill == Ranged && sent[0].Target == 7 && sent[0].ViewTick == 95, "target skill: id, target, view_tick");
            Check(sent[1].Skill == Burst && sent[1].Target == 0 && sent[1].ViewTick == 96,
                  "area skill: the target is never sent (the server computes the victims)");
            Check(c.GetCommand(99) == null, "unknown skill has no command");
        });

        Run("skills: a failed send consumes nothing", () =>
        {
            bool ok = false;
            var c = new SkillController((seq, skill, target, view) => ok);
            Check(!c.GetCommand(Melee).Execute(Ctx(7, 90, 100)), "send failed");
            Check(c.LastSeq == 0 && c.SentCount == 0 && c.PendingCount == 0 && c.ReadyTick(Melee) == 0,
                  "no seq, no pending request, no cooldown");
            ok = true;
            Check(c.GetCommand(Melee).Execute(Ctx(7, 90, 100)) && c.LastSeq == 1, "retry uses seq 1");
        });

        Run("skills: hints block casting without sending", () =>
        {
            int sends = 0;
            var c = new SkillController((seq, skill, target, view) => { sends++; return true; });
            ISkillCommand melee = c.GetCommand(Melee);
            ISkillCommand burst = c.GetCommand(Burst);

            Check(!melee.CanExecute(Ctx(0, 90, 100)) && !melee.Execute(Ctx(0, 90, 100)), "target skill needs a target");
            Check(burst.CanExecute(Ctx(0, 90, 100)), "area skill needs no target");
            Check(!melee.CanExecute(Ctx(7, 90, 100, alive: false)) && !burst.Execute(Ctx(0, 90, 100, alive: false)), "dead caster cannot cast");
            Check(sends == 0, "nothing was sent");
            Check(c.Check(SkillTable.All[0], Ctx(0, 0, 100)) == CastBlock.NeedsTarget
                  && c.Check(SkillTable.All[0], Ctx(7, 0, 100, alive: false)) == CastBlock.CasterDead, "block reasons");
        });

        Run("skills: cooldown starts optimistically and the server's ready_tick wins", () =>
        {
            var c = new SkillController((seq, skill, target, view) => true);
            ISkillCommand melee = c.GetCommand(Melee);  // 쿨타임 10틱
            Check(melee.Execute(Ctx(7, 98, 100)), "cast at estimated tick 100");
            Check(c.ReadyTick(Melee) == 110, "optimistic ready tick = 100 + 10");
            Check(!melee.CanExecute(Ctx(7, 98, 109)) && melee.CanExecute(Ctx(7, 98, 110)), "blocked until the ready tick, allowed at it");
            Check(c.RemainingTicks(Melee, 104) == 6 && c.RemainingTicks(Melee, 120) == 0, "remaining ticks");

            c.OnResult(Result(1, SkillResultCode.SkillOk, Melee, readyTick: 113));  // 서버가 센 값이 다르다
            Check(c.ReadyTick(Melee) == 113 && c.PendingCount == 0, "OK: ready tick comes from the server");
            Check(c.LastResult.Result == SkillResultCode.SkillOk && c.ResultCount(SkillResultCode.SkillOk) == 1, "result recorded");
        });

        Run("skills: a cooldown rejection adopts the server's ready tick", () =>
        {
            var c = new SkillController((seq, skill, target, view) => true);
            ISkillCommand ranged = c.GetCommand(Ranged);
            ranged.Execute(Ctx(7, 98, 100));                                          // 낙관적: 160
            c.OnResult(Result(1, SkillResultCode.SkillOk, Ranged, readyTick: 163));
            ranged.Execute(Ctx(7, 98, 170));                                          // 힌트가 막지 않는 시점에 다시 시도
            Check(c.ReadyTick(Ranged) == 230, "second optimistic start");
            c.OnResult(Result(2, SkillResultCode.SkillOnCooldown, Ranged, readyTick: 165));
            Check(c.ReadyTick(Ranged) == 165, "ON_COOLDOWN: the server's value replaces the optimistic one");
        });

        Run("skills: other rejections roll the optimistic cooldown back", () =>
        {
            var c = new SkillController((seq, skill, target, view) => true);
            ISkillCommand melee = c.GetCommand(Melee);
            melee.Execute(Ctx(7, 98, 100));
            Check(c.ReadyTick(Melee) == 110, "optimistic");
            c.OnResult(Result(1, SkillResultCode.SkillOutOfRange, Melee));
            Check(c.ReadyTick(Melee) == 0, "OUT_OF_RANGE: the server did not use the cooldown, so neither do we");
            Check(melee.CanExecute(Ctx(7, 98, 100)), "can try again right away");

            // 이전 성공 시전의 쿨타임 위에 낙관적으로 덮었다가 거부되면 이전 값으로 돌아간다
            melee.Execute(Ctx(7, 98, 100));
            c.OnResult(Result(2, SkillResultCode.SkillOk, Melee, readyTick: 111));
            melee.Execute(Ctx(7, 98, 120));
            c.OnResult(Result(3, SkillResultCode.SkillInvalidTarget, Melee));
            Check(c.ReadyTick(Melee) == 111, "restored to the previous server-confirmed value");
        });

        Run("skills: results are matched by request seq and unknown ones change nothing", () =>
        {
            var c = new SkillController((seq, skill, target, view) => true);
            var seen = new List<SkillResult>();
            c.ResultReceived += seen.Add;
            c.GetCommand(Melee).Execute(Ctx(7, 98, 100));
            c.GetCommand(Burst).Execute(Ctx(0, 98, 100));
            c.OnResult(Result(2, SkillResultCode.SkillOk, Burst, readyTick: 262));  // 응답 순서가 달라도 번호로 맞춘다
            Check(c.ReadyTick(Burst) == 262 && c.ReadyTick(Melee) == 110 && c.PendingCount == 1, "only the burst was resolved");
            c.OnResult(Result(99, SkillResultCode.SkillOk, Melee, readyTick: 5000));
            Check(c.UnmatchedResultCount == 1 && c.ReadyTick(Melee) == 110, "unknown seq: counted, state untouched");
            Check(seen.Count == 2, "listeners still get every result");
        });

        Run("skills: without a tick estimate no cooldown is invented; Reset clears state", () =>
        {
            var c = new SkillController((seq, skill, target, view) => true);
            c.GetCommand(Melee).Execute(Ctx(7, 0, 0));
            Check(c.ReadyTick(Melee) == 0 && c.PendingCount == 1, "estimate 0: no optimistic cooldown");
            c.OnResult(Result(1, SkillResultCode.SkillOk, Melee, readyTick: 50));
            c.Reset();
            Check(c.LastSeq == 0 && c.ReadyTick(Melee) == 0 && c.PendingCount == 0 && c.LastResult == null, "reset");
        });

        Run("timeline: events are shown when the render time reaches the tick after the cast", () =>
        {
            var t = new SkillEventTimeline(Dt);
            var shown = new List<SkillEvent>();
            t.Enqueue(new SkillEvent { Tick = 12, CasterId = 2 });
            t.Enqueue(new SkillEvent { Tick = 10, CasterId = 1 });  // 늦게 도착해도 틱 순서
            t.Enqueue(new SkillEvent { Tick = 10, CasterId = 3 });  // 같은 틱은 도착 순서

            Check(t.Drain(11 * Dt - 1e-9, shown) == 0, "just before tick 10 + 1: nothing yet");
            Check(t.Drain(11 * Dt, shown) == 2 && shown[0].CasterId == 1 && shown[1].CasterId == 3, "at tick 11: the two tick-10 events, in order");
            Check(t.Count == 1, "tick-12 event still waiting");
            shown.Clear();
            Check(t.Drain(100.0, shown) == 1 && shown[0].CasterId == 2 && t.Count == 0, "late render time drains the rest");

            for (uint i = 0; i < 100; i++) t.Enqueue(new SkillEvent { Tick = i });
            Check(t.Count == 64, "bounded queue: " + t.Count);
        });

        Run("interpolator: HP follows the render time and view_tick is the displayed tick", () =>
        {
            var interp = new SnapshotInterpolator();
            for (uint tick = 1; tick <= 40; tick++)
            {
                uint hp = tick >= 20 ? 60u : 100u;  // 틱 20 스냅샷부터 HP 60
                interp.AddSnapshot(tick, new[] { new SnapshotPlayer(1, tick * 0.1f, 0f, 0, hp) }, tick * Dt + 0.02);
            }
            var samples = new List<PlayerSample>();

            Check(interp.ViewTick == 0 && interp.EstimateServerTick(0.0) > 0, "no TrySample yet: view tick 0");
            // 렌더 시각 = now - offset(0.02) - 0.1
            interp.TrySample(0.02 + 0.1 + 18.4 * Dt, samples);  // 틱 18.4
            Check(interp.ViewTick == 18 && samples[0].Hp == 100, "tick 18.4: view tick 18, HP before the damage");
            interp.TrySample(0.02 + 0.1 + 19.9 * Dt, samples);
            Check(interp.ViewTick == 20 && samples[0].Hp == 100, "tick 19.9: view tick rounds to 20, but HP still from the frame before (same axis as position)");
            interp.TrySample(0.02 + 0.1 + 20.2 * Dt, samples);
            Check(samples[0].Hp == 60, "tick 20.2: HP 60 appears together with the interpolation passing tick 20");
            Check(interp.EstimateServerTick(0.02 + 30.3 * Dt) == 30, "estimated server tick: " + interp.EstimateServerTick(0.02 + 30.3 * Dt));

            interp.TrySample(60.0, samples);  // 스냅샷이 끊겨 외삽 중
            Check(interp.IsExtrapolating && interp.ViewTick == 40 && samples[0].Hp == 60, "extrapolating: view tick capped at the newest snapshot tick");

            interp.Clear();
            Check(interp.ViewTick == 0 && !interp.TrySample(1.0, samples), "cleared: view tick 0 again");
        });

        Run("interpolator: the server tick estimate removes the clock offset", () =>
        {
            var interp = new SnapshotInterpolator();
            // 클라이언트 시계가 서버 시계보다 0.5초(10틱) 앞서 있다: 도착 시각 = 서버 시각 + 0.5
            for (uint tick = 1; tick <= 40; tick++)
            {
                interp.AddSnapshot(tick, new[] { new SnapshotPlayer(1, 0f, 0f, 0) }, tick * Dt + 0.5);
            }
            uint estimate = interp.EstimateServerTick(0.5 + 30.3 * Dt);
            Check(estimate == 30, "estimated tick 30 (not 40): " + estimate);
        });

        Run("interpolator: new players and HP of a missing-from-previous player use the newer frame", () =>
        {
            var interp = new SnapshotInterpolator();
            interp.AddSnapshot(1, new[] { new SnapshotPlayer(1, 0f, 0f, 0, 100) }, 0.05 + 0.01);
            interp.AddSnapshot(2, new[] { new SnapshotPlayer(1, 0f, 0f, 0, 100), new SnapshotPlayer(2, 3f, 3f, 0, 40) }, 0.10 + 0.01);
            interp.AddSnapshot(3, new[] { new SnapshotPlayer(1, 0f, 0f, 0, 100), new SnapshotPlayer(2, 3f, 3f, 0, 40) }, 0.15 + 0.01);
            var samples = new List<PlayerSample>();
            interp.TrySample(0.01 + 0.1 + 1.5 * Dt, samples);  // 틱 1 과 2 사이
            PlayerSample p2 = samples.Find(s => s.Id == 2);
            Check(samples.Count == 2 && p2.Hp == 40, "player 2 first appears with its own HP");
        });

        Run("prediction: a dead player stops moving and follows the server until respawn", () =>
        {
            var sent = new List<string>();
            var p = new PredictedPlayer((seq, x, z) => { sent.Add(seq + ":" + x + "," + z); return true; });
            double now = 0;
            p.OnSnapshot(1, -5f, -5f, 0);
            p.Update(now, 1f, 0f);  // 입력 1: +x
            for (int i = 0; i < 20; i++) { now += Dt; p.Update(now, 1f, 0f); }
            Check(p.X > -5f + 0.9f, "alive: predicted movement, x = " + p.X);

            // 서버는 이 틱에 이미 죽어 있었다: 서버 위치에 맞추고 멈춘다
            p.OnSnapshot(8, -4.5f, -5f, 1, alive: false);
            Check(p.IsDead && Math.Abs(p.X - -4.5f) < 1e-6f, "dead snapshot: snapped to the server position " + p.X);
            float frozen = p.X;
            for (int i = 0; i < 62; i++) { now += Dt; p.Update(now, 1f, 0f); }  // 입력은 계속 누르고 있다 (서버 틱 8 -> 70 만큼 로컬 틱도 진행)
            Check(Math.Abs(p.X - frozen) < 1e-6f && Math.Abs(p.DisplayX - frozen) < 1e-6f, "no predicted movement while dead: x = " + p.X);
            Check(sent.Count == 1, "input is still sent only on change (the server keeps the direction for the respawn)");

            // 부활: 서버는 스폰 위치로 옮겼다. 큰 차이는 한 번에 맞춘다
            p.OnSnapshot(70, 5f, -5f, 1, alive: true);
            Check(!p.IsDead && Math.Abs(p.X - 5f) < 0.3f, "alive again, back near the spawn: x = " + p.X);
            float afterRespawn = p.X;
            for (int i = 0; i < 20; i++) { now += Dt; p.Update(now, 1f, 0f); }
            Check(p.X > afterRespawn + 0.9f, "movement resumes after the respawn: " + afterRespawn + " -> " + p.X);
        });

        Run("lobby: SkillResult and SkillEvent are routed (not treated as protocol violations)", () =>
        {
            var client = new CppGameServer.Network.GameClient();
            var lobby = new CppGameServer.Network.LobbyClient(client);
            Check(!lobby.SendSkillRequest(1, 1, 2, 3), "not connected: nothing sent");
            Check(typeof(CppGameServer.Network.LobbyClient).GetEvent("SkillResultReceived") != null
                  && typeof(CppGameServer.Network.LobbyClient).GetEvent("SkillEventReceived") != null, "events exist");
        });
    }
}
