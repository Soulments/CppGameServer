#include <cstdio>

#include "game/TickStats.h"

namespace {
int g_failures = 0;
#define CHECK(condition)                                                              \
    do {                                                                              \
        if (!(condition)) {                                                           \
            std::fprintf(stderr, "FAIL %s:%d  %s\n", __FILE__, __LINE__, #condition); \
            ++g_failures;                                                             \
        }                                                                             \
    } while (0)
}  // namespace

int main() {
    game::TickStats s;
    CHECK(s.ticks == 0 && s.AverageMicros() == 0 && s.maxMicros == 0);  // 0으로 나누지 않는다

    s.Add(100);
    s.Add(300);
    s.Add(200);
    CHECK(s.ticks == 3 && s.AverageMicros() == 200 && s.maxMicros == 300 && s.slowTicks == 0);

    s.Add(game::TickStats::kSlowThresholdMicros);      // 경계: 같으면 느린 틱이 아니다
    CHECK(s.slowTicks == 0);
    s.Add(game::TickStats::kSlowThresholdMicros + 1);  // 넘으면 느린 틱
    CHECK(s.slowTicks == 1 && s.maxMicros == game::TickStats::kSlowThresholdMicros + 1);

    if (g_failures != 0) return 1;
    std::printf("all tick stats tests passed\n");
    return 0;
}
