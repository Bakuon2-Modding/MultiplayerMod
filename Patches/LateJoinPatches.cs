using System;
using System.Collections.Generic;
using BakuonOfflinePatch;
using HarmonyLib;
using MBakuon;
using UnityEngine;

namespace PrivateServerMod
{
    // ==========================================
    // ステアゲイル遺跡マルチの「途中参加」パッチ群
    // ==========================================
    //
    // バニラでは MatchingRoomController.GotoNextScene / GotoNextSceneRPC が
    // ゲーム開始時に room.IsOpen=false + roomStatus="" 配信でルームを閉じるため、
    // 一度開始すると誰も入れず、通信落ちした参加者も戻れない。
    //
    // 本パッチ群は以下でこれを解消する (詳細は LateJoinManager 参照):
    //   ① 開始ボタンに「途中参加を許可 / パスワード」ダイアログを挟む
    //   ② 許可時はゲーム開始後もルームを閉じない (IsOpen 維持)
    //   ③ プレイ中も RoomInfo を配信し続けてルーム一覧に載せる (roomStatus="Matching" +
    //      添字7 マーカーで MOD 同士が識別。バニラは添字7 を読まないので無害)
    //   ④ 一覧から参加を選ぶと「待機」になり、フロア切り替わり (BKLJGO シグナル) で自動合流
    //   ⑤ 合流者はシード等をルームプロパティから受け取り、フロア/ルートを補正して
    //      本編と同一の抽選結果でダンジョンを再構築する
    //   ⑥ 合流直後に master へ現在ステートを問い合わせて追従 (LateJoinSync)
    //
    // 人数上限は Photon の満室チェック (32765) がそのまま効く。部屋主が /limit で
    // room.MaxPlayers を増やせば (LimitCommandPatch)、次のフロア開始時に合流できる。

    // ── ① ゲーム開始ボタン: 途中参加設定ダイアログを挟む ──
    [HarmonyPatch(typeof(MatchingRoomController), "GotoNextScene")]
    public static class MatchingRoomController_GotoNextScene_LateJoin_Patch
    {
        [HarmonyPriority(Priority.High)]
        static bool Prefix(MatchingRoomController __instance)
        {
            try
            {
                if (!OnlineMode.IsActive) return true;
                if (!PhotonNetwork.inRoom || !PhotonNetwork.isMasterClient) return true;
                GameManager gm = SingletonMonoBehaviour<GameManager>.Instance;
                if (gm == null) return true;
                string next = gm.matchingRoomNextLoadSceneName;
                if (string.IsNullOrEmpty(next) || !next.StartsWith("Suteage_")) return true;

                if (LateJoinState.StartConfirmed)
                {
                    // ダイアログで確定済み → 設定をルームプロパティへ保存してバニラ処理へ。
                    // プロパティ設定は GotoNextSceneRPC より先にサーバーへ届く (同一 reliable
                    // シーケンス) ため、各クライアントの ② は必ず設定済みの値を読める。
                    var props = new ExitGames.Client.Photon.Hashtable();
                    props[LateJoinState.PropAllow] = LateJoinState.HostAllow ? "1" : "0";
                    props[LateJoinState.PropPass] = LateJoinState.HostPassHash ?? "";
                    PhotonNetwork.room.SetCustomProperties(props);
                    return true;
                }
                if (LateJoinManager.Instance != null)
                {
                    LateJoinManager.Instance.OpenStartDialog();
                    return false; // ダイアログの「ゲーム開始」から再入する
                }
                return true;
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[LateJoin] GotoNextScene prefix failed: " + ex);
                return true;
            }
        }

        // バニラ不具合の救済: readyPlayer 不一致で RPC が飛ばなかった場合、
        // IsOpen=false とボタン無効化だけが残って待合所が詰む。ステアゲに限り復旧する。
        static void Postfix(MatchingRoomController __instance)
        {
            try
            {
                if (!OnlineMode.IsActive || !PhotonNetwork.isMasterClient || PhotonNetwork.room == null) return;
                GameManager gm = SingletonMonoBehaviour<GameManager>.Instance;
                if (gm == null || string.IsNullOrEmpty(gm.matchingRoomNextLoadSceneName)
                    || !gm.matchingRoomNextLoadSceneName.StartsWith("Suteage_")) return;
                if (__instance.isFinishedGotoNextScene) return;
                PhotonNetwork.room.IsOpen = true;
                if (__instance.gameStartButton != null) __instance.gameStartButton.interactable = true;
                if (__instance.matchingRequestButton != null) __instance.matchingRequestButton.interactable = true;
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[LateJoin] GotoNextScene postfix failed: " + ex.Message);
            }
        }
    }

