using System;
using System.Collections.Generic;
using System.Diagnostics;
using CppGameServer.Combat;
using CppGameServer.Network;
using CppGameServer.Protocol;
using CppGameServer.Sync;

// 네트워크 조건(tools/latency_proxy.py 의 지연·지터·손실)에서 클라이언트가 어떻게 동작하는지 측정한다 (tools/measure.py 가 조건별로 부른다).
// 판정(PASS/FAIL)이 아니라 숫자를 "MEASURE 이름=값" 줄로 출력하는 도구다.
public static partial class Program
{
    private static double Median(List<double> values)
    {
        if (values.Count == 0) return double.NaN;
        var sorted = new List<double>(values);
        sorted.Sort();
        return sorted[sorted.Count / 2];
    }

    private static double Percentile(List<double> values, double p)
    {
        if (values.Count == 0) return double.NaN;
        var sorted = new List<double>(values);
        sorted.Sort();
        int index = (int)Math.Ceiling(p / 100.0 * sorted.Count) - 1;
        return sorted[Math.Max(0, Math.Min(sorted.Count - 1, index))];
    }

    private static void Emit(string name, double value, string format = "F1")
    {
        Console.WriteLine("MEASURE " + name + "=" + (double.IsNaN(value) ? "nan" : value.ToString(format, System.Globalization.CultureInfo.InvariantCulture)));
    }

    /// <param name="margin">지연 보상 시도에서 화면상 사거리 끝 몇 유닛 안쪽에서 쏠지 (작을수록 상한 부족이 드러난다)</param>
    /// <param name="lagOnly">연결 품질 측정을 건너뛰고 지연 보상만 측정한다</param>
    /// <param name="warmupSeconds">방에 입장한 뒤 첫 시도 전에 기다릴 시간 (서버가 적응형일 때 상한이 자리 잡게 한다)</param>
    private static void RunMeasure(int port, float margin, bool lagOnly, double warmupSeconds)
    {
        var watch = Stopwatch.StartNew();
        Func<double> clock = () => watch.Elapsed.TotalSeconds;
        uint room = 900 + (uint)new Random().Next(0, 90);

        if (!lagOnly) MeasureConnection(port, clock, room);
        MeasureLagCompensation(port, clock, room + 5, margin, warmupSeconds);
    }

    // 왕복 지연, 입력 반응, 예측 보정, 스냅샷 간격과 외삽
    private static void MeasureConnection(int port, Func<double> clock, uint room)
    {
        CombatPeer a = JoinCombat(port, room, "ma", clock, 1);
        a.Predicted = new PredictedPlayer((seq, x, z) => a.Net.Lobby.SendMoveInput(seq, x, z));
        Check(PumpCombat(() => a.Predicted.IsInitialized && a.Interp.ViewTick > 0, 5, clock, a), "ready");
        PumpCombat(() => false, 1.0, clock, a);
        Emit("rtt_ms", a.Net.Client.LastRttMs, "F0");

        // 1) 입력 -> 화면 반응 시간: 예측 vs 서버 스냅샷만 (3회 중앙값)
        var predicted = new List<double>();
        var interpolated = new List<double>();
        for (int rep = 0; rep < 3; rep++)
        {
            float dir = rep % 2 == 0 ? 1f : -1f;  // 아레나 밖으로 나가지 않게 왔다 갔다 한다
            PumpCombat(() => false, 0.3, clock, a);
            float refPred = a.Predicted.DisplayX, refBase = BaselineX(a);
            double press = clock();
            double predLatency = -1, baseLatency = -1;
            PumpCombat(() =>
            {
                a.Predicted.Update(clock(), dir, 0f);
                double since = clock() - press;
                if (predLatency < 0 && Math.Abs(a.Predicted.DisplayX - refPred) > 0.02f) predLatency = since;
                if (baseLatency < 0 && Math.Abs(BaselineX(a) - refBase) > 0.02f) baseLatency = since;
                return predLatency >= 0 && baseLatency >= 0 && since > 0.3;
            }, 3, clock, a);
            PumpCombat(() => { a.Predicted.Update(clock(), dir, 0f); return false; }, 0.8, clock, a);  // 잠깐 유지
            PumpCombat(() => { a.Predicted.Update(clock(), 0f, 0f); return false; }, 1.0, clock, a);   // 멈춘다
            if (predLatency >= 0) predicted.Add(predLatency * 1000);
            if (baseLatency >= 0) interpolated.Add(baseLatency * 1000);
        }
        Emit("input_to_display_prediction_ms", Median(predicted), "F0");
        Emit("input_to_display_interpolation_only_ms", Median(interpolated), "F0");

        MeasurePredictionRun(a, clock, 8.0);

        MeasureSnapshotRun(a, clock, 8.0);
        Check(a.Net.Disconnects.Count == 0, "no disconnects");
        a.Net.Client.Dispose();
    }

