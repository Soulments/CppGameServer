using System.Collections.Generic;
using CppGameServer.Protocol;

namespace CppGameServer.Combat
{
    /// <summary>
    /// SkillEvent 를 위치와 같은 **보간 시간축**에서 보여 주기 위한 대기열. Unity API 에 의존하지 않는 순수 C# 이다.
    ///
    /// 서버는 틱 T 에 시전을 처리하고 그 결과(HP)는 틱 T+1 스냅샷부터 담긴다. 화면은 서버보다 약 100ms 늦은 시각(렌더 시각)을
    /// 그리므로, 이벤트를 받자마자 보여 주면 상대가 아직 이전 위치에 있고 HP 도 그대로인 화면에 타격 효과가 먼저 나온다.
    /// 그래서 이벤트를 쌓아 두었다가 렌더 시각이 효과가 반영되는 틱(T+1)에 닿았을 때 꺼내 쓴다.
    /// 그러면 타격 효과와 HP 변화가 같은 프레임 근처에 나온다.
    /// </summary>
    public sealed class SkillEventTimeline
    {
        private const int MaxQueued = 64;

        private readonly List<SkillEvent> _queue = new List<SkillEvent>();
        private readonly double _tickSeconds;

        public SkillEventTimeline(double tickSeconds)
        {
            _tickSeconds = tickSeconds;
        }

        public int Count { get { return _queue.Count; } }

        /// <summary>이벤트를 대기열에 넣는다 (서버 틱 순서로 유지한다).</summary>
        public void Enqueue(SkillEvent skillEvent)
        {
            int index = _queue.Count;
            while (index > 0 && _queue[index - 1].Tick > skillEvent.Tick) index--;
            _queue.Insert(index, skillEvent);
            if (_queue.Count > MaxQueued) _queue.RemoveAt(0);
        }

        /// <summary>렌더 시각(서버 시각 기준 초)까지 도달한 이벤트를 output 에 추가하고 대기열에서 뺀다. 꺼낸 개수를 돌려준다.</summary>
        public int Drain(double renderTime, List<SkillEvent> output)
        {
            int taken = 0;
            while (_queue.Count > 0 && (_queue[0].Tick + 1) * _tickSeconds <= renderTime)
            {
                output.Add(_queue[0]);
                _queue.RemoveAt(0);
                taken++;
            }
            return taken;
        }

        public void Clear()
        {
            _queue.Clear();
        }
    }
}