    // ── ② room.IsOpen の開け直しについて ──
    // GotoNextSceneRPC の IsOpen=false はあえてそのままにする (シーン遷移中の
    // 古いルーム一覧エントリからバニラ経路で誤入室されるのを防ぐ)。
    // master がステアゲシーンに到達した後、LateJoinManager.UpdateMasterBroadcast と
    // PublishFloorStart (フロア開始) が IsOpen=true へ開け直す。master の true は
    // 各クライアントの false より後にサーバーへ届くため最終状態は open になる。

    // ── ③④ チャット受信: マーカー付き RoomInfo の取り込みと BKLJGO 合流トリガ ──
    [HarmonyPatch(typeof(PhotonChatManager), "OnGetMessages")]
    public static class PhotonChatManager_OnGetMessages_LateJoin_Patch
    {
        static void Postfix(string channelName, string[] senders, object[] messages)
        {
            try
            {
                if (!OnlineMode.IsActive) return;
                if (channelName != "Server") return;
                if (Application.loadedLevelName == "Title") return; // バニラの早期returnに合わせる
                bool renew = false;
                for (int i = 0; i < messages.Length; i++)
                {
                    string[] a = messages[i] as string[];
                    if (a == null || a.Length == 0) continue;

                    if (a[0] == "RoomInfo" && a.Length >= 10)
                    {
                        if (a[6] == "Matching" && a[7] != null && a[7].StartsWith("BKLJ1|"))
                        {
                            LateJoinRoomInfo info;
                            if (!LateJoinState.Registry.TryGetValue(a[1], out info))
                            {
                                info = new LateJoinRoomInfo();
                                LateJoinState.Registry[a[1]] = info;
                            }
                            info.roomNameFull = a[1];
                            int.TryParse(a[2], out info.currentPlayers);
                            int.TryParse(a[3], out info.maxPlayers);
                            info.sceneName = a[4];
                            info.ownerPlayerName = a[9];
                            LateJoinState.TryParseMarker(a[7], info);
                            info.lastSeenRealtime = Time.realtimeSinceStartup;
                            renew = true;
                            if (LateJoinManager.Instance != null)
                            {
                                LateJoinManager.Instance.OnRoomListed(a[1]);
                            }
                        }
                        else if (a[6] != "Matching")
                        {
                            // 掲載取り下げ。スロット7が BKLJPAUSE ならリザルト突入 (続行の可能性
                            // あり、待機継続)、それ以外は解散 (待機を即時解除)。
                            if (LateJoinState.Registry.ContainsKey(a[1]))
                            {
                                LateJoinState.Registry.Remove(a[1]);
                                renew = true;
                            }
                            if (LateJoinManager.Instance != null)
                            {
                                LateJoinManager.Instance.OnRoomRemoved(a[1], a[7] == "BKLJPAUSE");
                            }
                        }
                    }
                    else if (a[0] == "BKLJGO")
                    {
                        if (LateJoinManager.Instance != null)
                        {
                            LateJoinManager.Instance.OnFloorStartSignal(a);
                        }
                    }
                }
                if (renew)
                {
                    // ルーム検索ウィンドウが開いていれば即時反映 (MatchingRoomFix と同じ手法)
                    RoomSearchScreenManager mgr = SingletonMonoBehaviour<RoomSearchScreenManager>.Instance;
                    if (mgr != null && mgr.root != null && mgr.root.activeSelf)
                    {
                        mgr.RenewRoomList();
                        mgr.RenewRoomCount();
                    }
                }
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[LateJoin] OnGetMessages postfix failed: " + ex.Message);
            }
        }
    }