    // 예측 보정: 0.4초마다 방향을 바꾸며 seconds 초 이동하고 보정 횟수 등을 출력한다
    private static void MeasurePredictionRun(CombatPeer a, Func<double> clock, double seconds)
    {
        var rng = new Random(11);
        int corrections0 = a.Predicted.CorrectionCount, agreements0 = a.Predicted.AgreementCount, snaps0 = a.Predicted.SnapCount;
        float maxCorrection0 = a.Predicted.MaxCorrection;
        double nextTurn = 0;
        float dx = 0, dz = 0;
        float prevDx = float.NaN, prevDz = float.NaN, maxJump = 0f;
        double end = clock() + seconds;
        while (clock() < end)
        {
            a.Frame();
            double now = clock();
            if (now >= nextTurn)
            {
                nextTurn = now + 0.4;
                double angle = rng.NextDouble() * Math.PI * 2;
                bool stop = rng.Next(5) == 0;
                dx = stop ? 0f : (float)Math.Cos(angle);
                dz = stop ? 0f : (float)Math.Sin(angle);
                // 아레나 가장자리에서는 중앙을 향한다 (경계에서 서버와 예측이 같은 결과를 내는지는 단위 테스트가 확인한다)
                if (Math.Abs(a.Predicted.X) > 15f) dx = -Math.Sign(a.Predicted.X);
                if (Math.Abs(a.Predicted.Z) > 15f) dz = -Math.Sign(a.Predicted.Z);
            }
            a.Predicted.Update(now, dx, dz);
            if (!float.IsNaN(prevDx))
            {
                float jx = a.Predicted.DisplayX - prevDx, jz = a.Predicted.DisplayZ - prevDz;
                maxJump = Math.Max(maxJump, (float)Math.Sqrt(jx * jx + jz * jz));
            }
            prevDx = a.Predicted.DisplayX;
            prevDz = a.Predicted.DisplayZ;
            System.Threading.Thread.Sleep(8);
        }
        Emit("prediction_max_frame_jump", maxJump, "F2");
        int corrections = a.Predicted.CorrectionCount - corrections0;
        int agreements = a.Predicted.AgreementCount - agreements0;
        Emit("prediction_corrections", corrections, "F0");
        Emit("prediction_agreements", agreements, "F0");
        Emit("prediction_snaps", a.Predicted.SnapCount - snaps0, "F0");
        Emit("prediction_max_correction", a.Predicted.MaxCorrection > maxCorrection0 ? a.Predicted.MaxCorrection : 0, "F2");
        a.Predicted.Update(clock(), 0f, 0f);
    }

    // 스냅샷 도착 간격과 외삽 (가만히 서서 seconds 초)
    private static void MeasureSnapshotRun(CombatPeer a, Func<double> clock, double seconds)
    {
        var gaps = new List<double>();   // 스냅샷이 도착한 시점(배치) 사이의 실제 시간. 정체 뒤 한꺼번에 오면 긴 간격이 한 번 보인다
        int maxBurst = 0;               // 한 번에 도착한 스냅샷 수의 최대 (정체 뒤 몰려 오는 정도)
        int frames = 0, extrapolating = 0;
        int lastCount = a.Net.SnapshotCount;
        int firstCount = lastCount;
        uint firstTick = a.Net.Latest != null ? a.Net.Latest.Tick : 0;
        double lastArrival = clock();
        double end = clock() + seconds;
        while (clock() < end)
        {
            a.Frame();
            double now = clock();
            if (a.Net.SnapshotCount != lastCount)
            {
                gaps.Add((now - lastArrival) * 1000.0);
                maxBurst = Math.Max(maxBurst, a.Net.SnapshotCount - lastCount);
                lastCount = a.Net.SnapshotCount;
                lastArrival = now;
            }
            frames++;
            if (a.Interp.IsExtrapolating) extrapolating++;
            System.Threading.Thread.Sleep(8);
        }
        Emit("snapshot_gap_p50_ms", Percentile(gaps, 50), "F0");
        Emit("snapshot_gap_p99_ms", Percentile(gaps, 99), "F0");
        Emit("snapshot_gap_max_ms", Percentile(gaps, 100), "F0");
        Emit("snapshot_burst_max", maxBurst, "F0");
        Emit("extrapolating_frames_percent", frames == 0 ? 0 : 100.0 * extrapolating / frames, "F1");
        // 서버는 틱마다 스냅샷 하나를 보낸다. 받은 개수 / 그 사이에 지나간 틱 수 = 실제로 받은 비율 (TCP 는 100% 에 가깝고 UDP 는 손실만큼 줄어든다)
        uint lastTick = a.Net.Latest != null ? a.Net.Latest.Tick : firstTick;
        double expected = (double)lastTick - firstTick;
        Emit("snapshot_received_percent", expected <= 0 ? double.NaN : 100.0 * (a.Net.SnapshotCount - firstCount) / expected, "F1");
    }

