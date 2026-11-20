using System;
using System.Collections;
using System.Collections.Generic;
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
        private const float ResultPauseTimeoutSec = 300f; // リザルト中は長めに待つ (雑談等で伸びる)
        private const float JoinInFlightTimeoutSec = 45f;
        private const string NotePausedAtResult = "リザルト中のため待機します。メンバーが「更に奥へ」で続行すると自動で合流します";
        private const string NoteFullRoom = "満室のため待機します。部屋主が /limit で枠を増やす(または誰かが抜ける)と自動で合流します";
        private const string NoteResultTransition = "リザルトへ移行中のため待機します";
        private const string NoteUnsafePlace = "今いる場所からは合流できません。ホーム等に戻ると自動で合流します";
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
        private bool pausedAtResult; // 待機対象がリザルト中 (掲載一時取り下げ) か

        internal bool JoinInFlight { get { return joinInFlight; } }

        // ---- UI ----
        // ダイアログはゲーム内uGUI流用版 (yesNoDialog複製+チャット入力欄複製)。
        // 構築に失敗した場合のみ従来の IMGUI (OnGUI) にフォールバックする。
        // 待機状況の表示はシステムメッセージのみ (オーバーレイは廃止・2026-08-19)。
        private readonly LateJoinUi ui = new LateJoinUi();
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
            ui.HideAll(); // 待機オーバーレイは待機継続中なら次の Update で再表示される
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
                ui.HideAll();
                return;
            }
            float now = Time.realtimeSinceStartup;
            LateJoinState.PruneRegistry(now);
            UpdateMasterBroadcast();
            UpdateWaiting(now);
        }

        // 待機状況の通知はシステムメッセージ (チャット欄) のみで行う。
        // waitingNote は「最後に通知した理由」の記録で、同じ理由を繰り返し
        // 通知しないためのデデュープに使う (10秒毎の掲載更新でのスパム防止)。
        private void SetWaitingNote(string note)
        {
            if (waitingNote == note) return;
            waitingNote = note;
            if (!string.IsNullOrEmpty(note))
            {
                GameManager gm = SingletonMonoBehaviour<GameManager>.Instance;
                if (gm != null) gm.ShowSystemMessage(note);
            }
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
                    // リザルト中は募集を一時取り下げる (IsOpen はバニラが閉じる)。
                    // 「更に奥へ」で次のフロアが始まれば Start 側から再開される。
                    // BKLJPAUSE マーカー付きで配信し、待機側は「解散」でなく「一時停止」と
                    // 解釈して待機を継続する。broadcastActive は維持する (リザルトから
                    // そのまま解散した場合の取り下げ配信を else 側で出せるように)。
                    if (broadcastActive && lastStateIndex != 5)
                    {
                        PublishRoomInfo(ctrl, "", resultPause: true);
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
        private void PublishRoomInfo(SuteageIsekiController ctrl, string status, bool resultPause = false)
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
                string marker = resultPause ? "BKLJPAUSE" : "";
                if (status == "Matching")
                {
                    string passHash = (PhotonNetwork.room.customProperties[LateJoinState.PropPass] as string) ?? "";
                    bool isBoss = ctrl.currentSuteageMapData != null && ctrl.currentSuteageMapData.isBoss;
                    marker = LateJoinState.BuildMarker(
                        passHash,
                        ctrl.playerData.currentFloor,
                        dispFloor,
                        ctrl.currentStateIndex,
                        Application.loadedLevelName,
                        gm.currentSuteageSeed,
                        DungeonName(gm),
                        ctrl.playerData.currentSelectGoalID,
                        gm.appendSuteageFloor,
                        isBoss);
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
                SetWaitingNote("合流がタイムアウトしました。次の機会に再試行します");
            }
            if (!waiting || joinInFlight) return;

            LateJoinRoomInfo info;
            if (LateJoinState.Registry.TryGetValue(waitingRoomFull, out info))
            {
                waitingLastSeen = info.lastSeenRealtime;
            }
            // リザルト中 (一時取り下げ) は配信が止まるため、タイムアウトを長めにとる
            float timeout = pausedAtResult ? ResultPauseTimeoutSec : RegistryLostTimeoutSec;
            if (now - waitingLastSeen > timeout)
            {
                CancelWaiting("ルームの情報が途絶えたため、途中参加の待機を解除しました");
            }
        }

        // 待機対象ルームの通常掲載を受信した (プレイ中の定期配信、約10秒毎)。
        // 満室/ボス戦/リザルトで待機していた場合の自動再試行トリガを兼ね、
        // 待機理由の表示も最新の状況へ更新する (満室→ボス戦中 等の変化を反映)。
        internal void OnRoomListed(string roomNameFull)
        {
            if (!waiting || roomNameFull != waitingRoomFull) return;
            pausedAtResult = false; // 通常掲載がある = リザルトではない
            if (joinInFlight) return;
            LateJoinRoomInfo info;
            if (!LateJoinState.Registry.TryGetValue(roomNameFull, out info)) return;
            string reason = GetWaitReason(info);
            if (reason != null)
            {
                SetWaitingNote(reason); // 理由が変わったときだけ通知される
                return;
            }
            waitingNote = "";
            TryJoinNow(info.roomNameFull, info.floor, info.goalID, info.append, info.seed, info.dungeonName);
        }

        // 待機対象ルームの掲載取り下げを受信した。
        // isPause=true はリザルト突入 (続行の可能性あり) → 待機継続。
        // isPause=false は解散 (メンバーが遺跡を離れた) → 即時キャンセル。
        internal void OnRoomRemoved(string roomNameFull, bool isPause)
        {
            if (!waiting || joinInFlight) return;
            if (roomNameFull != waitingRoomFull) return;
            if (isPause)
            {
                pausedAtResult = true;
                waitingLastSeen = Time.realtimeSinceStartup; // ここから長めのタイムアウトで待つ
                SetWaitingNote(NotePausedAtResult);
                LogHelper.LogInfo("[LateJoin] 待機対象がリザルト突入 → 続行を待ちます");
            }
            else
            {
                CancelWaiting("ルームが解散したため、途中参加の待機を解除しました");
            }
        }

        // 今すぐ参加できるかを判定し、できない場合は待機理由 (オーバーレイ表示文) を返す。
        //   合流可: 攻略中 (ボス戦含む)・扉前集合中など、プレイ中は常時
        //   待機:   満室 / 全滅→リザルト移行中 / リザルト中
        // ボス戦中も合流可: 多段変身は「次形態モブの InstantiateSceneObject」(キャッシュされる)
        // で実装されており、途中入室でも現在形態が正しく再現されると確認済み
        // (SuteageIsekiController.AppearBossMobFireDragon / isWaveBoss は常時シリアライズ)。
        private static string GetWaitReason(LateJoinRoomInfo info)
        {
            if (info.stateIndex == 5) return NotePausedAtResult;
            if (info.currentPlayers >= info.maxPlayers) return NoteFullRoom;
            if (info.stateIndex == 3) return NoteResultTransition;
            return null;
        }

        // ルーム一覧から選択された (パスワード確認済み)。
        // 参加可能なら即時合流し、満室/ボス戦中/リザルト中なら待機して自動再試行する。
        internal void BeginJoinOrWait(LateJoinRoomInfo info)
        {
            waiting = true;
            waitingRoomFull = info.roomNameFull;
            waitingLastSeen = Time.realtimeSinceStartup;
            waitingNote = "";
            pausedAtResult = false;
            GameManager gm = SingletonMonoBehaviour<GameManager>.Instance;
            LogHelper.LogInfo("[LateJoin] 参加要求: " + waitingRoomFull
                + " (" + info.currentPlayers + "/" + info.maxPlayers
                + " state=" + info.stateIndex + " boss=" + info.isBoss + ")");

            string reason = GetWaitReason(info);
            if (reason != null)
            {
                pausedAtResult = (info.stateIndex == 5);
                SetWaitingNote(reason);
                if (gm != null) gm.ShowSystemMessage("(もう一度この部屋を選ぶと待機を解除できます)");
                return;
            }
            TryJoinNow(info.roomNameFull, info.floor, info.goalID, info.append, info.seed, info.dungeonName);
        }

        // 待機中の対象ルームか (一覧から同じ部屋を再選択したときの解除判定に使う)
        internal bool IsWaitingFor(string roomNameFull)
        {
            return waiting && !joinInFlight && waitingRoomFull == roomNameFull;
        }

        internal void CancelWaitingByUser()
        {
            CancelWaiting("途中参加の待機を解除しました");
        }

        private void CancelWaiting(string message)
        {
            waiting = false;
            joinInFlight = false;
            LateJoinState.PendingActive = false;
            waitingNote = "";
            pausedAtResult = false;
            if (!string.IsNullOrEmpty(message))
            {
                GameManager gm = SingletonMonoBehaviour<GameManager>.Instance;
                if (gm != null) gm.ShowSystemMessage(message);
            }
            LogHelper.LogInfo("[LateJoin] 待機解除");
        }

        // "Server" チャンネルで BKLJGO (フロア開始シグナル) を受信したとき呼ばれる。
        // 待機中 (満室/リザルト等で即時合流できなかった) の対象ルームなら再試行する
        // (満室なら Photon が弾き、OnJoinFailed が待機を継続させる)。
        internal void OnFloorStartSignal(string[] a)
        {
            if (!waiting || joinInFlight) return;
            if (a == null || a.Length < 8) return;
            if (a[1] != waitingRoomFull) return;
            try
            {
                TryJoinNow(a[1], int.Parse(a[3]), int.Parse(a[4]), int.Parse(a[5]), int.Parse(a[6]), a[7]);
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[LateJoin] OnFloorStartSignal failed: " + ex.Message);
            }
        }

        // 対象ルームへの合流を即時に開始する。シーンロード後の初期化補正に使う値を添えるが、
        // 入室後は OnJoinedRoom Postfix がルームプロパティの正値で上書きするため、
        // ここに渡す値 (チャット配信由来) が多少古くても自己修復される。
        private void TryJoinNow(string roomNameFull, int floor, int goal, int append, int seed, string dungeon)
        {
            if (joinInFlight) return;

            GameManager gm = SingletonMonoBehaviour<GameManager>.Instance;
            PUNController pun = SingletonMonoBehaviour<PUNController>.Instance;
            if (gm == null || pun == null) return;

            // バトル中・待合所・別の遺跡内などからの強制移動は避け、平和なシーンでのみ合流する。
            // 見送っても待機は継続され、定期配信/フロア開始シグナルで再試行される。
            string lvl = Application.loadedLevelName;
            bool safePlace = lvl.StartsWith("Home") || lvl.StartsWith("City_") || lvl.StartsWith("MMOField");
            if (!safePlace)
            {
                SetWaitingNote(NoteUnsafePlace);
                return;
            }

            try
            {
                // 切断からの復帰 (同じダンジョンの playerData が手元に残っている) なら
                // 手持ちアイテムを温存し、抽選リストだけ現在のシードで再生成させる。
                // これは本編の周回処理 (isForceInitializeSuteagePlayerData) と同じ仕組み。
                SuteagePlayerDataProperty pd = gm.GetComponent<SuteagePlayerDataProperty>();
                bool keepItems = pd != null
                    && pd.playType == SuteagePlayerDataProperty.enumPlayType.MULTIPLAY
                    && pd.suteageDungeonMasterDataProperty != null
                    && !string.IsNullOrEmpty(dungeon)
                    && dungeon.EndsWith(pd.suteageDungeonMasterDataProperty.name)
                    && LateJoinState.LastRunRoom == roomNameFull; // 同じルームへの復帰に限る
                LateJoinState.PendingFresh = !keepItems;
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
                gm.ShowSystemMessage("ステアゲイル遺跡へ合流します");

                string stripped = roomNameFull.Replace(":" + gm.gameVersion, "");
                LogHelper.LogInfo("[LateJoin] 合流開始: room=" + stripped
                    + " floor=" + floor + " goal=" + goal + " append=" + append + " seed=" + seed);
                // loadSceneName="" で入室 → バニラの復帰経路がルームプロパティ
                // loadedLevelName から現在フロアのシーンをロードする
                pun.StartJoinRoom(stripped, "", PUNController.roomType.INSTANCE);
            }
            catch (Exception ex)
            {
                joinInFlight = false;
                LateJoinState.PendingActive = false;
                LogHelper.LogError("[LateJoin] TryJoinNow failed: " + ex);
            }
        }

        // 合流に成功してステアゲシーンの Start まで到達した (Start Postfix から呼ばれる)
        internal void NotifyJoinedSuteage()
        {
            joinInFlight = false;
            pausedAtResult = false;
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
                SetWaitingNote(code == 32765
                    ? "満室のため合流できませんでした。部屋主が /limit で枠を増やす(または誰かが抜ける)と自動で再試行します"
                    : "締切状態のため合流できませんでした。自動で再試行します");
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

        // ============ 亡霊アバターの掃除 (合流側の保険) ============
        // 根本対策は LateJoinPatches ⑦ (各クライアントがシーン遷移前に自アバターを
        // ネットワーク破棄してキャッシュを掃除する) だが、旧バージョン MOD のメンバーが
        // 居るとキャッシュに過去フロアのアバター生成イベントが残り、途中参加者の
        // 入室時再生で「名無しの亡霊」が湧く。ここでは合流側からローカル削除する。
        //
        // 判定: 名前未同期 (myUserID が空) のリモート Player で、同じ所有者の
        // アバターが複数存在するもの。実プレイヤーの名前同期は入室直後の
        // SyncPlayerInformationRPC で届くため、時間を置いて2回連続で該当した
        // 場合のみ削除する (消し間違い防止)。フロア遷移を挟んだら中止
        // (遷移で亡霊は消滅する上、viewID が再利用されて誤爆しうるため)。
        internal void BeginGhostSweep()
        {
            StartCoroutine(GhostSweepCoroutine());
        }

        private IEnumerator GhostSweepCoroutine()
        {
            string sceneAtStart = Application.loadedLevelName;
            yield return new WaitForSeconds(8f);
            if (!OnlineMode.IsActive || Application.loadedLevelName != sceneAtStart) yield break;
            var suspects = new List<int>();
            CollectGhostSuspects(suspects);
            if (suspects.Count == 0) yield break;
            yield return new WaitForSeconds(6f);
            if (!OnlineMode.IsActive || Application.loadedLevelName != sceneAtStart) yield break;
            var confirmed = new List<int>();
            CollectGhostSuspects(confirmed);
            int removed = 0;
            for (int i = 0; i < confirmed.Count; i++)
            {
                int viewId = confirmed[i];
                if (!suspects.Contains(viewId)) continue;
                PhotonView pv = PhotonView.Find(viewId);
                if (pv == null || pv.gameObject == null) continue;
                LogHelper.LogInfo("[LateJoin] 亡霊アバターを削除: view=" + viewId + " owner=" + pv.ownerId);
                UnityEngine.Object.Destroy(pv.gameObject);
                removed++;
            }
            if (removed > 0)
            {
                LogHelper.LogWarning("[LateJoin] 亡霊アバターを" + removed + "体掃除しました。"
                    + "他のメンバーの MOD が旧バージョンの可能性があります (全員の更新を推奨)");
            }
        }

        private static void CollectGhostSuspects(List<int> result)
        {
            result.Clear();
            try
            {
                GameObject[] players = GameObject.FindGameObjectsWithTag("Player");
                var countByOwner = new Dictionary<int, int>();
                for (int i = 0; i < players.Length; i++)
                {
                    PhotonView pv = players[i].GetComponent<PhotonView>();
                    if (pv == null || pv.isSceneView) continue;
                    int c;
                    countByOwner.TryGetValue(pv.ownerId, out c);
                    countByOwner[pv.ownerId] = c + 1;
                }
                for (int i = 0; i < players.Length; i++)
                {
                    PhotonView pv = players[i].GetComponent<PhotonView>();
                    FieldCharacterController fcc = players[i].GetComponent<FieldCharacterController>();
                    if (pv == null || fcc == null) continue;
                    if (pv.isMine || pv.isSceneView) continue;
                    if (!string.IsNullOrEmpty(fcc.myUserID)) continue; // 名前同期済み = 本物
                    int c;
                    countByOwner.TryGetValue(pv.ownerId, out c);
                    if (c < 2) continue; // 唯一のアバターは消さない (本物の同期遅延かもしれない)
                    result.Add(pv.viewID);
                }
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[LateJoin] CollectGhostSuspects failed: " + ex.Message);
            }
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
            // ゲーム内uGUI版を優先。構築できない環境では IMGUI 版を出す。
            if (ui.ShowStartDialog(ApplyStartSettingsAndGo, null)) return;
            startDialogAllow = true;
            startDialogPass = "";
            dialogRectInitialized = false;
            startDialogVisible = true;
        }

        internal void OpenPasswordPrompt(LateJoinRoomInfo info)
        {
            Func<string, bool> tryPassword = delegate (string input)
            {
                if (LateJoinState.Hash(input) == info.passHash)
                {
                    BeginJoinOrWait(info);
                    return true;
                }
                return false;
            };
            string label = "部屋主: " + info.ownerPlayerName + " ／ 現在 " + info.displayFloor + "階";
            if (ui.ShowPasswordDialog(label, tryPassword, null)) return;
            passDialogTarget = info;
            passDialogInput = "";
            passDialogError = "";
            dialogRectInitialized = false;
            passDialogVisible = true;
        }

        // 開始ダイアログ確定時の共通処理 (uGUI/IMGUI 共用)
        private void ApplyStartSettingsAndGo(bool allow, string password)
        {
            try
            {
                LateJoinState.HostAllow = allow;
                LateJoinState.HostPassHash = allow ? LateJoinState.Hash(password ?? "") : "";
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
                LogHelper.LogError("[LateJoin] ApplyStartSettingsAndGo failed: " + ex);
            }
        }

        private void OnGUI()
        {
            if (!OnlineMode.IsActive) return;

            float scale = Screen.height / 1080f;
            GUI.matrix = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, new Vector3(scale, scale, 1f));
            float vw = Screen.width / scale;
            float vh = Screen.height / scale;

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
            ApplyStartSettingsAndGo(startDialogAllow, startDialogPass.Trim());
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
                    BeginJoinOrWait(passDialogTarget);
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
