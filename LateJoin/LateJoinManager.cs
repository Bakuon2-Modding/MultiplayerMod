using System;
using System.Collections;
using BakuonOfflinePatch;
using MBakuon;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace PrivateServerMod
{
    // ステアゲ遺跡マルチの「途中参加」を統括する常駐コンポーネント (PrivateServerMod_UI に常駐)。
    //
    //  master 側:
    //    - プレイ中ルームの RoomInfo をチャット "Server" チャンネルへ定期配信
    //      (roomStatus="Matching" + 添字7 にマーカー → バニラのルーム一覧にそのまま載る)
    //    - フロア開始時に BKLJGO シグナルを配信 (待機者への合流トリガ)
    //    - room.IsOpen を維持 (バニラは開始時/マスター交代時に閉じてしまう)
    //    - リザルト突入で掲載を取り下げ (「更に奥へ」で次周回が始まれば自動再開)
    //  参加側:
    //    - 待機状態の管理と待機テキスト表示 (現フロアクリア後の次フロア開始で自動合流)
    //    - 合流失敗 (満室等) 時のリトライ継続
    //  UI (IMGUI):
    //    - ホストのゲーム開始ダイアログ (途中参加許可 / パスワード)
    //    - 参加側のパスワード入力ダイアログ
    //    - 待機中オーバーレイ (文字表示 + キャンセルボタン)
    public class LateJoinManager : MonoBehaviour
    {
        internal static LateJoinManager Instance { get; private set; }

        private const float BroadcastIntervalSec = 10f;
        private const float RegistryLostTimeoutSec = 90f;
        private const float JoinInFlightTimeoutSec = 45f;
        private const int WindowIdStart = 98770;
        private const int WindowIdPassword = 98771;

        // ---- master 配信 ----
        private float broadcastTimer;
        private bool broadcastActive;          // 掲載中か (終了時の取り下げ配信用)
        private string broadcastRoomName = ""; // 取り下げ配信用に保持
        private int lastStateIndex = -1;

        // ---- 待機側 ----
        private bool waiting;
        private string waitingRoomFull = "";
        private bool joinInFlight;
        private float joinInFlightSince;
        private float waitingLastSeen;
        private string waitingNote = "";

        internal bool JoinInFlight { get { return joinInFlight; } }

        // ---- UI ----
        private bool startDialogVisible;
        private bool startDialogAllow = true;
        private string startDialogPass = "";
        private bool passDialogVisible;
        private string passDialogInput = "";
        private string passDialogError = "";
        private LateJoinRoomInfo passDialogTarget;
        private Rect startDialogRect = new Rect(0, 0, 620, 250);
        private Rect passDialogRect = new Rect(0, 0, 460, 190);
        private bool dialogRectInitialized;

        private void Awake()
        {
            Instance = this;
            SceneManager.activeSceneChanged += OnSceneChanged;
        }

        private void OnDestroy()
        {
            SceneManager.activeSceneChanged -= OnSceneChanged;
            if (Instance == this) Instance = null;
        }

        private void OnSceneChanged(Scene from, Scene to)
        {
            // マッチングルームを離れたら開始ダイアログは閉じる
            startDialogVisible = false;
            if (to.name.Contains("Title"))
            {
                // タイトルへ戻った = 切断/終了。待機はすべて解除する。
                waiting = false;
                joinInFlight = false;
                passDialogVisible = false;
                LateJoinState.PendingActive = false;
            }
        }

        private void Update()
        {
            if (!OnlineMode.IsActive)
            {
                if (waiting || joinInFlight)
                {
                    waiting = false;
                    joinInFlight = false;
                    LateJoinState.PendingActive = false;
                }
                broadcastActive = false;
                return;
            }
            float now = Time.realtimeSinceStartup;
            LateJoinState.PruneRegistry(now);
            UpdateMasterBroadcast();
            UpdateWaiting(now);
        }

        // ================= master 側: プレイ中ルームの掲載維持 =================

        private void UpdateMasterBroadcast()
        {
            SuteageIsekiController ctrl = SuteageIsekiController.Instance;
            bool eligible = ctrl != null
                && ctrl.playerData != null
                && ctrl.playerData.playType == SuteagePlayerDataProperty.enumPlayType.MULTIPLAY
                && PhotonNetwork.inRoom
                && PhotonNetwork.isMasterClient
                && LateJoinState.IsAllowedByRoomProps();

            if (eligible)
            {
                int state = ctrl.currentStateIndex;
                if (state == 5)
                {
                    // リザルト中は募集を取り下げる (IsOpen はバニラが閉じる)。
                    // 「更に奥へ」で次のフロアが始まれば Start 側から再開される。
                    if (broadcastActive)
                    {
                        broadcastActive = false;
                        PublishRoomInfo(ctrl, "");
                    }
                    lastStateIndex = state;
                    return;
                }
                lastStateIndex = state;
                broadcastActive = true;
                broadcastRoomName = PhotonNetwork.room.Name;

                // バニラがゲーム開始/マスター交代/離脱処理などで閉じても開け直す
                if (!PhotonNetwork.room.IsOpen) PhotonNetwork.room.IsOpen = true;

                broadcastTimer -= Time.deltaTime;
                if (broadcastTimer <= 0f)
                {
                    broadcastTimer = BroadcastIntervalSec;
                    PublishRoomInfo(ctrl, "Matching");
                }
            }
            else
            {
                if (broadcastActive)
                {
                    // マイホーム帰還などで掲載が終わった → 取り下げを配信 (ルーム外でも chat で送れる)
                    broadcastActive = false;
                    PublishRemoval(broadcastRoomName);
                }
                broadcastTimer = 0f; // 次にプレイ中になったら即配信
                lastStateIndex = -1;
            }
        }

        private ExitGames.Client.Photon.Chat.ChatClient ChatClientOrNull()
        {
            PhotonChatManager mgr = SingletonMonoBehaviour<PhotonChatManager>.Instance;
            if (mgr == null || mgr.chatClient == null || !mgr.chatClient.CanChat) return null;
            if (!mgr.chatClient.CanChatInChannel("Server")) return null;
            return mgr.chatClient;
        }

        // バニラの MatchingRoomController.SendRoomInformation と同型の RoomInfo を配信する。
        // roomStatus="Matching" にすることでバニラのルーム一覧/参加ガードをそのまま通し、
        // 添字7 のマーカーで MOD 同士が「プレイ中の途中参加可ルーム」と識別する。
        private void PublishRoomInfo(SuteageIsekiController ctrl, string status)
        {
            try
            {
                GameManager gm = SingletonMonoBehaviour<GameManager>.Instance;
                if (gm == null || gm.isGuestLogined || PhotonNetwork.room == null) return;
                var chat = ChatClientOrNull();
                if (chat == null) return;

                string baseGameName = (gm.matchingRoomData != null && !string.IsNullOrEmpty(gm.matchingRoomData.gameName))
                    ? gm.matchingRoomData.gameName : "ステアゲイル遺跡";
                int dispFloor = ctrl.playerData.currentFloor + gm.appendSuteageFloor;
                string marker = "";
                if (status == "Matching")
                {
                    string passHash = (PhotonNetwork.room.customProperties[LateJoinState.PropPass] as string) ?? "";
                    marker = LateJoinState.BuildMarker(
                        passHash,
                        ctrl.playerData.currentFloor,
                        dispFloor,
                        ctrl.currentStateIndex,
                        Application.loadedLevelName,
                        gm.currentSuteageSeed,
                        DungeonName(gm),
                        ctrl.playerData.currentSelectGoalID,
                        gm.appendSuteageFloor);
                }
                string displayName = baseGameName + "(プレイ中:" + dispFloor + "階)"
                    + (string.IsNullOrEmpty(PhotonNetwork.room.customProperties[LateJoinState.PropPass] as string) ? "" : "【鍵】");

                string[] message = new string[10]
                {
                    "RoomInfo",
                    PhotonNetwork.room.Name,
                    PhotonNetwork.room.PlayerCount.ToString(),
                    PhotonNetwork.room.MaxPlayers.ToString(),
                    Application.loadedLevelName,
                    displayName,
                    status,
                    marker,
                    gm.userID,
                    gm.playerName
                };
                chat.PublishMessage("Server", message);
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[LateJoin] PublishRoomInfo failed: " + ex.Message);
            }
        }

        // ルームを離れた後の掲載取り下げ (roomStatus="" で一覧から消える)
        private void PublishRemoval(string roomNameFull)
        {
            try
            {
                GameManager gm = SingletonMonoBehaviour<GameManager>.Instance;
                if (gm == null || string.IsNullOrEmpty(roomNameFull)) return;
                var chat = ChatClientOrNull();
                if (chat == null) return;
                string[] message = new string[10]
                {
                    "RoomInfo", roomNameFull, "0", "0", "Suteage_System",
                    "ステアゲイル遺跡", "", "", gm.userID, gm.playerName
                };
                chat.PublishMessage("Server", message);
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[LateJoin] PublishRemoval failed: " + ex.Message);
            }
        }

        private static string DungeonName(GameManager gm)
        {
            if (!string.IsNullOrEmpty(gm.currentSuteageDungeonMasterDataPropertyName))
                return gm.currentSuteageDungeonMasterDataPropertyName;
            return gm.resumeSuteageDungeonMasterDataPropertyName ?? "";
        }

        // master がフロア開始 (SuteageIsekiController.Start) するたびに呼ばれる。
        //  - 待機者への合流トリガ (BKLJGO) を配信
        //  - 途中参加者が入室時に読む同期用ルームプロパティを更新
        //  - リザルトで閉じられた room.IsOpen を開け直す
        internal void PublishFloorStart(SuteageIsekiController ctrl)
        {
            try
            {
                GameManager gm = SingletonMonoBehaviour<GameManager>.Instance;
                if (gm == null || PhotonNetwork.room == null) return;

                // 入室時スナップショットで確実に読めるよう、シード等をルームプロパティへ
                // (loadedLevelName と同じタイミングで master が毎フロア更新する)
                var props = new ExitGames.Client.Photon.Hashtable();
                props[LateJoinState.PropFloor] = ctrl.playerData.currentFloor;
                props[LateJoinState.PropGoal] = ctrl.playerData.currentSelectGoalID;
                props[LateJoinState.PropAppend] = gm.appendSuteageFloor;
                props[LateJoinState.PropSeed] = gm.currentSuteageSeed;
                props[LateJoinState.PropDungeon] = DungeonName(gm);
                PhotonNetwork.room.SetCustomProperties(props);

                if (!PhotonNetwork.room.IsOpen) PhotonNetwork.room.IsOpen = true;
                broadcastTimer = 0f; // 次の Update で即 RoomInfo を配信

                var chat = ChatClientOrNull();
                if (chat == null) return;
                string[] msg = new string[8]
                {
                    "BKLJGO",
                    PhotonNetwork.room.Name,
                    Application.loadedLevelName,
                    ctrl.playerData.currentFloor.ToString(),
                    ctrl.playerData.currentSelectGoalID.ToString(),
                    gm.appendSuteageFloor.ToString(),
                    gm.currentSuteageSeed.ToString(),
                    DungeonName(gm)
                };
                chat.PublishMessage("Server", msg);
                LogHelper.LogInfo("[LateJoin] フロア開始シグナル配信: " + Application.loadedLevelName
                    + " floor=" + ctrl.playerData.currentFloor + " append=" + gm.appendSuteageFloor);
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[LateJoin] PublishFloorStart failed: " + ex.Message);
            }
        }

        // ================= 参加側: 待機と合流 =================

        private void UpdateWaiting(float now)
        {
            if (joinInFlight && now - joinInFlightSince > JoinInFlightTimeoutSec)
            {
                joinInFlight = false;
                LateJoinState.PendingActive = false;
                waitingNote = "合流がタイムアウトしました。次のフロア開始を待ちます";
            }
            if (!waiting || joinInFlight) return;

            LateJoinRoomInfo info;
            if (LateJoinState.Registry.TryGetValue(waitingRoomFull, out info))
            {
                waitingLastSeen = info.lastSeenRealtime;
            }
            if (now - waitingLastSeen > RegistryLostTimeoutSec)
            {
                CancelWaiting("ルームの情報が途絶えたため、途中参加の待機を解除しました");
            }
        }

        internal void StartWaiting(LateJoinRoomInfo info)
        {
            waiting = true;
            waitingRoomFull = info.roomNameFull;
            waitingLastSeen = Time.realtimeSinceStartup;
            waitingNote = "";
            GameManager gm = SingletonMonoBehaviour<GameManager>.Instance;
            if (gm != null)
            {
                gm.ShowSystemMessage("ステアゲイル遺跡への途中参加を予約しました。次のフロア開始時に自動で合流します");
            }
            LogHelper.LogInfo("[LateJoin] 待機開始: " + waitingRoomFull);
        }

        private void CancelWaiting(string message)
        {
            waiting = false;
            joinInFlight = false;
            LateJoinState.PendingActive = false;
            waitingNote = "";
            if (!string.IsNullOrEmpty(message))
            {
                GameManager gm = SingletonMonoBehaviour<GameManager>.Instance;
                if (gm != null) gm.ShowSystemMessage(message);
            }
            LogHelper.LogInfo("[LateJoin] 待機解除");
        }

        // "Server" チャンネルで BKLJGO (フロア開始シグナル) を受信したとき呼ばれる。
        // 待機中の対象ルームなら、シード等をセットして入室を開始する。
        internal void OnFloorStartSignal(string[] a)
        {
            if (!waiting || joinInFlight) return;
            if (a == null || a.Length < 8) return;
            if (a[1] != waitingRoomFull) return;

            GameManager gm = SingletonMonoBehaviour<GameManager>.Instance;
            PUNController pun = SingletonMonoBehaviour<PUNController>.Instance;
            if (gm == null || pun == null) return;

            // バトル中・待合所・別の遺跡内などからの強制移動は避け、平和なシーンでのみ合流する。
            // 見送っても待機は継続され、次のフロア開始シグナルで再試行される。
            string lvl = Application.loadedLevelName;
            bool safePlace = lvl.StartsWith("Home") || lvl.StartsWith("City_") || lvl.StartsWith("MMOField");
            if (!safePlace)
            {
                waitingNote = "現在の場所からは合流できません。ホーム等に戻ると次のフロア開始時に合流します";
                return;
            }

            try
            {
                int floor = int.Parse(a[3]);
                int goal = int.Parse(a[4]);
                int append = int.Parse(a[5]);
                int seed = int.Parse(a[6]);
                string dungeon = a[7];

                // 切断からの復帰 (同じダンジョンの playerData が手元に残っている) なら
                // 手持ちアイテムを温存し、抽選リストだけ現在のシードで再生成させる。
                // これは本編の周回処理 (isForceInitializeSuteagePlayerData) と同じ仕組み。
                SuteagePlayerDataProperty pd = gm.GetComponent<SuteagePlayerDataProperty>();
                bool keepItems = pd != null
                    && pd.playType == SuteagePlayerDataProperty.enumPlayType.MULTIPLAY
                    && pd.suteageDungeonMasterDataProperty != null
                    && !string.IsNullOrEmpty(dungeon)
                    && dungeon.EndsWith(pd.suteageDungeonMasterDataProperty.name);
                if (keepItems)
                {
                    gm.isForceInitializeSuteagePlayerData = true;
                    LogHelper.LogInfo("[LateJoin] 既存の遺跡データを検出 → アイテム温存で復帰します");
                }
                else
                {
                    gm.ClearSuteageData();
                }

                gm.currentSuteageSeed = seed;
                gm.currentSuteageDungeonMasterDataPropertyName = dungeon;
                gm.currentSuteagePlayType = SuteagePlayerDataProperty.enumPlayType.MULTIPLAY;
                gm.appendSuteageFloor = append;
                LateJoinState.PendingFloor = floor;
                LateJoinState.PendingGoalID = goal;
                LateJoinState.PendingActive = true;

                joinInFlight = true;
                joinInFlightSince = Time.realtimeSinceStartup;
                waitingNote = "";

                string stripped = a[1].Replace(":" + gm.gameVersion, "");
                LogHelper.LogInfo("[LateJoin] 合流開始: room=" + stripped + " scene=" + a[2]
                    + " floor=" + floor + " goal=" + goal + " append=" + append + " seed=" + seed);
                // loadSceneName="" で入室 → バニラの復帰経路がルームプロパティ
                // loadedLevelName から現在フロアのシーンをロードする
                pun.StartJoinRoom(stripped, "", PUNController.roomType.INSTANCE);
            }
            catch (Exception ex)
            {
                joinInFlight = false;
                LateJoinState.PendingActive = false;
                LogHelper.LogError("[LateJoin] OnFloorStartSignal failed: " + ex);
            }
        }

        // 合流に成功してステアゲシーンの Start まで到達した (Start Postfix から呼ばれる)
        internal void NotifyJoinedSuteage()
        {
            joinInFlight = false;
            if (waiting)
            {
                waiting = false;
                GameManager gm = SingletonMonoBehaviour<GameManager>.Instance;
                if (gm != null) gm.ShowSystemMessage("ステアゲイル遺跡に途中参加しました！");
            }
            waitingNote = "";
        }

        // 入室失敗 (OnPhotonJoinRoomFailed Prefix から呼ばれる)
        internal void OnJoinFailed(int code)
        {
            joinInFlight = false;
            LateJoinState.PendingActive = false;
            GameManager gm = SingletonMonoBehaviour<GameManager>.Instance;
            if (code == 32765 || code == 32764)
            {
                // 満室 / 締切 → 待機は継続 (部屋主の /limit や次周回の再開で合流できる)
                waitingNote = (code == 32765)
                    ? "満室のため合流できませんでした。枠が空くのを待っています"
                    : "締切状態のため合流できませんでした。次のフロア開始を待ちます";
                if (gm != null && code == 32765)
                {
                    gm.ShowSystemMessage("満室のため合流できませんでした。部屋主が /limit で枠を増やすと次のフロアで合流できます");
                }
            }
            else
            {
                waiting = false;
                if (gm != null) gm.ShowSystemMessage("途中参加に失敗しました (code=" + code + ")。待機を解除します");
            }
            LogHelper.LogInfo("[LateJoin] 合流失敗: code=" + code + " waiting継続=" + waiting);
        }

        // 合流後のステート同期 (master に現在ステートを問い合わせる)
        internal void BeginStateSync()
        {
            StartCoroutine(StateSyncCoroutine());
        }

        private IEnumerator StateSyncCoroutine()
        {
            // シーンロード完了 (メッセージキュー再開) を待つ
            float waited = 0f;
            while (!PhotonNetwork.isMessageQueueRunning && waited < 15f)
            {
                waited += Time.deltaTime;
                yield return null;
            }
            yield return new WaitForSeconds(0.5f);
            for (int i = 0; i < 5; i++)
            {
                SuteageIsekiController ctrl = SuteageIsekiController.Instance;
                if (ctrl == null || !PhotonNetwork.inRoom || PhotonNetwork.isMasterClient) yield break;
                if (ctrl.currentStateIndex != 0) yield break; // 通常の RPC で追いついた
                LateJoinSync.RequestState();
                yield return new WaitForSeconds(2f);
            }
        }

        // ================= UI (IMGUI) =================

        internal void OpenStartDialog()
        {
            startDialogAllow = true;
            startDialogPass = "";
            dialogRectInitialized = false;
            startDialogVisible = true;
        }

        internal void OpenPasswordPrompt(LateJoinRoomInfo info)
        {
            passDialogTarget = info;
            passDialogInput = "";
            passDialogError = "";
            dialogRectInitialized = false;
            passDialogVisible = true;
        }

        private void OnGUI()
        {
            if (!OnlineMode.IsActive) return;

            float scale = Screen.height / 1080f;
            GUI.matrix = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, new Vector3(scale, scale, 1f));
            float vw = Screen.width / scale;
            float vh = Screen.height / scale;

            if (waiting || joinInFlight) DrawWaitingOverlay(vw);

            if (startDialogVisible || passDialogVisible)
            {
                var prevBg = GUI.backgroundColor;
                var prevContent = GUI.contentColor;
                var prevGuiColor = GUI.color;
                GUI.backgroundColor = new Color(0.08f, 0.08f, 0.12f, 1f);
                GUI.contentColor = Color.white;

                if (startDialogVisible)
                {
                    if (!dialogRectInitialized)
                    {
                        startDialogRect.x = (vw - startDialogRect.width) / 2f;
                        startDialogRect.y = (vh - startDialogRect.height) / 2f;
                        dialogRectInitialized = true;
                    }
                    GUI.color = new Color(0f, 0f, 0f, 0.92f);
                    GUI.DrawTexture(startDialogRect, Texture2D.whiteTexture);
                    GUI.color = prevGuiColor;
                    startDialogRect = GUILayout.Window(WindowIdStart, startDialogRect, DrawStartDialog, "ステアゲイル遺跡 マルチプレイ開始");
                }
                if (passDialogVisible)
                {
                    if (!dialogRectInitialized)
                    {
                        passDialogRect.x = (vw - passDialogRect.width) / 2f;
                        passDialogRect.y = (vh - passDialogRect.height) / 2f;
                        dialogRectInitialized = true;
                    }
                    GUI.color = new Color(0f, 0f, 0f, 0.92f);
                    GUI.DrawTexture(passDialogRect, Texture2D.whiteTexture);
                    GUI.color = prevGuiColor;
                    passDialogRect = GUILayout.Window(WindowIdPassword, passDialogRect, DrawPasswordDialog, "パスワード付きルーム");
                }

                GUI.backgroundColor = prevBg;
                GUI.contentColor = prevContent;
                GUI.color = prevGuiColor;
            }
        }

        private void DrawWaitingOverlay(float vw)
        {
            const float w = 680f;
            float x = (vw - w) / 2f;
            float y = 64f;

            LateJoinRoomInfo info;
            LateJoinState.Registry.TryGetValue(waitingRoomFull, out info);

            string line2;
            if (joinInFlight)
            {
                line2 = "合流中…";
            }
            else if (info != null)
            {
                string stateText;
                switch (info.stateIndex)
                {
                    case 4: stateText = "扉前に集合中"; break;
                    case 3: stateText = "全滅…"; break;
                    case 5: stateText = "リザルト中"; break;
                    default: stateText = "攻略中"; break;
                }
                line2 = "部屋主: " + info.ownerPlayerName + " ／ 現在 " + info.displayFloor + "階 (" + stateText + ") "
                    + info.currentPlayers + "/" + info.maxPlayers + "人";
            }
            else
            {
                line2 = "ルーム情報を待っています…";
            }

            var prevColor = GUI.color;
            GUI.color = new Color(0f, 0f, 0f, 0.75f);
            GUI.DrawTexture(new Rect(x, y, w, 108f), Texture2D.whiteTexture);
            GUI.color = prevColor;

            var style = new GUIStyle(GUI.skin.label);
            style.alignment = TextAnchor.MiddleCenter;
            style.fontSize = 20;
            GUI.Label(new Rect(x, y + 6f, w, 26f), "【ステアゲイル遺跡 途中参加 待機中】", style);
            style.fontSize = 16;
            GUI.Label(new Rect(x, y + 34f, w, 22f), line2, style);
            GUI.Label(new Rect(x, y + 56f, w, 22f),
                string.IsNullOrEmpty(waitingNote) ? "現在のフロアがクリアされ、次のフロアが始まると自動で合流します" : waitingNote,
                style);

            if (!joinInFlight)
            {
                if (GUI.Button(new Rect(x + w / 2f - 70f, y + 80f, 140f, 24f), "待機をやめる"))
                {
                    CancelWaiting("途中参加の待機を解除しました");
                }
            }
        }

        private void DrawStartDialog(int id)
        {
            GUILayout.Space(8);
            startDialogAllow = GUILayout.Toggle(startDialogAllow, " 途中参加を許可する");
            GUILayout.Label("許可すると、ゲーム開始後もルーム一覧に「プレイ中」として表示され、\nフロアの切り替わりのタイミングで他のプレイヤーが合流できます。\n(通信落ちした参加者の復帰もこの仕組みを使います)");
            GUILayout.Space(6);
            if (startDialogAllow)
            {
                GUILayout.BeginHorizontal();
                GUILayout.Label("パスワード (空欄 = なし): ", GUILayout.ExpandWidth(false));
                startDialogPass = GUILayout.PasswordField(startDialogPass, '*', 32, GUILayout.Width(240));
                GUILayout.EndHorizontal();
            }
            GUILayout.FlexibleSpace();
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("ゲーム開始", GUILayout.Height(34)))
            {
                startDialogVisible = false;
                ConfirmStart();
            }
            if (GUILayout.Button("キャンセル", GUILayout.Height(34), GUILayout.Width(140)))
            {
                startDialogVisible = false;
            }
            GUILayout.EndHorizontal();
            GUI.DragWindow(new Rect(0, 0, startDialogRect.width, 20));
        }

        private void ConfirmStart()
        {
            try
            {
                LateJoinState.HostAllow = startDialogAllow;
                LateJoinState.HostPassHash = startDialogAllow ? LateJoinState.Hash(startDialogPass.Trim()) : "";
                MatchingRoomController mrc = SingletonMonoBehaviour<MatchingRoomController>.Instance;
                if (mrc == null) return;
                LateJoinState.StartConfirmed = true;
                try
                {
                    mrc.GotoNextScene();
                }
                finally
                {
                    LateJoinState.StartConfirmed = false;
                }
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[LateJoin] ConfirmStart failed: " + ex);
            }
        }

        private void DrawPasswordDialog(int id)
        {
            GUILayout.Space(8);
            GUILayout.Label("このルームはパスワードが設定されています。");
            GUILayout.BeginHorizontal();
            GUILayout.Label("パスワード: ", GUILayout.ExpandWidth(false));
            passDialogInput = GUILayout.PasswordField(passDialogInput, '*', 32, GUILayout.Width(220));
            GUILayout.EndHorizontal();
            if (!string.IsNullOrEmpty(passDialogError))
            {
                var prev = GUI.contentColor;
                GUI.contentColor = new Color(1f, 0.55f, 0.55f);
                GUILayout.Label(passDialogError);
                GUI.contentColor = prev;
            }
            GUILayout.FlexibleSpace();
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("参加待機する", GUILayout.Height(32)))
            {
                if (passDialogTarget != null && LateJoinState.Hash(passDialogInput.Trim()) == passDialogTarget.passHash)
                {
                    passDialogVisible = false;
                    StartWaiting(passDialogTarget);
                }
                else
                {
                    passDialogError = "パスワードが違います";
                }
            }
            if (GUILayout.Button("キャンセル", GUILayout.Height(32), GUILayout.Width(130)))
            {
                passDialogVisible = false;
            }
            GUILayout.EndHorizontal();
            GUI.DragWindow(new Rect(0, 0, passDialogRect.width, 20));
        }
    }
}
