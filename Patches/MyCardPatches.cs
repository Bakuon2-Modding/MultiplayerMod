using System;
using System.Collections.Generic;
using System.Reflection;
using BakuonOfflinePatch;
using HarmonyLib;
using UnityEngine;

namespace PrivateServerMod
{
    // ==========================================
    // MyCard 模擬パッチ群（Multiplayer モード）
    // ==========================================
    //
    // OfflinePatch の同種パッチ (UIPatches.cs) は PhotonNetwork.offlineMode == true でしか
    // 動かないため、Multiplayer 接続中は素通りして NCMB を直叩きしてしまう。
    //
    // ここでは OnlineMode.IsActive == true の場合に限り NCMB 呼び出しをローカル処理に
    // 差し替え、SocialStore でサーバー固有 JSON へ永続化する。
    // OfflinePatch の Prefix が並走しても両者ともガード条件で短絡するので干渉しない。

    internal static class MyCardLocal
    {
        // SocialStore + GameManager から自分用の UserInformation を組み立てる。
        // OfflinePatch.MyCardBoardHelper.CreateLocalPlayerUserInformation の Multiplayer 版。
        internal static UserInformation CreateSelfUserInformation(GameManager gm)
        {
            var data = SocialStore.Current.myCard;

            UserInformation userInfo = new UserInformation();
            userInfo.userID = gm.userID ?? "@MultiplayerPlayer";
            userInfo.playerName = gm.playerName ?? "Player";
            userInfo.subPlayerName = data.subPlayerName ?? "";
            userInfo.comment = data.comment ?? "";
            userInfo.tapWord = data.tapWord ?? "";
            userInfo.tapEmotionID = string.IsNullOrEmpty(data.tapEmotionID) ? "0" : data.tapEmotionID;
            userInfo.guildName = gm.myGuildName ?? "";
            userInfo.countryID = 0;
            userInfo.goodCount = data.goodCount;
            userInfo.avaterEquipAccessoryList = new List<string>();

            // アバター: 保存値が空なら現在の primaryUnit / 装備をデフォルトとして採用
            if (!string.IsNullOrEmpty(data.avaterUnitID))
            {
                userInfo.avaterUnitID = data.avaterUnitID;
            }
            else if (gm.primaryUnitData != null)
            {
                userInfo.avaterUnitID = ((int)gm.primaryUnitData.unitID).ToString();
            }
            else
            {
                userInfo.avaterUnitID = "0";
            }

            if (data.avaterEquipAccessoryList != null && data.avaterEquipAccessoryList.Count > 0)
            {
                userInfo.avaterEquipAccessoryList = new List<string>(data.avaterEquipAccessoryList);
            }
            else if (gm.primaryUnitData != null && gm.primaryUnitData.equipAccessoryList != null)
            {
                userInfo.avaterEquipAccessoryList = new List<string>(gm.primaryUnitData.equipAccessoryList);
            }

            return userInfo;
        }

        // PhotonNetwork から情報が取れない他プレイヤー向けの最小スタブ。
        // 自分のデータを流用すると「他人をタップしても自分のカードが表示される」
        // という問題が起きるため、必ず空フィールドで埋める。
        internal static UserInformation CreateStubUserInformation(string userId)
        {
            return new UserInformation
            {
                userID = userId,
                playerName = userId,
                subPlayerName = "",
                comment = "(情報取得不可)",
                tapWord = "",
                tapEmotionID = "0",
                guildName = "",
                countryID = 0,
                goodCount = 0,
                avaterUnitID = "0",
                avaterEquipAccessoryList = new List<string>()
            };
        }

        // gm.userInformationList に自分のエントリを 1 つ揃える（重複なら更新、無ければ追加）。
        internal static UserInformation EnsureSelfInList(GameManager gm)
        {
            UserInformation built = CreateSelfUserInformation(gm);
            for (int i = 0; i < gm.userInformationList.Count; i++)
            {
                if (gm.userInformationList[i].userID == built.userID)
                {
                    gm.userInformationList[i] = built;
                    return built;
                }
            }
            gm.userInformationList.Add(built);
            return built;
        }

        internal static void SetIsBusyFalse(NCMBManager mgr)
        {
            var f = typeof(NCMBManager).GetField("isBusy",
                BindingFlags.NonPublic | BindingFlags.Instance);
            if (f != null) f.SetValue(mgr, false);
        }