    // ── ④ ルーム一覧からの参加: プレイ中ルームは即入室せず「待機」へ振り替える ──
    // バニラの MoveArea は roomStatus=="Matching" なら即 JoinOrCreate してしまい、
    // フロア途中のシーンへ生ロードして壊れるため必ず横取りする。
    [HarmonyPatch(typeof(RoomSearchScreenManager), "MoveArea")]
    public static class RoomSearchScreenManager_MoveArea_LateJoin_Patch
    {
        [HarmonyPriority(Priority.High)]
        static bool Prefix(RoomSearchScreenManager __instance, bool _result)
        {
            try
            {
                if (!OnlineMode.IsActive) return true;
                GameManager gm = SingletonMonoBehaviour<GameManager>.Instance;
                if (gm == null) return true;
                string joinName = AccessTools.Field(typeof(RoomSearchScreenManager), "joinRoomName")
                    .GetValue(__instance) as string;
                if (string.IsNullOrEmpty(joinName)) return true;
                LateJoinRoomInfo info = LateJoinState.FindByStrippedName(joinName, gm.gameVersion);
                if (info == null) return true; // 通常のマッチング部屋 → バニラへ

                if (!_result)
                {
                    gm.ShowSystemMessage("エリア移動をキャンセルしました");
                    return false;
                }
                if (LateJoinManager.Instance == null) return false;
                if (LateJoinManager.Instance.IsWaitingFor(info.roomNameFull))
                {
                    // 待機中の部屋をもう一度選んだ → 待機解除
                    LateJoinManager.Instance.CancelWaitingByUser();
                    return false;
                }
                if (!string.IsNullOrEmpty(info.passHash))
                {
                    LateJoinManager.Instance.OpenPasswordPrompt(info);
                    return false;
                }
                LateJoinManager.Instance.BeginJoinOrWait(info);
                return false;
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[LateJoin] MoveArea prefix failed: " + ex);
                return true;
            }
        }
    }

    // ── ⑤ 入室直後: ルームプロパティから同期データを取り込む ──
    // BKLJGO の値でも動くが、入室スナップショットのプロパティは loadedLevelName と
    // 同時に master が更新した「そのフロアの正値」なので、こちらを最終権威にする
    // (シグナル受信〜入室完了の間にフロアが進んだ場合のズレを吸収する)。
    [HarmonyPatch(typeof(PUNController), "OnJoinedRoom")]
    public static class PUNController_OnJoinedRoom_LateJoin_Patch
    {
        static void Postfix()
        {
            try
            {
                if (!OnlineMode.IsActive || !LateJoinState.PendingActive) return;
                if (PhotonNetwork.room == null) return;
                GameManager gm = SingletonMonoBehaviour<GameManager>.Instance;
                if (gm == null) return;
                var props = PhotonNetwork.room.customProperties;
                if (props == null) return;
                object v;
                v = props[LateJoinState.PropSeed];
                if (v is int) gm.currentSuteageSeed = (int)v;
                v = props[LateJoinState.PropAppend];
                if (v is int) gm.appendSuteageFloor = (int)v;
                v = props[LateJoinState.PropFloor];
                if (v is int) LateJoinState.PendingFloor = (int)v;
                v = props[LateJoinState.PropGoal];
                if (v is int) LateJoinState.PendingGoalID = (int)v;
                string dungeon = props[LateJoinState.PropDungeon] as string;
                if (!string.IsNullOrEmpty(dungeon)) gm.currentSuteageDungeonMasterDataPropertyName = dungeon;
                LogHelper.LogInfo("[LateJoin] 入室時同期: floor=" + LateJoinState.PendingFloor
                    + " goal=" + LateJoinState.PendingGoalID + " append=" + gm.appendSuteageFloor
                    + " seed=" + gm.currentSuteageSeed);
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[LateJoin] OnJoinedRoom postfix failed: " + ex.Message);
            }
        }
    }

