using CppGameServer.Protocol;

namespace CppGameServer.Combat
{
    /// <summary>스킬을 쓰는 시점의 클라이언트 상태. 힌트 계산과 요청 전송에 쓴다.</summary>
    public struct SkillContext
    {
        /// <summary>단일 대상 스킬의 대상 (범위 스킬은 쓰지 않는다: 서버가 피해자를 계산한다).</summary>
        public ulong TargetId;

        /// <summary>내가 대상을 보고 있는 서버 틱 (SnapshotInterpolator.ViewTick). 0 이면 지연 보상 없이 요청한다.</summary>
        public uint ViewTick;

        /// <summary>지금 서버 틱의 추정값 (SnapshotInterpolator.EstimateServerTick). 쿨타임을 낙관적으로 시작하는 데만 쓴다.</summary>
        public uint EstimatedServerTick;

        /// <summary>내 캐릭터가 살아 있는가 (마지막으로 받은 스냅샷의 HP 가 0 보다 큰가).</summary>
        public bool CasterAlive;
    }

    /// <summary>
    /// 스킬 사용 명령. 샌드박스의 RPG ISkillCommand { CanExecute; Execute } 와 같은 모양이지만 의미가 다르다.
    ///  - CanExecute: 쿨타임 UI 와 입력 안내용 **힌트**다. 서버가 최종 판정하므로 true 여도 거부될 수 있다.
    ///  - Execute: 로컬 효과를 내는 대신 SkillRequest 를 서버로 **전송**한다. 피해와 HP 는 서버 이벤트로만 바뀐다.
    /// </summary>
    public interface ISkillCommand
    {
        uint SkillId { get; }
        bool CanExecute(SkillContext context);

        /// <summary>요청을 서버로 보냈으면 true (CanExecute 가 false 이거나 전송에 실패하면 false).</summary>
        bool Execute(SkillContext context);
    }

    /// <summary>SkillController 에 위임하는 ISkillCommand 구현.</summary>
    public sealed class SkillCommand : ISkillCommand
    {
        private readonly SkillDef _skill;
        private readonly SkillController _controller;

        public SkillCommand(SkillDef skill, SkillController controller)
        {
            _skill = skill;
            _controller = controller;
        }

        public uint SkillId { get { return _skill.Id; } }

        public bool CanExecute(SkillContext context)
        {
            return _controller.Check(_skill, context) == CastBlock.None;
        }

        public bool Execute(SkillContext context)
        {
            return _controller.Cast(_skill, context);
        }
    }
}
