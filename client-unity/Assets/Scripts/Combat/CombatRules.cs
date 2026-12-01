namespace CppGameServer.Combat
{
    /// <summary>
    /// 서버 전투 규칙 중 클라이언트가 알아야 하는 상수 (server/src/game/Combat.h 와 docs/protocol.md 8장).
    /// 스킬 수치(사거리, 쿨타임 등)는 SkillTable.generated.cs 에 있다. 값을 바꿀 때는 서버와 같이 바꾼다.
    /// 클라이언트는 이 값으로 판정하지 않고 화면 표시와 사전 안내(힌트)에만 쓴다. 판정은 항상 서버가 한다.
    /// </summary>
    public static class CombatRules
    {
        /// <summary>방에 입장하거나 부활했을 때의 HP.</summary>
        public const uint MaxHp = 100;

        /// <summary>서버가 지연 보상으로 되감을 수 있는 최대 틱 수 (4틱 = 200ms). 이보다 오래된 view_tick 은 잘린다.</summary>
        public const uint MaxRewindTicks = 4;
    }
}
