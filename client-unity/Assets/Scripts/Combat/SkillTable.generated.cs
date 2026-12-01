// 자동 생성 파일: 직접 고치지 마세요. proto/skills.csv 를 고친 뒤 python3 tools/gen_skills.py 를 실행하세요.
namespace CppGameServer.Combat
{
    public enum SkillKind
    {
        Target,
        Area,
    }

    public struct SkillDef
    {
        public uint Id;
        public string Name;
        public SkillKind Kind;
        public float Range;          // Target: 사거리
        public float Radius;         // Area: 반경
        public int Damage;
        public int CooldownTicks;    // 서버 틱 단위 재사용 대기 시간

        public SkillDef(uint id, string name, SkillKind kind, float range, float radius, int damage, int cooldownTicks)
        {
            Id = id;
            Name = name;
            Kind = kind;
            Range = range;
            Radius = radius;
            Damage = damage;
            CooldownTicks = cooldownTicks;
        }
    }

    public static class SkillTable
    {
        public static readonly SkillDef[] All = new SkillDef[]
        {
            new SkillDef(1, "melee", SkillKind.Target, 2.0f, 0.0f, 20, 10),
            new SkillDef(2, "ranged", SkillKind.Target, 12.0f, 0.0f, 25, 60),
            new SkillDef(3, "burst", SkillKind.Area, 0.0f, 4.0f, 40, 160),
        };

        public static bool TryGet(uint id, out SkillDef skill)
        {
            for (int i = 0; i < All.Length; i++)
            {
                if (All[i].Id == id)
                {
                    skill = All[i];
                    return true;
                }
            }
            skill = default(SkillDef);
            return false;
        }
    }
}