    /// <summary>스냅샷을 TCP 로 받을 때와 UDP 로 받을 때를 같은 조건(프록시 포트)에서 재서 비교하는 숫자를 출력한다 (tools/measure_transport.py).</summary>
    private static void RunMeasureTransport(int port, bool udp, double snapshotSeconds)
    {
        var watch = Stopwatch.StartNew();
        Func<double> clock = () => watch.Elapsed.TotalSeconds;
        uint room = 800 + (uint)new Random().Next(0, 90);
        CombatPeer a = JoinCombat(port, room, "mt", clock, 1, udp);
        a.Predicted = new PredictedPlayer((seq, x, z) => a.Net.Lobby.SendMoveInput(seq, x, z));
        Check(PumpCombat(() => a.Predicted.IsInitialized && a.Interp.ViewTick > 0, 5, clock, a), "ready");
        if (udp)
        {
            // 연결이 끝난 뒤부터 잰다 (그 전의 TCP 스냅샷이 UDP 숫자에 섞이지 않게). 연결이 안 되면 TCP 로 남은 채 재고 그렇게 표시한다
            PumpCombat(() => a.Net.Lobby.UdpState == UdpTransportState.Active, 6, clock, a);
            Emit("udp_active", a.Net.Lobby.UdpState == UdpTransportState.Active ? 1 : 0, "F0");
            if (a.Net.Lobby.UdpTransport != null) Emit("udp_handshake_ms", a.Net.Lobby.UdpTransport.HandshakeSeconds * 1000.0, "F0");
        }
        PumpCombat(() => false, 1.0, clock, a);
        Emit("rtt_ms", a.Net.Client.LastRttMs, "F0");
        int fromTcp0 = a.Net.Lobby.SnapshotsFromTcp, fromUdp0 = a.Net.Lobby.SnapshotsFromUdp;
        int stale0 = a.Net.Lobby.StaleSnapshotsDropped;
        int predStale0 = a.Predicted.StaleDropped, gaps0 = a.Predicted.GapCount, deferred0 = a.Predicted.AnchorDeferred, guessed0 = a.Predicted.AnchorGuessed;

        MeasurePredictionRun(a, clock, 12.0);
        Emit("prediction_gaps", a.Predicted.GapCount - gaps0, "F0");
        Emit("prediction_anchor_guessed", a.Predicted.AnchorGuessed - guessed0, "F0");
        Emit("prediction_anchor_deferred", a.Predicted.AnchorDeferred - deferred0, "F0");
        Emit("prediction_stale_dropped", a.Predicted.StaleDropped - predStale0, "F0");
        MeasureSnapshotRun(a, clock, snapshotSeconds);

        Emit("snapshots_from_tcp", a.Net.Lobby.SnapshotsFromTcp - fromTcp0, "F0");
        Emit("snapshots_from_udp", a.Net.Lobby.SnapshotsFromUdp - fromUdp0, "F0");
        Emit("stale_snapshots_dropped", a.Net.Lobby.StaleSnapshotsDropped - stale0, "F0");
        if (udp) Emit("udp_active_at_end", a.Net.Lobby.UdpState == UdpTransportState.Active ? 1 : 0, "F0");
        Check(a.Net.Disconnects.Count == 0, "no disconnects");
        a.Net.Client.Dispose();
    }

    private static float BaselineX(CombatPeer peer)
    {
        foreach (PlayerSample s in peer.Samples) if (s.Id == peer.Id) return s.X;
        return 0f;
    }

    // 지연 보상: 화면 사거리 끝에서의 승인 횟수와, 서버가 되감아야 했던 틱 수
    private static void MeasureLagCompensation(int port, Func<double> clock, uint room, float margin, double warmupSeconds)
    {
        var o1 = LagTrials(port, clock, room, 4, margin, verbose: false, warmupSeconds: warmupSeconds);
        var o2 = LagTrials(port, clock, room + 1, 4, margin, verbose: false, warmupSeconds: warmupSeconds);
        Emit("lag_first_trial_tick_1", o1.FirstTrialTick, "F0");
        Emit("lag_first_trial_tick_2", o2.FirstTrialTick, "F0");
        int trials = o1.TrialsPerMode + o2.TrialsPerMode;
        var lags = new List<double>();
        foreach (int l in o1.Lags) lags.Add(l);
        foreach (int l in o2.Lags) lags.Add(l);
        Emit("lag_trials_per_mode", trials, "F0");
        Emit("lag_hits_with_view_tick", o1.CompensatedHits + o2.CompensatedHits, "F0");
        Emit("lag_hits_without_view_tick", o1.PlainHits + o2.PlainHits, "F0");
        Emit("lag_setup_failures", o1.Failures + o2.Failures, "F0");
        Emit("lag_needed_rewind_ticks_median", Median(lags), "F1");
        Emit("lag_needed_rewind_ticks_max", Percentile(lags, 100), "F0");
        Emit("lag_trials_reaching_the_4_tick_cap", o1.Clamped + o2.Clamped, "F0");
    }
}
