// 플레이어별 지연 보상 상한(RewindCap, TargetRewindTicks)의 단위 테스트.
//   rewind_cap_test            검사만 한다 (ctest)
//   rewind_cap_test --table    RTT 별 목표 상한과 부정 이득을 마크다운 표로 출력한다 (docs/decisions.md 11장)
#include <algorithm>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <random>
#include <vector>

#include "game/RewindCap.h"
#include "game/RttEstimator.h"

namespace {

int g_failures = 0;

#define CHECK(condition)                                                              \
    do {                                                                              \
        if (!(condition)) {                                                           \
            std::fprintf(stderr, "FAIL %s:%d  %s\n", __FILE__, __LINE__, #condition); \
            ++g_failures;                                                             \
        }                                                                             \
    } while (0)

using game::DefaultRewindTicks;
using game::RewindCap;
using game::RewindCapPolicy;
using game::RttEstimator;
using game::TargetRewindTicks;

constexpr std::int64_t kMs = 1000;  // 마이크로초
const RewindCapPolicy kPolicy{};    // 기본 정책 (프로덕션과 같다)

void Feed(RttEstimator& e, std::int64_t rttUs, int count) {
    for (int i = 0; i < count; ++i) e.AddSample(rttUs);
}

// ---------------------------------------------------------------------------------------------
// 목표 상한 (순수 함수)
// ---------------------------------------------------------------------------------------------

void TestTargetFollowsTheHypothesis() {
    // ceil((RTT + 100ms) / 50ms): 경계 바로 아래와 바로 위를 모두 본다. 위(+1us)에서 한 틱 늘어난다.
    CHECK(TargetRewindTicks(0, 8, kPolicy) == 2);
    CHECK(TargetRewindTicks(1, 8, kPolicy) == 3);
    CHECK(TargetRewindTicks(200, 8, kPolicy) == 3);  // 루프백 RTT(0.2ms)도 3틱이다: 올림이라서 0 이 아닌 RTT 는 한 틱 더 나온다
    CHECK(TargetRewindTicks(50 * kMs, 8, kPolicy) == 3);
    CHECK(TargetRewindTicks(50 * kMs + 1, 8, kPolicy) == 4);
    CHECK(TargetRewindTicks(100 * kMs, 8, kPolicy) == 4);
    CHECK(TargetRewindTicks(100 * kMs + 1, 8, kPolicy) == 5);
    CHECK(TargetRewindTicks(150 * kMs, 8, kPolicy) == 5);
    CHECK(TargetRewindTicks(200 * kMs, 8, kPolicy) == 6);
    CHECK(TargetRewindTicks(200 * kMs + 1, 8, kPolicy) == 7);
    CHECK(TargetRewindTicks(300 * kMs, 8, kPolicy) == 8);
}

void TestTargetIsClampedToTheHardCap() {
    CHECK(TargetRewindTicks(300 * kMs, 6, kPolicy) == 6);
    CHECK(TargetRewindTicks(200 * kMs, 4, kPolicy) == 4);
    CHECK(TargetRewindTicks(2'000 * kMs, 15, kPolicy) == 15);  // 2초(기한)짜리 RTT 도 전체 상한을 넘지 못한다
    CHECK(TargetRewindTicks(INT64_C(1) << 40, 6, kPolicy) == 6);  // 터무니없이 큰 값에도 넘치지 않는다
    // 전체 상한이 하한보다 작으면 전체 상한이 우선이다.
    CHECK(TargetRewindTicks(0, 1, kPolicy) == 1);
    CHECK(TargetRewindTicks(500 * kMs, 1, kPolicy) == 1);
    CHECK(TargetRewindTicks(500 * kMs, 2, kPolicy) == 2);
    // 전체 상한 0 은 지연 보상을 끈 것이다.
    CHECK(TargetRewindTicks(0, 0, kPolicy) == 0);
    CHECK(TargetRewindTicks(500 * kMs, 0, kPolicy) == 0);
}

void TestTargetFloorAndMargin() {
    RewindCapPolicy noInterp = kPolicy;
    noInterp.interpolationUs = 0;  // 식이 하한 아래를 내놓게 만들어서 하한이 실제로 적용되는지 본다
    CHECK(TargetRewindTicks(0, 8, noInterp) == 2);
    CHECK(TargetRewindTicks(20 * kMs, 8, noInterp) == 2);  // 식은 1틱
    CHECK(TargetRewindTicks(100 * kMs, 8, noInterp) == 2);
    CHECK(TargetRewindTicks(100 * kMs + 1, 8, noInterp) == 3);

    // 식이 하한 아래를 내는 정책에서도 전체 상한이 하한보다 작으면 전체 상한이 우선이다 (하한이 전체 상한을 넘게 만들지 않는다)
    CHECK(TargetRewindTicks(0, 1, noInterp) == 1);
    CHECK(TargetRewindTicks(30 * kMs, 1, noInterp) == 1);
    CHECK(TargetRewindTicks(0, 0, noInterp) == 0);
    CHECK(TargetRewindTicks(0, 2, noInterp) == 2);

    RewindCapPolicy margin = kPolicy;
    margin.marginTicks = 1;
    CHECK(TargetRewindTicks(100 * kMs, 8, margin) == 5);
    CHECK(TargetRewindTicks(100 * kMs, 4, margin) == 4);  // 여유를 더해도 전체 상한을 넘지 못한다

    CHECK(TargetRewindTicks(-5 * kMs, 8, kPolicy) == 2);  // 음수 RTT 는 0 으로 본다 (추정기가 걸러서 오지 않지만 함수 자체도 안전하다)
}

void TestDefaultMatchesTheOldFixedCap() {
    // 적응형을 쓰지 않던 때의 고정 상한 4틱과 같고, 전체 상한이 더 작으면 그것을 따른다.
    CHECK(DefaultRewindTicks(4, kPolicy) == game::kMaxRewindTicks);
    CHECK(DefaultRewindTicks(6, kPolicy) == game::kMaxRewindTicks);
    CHECK(DefaultRewindTicks(15, kPolicy) == game::kMaxRewindTicks);
    CHECK(DefaultRewindTicks(3, kPolicy) == 3);
    CHECK(DefaultRewindTicks(0, kPolicy) == 0);
}

// ---------------------------------------------------------------------------------------------
// 플레이어 상태 (RewindCap)
// ---------------------------------------------------------------------------------------------

void TestStartsAtTheDefaultUntilTheEstimateIsReady() {
    RewindCap cap(6, kPolicy, 100);
    RttEstimator e;
    CHECK(cap.current() == 4 && !cap.usedEstimate());
    cap.Update(101, e, 0);
    CHECK(cap.current() == 4 && !cap.usedEstimate());

    // 표본이 2개: 아직 준비되지 않았다 (낮은 RTT 라도 기본 상한을 쓴다)
    Feed(e, 1 * kMs, 2);
    cap.Update(102, e, 102);
    CHECK(!e.Ready() && cap.current() == 4 && cap.lowers() == 0);

    // 3개째에 준비되고, 낮은 RTT 라서 곧바로 내려간다 (내려가는 것은 제한하지 않는다)
    Feed(e, 1 * kMs, 1);
    cap.Update(103, e, 103);
    CHECK(e.Ready() && cap.usedEstimate());
    CHECK(cap.current() == 3 && cap.target() == 3 && cap.lowers() == 1);
}

void TestGrowthIsOneTickPerInterval() {
    RewindCap cap(6, kPolicy, 100);
    RttEstimator e;
    Feed(e, 200 * kMs, 8);  // 목표 6 (RTT 200ms)

    std::vector<std::uint32_t> raiseTicks;
    std::uint32_t before = cap.current();
    for (std::uint32_t tick = 101; tick <= 600; ++tick) {
        cap.Update(tick, e, tick);
        if (cap.current() != before) {
            CHECK(cap.current() == before + 1);  // 한 번에 1틱
            raiseTicks.push_back(tick);
            before = cap.current();
        }
    }
    CHECK(raiseTicks.size() == 2);                              // 4 -> 5 -> 6, 그 뒤로는 더 오르지 않는다
    CHECK(raiseTicks.size() == 2 && raiseTicks[0] == 160);      // 시작(100)에서 60틱을 기다린 뒤 첫 상승
    CHECK(raiseTicks.size() == 2 && raiseTicks[1] == 220);      // 다음은 60틱 뒤
    CHECK(cap.current() == 6 && cap.peak() == 6 && cap.raises() == 2);
}

void TestNeverExceedsTheHardCapEvenWithAHugeEstimate() {
    for (std::uint32_t hard : {0u, 1u, 2u, 3u, 4u, 6u, 8u, 15u}) {
        RewindCap cap(hard, kPolicy, 1);
        RttEstimator e;
        Feed(e, 1'900 * kMs, 8);  // 기한(2초) 안에서 가능한 가장 큰 RTT 에 가까운 값
        for (std::uint32_t tick = 2; tick <= 5'000; ++tick) {
            cap.Update(tick, e, tick);
            CHECK(cap.current() <= hard);
        }
        CHECK(cap.peak() <= hard);
        // 충분히 기다리면 전체 상한에는 닿는다 (기본 상한 4 에서 시작해 1틱씩)
        CHECK(cap.current() == hard);
    }
}

void TestLoweringIsImmediateButRaisingIsSlow() {
    RewindCap cap(6, kPolicy, 1);
    RttEstimator e;
    Feed(e, 200 * kMs, 8);
    std::uint32_t tick = 2;
    for (; tick < 400; ++tick) cap.Update(tick, e, tick);
    CHECK(cap.current() == 6);

    // 응답이 한 번이라도 빨리 오면 최솟값이 내려가서 상한이 바로 내려간다
    e.AddSample(1 * kMs);
    cap.Update(tick, e, tick);
    CHECK(cap.current() == 3);
    const std::uint32_t lowTick = tick;

    // 다시 높은 값으로 8번 채워서 창이 모두 바뀌면 목표가 6 으로 돌아오지만, 상한은 60틱마다 1틱씩만 오른다
    Feed(e, 200 * kMs, 8);
    std::vector<std::uint32_t> raiseTicks;
    std::uint32_t before = cap.current();
    for (++tick; tick < lowTick + 1000; ++tick) {
        cap.Update(tick, e, tick);
        if (cap.current() != before) {
            CHECK(cap.current() == before + 1);
            raiseTicks.push_back(tick);
            before = cap.current();
        }
    }
    CHECK(raiseTicks.size() == 3 && cap.current() == 6);  // 3 -> 4 -> 5 -> 6
    for (std::size_t i = 1; i < raiseTicks.size(); ++i) CHECK(raiseTicks[i] - raiseTicks[i - 1] >= kPolicy.growthIntervalTicks);
}

void TestSporadicDelayDoesNotRaiseTheCap() {
    // 응답을 가끔 늦추면 최솟값이 그대로라서 상한이 오르지 않는다.
    RewindCap cap(6, kPolicy, 1);
    RttEstimator e;
    std::uint32_t tick = 1;
    for (int i = 0; i < 60; ++i) {
        e.AddSample(i % 2 == 0 ? 1 * kMs : 700 * kMs);  // 한 번 걸러 700ms 늦춘다
        for (int t = 0; t < 20; ++t) {
            ++tick;
            cap.Update(tick, e, tick);
        }
    }
    CHECK(cap.current() == 3 && cap.peak() == 4 && cap.raises() == 0);
}

void TestStaleEstimateFallsBackToTheDefault() {
    RewindCap cap(8, kPolicy, 1);
    RttEstimator e;
    Feed(e, 300 * kMs, 8);  // 목표 8
    std::uint32_t tick = 2;
    for (; tick <= 400; ++tick) cap.Update(tick, e, 2);  // 표본은 틱 2 에서 마지막으로 들어왔다
    // 틱 2 + 200 = 202 까지는 믿는다. 그 뒤로는 기본 상한(4)으로 돌아간다.
    CHECK(cap.current() == 4 && !cap.usedEstimate());
    CHECK(cap.peak() >= 5);  // 믿던 동안 올랐다가 내려왔다

    // 새 표본이 다시 들어오면 추정치를 다시 쓰고, 상승은 다시 60틱마다 1틱이다.
    std::uint32_t last = cap.current();
    std::uint32_t firstRaise = 0;
    for (; tick <= 600; ++tick) {
        e.AddSample(300 * kMs);
        cap.Update(tick, e, tick);
        if (cap.current() > last && firstRaise == 0) firstRaise = tick;
        last = std::max(last, cap.current());
    }
    CHECK(cap.usedEstimate() && cap.current() == 8);
    CHECK(firstRaise == 401);  // 마지막 상승(틱 181)으로부터 60틱이 훨씬 지나서 새 증거가 오자마자 한 틱 오른다

    // 표본이 한 번도 받아들여지지 않았으면(lastSampleTick = 0) 추정기가 준비돼 있어도 기본 상한이다.
    RewindCap never(8, kPolicy, 1);
    never.Update(10, e, 0);
    CHECK(!never.usedEstimate() && never.current() == 4);
}

void TestHardCapAboveOldDefaultDoesNotRaiseBeforeEvidence() {
    // 전체 상한이 15 여도 증거(추정치)가 없으면 이전과 같은 4틱이다.
    RewindCap cap(15, kPolicy, 1);
    RttEstimator e;
    for (std::uint32_t tick = 2; tick < 1000; ++tick) cap.Update(tick, e, 0);
    CHECK(cap.current() == 4 && cap.peak() == 4 && cap.raises() == 0);
}

void TestRandomSequencesKeepTheInvariants() {
    std::mt19937 rng(12345);
    const std::int64_t rtts[] = {200, 20 * kMs, 50 * kMs, 100 * kMs, 200 * kMs, 400 * kMs, 1'900 * kMs};
    for (int round = 0; round < 300; ++round) {
        const std::uint32_t hard = rng() % 10;
        const std::uint32_t start = 1 + rng() % 100;
        RewindCap cap(hard, kPolicy, start);
        RttEstimator e;
        std::uint32_t lastSample = 0;
        std::uint32_t lastRaise = start;
        std::uint32_t prev = cap.current();
        const std::uint32_t floorTicks = std::min(kPolicy.minTicks, hard);
        for (std::uint32_t tick = start + 1; tick < start + 1500; ++tick) {
            // 표본이 들어오는 구간과 끊기는 구간이 번갈아 나온다
            if ((tick / 150) % 3 != 2 && rng() % 20 == 0) {
                e.AddSample(rtts[rng() % 7]);
                lastSample = tick;
            }
            cap.Update(tick, e, lastSample);
            CHECK(cap.current() <= hard);
            CHECK(cap.current() >= floorTicks);
            if (cap.current() > prev) {
                CHECK(cap.current() == prev + 1);
                CHECK(tick - lastRaise >= kPolicy.growthIntervalTicks);
                lastRaise = tick;
            }
            prev = cap.current();
        }
        CHECK(cap.peak() <= hard);
    }
}

// ---------------------------------------------------------------------------------------------
// 표
// ---------------------------------------------------------------------------------------------

void PrintTable() {
    const double unitsPerTick = game::kMoveSpeed * game::kTickSeconds;
    std::printf("| RTT 추정치 | 식의 값(상한 없음) | 전체 상한 4 | 전체 상한 6 | 전체 상한 8 |\n");
    std::printf("| --- | ---: | ---: | ---: | ---: |\n");
    const struct {
        const char* label;
        std::int64_t us;
    } rows[] = {{"0.2ms (루프백)", 200}, {"25ms", 25 * kMs}, {"50ms", 50 * kMs}, {"52ms", 52 * kMs},   {"75ms", 75 * kMs},
                {"100ms", 100 * kMs},     {"102ms", 102 * kMs}, {"150ms", 150 * kMs}, {"200ms", 200 * kMs}, {"202ms", 202 * kMs},
                {"300ms", 300 * kMs}};
    for (const auto& row : rows) {
        std::printf("| %s | %u틱 | %u틱 (%.2f) | %u틱 (%.2f) | %u틱 (%.2f) |\n", row.label, TargetRewindTicks(row.us, 15, kPolicy),
                    TargetRewindTicks(row.us, 4, kPolicy), TargetRewindTicks(row.us, 4, kPolicy) * unitsPerTick,
                    TargetRewindTicks(row.us, 6, kPolicy), TargetRewindTicks(row.us, 6, kPolicy) * unitsPerTick,
                    TargetRewindTicks(row.us, 8, kPolicy), TargetRewindTicks(row.us, 8, kPolicy) * unitsPerTick);
    }
    std::printf("\n괄호는 대상이 달려 멀어질 때 되감기로 얻는 최대 거리(유닛) = 상한 틱 x %.2f 유닛/틱.\n", unitsPerTick);
}

}  // namespace

int main(int argc, char** argv) {
    if (argc >= 2 && std::strcmp(argv[1], "--table") == 0) {
        PrintTable();
        return 0;
    }

    TestTargetFollowsTheHypothesis();
    TestTargetIsClampedToTheHardCap();
    TestTargetFloorAndMargin();
    TestDefaultMatchesTheOldFixedCap();
    TestStartsAtTheDefaultUntilTheEstimateIsReady();
    TestGrowthIsOneTickPerInterval();
    TestNeverExceedsTheHardCapEvenWithAHugeEstimate();
    TestLoweringIsImmediateButRaisingIsSlow();
    TestSporadicDelayDoesNotRaiseTheCap();
    TestStaleEstimateFallsBackToTheDefault();
    TestHardCapAboveOldDefaultDoesNotRaiseBeforeEvidence();
    TestRandomSequencesKeepTheInvariants();

    if (g_failures != 0) {
        std::fprintf(stderr, "%d check(s) failed\n", g_failures);
        return 1;
    }
    std::printf("rewind_cap_test: all checks passed\n");
    return 0;
}
