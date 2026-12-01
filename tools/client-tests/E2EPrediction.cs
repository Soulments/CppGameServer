using System;
using System.Collections.Generic;
using System.Diagnostics;
using CppGameServer.Protocol;
using CppGameServer.Sync;

// 실제 서버 앞에 지연 프록시(tools/latency_proxy.py)를 두고, 클라이언트 예측이 지연을 가려 주는지 확인한다.
public static partial class Program
{
    private static void RunE2EPredict(int port)
    {
        var watch = Stopwatch.StartNew();
        Func<double> clock = () => watch.Elapsed.TotalSeconds;

        var a = new Peer(port);
        Check(PumpUntil(() => a.Connected, 5, a), "connected (through the latency proxy)");

        string suffix = (DateTime.UtcNow.Ticks % 1000000).ToString();
        a.Lobby.Login("ep" + suffix);
        Check(PumpUntil(() => a.LoginResult.HasValue, 5, a) && a.LoginResult == ResultCode.ResultOk, "logged in");
        uint room = 400 + (uint)new Random().Next(0, 150);
        a.Lobby.JoinRoom(room);
        Check(PumpUntil(() => a.Room != null, 5, a) && a.Room.Result == ResultCode.ResultOk, "joined room " + room);

        var predicted = new PredictedPlayer((seq, x, z) => a.Lobby.SendMoveInput(seq, x, z));
        var baseline = new SnapshotInterpolator();  // 예측 없이 서버 스냅샷만 보여 주는 경우와 비교한다
        ulong me = a.PlayerId;
        a.Lobby.SnapshotReceived += snap =>
        {
            var players = new List<SnapshotPlayer>();
            foreach (PlayerSnapshot p in snap.Players)
            {
                players.Add(new SnapshotPlayer(p.PlayerId, p.X, p.Z, p.LastInputSeq));
                if (p.PlayerId == me) predicted.OnSnapshot(snap.Tick, p.X, p.Z, p.LastInputSeq);
            }
            baseline.AddSnapshot(snap.Tick, players, clock());
        };

        var samples = new List<PlayerSample>();
        double start = clock();
        double pressAt = start + 2.5, releaseAt = pressAt + 2.5, end = releaseAt + 3.0;
        double pressTime = -1, predLatency = -1, baseLatency = -1;
        float prevPred = 0, prevBase = 0, refPred = 0, refBase = 0;
        float minStep = float.MaxValue, prevDisplay = float.NaN;

        while (clock() < end)
        {
            a.Client.Tick();
            double now = clock();
            float dirX = now >= pressAt && now < releaseAt ? 1f : 0f;
            predicted.Update(now, dirX, 0f);
            float baseX = 0;
            if (baseline.TrySample(now, samples))
            {
                foreach (PlayerSample s in samples) if (s.Id == me) baseX = s.X;
            }

            if (pressTime < 0 && now >= pressAt)
            {
                pressTime = now;
                refPred = prevPred;
                refBase = prevBase;
            }
            if (pressTime >= 0 && predicted.IsInitialized)
            {
                if (predLatency < 0 && Math.Abs(predicted.DisplayX - refPred) > 0.02f) predLatency = now - pressTime;
                if (baseLatency < 0 && Math.Abs(baseX - refBase) > 0.02f) baseLatency = now - pressTime;
            }
            if (now > pressAt + 0.7 && now < releaseAt - 0.2 && !float.IsNaN(prevDisplay))
            {
                minStep = Math.Min(minStep, predicted.DisplayX - prevDisplay);
            }
            prevPred = predicted.DisplayX;
            prevBase = baseX;
            prevDisplay = predicted.DisplayX;
            System.Threading.Thread.Sleep(8);
        }

        float serverX = 0;
        foreach (PlayerSnapshot p in a.Latest.Players) if (p.PlayerId == me) serverX = p.X;
        double rtt = a.Client.LastRttMs;
        Console.WriteLine("  e2e-predict: round trip " + rtt.ToString("F0") + " ms | input -> display: prediction "
                          + (predLatency * 1000).ToString("F0") + " ms, interpolation only " + (baseLatency * 1000).ToString("F0") + " ms");
        Console.WriteLine("  corrections " + predicted.CorrectionCount + " (max " + predicted.MaxCorrection.ToString("F3") + "), agreements "
                          + predicted.AgreementCount + ", snaps " + predicted.SnapCount + ", min per-frame step while moving " + minStep.ToString("F3"));

        Check(rtt > 80, "the proxy really delays traffic (round trip " + rtt.ToString("F0") + " ms)");
        Check(predLatency >= 0 && predLatency <= 0.12, "prediction reacts within 120ms: " + predLatency);
        Check(baseLatency >= predLatency + 0.10, "interpolation alone is at least 100ms slower: " + baseLatency);
        Check(predicted.SnapCount == 0, "no snaps");
        Check(predicted.MaxCorrection <= 0.6f, "corrections stay small: " + predicted.MaxCorrection);
        Check(predicted.AgreementCount > 50, "most snapshots agree with the prediction: " + predicted.AgreementCount);
        Check(minStep >= -0.02f, "display does not jump backward while moving: " + minStep);
        Check(serverX > -5f + 8f, "the server moved the player: x = " + serverX);
        Check(Math.Abs(predicted.DisplayX - serverX) < 5e-3f, "display converged on the server position: " + predicted.DisplayX + " vs " + serverX);
        Check(a.Disconnects.Count == 0, "no unexpected disconnects");
        a.Client.Dispose();
    }
}