    // ── ⑤ 抽選データ生成直後: 合流者のフロア/ルートを補正し、装備欠落を防ぐ ──
    // InitializeSuteagePlayerData は Awake 内で floor=0 前提のまま呼ばれるため、
    // メソッド復帰直後 (Awake が currentFloor を読む前) にここで差し替える。
    [HarmonyPatch(typeof(SuteageIsekiController), "InitializeSuteagePlayerData")]
    public static class SuteageIsekiController_InitializeSuteagePlayerData_LateJoin_Patch
    {
        static void Postfix(SuteageIsekiController __instance)
        {
            if (!OnlineMode.IsActive || !LateJoinState.PendingActive) return;
            try
            {
                SuteagePlayerDataProperty pd = __instance.playerData;
                if (pd == null) return;
                pd.currentFloor = LateJoinState.PendingFloor;
                pd.currentSelectGoalID = LateJoinState.PendingGoalID;

                // 周回中の新規合流: 扉ID1側の敵リストを1周目の抽選値へ揃える (下記メソッド参照)
                GameManager gmLoop = SingletonMonoBehaviour<GameManager>.Instance;
                if (LateJoinState.PendingFresh && gmLoop != null && gmLoop.appendSuteageFloor > 0)
                {
                    LateJoinState.PendingFresh = false;
                    RestoreFirstLoopRoute2Waves(pd, gmLoop);
                }

                // 周回中 (appendSuteageFloor != 0) はバニラが初期装備を生成しないため、
                // 新規合流者は stockSuteageWeapon[0] 参照 (RenewParamater 等) で落ちる。
                // アイテム温存合流 (復帰) の場合は既に持っているのでスキップされる。
                GameManager gm = SingletonMonoBehaviour<GameManager>.Instance;
                if (gm != null)
                {
                    if (pd.stockSuteageWeapon.Count == 0)
                        CreateStockItem(__instance, gm, SuteageItemData.enumItemID.NormalWeapon, pd.stockSuteageWeapon);
                    if (pd.stockSuteageShield.Count == 0)
                        CreateStockItem(__instance, gm, SuteageItemData.enumItemID.NormalShield, pd.stockSuteageShield);
                    if (pd.stockSuteageAmulet.Count == 0)
                        CreateStockItem(__instance, gm, SuteageItemData.enumItemID.NormalAmulet, pd.stockSuteageAmulet);
                    while (pd.stockSuteageItemDataList.Count < 3)
                        pd.stockSuteageItemDataList.Add(null);
                }
                LogHelper.LogInfo("[LateJoin] playerData 補正: floor=" + pd.currentFloor
                    + " goal=" + pd.currentSelectGoalID);
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[LateJoin] Initialize postfix failed: " + ex);
            }
        }

        // 本編の周回は InitializeSuteagePlayerData 冒頭の Clear 漏れにより、
        // suteageWaveDataList_2 (扉ID1側の敵/ボス) が1周目の値のまま残る
        // (プレイヤーが1周目を記録して2周目以降の戦略を立てる、遺跡のゲーム性の核。直さない)。
        // 周回中に新規合流した人は1周目のデータを持たず「今の周回の抽選値」になるため、
        // その人に master が移ると扉ID1側で1周目と違うボスが出てしまう。
        // マルチの敵抽選はフロアごとに InitState(seed+床番号) から決定的なので、
        // 1周目のシードを逆算して同じ手順で再現し、元からいる人と完全一致させる。
        //   周回時: append += 周長 (クリア時の currentFloor), seed += append
        //   → n 周済みなら seed1 = seedNow - 周長 * n(n+1)/2   (int は本編同様ラップ)
        private static void RestoreFirstLoopRoute2Waves(SuteagePlayerDataProperty pd, GameManager gm)
        {
            try
            {
                if (pd.playType != SuteagePlayerDataProperty.enumPlayType.MULTIPLAY) return;
                SuteageDungeonMasterDataProperty master = pd.suteageDungeonMasterDataProperty;
                if (master == null || master.suteageDungeonFloorMasterDataList == null) return;
                List<SuteageDungeonFloorMasterData> floors = master.suteageDungeonFloorMasterDataList;
                int loopLen = floors.Count - 1; // 最終床 (ゴール) の番号 = 1周で足される階数
                int append = gm.appendSuteageFloor;
                if (loopLen <= 0 || append % loopLen != 0)
                {
                    LogHelper.LogWarning("[LateJoin] 1周目の敵リスト復元を中止: 周長を特定できない (append="
                        + append + " floors=" + floors.Count + ")");
                    return;
                }
                if (pd.suteageWaveDataList_2.Count != floors.Count || pd.suteageMobSetPropertyList_2.Count != floors.Count)
                {
                    LogHelper.LogWarning("[LateJoin] 1周目の敵リスト復元を中止: 抽選リストの件数が想定外 ("
                        + pd.suteageWaveDataList_2.Count + "/" + floors.Count + ")");
                    return;
                }
                int n = append / loopLen;
                int seed1 = unchecked(gm.currentSuteageSeed - loopLen * (n * (n + 1) / 2));

                UnityEngine.Random.State saved = UnityEngine.Random.state;
                int changed = 0;
                try
                {
                    for (int num = 0; num < floors.Count; num++)
                    {
                        // 以下、本編 InitializeSuteagePlayerData のマルチ時の乱数消費順を忠実に再現
                        UnityEngine.Random.InitState(unchecked(seed1 + num));
                        SuteageFloorDataProperty fp = floors[num].suteageFloorDataProperty;
                        bool rare1 = RollMap(gm, fp);
                        bool rare2 = RollMap(gm, fp);
                        List<SuteageMobSetList> list3 = rare1 ? fp.suteageRareMobSetList : fp.suteageMobSetList;
                        List<SuteageMobSetList> list4 = rare2 ? fp.suteageRareMobSetList : fp.suteageMobSetList;
                        if (list3.Count > 0) RollMobSet(gm, list3); // 扉ID0側 (乱数消費のみ)
                        if (list4.Count > 0)
                        {
                            SuteageMobSetProperty set = list4[RollMobSet(gm, list4)].suteageMobSetProperty;
                            SuteageWaveData wave = new SuteageWaveData();
                            wave.maximumExsistMobValue = set.maximumExsistMobValue;
                            foreach (SuteageMobData m in set.suteageMobDataList) wave.suteageMobDataList.Add(m);
                            if (pd.suteageMobSetPropertyList_2[num] != set) changed++;
                            pd.suteageMobSetPropertyList_2[num] = set;
                            pd.suteageWaveDataList_2[num] = wave;
                        }
                        else
                        {
                            pd.suteageMobSetPropertyList_2[num] = null;
                            pd.suteageWaveDataList_2[num] = null;
                        }
                    }
                }
                finally
                {
                    UnityEngine.Random.state = saved;
                }
                LogHelper.LogInfo("[LateJoin] 周回中の合流: 扉ID1側の敵リストを1周目の抽選値へ復元 ("
                    + n + "周済み, 差し替わった床=" + changed + ")");
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[LateJoin] 1周目の敵リスト復元に失敗: " + ex);
            }
        }