        internal static void RunFinishedDelegate(NCMBManager mgr, bool result)
        {
            var m = typeof(NCMBManager).GetMethod("RunDelegateOnFinishedNetworkProcess",
                BindingFlags.Public | BindingFlags.Instance);
            if (m != null) m.Invoke(mgr, new object[] { result });
        }
    }


    // ==========================================
    // GetUserInformation: 自分のカードを SocialStore から組み立てて返す
    // ==========================================
    [HarmonyPatch(typeof(NCMBManager), "GetUserInformation")]
    public static class NCMBManager_GetUserInformation_Online_Patch
    {
        static bool Prefix(NCMBManager __instance, List<string> _list, List<string> _originalList)
        {
            if (!OnlineMode.IsActive) return true;
            try
            {
                var gm = SingletonMonoBehaviour<GameManager>.Instance;

                // フレンドのID検索 (FriendScreenManager.OutputSearchResult がコールバック) の
                // 場合のみ、未知の userID を「存在しない」として失敗で返す。
                // それ以外の呼び出し (カード表示・ギルドメンバー等) は従来どおりスタブで
                // 補完して成功扱いにする (UI 崩れ防止)。
                var del = gm.delegateOnGotUserInformation;
                bool isIdSearch = del != null
                    && del.Target is FriendScreenManager
                    && del.Method.Name == "OutputSearchResult";
                bool allResolved = true;

                // 自分: SocialStore から自カードを再構築。
                // 他プレイヤー: PhotonNetwork.playerList から CustomProperties で取得。
                //   見つからなければ最低限のスタブ (userID とプレースホルダ名のみ) で返す。
                foreach (string userId in _originalList)
                {
                    if (userId == gm.userID)
                    {
                        MyCardLocal.EnsureSelfInList(gm);
                        continue;
                    }

                    UserInformation fresh = MyCardBroadcast.TryReadFor(userId);
                    if (fresh == null)
                    {
                        // Photon で取れない (オフライン/別ルーム) → 疑似DBの最終既知カードを試す。
                        UserInformation cached = KnownPlayersStore.TryGet(userId);
                        if (cached != null)
                        {
                            fresh = cached;
                        }
                        else
                        {
                            // 同室にも疑似DBにも存在しない ID。
                            allResolved = false;
                            if (isIdSearch)
                            {
                                // 検索ではスタブを作らない (デタラメIDがヒットしてしまうため)
                                LogHelper.LogInfo("[GetUserInformation/Online] ID検索ヒットなし: " + userId);
                                continue;
                            }

                            // 既に userInformationList にあればそれを温存。無ければスタブ。
                            bool exists = false;
                            foreach (var u in gm.userInformationList)
                            {
                                if (u.userID == userId) { exists = true; break; }
                            }
                            if (!exists)
                            {
                                gm.userInformationList.Add(MyCardLocal.CreateStubUserInformation(userId));
                            }
                        }
                    }

                    if (fresh != null)
                    {
                        // Photon の最新 or 疑似DBの既知カードで置き換える
                        bool replaced = false;
                        for (int i = 0; i < gm.userInformationList.Count; i++)
                        {
                            if (gm.userInformationList[i].userID == userId)
                            {
                                gm.userInformationList[i] = fresh;
                                replaced = true;
                                break;
                            }
                        }
                        if (!replaced) gm.userInformationList.Add(fresh);
                    }
                }

                if (gm.delegateOnGotUserInformation != null)
                {
                    gm.delegateOnGotUserInformation(_originalList, !isIdSearch || allResolved);
                }
                gm.initializeDelegate();
                MyCardLocal.SetIsBusyFalse(__instance);
                return false;
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[GetUserInformation/Online] " + ex);
                return true;
            }
        }
    }


