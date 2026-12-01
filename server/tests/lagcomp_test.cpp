// 지연 보상의 순수 로직(위치 기록, 틱 보정)의 단위 테스트.
#include <cstdint>
#include <cstdio>

#include "game/Combat.h"
#include "game/PositionHistory.h"

namespace {

int g_failures = 0;

#define CHECK(condition)                                                              \
    do {                                                                              \
        if (!(condition)) {                                                           \
            std::fprintf(stderr, "FAIL %s:%d  %s\n", __FILE__, __LINE__, #condition); \
            ++g_failures;                                                             \
        }                                                                             \
    } while (0)

using game::PositionHistory;
using game::Vec2;

bool Same(Vec2 a, Vec2 b) { return a.x == b.x && a.z == b.z; }

void TestClampViewTick() {
    const std::uint32_t kMax = game::kMaxRewindTicks;  // 4
    CHECK(kMax == 4);

    // 지금과 같거나 미래: 지금으로 (보상이 없다)
    CHECK(game::ClampViewTick(100, 100, kMax) == 100);
    CHECK(game::ClampViewTick(101, 100, kMax) == 100);
    CHECK(game::ClampViewTick(0xFFFFFFFFu, 100, kMax) == 100);

    // 상한 안: 그대로
    CHECK(game::ClampViewTick(99, 100, kMax) == 99);
    CHECK(game::ClampViewTick(97, 100, kMax) == 97);
    CHECK(game::ClampViewTick(96, 100, kMax) == 96);  // 정확히 상한(4틱 전)

    // 상한보다 오래됨: 지금 - 4 로 자른다 (경계 바로 바깥)
    CHECK(game::ClampViewTick(95, 100, kMax) == 96);
    CHECK(game::ClampViewTick(1, 100, kMax) == 96);
    CHECK(game::ClampViewTick(0, 100, kMax) == 96);

    // 서버 틱이 상한보다 작을 때는 0 아래로 내려가지 않는다
    CHECK(game::ClampViewTick(0, 3, kMax) == 0);
    CHECK(game::ClampViewTick(1, 3, kMax) == 1);
    CHECK(game::ClampViewTick(5, 3, kMax) == 3);
    CHECK(game::ClampViewTick(0, 0, kMax) == 0);

    // 상한을 바꿔도 같은 규칙
    CHECK(game::ClampViewTick(90, 100, 6) == 94);
    CHECK(game::ClampViewTick(90, 100, 0) == 100);  // 되감기를 끄면 항상 지금
}

void TestHistoryBasics() {
    PositionHistory h;
    const Vec2 fallback{-1, -1};
    CHECK(h.Empty() && h.Size() == 0);
    CHECK(Same(h.At(5, fallback), fallback));  // 기록이 없으면 fallback

    h.Record(10, Vec2{1, 0});
    h.Record(11, Vec2{2, 0});
    h.Record(12, Vec2{3, 0});
    CHECK(h.Size() == 3 && h.OldestTick() == 10 && h.NewestTick() == 12);

    CHECK(Same(h.At(12, fallback), Vec2{3, 0}));
    CHECK(Same(h.At(11, fallback), Vec2{2, 0}));
    CHECK(Same(h.At(10, fallback), Vec2{1, 0}));
    CHECK(Same(h.At(13, fallback), Vec2{3, 0}));   // 가장 최근보다 늦으면 가장 최근
    CHECK(Same(h.At(1000, fallback), Vec2{3, 0}));
    CHECK(Same(h.At(9, fallback), Vec2{1, 0}));    // 가장 오래된 기록보다 이르면 가장 오래된 기록
    CHECK(Same(h.At(0, fallback), Vec2{1, 0}));

    // 같은 틱은 덮어쓴다
    h.Record(12, Vec2{9, 9});
    CHECK(h.Size() == 3 && Same(h.At(12, fallback), Vec2{9, 9}));

    h.Clear();
    CHECK(h.Empty() && Same(h.At(10, fallback), fallback));
}

void TestHistoryGapsReturnTheLatestEarlierRecord() {
    PositionHistory h;
    h.Record(10, Vec2{1, 0});
    h.Record(14, Vec2{5, 0});  // 11~13 은 기록이 없다 (예: 그 사이에 입장하기 전)
    CHECK(Same(h.At(12, Vec2{0, 0}), Vec2{1, 0}));  // 12 이하에서 가장 최근 = 10
    CHECK(Same(h.At(14, Vec2{0, 0}), Vec2{5, 0}));
}

void TestHistoryRingOverwritesTheOldest() {
    PositionHistory h;
    const std::uint32_t total = 40;  // 용량(16)보다 훨씬 많이 기록
    for (std::uint32_t t = 1; t <= total; ++t) h.Record(t, Vec2{static_cast<float>(t), 0});

    CHECK(h.Size() == PositionHistory::kCapacity);
    CHECK(h.NewestTick() == total);
    CHECK(h.OldestTick() == total - PositionHistory::kCapacity + 1);  // 25

    // 남아 있는 구간은 정확하고, 그보다 오래된 틱은 가장 오래된 기록으로 보정된다
    for (std::uint32_t t = h.OldestTick(); t <= total; ++t) {
        CHECK(Same(h.At(t, Vec2{-1, -1}), Vec2{static_cast<float>(t), 0}));
    }
    CHECK(Same(h.At(1, Vec2{-1, -1}), Vec2{static_cast<float>(h.OldestTick()), 0}));
    CHECK(Same(h.At(h.OldestTick() - 1, Vec2{-1, -1}), Vec2{static_cast<float>(h.OldestTick()), 0}));

    // 지연 보상 상한(4틱)은 기록 안에 충분히 들어온다
    CHECK(game::kMaxRewindTicks + 1 <= PositionHistory::kCapacity);
}

void TestHistoryBackwardsTickRestarts() {
    PositionHistory h;
    h.Record(50, Vec2{1, 1});
    h.Record(51, Vec2{2, 2});
    h.Record(3, Vec2{9, 9});  // 틱이 거꾸로: 이전 기록을 버리고 새로 시작
    CHECK(h.Size() == 1 && h.OldestTick() == 3 && h.NewestTick() == 3);
    CHECK(Same(h.At(51, Vec2{0, 0}), Vec2{9, 9}));
}

// 되감기가 실제로 하는 일: 대상이 +x 로 틱당 0.25 씩 멀어질 때, 4틱 전 위치는 1유닛 안쪽이다.
void TestRewindMovesTheTargetBackByTheMovementOfThoseTicks() {
    PositionHistory h;
    for (std::uint32_t t = 1; t <= 20; ++t) h.Record(t, Vec2{0.25f * static_cast<float>(t), 0});

    const std::uint32_t now = 20;
    const Vec2 current = h.At(now, Vec2{0, 0});
    CHECK(Same(current, Vec2{5.0f, 0}));

    const std::uint32_t used = game::ClampViewTick(now - 3, now, game::kMaxRewindTicks);
    CHECK(used == 17 && Same(h.At(used, Vec2{0, 0}), Vec2{4.25f, 0}));  // 0.75 안쪽

    // 위조한 아주 오래된 틱을 보내도 최대 4틱(1유닛)까지만 이득이다
    const std::uint32_t forged = game::ClampViewTick(1, now, game::kMaxRewindTicks);
    CHECK(forged == 16 && Same(h.At(forged, Vec2{0, 0}), Vec2{4.0f, 0}));
}

}  // namespace

int main() {
    TestClampViewTick();
    TestHistoryBasics();
    TestHistoryGapsReturnTheLatestEarlierRecord();
    TestHistoryRingOverwritesTheOldest();
    TestHistoryBackwardsTickRestarts();
    TestRewindMovesTheTargetBackByTheMovementOfThoseTicks();

    if (g_failures != 0) {
        std::fprintf(stderr, "%d check(s) failed\n", g_failures);
        return 1;
    }
    std::printf("all lag compensation tests passed\n");
    return 0;
}
