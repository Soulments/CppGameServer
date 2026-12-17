// RTT 추정(RttEstimator)과 프로브 응답 검증(RttProbeTracker)의 단위 테스트.
//   rtt_test            검사만 한다 (ctest)
//   rtt_test --table    추정 방식(최솟값, 평균, 중앙값, 최신값) 비교표를 마크다운으로 출력한다 (docs/decisions.md 11장)
#include <algorithm>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <vector>

#include "game/RttEstimator.h"
#include "game/RttProbeTracker.h"

namespace {

int g_failures = 0;

#define CHECK(condition)                                                              \
    do {                                                                              \
        if (!(condition)) {                                                           \
            std::fprintf(stderr, "FAIL %s:%d  %s\n", __FILE__, __LINE__, #condition); \
            ++g_failures;                                                             \
        }                                                                             \
    } while (0)

using game::RttEstimator;
using game::RttProbeTracker;

constexpr std::int64_t kMs = 1000;  // 마이크로초

// ---------------------------------------------------------------------------------------------
// RttEstimator
// ---------------------------------------------------------------------------------------------

void TestEstimatorReadiness() {
    RttEstimator e;
    CHECK(!e.Ready() && e.WindowCount() == 0 && e.EstimateUs() == 0);

    e.AddSample(100 * kMs);
    e.AddSample(120 * kMs);
    CHECK(!e.Ready());  // 표본이 kMinSamples(3) 개가 되기 전에는 쓰지 않는다
    CHECK(RttEstimator::kMinSamples == 3);
    e.AddSample(110 * kMs);
    CHECK(e.Ready() && e.WindowCount() == 3);
    CHECK(e.EstimateUs() == 100 * kMs);  // 최솟값

    e.Clear();
    CHECK(!e.Ready() && e.WindowCount() == 0 && e.TotalAccepted() == 0 && e.EstimateUs() == 0);
}

void TestEstimatorRejectsNegative() {
    RttEstimator e;
    CHECK(!e.AddSample(-1));
    CHECK(e.WindowCount() == 0 && e.TotalAccepted() == 0);
    CHECK(e.AddSample(0));  // 0 은 유효한 표본이다
    CHECK(e.WindowCount() == 1 && e.TotalAccepted() == 1 && e.EstimateUs() == 0);
}

// 창 밖으로 밀려난 표본은 더 이상 최솟값이 아니다 (실제 RTT 가 올라가면 추정치가 따라온다).
void TestEstimatorWindowSlides() {
    RttEstimator e;
    e.AddSample(50 * kMs);
    for (std::size_t i = 0; i < RttEstimator::kWindow - 1; ++i) e.AddSample(100 * kMs);
    CHECK(e.WindowCount() == RttEstimator::kWindow);
    CHECK(e.EstimateUs() == 50 * kMs);  // 50 이 창 안에 마지막으로 남아 있다
    e.AddSample(100 * kMs);             // 이제 50 이 밀려난다
    CHECK(e.WindowCount() == RttEstimator::kWindow);
    CHECK(e.EstimateUs() == 100 * kMs);
    CHECK(e.TotalAccepted() == RttEstimator::kWindow + 1);
}

// 클라이언트가 응답을 가끔만 늦추면 추정치는 오르지 않는다. 올리려면 창 안의 표본 전부를 늦춰야 한다.
void TestEstimatorIgnoresSporadicDelay() {
    RttEstimator e;
    for (int i = 0; i < 100; ++i) {
        // 3번에 2번은 900ms 늦춘다. 창(8개) 안에는 늦추지 않은 표본이 항상 있다.
        e.AddSample(i % 3 == 0 ? 100 * kMs : 1000 * kMs);
        if (e.Ready()) CHECK(e.EstimateUs() == 100 * kMs);
    }
    CHECK(e.EstimateUs() == 100 * kMs);

    // 표본 하나를 늦추는 것은 아무 영향이 없다
    RttEstimator single;
    for (int i = 0; i < 20; ++i) single.AddSample((i == 10 ? 2000 : 100) * kMs);
    CHECK(single.EstimateUs() == 100 * kMs);
}

// 한계: 모든 응답을 늦추면 추정치가 그만큼 오른다. 이 경우를 막는 것은 추정치가 아니라 전체 상한과 상승 속도 제한이다.
void TestEstimatorFollowsPersistentDelay() {
    RttEstimator e;
    for (int i = 0; i < 20; ++i) e.AddSample(100 * kMs);
    for (std::size_t i = 0; i < RttEstimator::kWindow - 1; ++i) {
        e.AddSample(400 * kMs);
        CHECK(e.EstimateUs() == 100 * kMs);  // 옛 표본이 창에 남아 있는 동안은 오르지 않는다
    }
    e.AddSample(400 * kMs);
    CHECK(e.EstimateUs() == 400 * kMs);  // kWindow 번 연속으로 늦추면 오른다
}

// ---------------------------------------------------------------------------------------------
// RttProbeTracker
// ---------------------------------------------------------------------------------------------

void TestTrackerAcceptsAGoodReply() {
    RttProbeTracker t;
    const auto p1 = t.Issue(1000 * kMs);
    const auto p2 = t.Issue(2000 * kMs);
    CHECK(p1.id == 1 && p2.id == 2);
    CHECK(p1.sentUs == 1000 * kMs && p2.sentUs == 2000 * kMs);
    CHECK(t.last_id() == 2);

    std::int64_t rtt = -1;
    CHECK(t.OnReply(p2.id, p2.sentUs, 2000 * kMs + 85 * kMs, &rtt) == RttProbeTracker::Reply::Accepted);
    CHECK(rtt == 85 * kMs);  // 서버가 기록한 보낸 시각과 서버의 지금 시각으로 계산한다
    CHECK(t.OnReply(p1.id, p1.sentUs, 2000 * kMs + 90 * kMs, &rtt) == RttProbeTracker::Reply::Accepted);  // 순서가 바뀌어도 된다
    CHECK(rtt == 1090 * kMs);
    CHECK(t.stats().sent == 2 && t.stats().accepted == 2);
}

void TestTrackerTimeoutBoundary() {
    RttProbeTracker t;
    const auto a = t.Issue(0);
    std::int64_t rtt = -1;
    CHECK(t.OnReply(a.id, a.sentUs, RttProbeTracker::kTimeoutUs, &rtt) == RttProbeTracker::Reply::Accepted);  // 기한 정각은 받는다
    CHECK(rtt == RttProbeTracker::kTimeoutUs);

    const auto b = t.Issue(10'000'000);
    rtt = -1;
    CHECK(t.OnReply(b.id, b.sentUs, 10'000'000 + RttProbeTracker::kTimeoutUs + 1, &rtt) == RttProbeTracker::Reply::Late);
    CHECK(rtt == -1);  // 늦은 응답은 표본을 돌려주지 않는다
    // 늦은 응답으로도 id 는 소비된다
    CHECK(t.OnReply(b.id, b.sentUs, 10'000'000 + RttProbeTracker::kTimeoutUs + 2, &rtt) == RttProbeTracker::Reply::Duplicate);
    CHECK(t.stats().accepted == 1 && t.stats().late == 1 && t.stats().duplicate == 1);
}

// 같은 응답을 다시 보내거나(중복), 이미 응답한 id 를 다시 쓰면(프로브 id 재사용) 표본이 되지 않는다.
void TestTrackerRejectsDuplicatesAndIdReuse() {
    RttProbeTracker t;
    const auto p = t.Issue(5 * kMs);
    std::int64_t rtt = 0;
    CHECK(t.OnReply(p.id, p.sentUs, 105 * kMs, &rtt) == RttProbeTracker::Reply::Accepted);
    for (int i = 0; i < 5; ++i) {
        CHECK(t.OnReply(p.id, p.sentUs, 106 * kMs + i, &rtt) == RttProbeTracker::Reply::Duplicate);
    }
    // 더 늦게 같은 id 로 보내서 RTT 를 부풀리려 해도 소용없다
    CHECK(t.OnReply(p.id, p.sentUs, 1500 * kMs, &rtt) == RttProbeTracker::Reply::Duplicate);
    CHECK(t.stats().accepted == 1 && t.stats().duplicate == 6);
}

void TestTrackerRejectsUnknownIds() {
    RttProbeTracker t;
    std::int64_t rtt = 0;
    CHECK(t.OnReply(1, 0, 100, &rtt) == RttProbeTracker::Reply::UnknownId);  // 아직 아무것도 보내지 않았다
    const auto p = t.Issue(100 * kMs);
    CHECK(t.OnReply(0, p.sentUs, 200 * kMs, &rtt) == RttProbeTracker::Reply::UnknownId);                   // id 0
    CHECK(t.OnReply(p.id + 1, p.sentUs, 200 * kMs, &rtt) == RttProbeTracker::Reply::UnknownId);            // 아직 보내지 않은 미래 id
    CHECK(t.OnReply(0xFFFFFFFFu, p.sentUs, 200 * kMs, &rtt) == RttProbeTracker::Reply::UnknownId);
    // 미래 id 를 미리 보내 둔 응답이 이후 그 id 의 프로브에 우연히 통하지 않는다: 시각까지 맞아야 한다
    const auto next = t.Issue(1000 * kMs);
    CHECK(next.id == p.id + 1);
    CHECK(t.OnReply(next.id, 1000 * kMs - 1, 1001 * kMs, &rtt) == RttProbeTracker::Reply::TimeMismatch);
    CHECK(t.OnReply(next.id, 0, 1001 * kMs, &rtt) == RttProbeTracker::Reply::TimeMismatch);

    // 덮어써진 옛 id: 칸이 순환해서 새 프로브가 그 칸을 쓰고 있다
    RttProbeTracker wrap;
    const auto first = wrap.Issue(0);
    for (std::size_t i = 0; i < RttProbeTracker::kSlots; ++i) wrap.Issue(static_cast<std::int64_t>(i + 1) * 100 * kMs);
    CHECK(wrap.OnReply(first.id, first.sentUs, 50 * kMs, &rtt) == RttProbeTracker::Reply::UnknownId);
}

// 시각이 기록과 다른 응답은 받지 않고, 진짜 응답이 뒤따르면 그것은 받는다 (위조가 진짜 응답을 막지 못한다).
void TestTrackerTimeMismatchDoesNotConsume() {
    RttProbeTracker t;
    const auto p = t.Issue(1000 * kMs);
    std::int64_t rtt = 0;
    CHECK(t.OnReply(p.id, p.sentUs + 1, 1100 * kMs, &rtt) == RttProbeTracker::Reply::TimeMismatch);
    CHECK(t.OnReply(p.id, 0, 1100 * kMs, &rtt) == RttProbeTracker::Reply::TimeMismatch);
    CHECK(t.OnReply(p.id, p.sentUs - 1, 1100 * kMs, &rtt) == RttProbeTracker::Reply::TimeMismatch);
    CHECK(t.OnReply(p.id, p.sentUs, 1100 * kMs, &rtt) == RttProbeTracker::Reply::Accepted);
    CHECK(rtt == 100 * kMs);
    CHECK(t.stats().timeMismatch == 3 && t.stats().accepted == 1);

    // 시계가 거꾸로 간 입력(보낸 시각보다 이른 지금)은 음수 RTT 를 만들지 않고 거부한다
    RttProbeTracker back;
    const auto q = back.Issue(1000 * kMs);
    CHECK(back.OnReply(q.id, q.sentUs, 999 * kMs, &rtt) == RttProbeTracker::Reply::TimeMismatch);
}

void TestTrackerInFlight() {
    RttProbeTracker t;
    CHECK(t.InFlight(0) == 0);
    const auto a = t.Issue(0);
    t.Issue(1'000'000);
    CHECK(t.InFlight(1'500'000) == 2);
    std::int64_t rtt = 0;
    CHECK(t.OnReply(a.id, a.sentUs, 1'500'000, &rtt) == RttProbeTracker::Reply::Accepted);
    CHECK(t.InFlight(1'500'000) == 1);
    CHECK(t.InFlight(1'000'000 + RttProbeTracker::kTimeoutUs) == 1);      // 기한 정각까지는 기다리는 중
    CHECK(t.InFlight(1'000'000 + RttProbeTracker::kTimeoutUs + 1) == 0);  // 기한이 지나면 세지 않는다
}

// 응답하지 않는 클라이언트: 프로브가 아무리 쌓여도 기록은 고정 크기이고 표본은 하나도 생기지 않는다.
void TestTrackerNonResponderStaysBounded() {
    RttProbeTracker t;
    for (int i = 0; i < 1000; ++i) t.Issue(static_cast<std::int64_t>(i) * 1000 * kMs);
    CHECK(t.stats().sent == 1000 && t.stats().accepted == 0);
    // 1초마다 보내고 기한이 2초라서, 기한 정각 경계에서 기다리는 프로브는 최대 3개다 (GameHandler 의 한도 kMaxRttProbesInFlight 와 같다)
    CHECK(t.InFlight(999 * 1000 * kMs) == 3);
    CHECK(t.InFlight(1010 * 1000 * kMs) == 0);
}

// ---------------------------------------------------------------------------------------------
// 추정 방식 비교 (--table)
// ---------------------------------------------------------------------------------------------

struct Rng {
    std::uint32_t state = 12345;
    double Next() {  // 0 이상 1 미만
        state = state * 1664525u + 1013904223u;
        return static_cast<double>(state >> 8) / 16777216.0;
    }
};

struct Scenario {
    const char* name;
    std::vector<double> samplesMs;  // 클라이언트가 응답한 순서대로 서버가 잰 표본
    double trueBaseMs;              // 정직한 경우 이 플레이어의 실제 RTT (과대 추정을 재는 기준)
};

double EstimateWindow(const std::vector<double>& window, int method) {
    if (window.empty()) return 0;
    switch (method) {
        case 0:  // 최솟값 (선택)
            return *std::min_element(window.begin(), window.end());
        case 1: {  // 평균
            double sum = 0;
            for (double v : window) sum += v;
            return sum / static_cast<double>(window.size());
        }
        case 2: {  // 중앙값
            std::vector<double> sorted = window;
            std::sort(sorted.begin(), sorted.end());
            return sorted[sorted.size() / 2];
        }
        default:  // 최신값
            return window.back();
    }
}

std::vector<Scenario> BuildScenarios() {
    std::vector<Scenario> scenarios;
    Rng rng;
    const std::size_t n = 120;

    Scenario steady{"안정 (100ms, 지터 ±10ms)", {}, 90};
    for (std::size_t i = 0; i < n; ++i) steady.samplesMs.push_back(90 + 20 * rng.Next());
    scenarios.push_back(steady);

    Scenario hol{"TCP 손실 정체 (표본 5% 가 +250ms)", {}, 90};
    for (std::size_t i = 0; i < n; ++i) hol.samplesMs.push_back(90 + 20 * rng.Next() + (rng.Next() < 0.05 ? 250 : 0));
    scenarios.push_back(hol);

    Scenario sporadic{"가끔 늦추기 (3번에 1번 +300ms)", {}, 90};
    for (std::size_t i = 0; i < n; ++i) sporadic.samplesMs.push_back(90 + 20 * rng.Next() + (i % 3 == 0 ? 300 : 0));
    scenarios.push_back(sporadic);

    Scenario mostly{"자주 늦추기 (4번에 3번 +300ms)", {}, 90};
    for (std::size_t i = 0; i < n; ++i) mostly.samplesMs.push_back(90 + 20 * rng.Next() + (i % 4 != 0 ? 300 : 0));
    scenarios.push_back(mostly);

    Scenario constant{"항상 늦추기 (모든 응답 +300ms)", {}, 90};
    for (std::size_t i = 0; i < n; ++i) constant.samplesMs.push_back(90 + 20 * rng.Next() + 300);
    scenarios.push_back(constant);

    return scenarios;
}

// 정직한 시나리오(안정, 손실 정체)에서 과대 추정이 작고 부정 시나리오에서 오르지 않을수록 좋다.
// 창이 가득 찬 뒤(kWindow 번째 표본부터)의 추정치로 센다.
void PrintTable() {
    const char* methods[] = {"최솟값 (선택)", "평균", "중앙값", "최신값"};
    std::printf("| 시나리오 (표본 %d개, 창 %zu) | 방식 | 실제 기준 RTT (ms) | 추정치 평균 (ms) | 추정치 최대 (ms) | 최대 과대 추정 (ms) |\n", 120,
                RttEstimator::kWindow);
    std::printf("| --- | --- | ---: | ---: | ---: | ---: |\n");
    for (const Scenario& s : BuildScenarios()) {
        for (int method = 0; method < 4; ++method) {
            double sum = 0, peak = 0;
            int counted = 0;
            for (std::size_t i = RttEstimator::kWindow - 1; i < s.samplesMs.size(); ++i) {
                std::vector<double> window(s.samplesMs.begin() + static_cast<std::ptrdiff_t>(i + 1 - RttEstimator::kWindow),
                                           s.samplesMs.begin() + static_cast<std::ptrdiff_t>(i + 1));
                const double est = EstimateWindow(window, method);
                sum += est;
                peak = std::max(peak, est);
                ++counted;
            }
            std::printf("| %s | %s | %.0f | %.0f | %.0f | %+.0f |\n", method == 0 ? s.name : "", methods[method], s.trueBaseMs,
                        sum / counted, peak, peak - s.trueBaseMs);
        }
    }
}

// 표가 보여 주는 성질을 검사로도 확인한다 (표와 실제 RttEstimator 가 어긋나지 않게, 최솟값은 실제 클래스로 계산).
void TestComparisonScenarios() {
    const std::vector<Scenario> scenarios = BuildScenarios();
    auto peakOfEstimator = [](const Scenario& s) {
        RttEstimator e;
        double peak = 0;
        for (std::size_t i = 0; i < s.samplesMs.size(); ++i) {
            e.AddSample(static_cast<std::int64_t>(s.samplesMs[i] * 1000.0));
            if (i + 1 >= RttEstimator::kWindow) peak = std::max(peak, static_cast<double>(e.EstimateUs()) / 1000.0);
        }
        return peak;
    };
    auto peakOfMethod = [](const Scenario& s, int method) {
        double peak = 0;
        for (std::size_t i = RttEstimator::kWindow - 1; i < s.samplesMs.size(); ++i) {
            std::vector<double> window(s.samplesMs.begin() + static_cast<std::ptrdiff_t>(i + 1 - RttEstimator::kWindow),
                                       s.samplesMs.begin() + static_cast<std::ptrdiff_t>(i + 1));
            peak = std::max(peak, EstimateWindow(window, method));
        }
        return peak;
    };

    const Scenario& steady = scenarios[0];
    const Scenario& hol = scenarios[1];
    const Scenario& sporadic = scenarios[2];
    const Scenario& mostly = scenarios[3];
    const Scenario& constant = scenarios[4];

    // 실제 클래스의 값이 표의 최솟값 방식과 같다
    for (const Scenario& s : scenarios) CHECK(std::abs(peakOfEstimator(s) - peakOfMethod(s, 0)) < 0.01);  // 정수 마이크로초로 바꾸는 오차만큼만 다르다

    // 정직한 플레이어: 최솟값은 정체와 지터에도 기준에서 지터(20ms) 넘게 벗어나지 않는다. 평균·최신값은 정체에 끌려 오른다.
    CHECK(peakOfMethod(steady, 0) - steady.trueBaseMs <= 20.0);
    CHECK(peakOfMethod(hol, 0) - hol.trueBaseMs <= 20.0);
    CHECK(peakOfMethod(hol, 1) - hol.trueBaseMs > 20.0);   // 평균은 정체 한 번에 오른다
    CHECK(peakOfMethod(hol, 3) - hol.trueBaseMs > 200.0);  // 최신값은 정체를 그대로 따라간다

    // 가끔 늦추기: 최솟값은 오르지 않고, 평균·최신값은 오른다
    CHECK(peakOfMethod(sporadic, 0) - sporadic.trueBaseMs <= 20.0);
    CHECK(peakOfMethod(sporadic, 3) - sporadic.trueBaseMs > 250.0);
    CHECK(peakOfMethod(mostly, 0) - mostly.trueBaseMs <= 20.0);  // 4번에 1번만 늦추지 않아도 창 안에 정상 표본이 남는다
    CHECK(peakOfMethod(mostly, 1) - mostly.trueBaseMs > 150.0);
    CHECK(peakOfMethod(mostly, 2) - mostly.trueBaseMs > 250.0);  // 중앙값은 과반이 늦으면 속는다

    // 한계: 항상 늦추면 어떤 방식도 막지 못한다 (전체 상한과 상승 속도 제한이 맡는다)
    CHECK(peakOfMethod(constant, 0) - constant.trueBaseMs > 250.0);
}

}  // namespace

int main(int argc, char** argv) {
    if (argc >= 2 && std::strcmp(argv[1], "--table") == 0) {
        PrintTable();
        return 0;
    }

    TestEstimatorReadiness();
    TestEstimatorRejectsNegative();
    TestEstimatorWindowSlides();
    TestEstimatorIgnoresSporadicDelay();
    TestEstimatorFollowsPersistentDelay();
    TestTrackerAcceptsAGoodReply();
    TestTrackerTimeoutBoundary();
    TestTrackerRejectsDuplicatesAndIdReuse();
    TestTrackerRejectsUnknownIds();
    TestTrackerTimeMismatchDoesNotConsume();
    TestTrackerInFlight();
    TestTrackerNonResponderStaysBounded();
    TestComparisonScenarios();

    if (g_failures != 0) {
        std::fprintf(stderr, "%d check(s) failed\n", g_failures);
        return 1;
    }
    std::printf("all rtt tests passed\n");
    return 0;
}