    // ==========================================
    // SaveMyCardEditResult: マイカード編集（名前・コメント・タップワード）を SocialStore へ
    // ==========================================
    [HarmonyPatch(typeof(NCMBManager), "SaveMyCardEditResult")]
    public static class NCMBManager_SaveMyCardEditResult_Online_Patch
    {
        static bool Prefix(NCMBManager __instance, string _userID, string _subPlayerName,
            string _comment, string _tapWord, string _enumEmotionID)
        {
            if (!OnlineMode.IsActive) return true;
            try
            {
                var gm = SingletonMonoBehaviour<GameManager>.Instance;

                // メモリ側を更新
                foreach (var u in gm.userInformationList)
                {
                    if (u.userID == _userID)
                    {
                        u.subPlayerName = _subPlayerName;
                        u.comment = _comment;
                        u.tapWord = _tapWord;
                        u.tapEmotionID = _enumEmotionID;
                    }
                }

                // 自分のカード編集なら SocialStore を更新して永続化、Photon にも公開
                if (_userID == gm.userID)
                {
                    var card = SocialStore.Current.myCard;
                    card.subPlayerName = _subPlayerName ?? "";
                    card.comment = _comment ?? "";
                    card.tapWord = _tapWord ?? "";
                    card.tapEmotionID = string.IsNullOrEmpty(_enumEmotionID) ? "0" : _enumEmotionID;
                    SocialStore.SaveCurrent();
                    MyCardBroadcast.PublishSelf(gm);
                    LogHelper.LogInfo("[MyCard/Online] 永続化: sub='" + card.subPlayerName
                        + "', tap='" + card.tapWord + "'");
                }
                else
                {
                    LogHelper.LogWarning("[MyCard/Online] 永続化スキップ: _userID('" + _userID
                        + "') != gm.userID('" + gm.userID + "')。マイカードが保存されません。");
                }

                gm.ShowSystemMessage("マイカードを更新しました");

                SingletonMonoBehaviour<MenuScreenManager>.Instance.CloseMyCardEditor();
                List<string> list = new List<string> { _userID };
                gm.delegateOnGotUserInformation = SingletonMonoBehaviour<MenuScreenManager>.Instance.ShowMyCardFront;
                gm.GetUserInformation(list);

                gm.IncrementMissionAchievement(MissionData.enumMissionID.Once_EditMyCard, 1);
                MyCardLocal.SetIsBusyFalse(__instance);
                return false;
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[SaveMyCardEditResult/Online] " + ex);
                return true;
            }
        }
    }


    // ==========================================
    // SaveMyCardAvater: マイカードのキャラ・装備設定を SocialStore へ
    // ==========================================
    [HarmonyPatch(typeof(NCMBManager), "SaveMyCardAvater")]
    public static class NCMBManager_SaveMyCardAvater_Online_Patch
    {
        static bool Prefix(NCMBManager __instance, string _userID, string _avaterUnitID,
            List<string> _avaterAccessoryList)
        {
            if (!OnlineMode.IsActive) return true;
            try
            {
                var gm = SingletonMonoBehaviour<GameManager>.Instance;

                foreach (var u in gm.userInformationList)
                {
                    if (u.userID == _userID)
                    {
                        u.avaterUnitID = _avaterUnitID;
                        u.avaterEquipAccessoryList = _avaterAccessoryList;
                    }
                }

                if (_userID == gm.userID)
                {
                    var card = SocialStore.Current.myCard;
                    card.avaterUnitID = _avaterUnitID ?? "";
                    card.avaterEquipAccessoryList = _avaterAccessoryList != null
                        ? new List<string>(_avaterAccessoryList)
                        : new List<string>();
                    SocialStore.SaveCurrent();
                    MyCardBroadcast.PublishSelf(gm);
                }

                gm.ShowSystemMessage("マイカードキャラクターを更新しました");

                SingletonMonoBehaviour<MenuScreenManager>.Instance.CloseMyCardEditor();
                List<string> list = new List<string> { _userID };
                gm.delegateOnGotUserInformation = SingletonMonoBehaviour<MenuScreenManager>.Instance.ShowMyCardFront;
                gm.GetUserInformation(list);

                MyCardLocal.SetIsBusyFalse(__instance);
                return false;
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[SaveMyCardAvater/Online] " + ex);
                return true;
            }
        }
    }