        // マップ抽選 (セット抽選 + セット内の添字) の乱数を消費し、選ばれたマップの isRare を返す。
        // マップセットが空の床は本編でも乱数を消費しないが、後段の .Last() が落ちるため来ない前提。
        private static bool RollMap(GameManager gm, SuteageFloorDataProperty fp)
        {
            if (fp.suteageMapSetList.Count == 0) return false;
            List<int> odds = new List<int>();
            for (int i = 0; i < fp.suteageMapSetList.Count; i++) odds.Add(fp.suteageMapSetList[i].odds);
            int idx = gm.GetRandomIndex(odds, false, 0);
            SuteageMapSetProperty set = fp.suteageMapSetList[idx].suteageMapSetProperty;
            int mapIdx = UnityEngine.Random.Range(0, set.suteageMapDataList.Count);
            return set.suteageMapDataList[mapIdx].isRare;
        }

        private static int RollMobSet(GameManager gm, List<SuteageMobSetList> list)
        {
            List<int> odds = new List<int>();
            for (int i = 0; i < list.Count; i++) odds.Add(list[i].odds);
            return gm.GetRandomIndex(odds, false, 0);
        }

        // バニラ InitializeSuteagePlayerData 末尾 (appendSuteageFloor==0 分岐) の忠実移植
        private static void CreateStockItem(SuteageIsekiController c, GameManager gm,
            SuteageItemData.enumItemID id, List<SuteageItemData> list)
        {
            GameObject go = UnityEngine.Object.Instantiate(c.stockSuteageItemPrefab);
            SuteageItemData data = go.GetComponent<SuteageItemData>();
            data.Initialize(id);
            list.Add(data);
            go.transform.SetParent(gm.stockSuteageItem.transform);
        }
    }

    // ── ③⑥ フロア開始: master はシグナル配信、合流者は後始末とステート同期 ──
    [HarmonyPatch(typeof(SuteageIsekiController), "Start")]
    public static class SuteageIsekiController_Start_LateJoin_Patch
    {
        static void Postfix(SuteageIsekiController __instance)
        {
            try
            {
                if (!OnlineMode.IsActive || !PhotonNetwork.inRoom) return;
                SuteagePlayerDataProperty pd = __instance.playerData;
                if (pd == null || pd.playType != SuteagePlayerDataProperty.enumPlayType.MULTIPLAY) return;
                GameManager gm = SingletonMonoBehaviour<GameManager>.Instance;

                // 手元の遺跡データがどのルームのものかを記録 (切断復帰のアイテム温存判定用)
                LateJoinState.RecordRunRoom(PhotonNetwork.room.Name);

                // 合流者側の後始末 (合流直後の最初のフロアのみ)
                if (LateJoinState.PendingActive)
                {
                    LateJoinState.PendingActive = false;
                    // バニラ復帰経路が立てる isResumedRoom は「復帰フロアの宝箱抑止」用。
                    // 途中参加者はフロア開始から参加しており未回収なので通常どおり出す。
                    if (gm != null) gm.isResumedRoom = false;
                    if (LateJoinManager.Instance != null)
                    {
                        LateJoinManager.Instance.NotifyJoinedSuteage();
                        LateJoinManager.Instance.BeginStateSync();
                        // 旧バージョンMODのメンバーが残したキャッシュ由来の亡霊アバター対策
                        LateJoinManager.Instance.BeginGhostSweep();
                    }
                }

                // master はフロア開始を配信 (待機者の合流トリガ + 同期プロパティ更新 + IsOpen 復元)
                if (PhotonNetwork.isMasterClient && LateJoinState.IsAllowedByRoomProps()
                    && LateJoinManager.Instance != null)
                {
                    LateJoinManager.Instance.PublishFloorStart(__instance);
                }
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[LateJoin] Start postfix failed: " + ex);
            }
        }
    }

