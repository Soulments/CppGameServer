using System;

namespace CppGameServer.Sync
{
    public struct MoveVector
    {
        public float X;
        public float Z;

        public MoveVector(float x, float z)
        {
            X = x;
            Z = z;
        }
    }

    /// <summary>
    /// 서버 이동 계산(server/src/game/Simulation.cpp)의 C# 복제. 클라이언트 예측이 서버와 같은 결과를 내려면 같아야 한다.
    /// server/tests/movement_vectors.txt(서버 계산 결과를 고정한 표)를 C++ 테스트와 tools/client-tests 가 함께 검증해서
    /// 두 구현이 어긋나면 자동으로 알 수 있다. 값을 바꿀 때는 Simulation.h 와 이 파일을 같이 바꾸고 표를 다시 생성한다.
    /// 순수 C# 이며 Unity API 에 의존하지 않는다.
    /// </summary>
    public static class PlayerMovement
    {
        public const int TickRate = 20;
        public const float TickSeconds = 1.0f / TickRate;
        public const float MoveSpeed = 5.0f;
        public const float ArenaHalfSize = 20.0f;

        // 입력값이 이보다 크면 제곱에서 오버플로가 날 수 있어서 먼저 이 범위로 제한한다.
        private const float MaxRawComponent = 1e6f;

        /// <summary>
        /// 입력 방향을 유효한 이동 방향으로 바꾼다. NaN/무한대면 false.
        /// 크기가 1보다 크면 1로 줄이므로 값을 부풀려도 속도가 올라가지 않는다.
        /// </summary>
        public static bool SanitizeDirection(float dirX, float dirZ, out MoveVector result)
        {
            result = new MoveVector(0f, 0f);
            if (float.IsNaN(dirX) || float.IsInfinity(dirX) || float.IsNaN(dirZ) || float.IsInfinity(dirZ))
            {
                return false;
            }

            dirX = Math.Max(-MaxRawComponent, Math.Min(MaxRawComponent, dirX));
            dirZ = Math.Max(-MaxRawComponent, Math.Min(MaxRawComponent, dirZ));

            float length = (float)Math.Sqrt((double)dirX * dirX + (double)dirZ * dirZ);
            if (length > 1.0f)
            {
                dirX /= length;
                dirZ /= length;
            }

            result = new MoveVector(dirX, dirZ);
            return true;
        }

        /// <summary>한 틱만큼 이동하고 아레나 경계 안으로 제한한 위치. direction 은 SanitizeDirection 을 거친 값이어야 한다.</summary>
        public static MoveVector Step(MoveVector position, MoveVector direction)
        {
            return new MoveVector(
                ClampToArena(position.X + direction.X * MoveSpeed * TickSeconds),
                ClampToArena(position.Z + direction.Z * MoveSpeed * TickSeconds));
        }

        private static float ClampToArena(float value)
        {
            return Math.Max(-ArenaHalfSize, Math.Min(ArenaHalfSize, value));
        }
    }
}