    // ==========================================
    // IncrementGoodCount: いいね（ローカル + 永続化）
    // ==========================================
    [HarmonyPatch(typeof(NCMBManager), "IncrementGoodCount")]
    public static class NCMBManager_IncrementGoodCount_Online_Patch
    {
        static bool Prefix(NCMBManager __instance, string _userID)
        {
            if (!OnlineMode.IsActive) return true;
            try
            {
                var gm = SingletonMonoBehaviour<GameManager>.Instance;

                SingletonMonoBehaviour<AudioManager>.Instance.PlaySE("ok");
                gm.ShowSystemMessage("「いいね！」しました");

                foreach (var u in gm.userInformationList)
                {
                    if (u.userID == _userID) u.goodCount++;
                }

                if (_userID == gm.userID)
                {
                    SocialStore.Current.myCard.goodCount++;
                    SocialStore.SaveCurrent();
                }

                var delF = typeof(NCMBManager).GetField("delegateOnFinishedNetworkProcess",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                if (delF != null)
                {
                    var del = delF.GetValue(__instance) as Action<bool>;
                    if (del != null) del(true);
                }

                var addM = typeof(NCMBManager).GetMethod("AddGiveGoodUser",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                if (addM != null) addM.Invoke(__instance, new object[] { _userID });

                MyCardLocal.SetIsBusyFalse(__instance);
                return false;
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[IncrementGoodCount/Online] " + ex);
                return true;
            }
        }
    }


    // ==========================================
    // GetUserInformation_FromUserName: playerName 検索
    //
    // 入力 (_list / _originalList) は playerName のリスト (検索クエリ)。userID ではない。
    // 同室のプレイヤー (最新) と複製 (ソーシャル同期 v2) から完全一致する者をヒットさせ、
    // userInformationList に追加して isSuccess=true で返す。
    // 1 件もマッチしなければ isSuccess=false を返し、ゲーム本体が
    // 「存在しないプレイヤー名です」を表示する。
    //
    // 同期中 (設計書 5.8): 「同期中です…」を出して最大 15 秒待ってから検索する。
    // 終わらなければその時点の結果に注記を添え、同期が終わったら自動で検索し直す (SocialV2)。
    // ==========================================
    [HarmonyPatch(typeof(NCMBManager), "GetUserInformation_FromUserName")]
    public static class NCMBManager_GetUserInformation_FromUserName_Online_Patch
    {
        private const float MaxWaitSec = 15f;

        static bool Prefix(NCMBManager __instance, List<string> _list, List<string> _originalList)
        {
            if (!OnlineMode.IsActive) return true;
            try
            {
                var gm = SingletonMonoBehaviour<GameManager>.Instance;
                var del = gm.delegateOnGotUserInformation;
                var queries = new List<string>(_originalList);
                if (SocialV2.IsSyncing)
                {
                    gm.ShowSystemMessage("同期中です…");
                    MyCardLocal.SetIsBusyFalse(__instance);
                    CoroutineRunner.Instance.StartCoroutine(WaitThenSearch(queries, del));
                    return false;
                }
                RunSearch(queries, del, false);
                MyCardLocal.SetIsBusyFalse(__instance);
                return false;
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[GetUserInformation_FromUserName/Online] " + ex);
                return true;
            }
        }

        private static System.Collections.IEnumerator WaitThenSearch(List<string> queries, GameManager.DelegateOnGotUserInformation del)
        {
            float until = Time.realtimeSinceStartup + MaxWaitSec;
            while (SocialV2.IsSyncing && Time.realtimeSinceStartup < until) yield return null;
            try { RunSearch(queries, del, SocialV2.IsSyncing); }
            catch (Exception ex) { LogHelper.LogError("[GetUserInformation_FromUserName/Online] " + ex); }
        }

        private static void RunSearch(List<string> queries, GameManager.DelegateOnGotUserInformation del, bool incomplete)
        {
            var gm = SingletonMonoBehaviour<GameManager>.Instance;
            bool anyFound = Search(gm, queries);
            if (del != null) del(queries, anyFound);
            // 待っている間に他の処理が別のデリゲートを設定していたら消さない
            if (gm.delegateOnGotUserInformation == del) gm.initializeDelegate();
            if (incomplete)
            {
                gm.ShowSystemMessage(SocialV2.SyncingNote);
                SocialV2.SearchWasIncomplete = true;
            }
        }

        private static bool Search(GameManager gm, List<string> _originalList)
        {
            {
                bool anyFound = false;

                foreach (string queryName in _originalList)
                {
                    if (string.IsNullOrEmpty(queryName)) continue;

                    // 同一ルームの生データを優先しつつ、疑似DBの既知プレイヤーも併合 (userID 重複排除)。
                    var matches = MyCardBroadcast.FindByPlayerName(queryName);
                    var seen = new HashSet<string>();
                    foreach (var live in matches) seen.Add(live.userID);
                    foreach (var cachedHit in KnownPlayersStore.FindByPlayerName(queryName))
                    {
                        if (seen.Add(cachedHit.userID)) matches.Add(cachedHit);
                    }

                    foreach (var m in matches)
                    {
                        bool replaced = false;
                        for (int i = 0; i < gm.userInformationList.Count; i++)
                        {
                            if (gm.userInformationList[i].userID == m.userID)
                            {
                                gm.userInformationList[i] = m;
                                replaced = true;
                                break;
                            }
                        }
                        if (!replaced) gm.userInformationList.Add(m);
                        anyFound = true;
                    }
                }
                return anyFound;
            }
        }
    }


    // ==========================================
    // GetUserInformation_MyCardBoard: マイカード掲示板（自分のカードを 1 枚表示）
    // ==========================================
    [HarmonyPatch(typeof(NCMBManager), "GetUserInformation_MyCardBoard")]
    public static class NCMBManager_GetUserInformation_MyCardBoard_Online_Patch
    {
        static bool Prefix(NCMBManager __instance)
        {
            if (!OnlineMode.IsActive) return true;
            try
            {
                var gm = SingletonMonoBehaviour<GameManager>.Instance;
                var ctrl = SingletonMonoBehaviour<MyCardScreenController>.Instance;
                if (ctrl != null)
                {
                    UserInformation ui = MyCardLocal.CreateSelfUserInformation(gm);
                    ctrl.userInformationList.Clear();
                    ctrl.userInformationList.Add(ui);
                    ctrl.RenewMyCardBoard();
                }
                MyCardLocal.SetIsBusyFalse(__instance);
                return false;
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[GetUserInformation_MyCardBoard/Online] " + ex);
                return true;
            }
        }
    }


    // ==========================================
    // GetUserInformation_MyCardBoard_Random: 疑似DB(KnownPlayersStore)から
    // 過去に出会ったプレイヤーのカードをランダムに掲示板へ流し込む。
    // (元コードは Good>0 を 200 件取得してシャッフルするが、num<100 で即 break する
    //  ため実質何も追加しないバグがあった。ここではキャッシュから最大 30 件出す。)
    // ==========================================
    [HarmonyPatch(typeof(NCMBManager), "GetUserInformation_MyCardBoard_Random")]
    public static class NCMBManager_GetUserInformation_MyCardBoard_Random_Online_Patch
    {
        private const int MaxBoardCards = 30;

        static bool Prefix(NCMBManager __instance)
        {
            if (!OnlineMode.IsActive) return true;
            try
            {
                var gm = SingletonMonoBehaviour<GameManager>.Instance;
                var ctrl = SingletonMonoBehaviour<MyCardScreenController>.Instance;
                if (ctrl != null)
                {
                    // まず現在ルームのプレイヤーを取り込んでからランダム抽出。
                    KnownPlayersStore.SweepRoom();

                    string selfId = gm != null ? gm.userID : null;
                    var picks = KnownPlayersStore.GetRandom(MaxBoardCards, selfId);
                    foreach (var ui in picks) ctrl.userInformationList.Add(ui);

                    if (ctrl.userInformationList.Count > 0)
                    {
                        ctrl.RenewMyCardBoard();
                    }
                    else
                    {
                        LogHelper.LogInfo("[MyCardBoard_Random/Online] 既知プレイヤー0件 (掲示板は空)");
                    }
                }
                MyCardLocal.SetIsBusyFalse(__instance);
                return false;
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[GetUserInformation_MyCardBoard_Random/Online] " + ex);
                return true;
            }
        }
    }


    // ==========================================
    // MyCardScreenController.Start: PhotonChat 購読をスキップ、自分のカードを直接表示
    // ==========================================
    [HarmonyPatch(typeof(MyCardScreenController), "Start")]
    public static class MyCardScreenController_Start_Online_Patch
    {
        static bool Prefix(MyCardScreenController __instance)
        {
            if (!OnlineMode.IsActive) return true;
            try
            {
                var gm = SingletonMonoBehaviour<GameManager>.Instance;
                gm.isTwitterEnabled = true;
                __instance.RenewVisibleDisableImage();

                UserInformation ui = MyCardLocal.CreateSelfUserInformation(gm);
                __instance.userInformationList.Clear();
                __instance.userInformationList.Add(ui);
                __instance.currentUserInformation = ui;
                __instance.ShowMyCardFront(ui);
                return false;
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[MyCardScreenController.Start/Online] " + ex);
                return true;
            }
        }
    }


    // ==========================================
    // MyCardScreenController.Update: PhotonChat 購読リトライをスキップ
    // ==========================================
    [HarmonyPatch(typeof(MyCardScreenController), "Update")]
    public static class MyCardScreenController_Update_Online_Patch
    {
        static bool Prefix(MyCardScreenController __instance)
        {
            if (!OnlineMode.IsActive) return true;
            try
            {
                if (__instance.userInformationList.Count == 0)
                {
                    var gm = SingletonMonoBehaviour<GameManager>.Instance;
                    __instance.userInformationList.Add(MyCardLocal.CreateSelfUserInformation(gm));
                }
                return false;
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[MyCardScreenController.Update/Online] " + ex);
                return true;
            }
        }
    }


    // ==========================================
    // MyCardScreenController.RenewMyCardBoard: PhotonChat をバイパスし直接表示
    // ==========================================
    [HarmonyPatch(typeof(MyCardScreenController), "RenewMyCardBoard")]
    public static class MyCardScreenController_RenewMyCardBoard_Online_Patch
    {
        static bool Prefix(MyCardScreenController __instance)
        {
            if (!OnlineMode.IsActive) return true;
            try
            {
                if (__instance.userInformationList.Count <= 0) return false;
                var ui = __instance.userInformationList[0];
                __instance.userInformationList.RemoveAt(0);
                __instance.currentUserInformation = ui;
                __instance.ShowMyCardFront(ui);
                return false;
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[MyCardScreenController.RenewMyCardBoard/Online] " + ex);
                return true;
            }
        }
    }


    // ==========================================
    // CheckPlayerName_NpcNameChange: 名前変更 NPC の重複チェック
    // OfflinePatch と同じ NG ワード判定を行い、重複チェックは省略して直接 ChangePlayerName へ。
    // ==========================================
    [HarmonyPatch(typeof(NCMBManager), "CheckPlayerName_NpcNameChange")]
    public static class NCMBManager_CheckPlayerName_NpcNameChange_Online_Patch
    {
        // OfflinePatch と同一の NG 名リスト
        private static readonly string[] s_ngNames = new string[]
        {
            "坂本", "西郷", "ミケ", "syo君", "K", "M", "O", "N君", "かじゃねこ", "キリザキ君",
            "モリ子", "N美", "美伊", "ノスタル志士", "獲威", "鋭", "霧崎鋭", "ei", "そっしー", "sossie",
            "多弁探偵SAKA", "ホームズ西", "パニ山パニ夫", "陰<<イン>>", "奈優", "冬香", "坂木リョウ", "西森タカ", "緑間希乃", "三ヶ原音子",
            "星野亜香里", "ゲラーマン", "坂本リョウマ", "西郷タカモリ", "緑野マッシュ", "三ヶ野原音狐子", "星野原亜香瑠璃", "一文梨無用之助", "底辺這擦周", "土場敷ぼり夫",
            "如月ザラギー", "hal"
        };

        static bool Prefix(NCMBManager __instance, string _userID, string _changedPlayerName, int _price)
        {
            if (!OnlineMode.IsActive) return true;
            try
            {
                var gm = SingletonMonoBehaviour<GameManager>.Instance;

                foreach (string ng in s_ngNames)
                {
                    if (_changedPlayerName == ng || (_changedPlayerName != null && _changedPlayerName.Contains("GUEST_")))
                    {
                        gm.ShowAlartWindow("", "その名前は使用できません");
                        var fld = typeof(NCMBManager).GetField("delegateOnFinishedNetworkProcess",
                            BindingFlags.NonPublic | BindingFlags.Instance);
                        if (fld != null) fld.SetValue(__instance, null);
                        return false;
                    }
                }

                if (string.IsNullOrEmpty(_changedPlayerName))
                {
                    gm.ShowAlartWindow("", "名前を入力してください");
                    var fld = typeof(NCMBManager).GetField("delegateOnFinishedNetworkProcess",
                        BindingFlags.NonPublic | BindingFlags.Instance);
                    if (fld != null) fld.SetValue(__instance, null);
                    return false;
                }

                // 重複チェック (ソーシャル同期 v2 の複製で確かめる。同期中は止める: 設計書 5.8)
                string note;
                if (!SocialV2.CanCheckUniqueness(out note))
                {
                    gm.ShowAlartWindow("", note);
                    var fld = typeof(NCMBManager).GetField("delegateOnFinishedNetworkProcess",
                        BindingFlags.NonPublic | BindingFlags.Instance);
                    if (fld != null) fld.SetValue(__instance, null);
                    return false;
                }
                if (KnownPlayersStore.NameTakenByOther(_changedPlayerName, gm.userID))
                {
                    gm.ShowAlartWindow("", "その名前は登録済みのため使用できません");
                    var fld = typeof(NCMBManager).GetField("delegateOnFinishedNetworkProcess",
                        BindingFlags.NonPublic | BindingFlags.Instance);
                    if (fld != null) fld.SetValue(__instance, null);
                    return false;
                }
                if (note != null) gm.ShowSystemMessage(note);

                SingletonMonoBehaviour<NCMBManager>.Instance.ChangePlayerName(_userID, _changedPlayerName, _price);
                return false;
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[CheckPlayerName_NpcNameChange/Online] " + ex);
                return true;
            }
        }
    }


    // ==========================================
    // ChangePlayerName: 名前変更を gm + Photon + ローカルセーブに反映
    //   - gm.userInformationList: 該当エントリの playerName を更新
    //   - PhotonNetwork.playerName: 即時に他クライアントへ反映
    //   - OfflineSaveDataManager.SavePlayerName: ユーザーの「本来の名前」として永続化
    //     (AnonymousMode 中は AssignedName と一致しない限り通る = 通常通り保存される)
    //   - SocialStore は触らない (playerName はサーバー横断のユーザー固有値であり、
    //     subPlayerName とは別物)
    // ==========================================
    [HarmonyPatch(typeof(NCMBManager), "ChangePlayerName")]
    public static class NCMBManager_ChangePlayerName_Online_Patch
    {
        static bool Prefix(NCMBManager __instance, string _userID, string _changedPlayerName, int _price)
        {
            if (!OnlineMode.IsActive) return true;
            try
            {
                var gm = SingletonMonoBehaviour<GameManager>.Instance;

                foreach (var u in gm.userInformationList)
                {
                    if (u.userID == _userID) u.playerName = _changedPlayerName;
                }

                // PhotonNetwork.playerName (= NickName) は書き換えない。
                // マルチでは NickName == userID が他クライアントの逆引き (MyCardBroadcast.
                // TryReadFor / フォロワー逆引き等) の前提で、名前で上書きすると次のマスター
                // 接続まで自分のカードが誰からも読めなくなる (名前検索にも出ない)。
                OfflineSaveDataManager.SavePlayerName(_changedPlayerName);

                // 完了デリゲート (NpcNameChangeController) が gm.playerName を新しい名前にする
                MyCardLocal.RunFinishedDelegate(__instance, true);
                MyCardLocal.SetIsBusyFalse(__instance);

                // 新しい名前を同室者へ配信 (BkPnm)。以前は再配信しておらず、
                // 次セッションまで旧名のまま疑似DBに記録され新しい名前で検索できなかった。
                if (_userID == gm.userID)
                {
                    if (!AnonymousMode.IsActive) gm.playerName = _changedPlayerName;
                    MyCardBroadcast.PublishSelf(gm);
                }
                return false;
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[ChangePlayerName/Online] " + ex);
                return true;
            }
        }
    }


    // ==========================================
    // MyCardScreenController.PressedMyCardOpenButton: 「マイカードを開く」ボタンの補完
    // ==========================================
    [HarmonyPatch(typeof(MyCardScreenController), "PressedMyCardOpenButton")]
    public static class MyCardScreenController_PressedMyCardOpenButton_Online_Patch
    {
        static void Prefix(MyCardScreenController __instance)
        {
            if (!OnlineMode.IsActive) return;
            try
            {
                var gm = SingletonMonoBehaviour<GameManager>.Instance;

                if (__instance.currentUserInformation == null
                    || string.IsNullOrEmpty(__instance.currentUserInformation.userID))
                {
                    __instance.currentUserInformation = MyCardLocal.CreateSelfUserInformation(gm);
                }

                MyCardLocal.EnsureSelfInList(gm);
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[PressedMyCardOpenButton/Online] " + ex);
            }
        }
    }
}
