// 이동 계산(Simulation)의 단위 테스트. 외부 라이브러리 없이 CHECK 매크로만 쓴다.
//
// 사용법
//   simulation_test                       단위 테스트
//   simulation_test <vectors.txt>         단위 테스트 + 골든 벡터 검증 (ctest 가 이 형태로 실행한다)
//   simulation_test --generate <file>     골든 벡터 파일을 다시 만든다 (이동 규칙을 일부러 바꿀 때만)
//
// 골든 벡터(server/tests/movement_vectors.txt)는 서버의 이동 계산 결과를 고정한 표이고, Unity 클라이언트의 C# 구현
// (PlayerMovement)도 같은 파일을 검증한다. 클라이언트 예측이 서버와 같은 결과를 내는지 자동으로 확인하려는 것이다.
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <limits>
#include <string>
#include <vector>

#include "game/Simulation.h"

namespace {

int g_failures = 0;

#define CHECK(condition)                                                          \
    do {                                                                          \
        if (!(condition)) {                                                       \
            std::fprintf(stderr, "FAIL %s:%d  %s\n", __FILE__, __LINE__, #condition); \
            ++g_failures;                                                         \
        }                                                                         \
    } while (0)

bool Near(float a, float b, float eps = 1e-4f) { return std::fabs(a - b) <= eps; }

void TestSanitizeDirection() {
    game::Vec2 d;

    CHECK(game::SanitizeDirection(0, 0, d) && Near(d.x, 0) && Near(d.z, 0));
    CHECK(game::SanitizeDirection(1, 0, d) && Near(d.x, 1) && Near(d.z, 0));
    CHECK(game::SanitizeDirection(0.5f, 0, d) && Near(d.x, 0.5f));  // 1 이하는 그대로 (천천히 이동)
    CHECK(game::SanitizeDirection(100, 0, d) && Near(d.x, 1) && Near(d.z, 0));
    CHECK(game::SanitizeDirection(3, 4, d) && Near(d.x, 0.6f) && Near(d.z, 0.8f));
    CHECK(game::SanitizeDirection(-3, -4, d) && Near(d.x, -0.6f) && Near(d.z, -0.8f));

    // 매우 큰 값도 오버플로 없이 정규화되어야 한다
    CHECK(game::SanitizeDirection(1e30f, 0, d) && Near(d.x, 1) && Near(d.z, 0));
    CHECK(game::SanitizeDirection(1e30f, 1e30f, d) && Near(d.x, 0.7071f, 1e-3f) && Near(d.z, 0.7071f, 1e-3f));
    CHECK(game::SanitizeDirection(3.0e38f, -3.0e38f, d) && Near(d.x, 0.7071f, 1e-3f) && Near(d.z, -0.7071f, 1e-3f));

    // 비정상 값은 거부
    const float nan = std::numeric_limits<float>::quiet_NaN();
    const float inf = std::numeric_limits<float>::infinity();
    CHECK(!game::SanitizeDirection(nan, 0, d));
    CHECK(!game::SanitizeDirection(0, nan, d));
    CHECK(!game::SanitizeDirection(inf, 0, d));
    CHECK(!game::SanitizeDirection(0, -inf, d));
}

void TestStep() {
    game::Vec2 p{0, 0};

    game::Vec2 next = game::Step(p, {1, 0});
    CHECK(Near(next.x, game::kMoveSpeed * game::kTickSeconds) && Near(next.z, 0));  // 0.25

    // 대각선도 같은 속도: 이동 거리가 한 틱 이동 거리(0.25)와 같아야 한다
    game::Vec2 dir;
    CHECK(game::SanitizeDirection(1, 1, dir));
    next = game::Step(p, dir);
    CHECK(Near(std::hypot(next.x, next.z), game::kMoveSpeed * game::kTickSeconds, 1e-4f));

    // 20틱(1초) 이동하면 5 유닛
    p = {0, 0};
    for (int i = 0; i < game::kTickRate; ++i) p = game::Step(p, {1, 0});
    CHECK(Near(p.x, game::kMoveSpeed, 1e-3f));

    // 정지
    next = game::Step({3, 4}, {0, 0});
    CHECK(Near(next.x, 3) && Near(next.z, 4));
}

void TestArenaBounds() {
    const float edge = game::kArenaHalfSize;
    game::Vec2 p = game::Step({edge - 0.1f, 0}, {1, 0});
    CHECK(Near(p.x, edge));  // 경계에서 멈춘다
    p = game::Step({edge, 0}, {1, 0});
    CHECK(Near(p.x, edge));
    p = game::Step({-edge + 0.1f, 0}, {-1, 0});
    CHECK(Near(p.x, -edge));
    p = game::Step({0, edge}, {0, 1});
    CHECK(Near(p.z, edge));
    p = game::Step({0, -edge}, {0, -1});
    CHECK(Near(p.z, -edge));

    // 한 축이 막혀도 다른 축은 계속 움직인다
    p = game::Step({edge, 0}, {1, 1});
    CHECK(Near(p.x, edge) && p.z > 0.0f);
}

void TestSpawnPositions() {
    for (std::size_t a = 0; a < game::kSpawnSlotCount; ++a) {
        const game::Vec2 pa = game::SpawnPosition(a);
        CHECK(std::fabs(pa.x) < game::kArenaHalfSize && std::fabs(pa.z) < game::kArenaHalfSize);
        for (std::size_t b = a + 1; b < game::kSpawnSlotCount; ++b) {
            const game::Vec2 pb = game::SpawnPosition(b);
            CHECK(!(Near(pa.x, pb.x) && Near(pa.z, pb.z)));  // 서로 겹치지 않는다
        }
    }
    const game::Vec2 fallback = game::SpawnPosition(99);
    const game::Vec2 first = game::SpawnPosition(0);
    CHECK(Near(fallback.x, first.x) && Near(fallback.z, first.z));
}

// --- 골든 벡터 ----------------------------------------------------------------------

const float kNaN = std::numeric_limits<float>::quiet_NaN();
const float kInf = std::numeric_limits<float>::infinity();

const float kVectorPositions[][2] = {
    {0.0f, 0.0f}, {-19.9f, 0.0f}, {19.9f, 19.9f}, {3.3f, -7.7f}, {20.0f, -20.0f}, {-5.0f, -5.0f},
};
const float kVectorDirections[] = {
    0.0f, 0.1f, -0.1f, 0.5f, -0.5f, 0.7071f, 1.0f, -1.0f, 3.0f, -4.0f,
    100.0f, -100.0f, 1e30f, -3.0e38f, kNaN, kInf, -kInf,
};

struct VectorRow {
    float px, pz, dx, dz;
    bool valid;
    float sx, sz;  // 정규화된 방향
    float nx, nz;  // 한 틱 이동 후 위치
};

VectorRow Compute(float px, float pz, float dx, float dz) {
    VectorRow row{px, pz, dx, dz, false, 0.0f, 0.0f, 0.0f, 0.0f};
    game::Vec2 dir;
    if (game::SanitizeDirection(dx, dz, dir)) {
        row.valid = true;
        row.sx = dir.x;
        row.sz = dir.z;
        const game::Vec2 next = game::Step({px, pz}, dir);
        row.nx = next.x;
        row.nz = next.z;
    }
    return row;
}

bool GenerateVectors(const char* path) {
    std::FILE* file = std::fopen(path, "w");
    if (!file) {
        std::fprintf(stderr, "cannot write %s\n", path);
        return false;
    }
    std::fprintf(file, "# 서버 이동 계산 골든 벡터 (simulation_test --generate 로 생성)\n");
    std::fprintf(file, "# px pz dx dz valid sdx sdz nx nz   (실수는 %%.9g, valid=0 이면 뒤의 4개는 0)\n");
    for (const auto& pos : kVectorPositions) {
        for (float dx : kVectorDirections) {
            for (float dz : kVectorDirections) {
                const VectorRow r = Compute(pos[0], pos[1], dx, dz);
                std::fprintf(file, "%.9g %.9g %.9g %.9g %d %.9g %.9g %.9g %.9g\n", r.px, r.pz, r.dx, r.dz,
                             r.valid ? 1 : 0, r.sx, r.sz, r.nx, r.nz);
            }
        }
    }
    std::fclose(file);
    std::printf("wrote %s\n", path);
    return true;
}

void VerifyVectors(const char* path) {
    std::FILE* file = std::fopen(path, "r");
    if (!file) {
        std::fprintf(stderr, "FAIL cannot open %s\n", path);
        ++g_failures;
        return;
    }
    char line[512];
    int rows = 0;
    int mismatches = 0;
    while (std::fgets(line, sizeof(line), file)) {
        if (line[0] == '#' || line[0] == '\n') continue;
        float v[9];
        char* cursor = line;
        bool ok = true;
        for (int i = 0; i < 9; ++i) {
            char* end = nullptr;
            v[i] = std::strtof(cursor, &end);
            if (end == cursor) { ok = false; break; }
            cursor = end;
        }
        if (!ok) { ++mismatches; continue; }
        ++rows;

        const VectorRow r = Compute(v[0], v[1], v[2], v[3]);
        const bool expectedValid = v[4] != 0.0f;
        bool same = (r.valid == expectedValid);
        if (same && r.valid) {
            // 컴파일러/플랫폼마다 hypot 이 1ulp 정도 다를 수 있어서 작은 허용 오차를 둔다.
            same = Near(r.sx, v[5], 1e-5f) && Near(r.sz, v[6], 1e-5f) && Near(r.nx, v[7], 1e-5f) &&
                   Near(r.nz, v[8], 1e-5f);
        }
        if (!same) {
            if (mismatches < 5) {
                std::fprintf(stderr, "vector mismatch: p=(%g,%g) d=(%g,%g)\n", v[0], v[1], v[2], v[3]);
            }
            ++mismatches;
        }
    }
    std::fclose(file);
    CHECK(rows > 1000);
    CHECK(mismatches == 0);
    std::printf("golden vectors: %d rows, %d mismatches\n", rows, mismatches);
}

}  // namespace

int main(int argc, char** argv) {
    if (argc == 3 && std::strcmp(argv[1], "--generate") == 0) {
        return GenerateVectors(argv[2]) ? 0 : 1;
    }

    TestSanitizeDirection();
    TestStep();
    TestArenaBounds();
    TestSpawnPositions();
    if (argc == 2) VerifyVectors(argv[1]);

    if (g_failures != 0) {
        std::fprintf(stderr, "%d check(s) failed\n", g_failures);
        return 1;
    }
    std::printf("all simulation tests passed\n");
    return 0;
}
