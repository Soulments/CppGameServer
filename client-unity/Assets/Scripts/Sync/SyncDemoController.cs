using System.Collections.Generic;
using System.Text;
using CppGameServer.Combat;
using CppGameServer.Network;
using CppGameServer.Protocol;
using UnityEngine;

namespace CppGameServer.Sync
{
    /// <summary>
    /// 이동 동기화 데모. GameNetworkManager 와 **같은 GameObject** 에 붙이면 된다 (씬이나 프리팹이 필요 없다).
    ///
    /// - 입력(WASD/방향키)을 서버에 보낸다. 위치가 아니라 입력을 보낸다.
    /// - 다른 플레이어는 서버 스냅샷을 SnapshotInterpolator 로 보간해서 그린다.
    /// - 내 캐릭터는 usePrediction 이 켜져 있으면 PredictedPlayer(클라이언트 예측 + 서버 보정)로, 꺼져 있으면 다른 플레이어처럼
    ///   서버 스냅샷만으로 그린다. 두 방식을 같은 화면에서 바꿔 가며 입력 반응 속도를 비교할 수 있다 (레거시 Input Manager 가 켜져 있으면 P 키).
    ///
    /// 지연이 없는 로컬 서버에서는 두 방식의 차이가 거의 보이지 않는다. tools/latency_proxy.py 를 서버 앞에 두고
    /// GameNetworkManager 의 포트를 프록시 포트로 바꾸면 차이가 드러난다.
    ///
    /// 전투 (M4): 1/2/3 키로 스킬(melee, ranged, burst)을 쓴다 (레거시 Input Manager 가 켜져 있어야 한다). 단일 대상 스킬의 대상은
    /// 화면에서 가장 가까운 다른 플레이어다. 클라이언트는 요청만 보내고, HP 와 사망은 서버 스냅샷으로만 바뀐다.
    /// 요청에는 화면에 그리고 있는 서버 틱(view_tick)을 담아서 서버가 지연 보상으로 판정하게 한다. 서버의 응답 코드, 쿨타임,
    /// 모든 플레이어의 HP 는 화면 왼쪽 위 글자로 보인다. 사망한 내 캐릭터는 예측 이동을 멈춘다.
    ///
    /// 카메라는 씬의 기본 카메라를 위에서 아래로(예: 위치 (0, 40, 0), 회전 (90, 0, 0)) 두면 아레나([-20, 20])가 보인다.
    /// 클라이언트 2개 확인: 에디터와 빌드를 같이 실행하면 서로 다른 큐브가 보인다.
    /// 주의: Unity 에디터에서 직접 확인하지 못했다. 컴파일은 UnityEngine 스텁으로 검사한다.
    /// </summary>
    [RequireComponent(typeof(GameNetworkManager))]
    public class SyncDemoController : MonoBehaviour
    {
        [SerializeField] private float interpolationDelaySeconds = 0.1f;

        [Tooltip("켜면 내 캐릭터를 클라이언트 예측으로 그리고, 끄면 서버 스냅샷만으로 그린다.")]
        [SerializeField] private bool usePrediction = true;

        [Tooltip("레거시 Input Manager가 꺼진 프로젝트(Input System 패키지만 사용)에서는 이 값으로 이동을 시험한다.")]
#pragma warning disable 0649  // 인스펙터에서 채워지는 필드
        [SerializeField] private Vector2 debugInput;
#pragma warning restore 0649

        private readonly SnapshotInterpolator _interpolator = new SnapshotInterpolator();
        private readonly Dictionary<ulong, GameObject> _views = new Dictionary<ulong, GameObject>();
        private readonly List<PlayerSample> _samples = new List<PlayerSample>();
        private readonly List<ulong> _stale = new List<ulong>();
        private readonly SkillEventTimeline _timeline = new SkillEventTimeline(SnapshotInterpolator.TickSeconds);
        private readonly List<SkillEvent> _due = new List<SkillEvent>();
        private readonly List<string> _log = new List<string>();
        private readonly Dictionary<ulong, uint> _hp = new Dictionary<ulong, uint>();
        private SkillController _skills;
        private bool _sendViewTick = true;
        private bool _myAlive = true;

        private GameNetworkManager _network;
        private LobbyClient _subscribed;
        private PredictedPlayer _predicted;

        private void Awake()
        {
            _network = GetComponent<GameNetworkManager>();
        }

