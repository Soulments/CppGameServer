using System;
using System.Collections.Generic;
using System.Diagnostics;
using CppGameServer.Combat;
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
    private static void RunMeasure(int port, float margin, bool lagOnly)
    {
        var watch = Stopwatch.StartNew();
        Func<double> clock = () => watch.Elapsed.TotalSeconds;
        uint room = 900 + (uint)new Random().Next(0, 90);

        if (!lagOnly) MeasureConnection(port, clock, room);
        MeasureLagCompensation(port, clock, room + 5, margin);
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

        // 2) 예측 보정: 0.4초마다 방향을 바꾸며 8초 이동
        var rng = new Random(11);
        int corrections0 = a.Predicted.CorrectionCount, agreements0 = a.Predicted.AgreementCount, snaps0 = a.Predicted.SnapCount;
        float maxCorrection0 = a.Predicted.MaxCorrection;
        double nextTurn = 0;
        float dx = 0, dz = 0;
        float prevDx = float.NaN, prevDz = float.NaN, maxJump = 0f;
        double end = clock() + 8.0;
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

        // 3) 스냅샷 도착 간격과 외삽 (가만히 서서 8초)
        var gaps = new List<double>();   // 스냅샷이 도착한 시점(배치) 사이의 실제 시간. 정체 뒤 한꺼번에 오면 긴 간격이 한 번 보인다
        int maxBurst = 0;               // 한 번에 도착한 스냅샷 수의 최대 (정체 뒤 몰려 오는 정도)
        int frames = 0, extrapolating = 0;
        int lastCount = a.Net.SnapshotCount;
        double lastArrival = clock();
        end = clock() + 8.0;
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
        Check(a.Net.Disconnects.Count == 0, "no disconnects");
        a.Net.Client.Dispose();
    }

    private static float BaselineX(CombatPeer peer)
    {
        foreach (PlayerSample s in peer.Samples) if (s.Id == peer.Id) return s.X;
        return 0f;
    }

    // 지연 보상: 화면 사거리 끝에서의 승인 횟수와, 서버가 되감아야 했던 틱 수
    private static void MeasureLagCompensation(int port, Func<double> clock, uint room, float margin)
    {
        var o1 = LagTrials(port, clock, room, 4, margin, verbose: false);
        var o2 = LagTrials(port, clock, room + 1, 4, margin, verbose: false);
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
