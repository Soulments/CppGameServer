using System.Collections.Generic;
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

            _interpolator.InterpolationDelay = interpolationDelaySeconds;
            if (_interpolator.TrySample(now, _samples))
            {
                ApplySamples();
            }
        }

        private void OnDestroy()
        {
            if (_subscribed != null) _subscribed.SnapshotReceived -= OnSnapshot;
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
        }

        private void EnsureSubscribed()
        {
            LobbyClient lobby = _network.Lobby;
            if (lobby == null || lobby == _subscribed) return;

            if (_subscribed != null) _subscribed.SnapshotReceived -= OnSnapshot;
            _subscribed = lobby;
            _subscribed.SnapshotReceived += OnSnapshot;
            _predicted = new PredictedPlayer((seq, x, z) => lobby.SendMoveInput(seq, x, z));
            _interpolator.Clear();
        }

        private void OnSnapshot(WorldSnapshot snapshot)
        {
            var players = new List<SnapshotPlayer>(snapshot.Players.Count);
            ulong me = _network.LocalPlayerId;
            foreach (PlayerSnapshot p in snapshot.Players)
            {
                players.Add(new SnapshotPlayer(p.PlayerId, p.X, p.Z, p.LastInputSeq));
                if (p.PlayerId == me && me != 0)
                {
                    _predicted.OnSnapshot(snapshot.Tick, p.X, p.Z, p.LastInputSeq);  // 내 항목은 예측 보정에도 쓴다 (빠짐없이, 순서대로)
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
            }
        }
    }
}