        private void Update()
        {
            EnsureSubscribed();
            if (_subscribed == null) return;  // GameNetworkManager.Start 가 아직 클라이언트를 만들지 않았다

            double now = Time.realtimeSinceStartupAsDouble;

#if ENABLE_LEGACY_INPUT_MANAGER
            if (Input.GetKeyDown(KeyCode.P)) usePrediction = !usePrediction;
#endif

            // 입력은 예측 사용 여부와 상관없이 항상 서버로 보낸다. 예측은 내 캐릭터를 어떻게 그리느냐만 바꾼다.
            Vector2 input = ReadInput();
            _predicted.Update(now, input.x, input.y);
            ReadSkillKeys(now);

            _interpolator.InterpolationDelay = interpolationDelaySeconds;
            if (_interpolator.TrySample(now, _samples))
            {
                ApplySamples();
                ShowDueEvents();
            }
        }

        private void OnDestroy()
        {
            Unsubscribe();
        }

        private void Unsubscribe()
        {
            if (_subscribed == null) return;
            _subscribed.SnapshotReceived -= OnSnapshot;
            _subscribed.SkillResultReceived -= OnSkillResult;
            _subscribed.SkillEventReceived -= OnSkillEvent;
        }

        private void OnGUI()
        {
            if (_subscribed == null) return;
            GUILayout.Label("Sync: " + _interpolator.BufferedCount + " snapshots buffered"
                            + (_interpolator.IsExtrapolating ? " (extrapolating)" : ""));
            GUILayout.Label("My character: " + (usePrediction ? "prediction ON" : "prediction OFF (server snapshots only)")
                            + "  [P to toggle]");
            if (_predicted != null && _predicted.IsInitialized)
            {
                GUILayout.Label("Corrections: " + _predicted.CorrectionCount + " (last " + _predicted.LastCorrection.ToString("F2")
                                + ", max " + _predicted.MaxCorrection.ToString("F2") + "), snaps " + _predicted.SnapCount);
            }

            GUILayout.Label("Skills: [1] melee  [2] ranged  [3] burst   view_tick " + (_sendViewTick ? "ON (lag compensation)" : "OFF")
                            + "   " + (_myAlive ? "" : "DEAD (waiting for respawn)"));
            uint nowTick = _interpolator.EstimateServerTick(Time.realtimeSinceStartupAsDouble);
            var skills = new StringBuilder();
            foreach (SkillDef skill in SkillTable.All)
            {
                uint left = _skills.RemainingTicks(skill.Id, nowTick);
                skills.Append(skill.Name).Append(left == 0 ? ": ready   " : ": " + (left * SnapshotInterpolator.TickSeconds).ToString("F1") + "s   ");
            }
            GUILayout.Label(skills.ToString());
            var hp = new StringBuilder("HP: ");
            foreach (KeyValuePair<ulong, uint> entry in _hp) hp.Append("#").Append(entry.Key).Append("=").Append(entry.Value).Append("  ");
            GUILayout.Label(hp.ToString());
            foreach (string line in _log) GUILayout.Label(line);
        }

        private void EnsureSubscribed()
        {
            LobbyClient lobby = _network.Lobby;
            if (lobby == null || lobby == _subscribed) return;

            Unsubscribe();
            _subscribed = lobby;
            _subscribed.SnapshotReceived += OnSnapshot;
            _subscribed.SkillResultReceived += OnSkillResult;
            _subscribed.SkillEventReceived += OnSkillEvent;
            _predicted = new PredictedPlayer((seq, x, z) => lobby.SendMoveInput(seq, x, z));
            _skills = new SkillController((seq, skill, target, viewTick) => lobby.SendSkillRequest(seq, skill, target, viewTick));
            _interpolator.Clear();
            _timeline.Clear();
        }

        private void OnSkillResult(SkillResult result)
        {
            _skills.OnResult(result);
            AddLog("#" + result.RequestSeq + " skill " + result.SkillId + " -> " + result.Result
                   + " (server tick " + result.Tick + ", view " + result.UsedViewTick + ")");
        }

        // 이벤트는 바로 보여 주지 않고 보간 시간축에 닿을 때까지 기다린다 (SkillEventTimeline 참고).
        private void OnSkillEvent(SkillEvent skillEvent)
        {
            _timeline.Enqueue(skillEvent);
        }

        private void ShowDueEvents()
        {
            _due.Clear();
            _timeline.Drain(_interpolator.RenderTime, _due);
            foreach (SkillEvent e in _due)
            {
                var text = new StringBuilder("tick " + e.Tick + ": #" + e.CasterId + " used skill " + e.SkillId + " ->");
                if (e.Hits.Count == 0) text.Append(" (no hit)");
                foreach (SkillHit hit in e.Hits) text.Append(" #" + hit.TargetId + " -" + hit.Damage + " (hp " + hit.HpAfter + (hit.HpAfter == 0 ? ", defeated" : "") + ")");
                AddLog(text.ToString());
            }
        }

        private void AddLog(string line)
        {
            _log.Add(line);
            if (_log.Count > 6) _log.RemoveAt(0);
        }

