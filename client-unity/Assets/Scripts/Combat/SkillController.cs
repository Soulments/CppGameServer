using System;
using System.Collections.Generic;
using CppGameServer.Protocol;

namespace CppGameServer.Combat
{
    /// <summary>클라이언트가 스킬 사용을 막는 이유 (힌트: 서버가 최종 판정한다).</summary>
    public enum CastBlock
    {
        None,
        CasterDead,
        OnCooldown,
        NeedsTarget,
    }

    /// <summary>
    /// 스킬 요청 전송과 쿨타임 모델. Unity API 에 의존하지 않는 순수 C# 이다.
    ///
    /// 서버 권위 규칙 (docs/protocol.md 8장)
    ///  - 요청마다 새 request_seq 를 쓴다 (1부터, 전송에 성공할 때만 늘어난다). 같은 요청을 다시 보내면 서버가 처리하지 않는다.
    ///  - 쿨타임은 서버 틱으로 센다. 보낸 직후에는 추정한 서버 틱으로 **낙관적으로** 시작하고, SkillResult 로 바로잡는다.
    ///      OK / ON_COOLDOWN : ready_tick 이 항상 우선 (서버가 센 값)
    ///      그 밖의 거부     : 서버는 거부된 요청의 쿨타임을 쓰지 않으므로 낙관적으로 시작한 쿨타임을 원래대로 되돌린다
    ///  - 피해, HP, 사망은 예측하지 않는다. SkillEvent 와 스냅샷으로만 반영한다 (이 클래스는 HP 를 건드리지 않는다).
    ///  - 지연 보상: 요청에 view_tick(내가 대상을 보던 서버 틱)을 담는다. 서버가 상한(4틱)으로 잘라서 판정한다.
    /// </summary>
    public sealed class SkillController
    {
        private const int MaxPending = 64;

        private struct Pending
        {
            public uint SkillId;
            public uint PreviousReadyTick;
        }

        private readonly Func<uint, uint, ulong, uint, bool> _send;
        private readonly Dictionary<uint, uint> _ready = new Dictionary<uint, uint>();   // skill id -> 다시 쓸 수 있는 서버 틱
        private readonly Dictionary<uint, Pending> _pending = new Dictionary<uint, Pending>();
        private readonly Dictionary<SkillResultCode, int> _resultCounts = new Dictionary<SkillResultCode, int>();
        private readonly Dictionary<uint, ISkillCommand> _commands = new Dictionary<uint, ISkillCommand>();
        private uint _lastSeq;

        /// <param name="send">(request_seq, skill_id, target_id, view_tick) 을 서버로 보내고 성공 여부를 돌려준다. 예: lobby.SendSkillRequest</param>
        public SkillController(Func<uint, uint, ulong, uint, bool> send)
        {
            if (send == null) throw new ArgumentNullException("send");
            _send = send;
            foreach (SkillDef skill in SkillTable.All) _commands[skill.Id] = new SkillCommand(skill, this);
        }

        /// <summary>서버가 SkillResult 를 보낼 때마다 (내 요청에 대한 응답).</summary>
        public event Action<SkillResult> ResultReceived;

        public uint LastSeq { get { return _lastSeq; } }
        public int SentCount { get; private set; }
        public int PendingCount { get { return _pending.Count; } }
        public int UnmatchedResultCount { get; private set; }
        public SkillResult LastResult { get; private set; }

        /// <summary>스킬 번호에 해당하는 명령 (없는 번호면 null).</summary>
        public ISkillCommand GetCommand(uint skillId)
        {
            ISkillCommand command;
            return _commands.TryGetValue(skillId, out command) ? command : null;
        }

        public int ResultCount(SkillResultCode code)
        {
            int count;
            return _resultCounts.TryGetValue(code, out count) ? count : 0;
        }

        /// <summary>이 스킬을 다시 쓸 수 있는 서버 틱 (한 번도 쓰지 않았으면 0).</summary>
        public uint ReadyTick(uint skillId)
        {
            uint tick;
            return _ready.TryGetValue(skillId, out tick) ? tick : 0;
        }

        /// <summary>쿨타임이 끝나기까지 남은 틱 수 (0 이면 쓸 수 있음).</summary>
        public uint RemainingTicks(uint skillId, uint serverTick)
        {
            uint ready = ReadyTick(skillId);
            return ready > serverTick ? ready - serverTick : 0;
        }

        /// <summary>클라이언트 쪽 힌트. 서버가 최종 판정하므로 None 이어도 거부될 수 있다.</summary>
        public CastBlock Check(SkillDef skill, SkillContext context)
        {
            if (!context.CasterAlive) return CastBlock.CasterDead;
            if (RemainingTicks(skill.Id, context.EstimatedServerTick) > 0) return CastBlock.OnCooldown;
            if (skill.Kind == SkillKind.Target && context.TargetId == 0) return CastBlock.NeedsTarget;
            return CastBlock.None;
        }

        /// <summary>힌트를 통과하면 요청을 보내고 쿨타임을 낙관적으로 시작한다. 보냈으면 true.</summary>
        public bool Cast(SkillDef skill, SkillContext context)
        {
            if (Check(skill, context) != CastBlock.None) return false;

            uint seq = _lastSeq + 1;
            ulong target = skill.Kind == SkillKind.Target ? context.TargetId : 0;  // 범위 스킬의 대상은 서버가 계산한다
            if (!_send(seq, skill.Id, target, context.ViewTick)) return false;  // 실패하면 번호를 쓰지 않는다

            _lastSeq = seq;
            SentCount++;
            if (_pending.Count >= MaxPending) _pending.Clear();  // 응답이 오지 않는 연결: 무한히 쌓지 않는다
            _pending[seq] = new Pending { SkillId = skill.Id, PreviousReadyTick = ReadyTick(skill.Id) };
            if (context.EstimatedServerTick > 0)
            {
                _ready[skill.Id] = context.EstimatedServerTick + (uint)skill.CooldownTicks;
            }
            return true;
        }

        /// <summary>서버의 SkillResult 를 반영한다 (LobbyClient.SkillResultReceived 에 연결).</summary>
        public void OnResult(SkillResult result)
        {
            _resultCounts[result.Result] = ResultCount(result.Result) + 1;
            LastResult = result;

            Pending pending;
            if (!_pending.TryGetValue(result.RequestSeq, out pending))
            {
                UnmatchedResultCount++;  // 모르는 요청 번호: 상태를 건드리지 않는다
            }
            else
            {
                _pending.Remove(result.RequestSeq);
                switch (result.Result)
                {
                    case SkillResultCode.SkillOk:
                    case SkillResultCode.SkillOnCooldown:
                        _ready[pending.SkillId] = result.ReadyTick;  // 서버가 센 값이 항상 우선
                        break;
                    default:
                        _ready[pending.SkillId] = pending.PreviousReadyTick;  // 거부된 요청은 쿨타임을 쓰지 않는다
                        break;
                }
            }

            var handler = ResultReceived;
            if (handler != null) handler(result);
        }

        /// <summary>재접속 등으로 모든 상태를 지운다. 요청 번호도 1부터 다시 시작한다 (서버도 방 입장 때 초기화한다).</summary>
        public void Reset()
        {
            _lastSeq = 0;
            SentCount = 0;
            _ready.Clear();
            _pending.Clear();
            _resultCounts.Clear();
            UnmatchedResultCount = 0;
            LastResult = null;
        }
    }
}