    // ── ⑦ フロア遷移時に自分の生成物を一括ネットワーク破棄する (残骸対策) ──
    // バニラのフロア遷移ではプレイヤー生成物 (アバター・投げた/設置した爆弾・
    // ドロップコイン等の PhotonNetwork.Instantiate 産) がシーンロードのローカル破棄で
    // 消えるだけで、PhotonView.OnDestroy はサーバーのルームイベントキャッシュを
    // 掃除しない (生成イベント+バッファ済みRPCが残留する)。
    // 全員同時にシーンを切り替える通常プレイでは無害だが、途中参加者は入室時に
    // キャッシュを全再生するため「過去フロアの亡霊アバター」や「置き去りの爆弾/
    // コイン」が現在のフロアに出現してしまう。
    // → ステアゲのシーン切替直前 (フェード完了後・キュー停止前) に、自分が生成した
    //   全オブジェクトを PhotonNetwork.DestroyPlayerObjects で正規破棄する。
    //   キャッシュから自分の生成イベントとバッファRPCがすべて除去され、全員が
    //   これを行うことでキャッシュは常に「現在フロアの生成物のみ」に保たれる。
    //   (master の InstantiateSceneObject 産のモブは対象外だが、フロアクリア時に
    //    全滅→死亡時の PhotonNetwork.Destroy で掃除される)
    //   直後の OnlineRoomController.CreatePlayerPrefab は myPlayerObject が null なら
    //   破棄をスキップして新規生成するだけなので、バニラのフローはそのまま成立する。
    [HarmonyPatch(typeof(PUNController), "LoadScene")]
    public static class PUNController_LoadScene_LateJoin_Patch
    {
        static void Prefix(PUNController __instance)
        {
            try
            {
                if (!OnlineMode.IsActive) return;
                if (!PhotonNetwork.inRoom) return;
                string target = __instance.loadSceneName;
                if (string.IsNullOrEmpty(target) || !target.StartsWith("Suteage_")) return;
                GameManager gm = SingletonMonoBehaviour<GameManager>.Instance;
                if (gm == null) return;
                PhotonNetwork.DestroyPlayerObjects(PhotonNetwork.player);
                gm.myPlayerObject = null;
                LogHelper.LogInfo("[LateJoin] シーン遷移前に自分の生成オブジェクトを一括ネットワーク破棄");
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[LateJoin] LoadScene prefix failed: " + ex.Message);
            }
        }
    }

    // ── ④ 入室失敗 (満室等): 待機を維持しつつマイホームへ戻す ──
    // バニラは再接続ダイアログを出すだけでルーム外に取り残されるため、
    // 途中参加の合流試行に限り自前でハンドリングする。
    [HarmonyPatch(typeof(PUNController), "OnPhotonJoinRoomFailed")]
    public static class PUNController_OnPhotonJoinRoomFailed_LateJoin_Patch
    {
        [HarmonyPriority(Priority.High)]
        static bool Prefix(PUNController __instance, object[] _codeAndMsg)
        {
            try
            {
                if (!OnlineMode.IsActive) return true;
                if (LateJoinManager.Instance == null || !LateJoinManager.Instance.JoinInFlight) return true;
                int code = 0;
                try { code = Convert.ToInt32(_codeAndMsg[0]); } catch { }
                LateJoinManager.Instance.OnJoinFailed(code);
                __instance.StartJoinMyHome();
                return false;
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[LateJoin] OnPhotonJoinRoomFailed prefix failed: " + ex);
                return true;
            }
        }
    }
}