        private void ReadSkillKeys(double now)
        {
#if ENABLE_LEGACY_INPUT_MANAGER
            if (Input.GetKeyDown(KeyCode.Alpha1)) TryCast(1, now);
            if (Input.GetKeyDown(KeyCode.Alpha2)) TryCast(2, now);
            if (Input.GetKeyDown(KeyCode.Alpha3)) TryCast(3, now);
#endif
        }

        private void TryCast(uint skillId, double now)
        {
            ISkillCommand command = _skills.GetCommand(skillId);
            if (command == null) return;

            var context = new SkillContext
            {
                TargetId = NearestOtherPlayer(),
                ViewTick = _sendViewTick ? _interpolator.ViewTick : 0,
                EstimatedServerTick = _interpolator.EstimateServerTick(now),
                CasterAlive = _myAlive,
            };
            if (!command.Execute(context)) AddLog("skill " + skillId + " not sent (cooldown, no target or dead)");
        }

        // 화면에 보이는 위치 기준으로 가장 가까운 다른 플레이어 (없으면 0).
        private ulong NearestOtherPlayer()
        {
            ulong me = _network.LocalPlayerId;
            float myX = 0f, myZ = 0f;
            bool found = false;
            foreach (PlayerSample s in _samples)
            {
                if (s.Id != me) continue;
                myX = usePrediction && _predicted.IsInitialized ? _predicted.DisplayX : s.X;
                myZ = usePrediction && _predicted.IsInitialized ? _predicted.DisplayZ : s.Z;
                found = true;
            }
            if (!found) return 0;

            ulong best = 0;
            float bestDistance = float.MaxValue;
            foreach (PlayerSample s in _samples)
            {
                if (s.Id == me || s.Hp == 0) continue;
                float dx = s.X - myX, dz = s.Z - myZ;
                float distance = dx * dx + dz * dz;
                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    best = s.Id;
                }
            }
            return best;
        }

        private void OnSnapshot(WorldSnapshot snapshot)
        {
            var players = new List<SnapshotPlayer>(snapshot.Players.Count);
            ulong me = _network.LocalPlayerId;
            foreach (PlayerSnapshot p in snapshot.Players)
            {
                players.Add(new SnapshotPlayer(p.PlayerId, p.X, p.Z, p.LastInputSeq, p.Hp));
                if (p.PlayerId == me && me != 0)
                {
                    _myAlive = p.Hp > 0;
                    _predicted.OnSnapshot(snapshot.Tick, p.X, p.Z, p.LastInputSeq, _myAlive);  // 내 항목은 예측 보정에도 쓴다 (UDP 면 틱이 건너뛸 수 있다. LobbyClient 가 옛 틱은 이미 걸러 준다)
                }
            }
            // GameClient.Tick() 이 메인 스레드에서 이벤트를 전달하므로, 도착 시각은 그 프레임의 시각이다.
            // 프레임 단위 지터는 SnapshotInterpolator 의 최소 오프셋 필터가 흡수한다.
            _interpolator.AddSnapshot(snapshot.Tick, players, Time.realtimeSinceStartupAsDouble);
        }

        private Vector2 ReadInput()
        {
            Vector2 input = debugInput;
#if ENABLE_LEGACY_INPUT_MANAGER
            input += new Vector2(Input.GetAxisRaw("Horizontal"), Input.GetAxisRaw("Vertical"));
#endif
            return Vector2.ClampMagnitude(input, 1f);
        }

        private void ApplySamples()
        {
            ulong me = _network.LocalPlayerId;
            foreach (PlayerSample s in _samples)
            {
                _hp[s.Id] = s.Hp;  // 화면에 보이는 시각의 HP (위치와 같은 보간 시간축)
                float x = s.X;
                float z = s.Z;
                if (usePrediction && s.Id == me && me != 0 && _predicted.IsInitialized)
                {
                    x = _predicted.DisplayX;
                    z = _predicted.DisplayZ;
                }

                GameObject view;
                if (!_views.TryGetValue(s.Id, out view))
                {
                    view = GameObject.CreatePrimitive(PrimitiveType.Cube);
                    view.name = "Player " + s.Id;
                    _views[s.Id] = view;
                }
                view.transform.position = new Vector3(x, 0.5f, z);
            }

            // 스냅샷에서 사라진(나간) 플레이어의 큐브를 지운다.
            _stale.Clear();
            foreach (KeyValuePair<ulong, GameObject> entry in _views)
            {
                bool present = false;
                foreach (PlayerSample s in _samples)
                {
                    if (s.Id == entry.Key) { present = true; break; }
                }
                if (!present) _stale.Add(entry.Key);
            }
            foreach (ulong id in _stale)
            {
                Destroy(_views[id]);
                _views.Remove(id);
                _hp.Remove(id);
            }
        }
    }
}
