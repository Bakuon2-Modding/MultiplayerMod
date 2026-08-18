using System;
using System.Collections.Generic;
using BakuonOfflinePatch;
using HarmonyLib;
using UnityEngine;

namespace PrivateServerMod
{
    // ==========================================
    // ギルド共有化パッチ群（Multiplayer モード）
    // ==========================================
    //
    // OfflinePatch の GuildPatches は `if (!PhotonNetwork.offlineMode) return true;` でガードして
    // いるため、Multiplayer 接続中 (offlineMode==false) は素通りして実 NCMB を叩いてしまう
    // (= NCMB が無いので事実上機能しない)。
    //
    // 本パッチ群は OnlineMode.IsActive == true のとき NCMB 呼び出しをローカル処理に差し替え、
    // GuildStore (サーバー固有 JSON で永続化) + GuildSync (RaiseEvent でクライアント間同期) により
    // プレイヤー間で共有されるギルドを実現する。
    //
    // OfflinePatch の Prefix より先に走らせるため [HarmonyPriority(Priority.High)] を付け、
    // すべて return false で元メソッド (=NCMB) の実行を止める。例外時も return false にして
    // 死んだ NCMB へフォールバックしない (isBusy はリセットする)。
    //
    // 承認制ギルド: SendJoinRequest は offline と同様に「直接加入」で扱う (非同期承認は master 常駐
    // 前提で複雑なため省略)。GetJoinRequest/AgreeJoinRequest は OfflinePatch 側の常時 no-op に委ねる。

    internal static class GuildLocal
    {
        // gm.guildInformationList を名前キーで update-or-add (重複防止)。
        internal static void UpsertGuildInfoInGM(GuildInformation info)
        {
            var gm = SingletonMonoBehaviour<GameManager>.Instance;
            if (gm == null || info == null) return;
            for (int i = 0; i < gm.guildInformationList.Count; i++)
            {
                if (gm.guildInformationList[i].guildName == info.guildName)
                {
                    gm.guildInformationList[i] = info;
                    return;
                }
            }
            gm.guildInformationList.Add(info);
        }

        internal static void RemoveGuildInfoInGM(string name)
        {
            var gm = SingletonMonoBehaviour<GameManager>.Instance;
            if (gm == null || string.IsNullOrEmpty(name)) return;
            gm.guildInformationList.RemoveAll(g => g.guildName == name);
        }

        // ネットワーク受信したギルドレコードを GameManager に反映する。
        internal static void ApplyRecordToGM(GuildRecord rec)
        {
            var gm = SingletonMonoBehaviour<GameManager>.Instance;
            if (gm == null || rec == null) return;

            if (rec.deleted)
            {
                RemoveGuildInfoInGM(rec.guildName);
                if (gm.myGuildName == rec.guildName)
                {
                    gm.myGuildName = "";
                    gm.isGuildMaster = false;
                    if (gm.myPlayerObject != null)
                    {
                        var fc = gm.myPlayerObject.GetComponent<FieldCharacterController>();
                        if (fc != null) fc.myGuildName = "";
                    }
                    UnsubscribeGuildChatChannel(rec.guildName);
                }
                return;
            }

            GuildInformation info = GuildStore.ToInfo(rec);

            // 自己修復: 自分の所属ギルドのレコードなら、自分をメンバーに含め直し、
            // マスターフラグを整合させる (同時更新で自分の加入が取りこぼされた場合の保険)。
            if (!string.IsNullOrEmpty(gm.myGuildName) && gm.myGuildName == rec.guildName)
            {
                if (!info.guildMemberUserIDList.Contains(gm.userID))
                {
                    info.guildMemberUserIDList.Add(gm.userID);
                    if (info.guildMemberCount < info.guildMemberUserIDList.Count)
                        info.guildMemberCount = info.guildMemberUserIDList.Count;
                }
                gm.isGuildMaster = (info.guildMasterUserID == gm.userID);
            }

            UpsertGuildInfoInGM(info);
        }

        internal static void SetIsBusyFalse(NCMBManager mgr) { MyCardLocal.SetIsBusyFalse(mgr); }

        // Photon Chat のギルドチャンネル購読。バニラは加入/作成の直後に Subscribe する
        // (NCMBManager.CreateGuild2/JoinGuild)。Prefix 差し替えでこれが抜けると
        // チャット再接続 (エリア移動) までギルドチャットが送信できない。
        // 未接続時は何もしない (PhotonChatManager.OnConnected の自動購読に任せる)。
        internal static void SubscribeGuildChatChannel(string guildName)
        {
            try
            {
                if (string.IsNullOrEmpty(guildName)) return;
                var chatManager = SingletonMonoBehaviour<PhotonChatManager>.Instance;
                if (chatManager == null || chatManager.chatClient == null) return;
                if (!chatManager.chatClient.CanChat) return;
                if (!chatManager.chatClient.CanChatInChannel(guildName))
                {
                    chatManager.chatClient.Subscribe(new string[] { guildName });
                    LogHelper.LogInfo("[Guild/Online] ギルドチャンネル購読: " + guildName);
                }
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[Guild/Online] ギルドチャンネル購読失敗: " + ex.Message);
            }
        }

        // 脱退/追放/解散時のチャンネル購読解除 (バニラ NCMBManager.LeaveGuild /
        // PhotonChatManager の "BanishGuild" 受信処理に相当)。
        internal static void UnsubscribeGuildChatChannel(string guildName)
        {
            try
            {
                if (string.IsNullOrEmpty(guildName)) return;
                var chatManager = SingletonMonoBehaviour<PhotonChatManager>.Instance;
                if (chatManager == null || chatManager.chatClient == null) return;
                if (!chatManager.chatClient.CanChat) return;
                chatManager.chatClient.Unsubscribe(new string[] { guildName });
                LogHelper.LogInfo("[Guild/Online] ギルドチャンネル購読解除: " + guildName);
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[Guild/Online] ギルドチャンネル購読解除失敗: " + ex.Message);
            }
        }
    }


    // ==========================================
    // CreateGuild
    // ==========================================
    [HarmonyPatch(typeof(NCMBManager), "CreateGuild")]
    public static class NCMBManager_CreateGuild_Online_Patch
    {
        [HarmonyPriority(Priority.High)]
        static bool Prefix(NCMBManager __instance, string _guildName, string _policy, string _approval, string _comment)
        {
            if (!OnlineMode.IsActive) return true;
            try
            {
                var gm = SingletonMonoBehaviour<GameManager>.Instance;
                if (string.IsNullOrEmpty(_guildName))
                {
                    gm.ShowSystemMessage("ギルド名が空です");
                    return false;
                }

                var guildInfo = new GuildInformation
                {
                    guildName = _guildName,
                    guildLevel = "1",
                    guildEXP = "0",
                    guildPolicy = _policy,
                    guildApproval = _approval,
                    guildComment = _comment,
                    guildMasterUserID = gm.userID,
                    guildMasterName = gm.playerName,
                    guildMemberCount = 1,
                    guildMemberUserIDList = new List<string> { gm.userID }
                };

                GuildLocal.UpsertGuildInfoInGM(guildInfo);
                GuildSync.BroadcastUpsert(GuildStore.UpsertFromInfo(guildInfo));

                gm.ShowSystemMessage("ギルド[" + _guildName + "]を作成しました");
                gm.myGuildName = _guildName;
                gm.isGuildMaster = true;
                GuildLocal.SubscribeGuildChatChannel(_guildName);

                foreach (var ui in gm.userInformationList)
                    if (ui.userID == gm.userID) ui.guildName = _guildName;

                if ((bool)SingletonMonoBehaviour<GuildScreenManager>.Instance)
                    SingletonMonoBehaviour<GuildScreenManager>.Instance.CloseRootMenu();

                SingletonMonoBehaviour<MenuScreenManager>.Instance.myCardGuildName = _guildName;

                var list = new List<string> { _guildName };
                gm.delegateOnGotGuildInformation = SingletonMonoBehaviour<MenuScreenManager>.Instance.ShowGuildCardFront;
                gm.GetGuildInformation(list);

                gm.IncrementMissionAchievement(MissionData.enumMissionID.Once_JoinGuild, 1);

                if (gm.myPlayerObject != null)
                {
                    var fc = gm.myPlayerObject.GetComponent<FieldCharacterController>();
                    if (fc != null) fc.myGuildName = _guildName;
                }

                OfflineSaveDataManager.SaveAllData();
                return false;
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[Guild/Online] CreateGuild: " + ex);
                GuildLocal.SetIsBusyFalse(__instance);
                return false;
            }
        }
    }


    // ==========================================
    // CreateGuild2: ギルド作成後の UserData 更新相当
    // ==========================================
    [HarmonyPatch(typeof(NCMBManager), "CreateGuild2")]
    public static class NCMBManager_CreateGuild2_Online_Patch
    {
        [HarmonyPriority(Priority.High)]
        static bool Prefix(NCMBManager __instance, string _guildName, bool _isGuildMaster)
        {
            if (!OnlineMode.IsActive) return true;
            try
            {
                var gm = SingletonMonoBehaviour<GameManager>.Instance;
                gm.myGuildName = _guildName;
                gm.isGuildMaster = _isGuildMaster;
                GuildLocal.SubscribeGuildChatChannel(_guildName);

                foreach (var ui in gm.userInformationList)
                    if (ui.userID == gm.userID) ui.guildName = _guildName;

                // ストアにギルドがあれば自分をメンバーに含めて共有
                var rec = GuildStore.Get(_guildName);
                if (rec != null)
                {
                    var info = GuildStore.ToInfo(rec);
                    if (!info.guildMemberUserIDList.Contains(gm.userID))
                    {
                        info.guildMemberUserIDList.Add(gm.userID);
                        info.guildMemberCount = info.guildMemberUserIDList.Count;
                        GuildLocal.UpsertGuildInfoInGM(info);
                        GuildSync.BroadcastUpsert(GuildStore.UpsertFromInfo(info));
                    }
                }

                if ((bool)SingletonMonoBehaviour<GuildScreenManager>.Instance)
                    SingletonMonoBehaviour<GuildScreenManager>.Instance.CloseRootMenu();

                SingletonMonoBehaviour<MenuScreenManager>.Instance.myCardGuildName = _guildName;

                var list = new List<string> { _guildName };
                gm.delegateOnGotGuildInformation = SingletonMonoBehaviour<MenuScreenManager>.Instance.ShowGuildCardFront;
                gm.GetGuildInformation(list);

                gm.IncrementMissionAchievement(MissionData.enumMissionID.Once_JoinGuild, 1);

                if (gm.myPlayerObject != null)
                {
                    var fc = gm.myPlayerObject.GetComponent<FieldCharacterController>();
                    if (fc != null) fc.myGuildName = _guildName;
                }

                return false;
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[Guild/Online] CreateGuild2: " + ex);
                GuildLocal.SetIsBusyFalse(__instance);
                return false;
            }
        }
    }


    // ==========================================
    // GetGuildInformation: 共有ストアからギルド情報を返す
    // ==========================================
    [HarmonyPatch(typeof(NCMBManager), "GetGuildInformation", new Type[] { typeof(List<string>), typeof(List<string>) })]
    public static class NCMBManager_GetGuildInformation_Online_Patch
    {
        [HarmonyPriority(Priority.High)]
        static bool Prefix(NCMBManager __instance, List<string> _list, List<string> _originalList)
        {
            if (!OnlineMode.IsActive) return true;
            try
            {
                var gm = SingletonMonoBehaviour<GameManager>.Instance;

                foreach (string name in _list)
                {
                    if (string.IsNullOrEmpty(name)) continue;
                    var rec = GuildStore.Get(name);
                    if (rec != null)
                    {
                        GuildLocal.UpsertGuildInfoInGM(GuildStore.ToInfo(rec));
                    }
                    else
                    {
                        // 共有ストアに無い → 最小ダミー (名前のみ) を補完
                        GuildLocal.UpsertGuildInfoInGM(new GuildInformation
                        {
                            guildName = name,
                            guildLevel = "1",
                            guildEXP = "0",
                            guildPolicy = "自由",
                            guildApproval = "0",
                            guildComment = "",
                            guildMasterUserID = gm.userID,
                            guildMasterName = gm.playerName,
                            guildMemberCount = 1
                        });
                    }
                }

                if (gm.delegateOnGotGuildInformation != null)
                    gm.delegateOnGotGuildInformation(_originalList, true);
                gm.initializeDelegate();
                GuildLocal.SetIsBusyFalse(__instance);
                return false;
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[Guild/Online] GetGuildInformation: " + ex);
                GuildLocal.SetIsBusyFalse(__instance);
                return false;
            }
        }
    }


    // ==========================================
    // GetGuildMember: 共有ストアのメンバーリストで埋めて表示
    // ==========================================
    [HarmonyPatch(typeof(NCMBManager), "GetGuildMember")]
    public static class NCMBManager_GetGuildMember_Online_Patch
    {
        [HarmonyPriority(Priority.High)]
        static bool Prefix(NCMBManager __instance, string _guildName, int _skip)
        {
            if (!OnlineMode.IsActive) return true;
            try
            {
                var gm = SingletonMonoBehaviour<GameManager>.Instance;
                var rec = GuildStore.Get(_guildName);
                if (rec != null) GuildLocal.UpsertGuildInfoInGM(GuildStore.ToInfo(rec));

                gm.ShowSystemMessage("ギルドメンバー取得成功");
                SingletonMonoBehaviour<MenuScreenManager>.Instance.ShowGuildMemberList(_guildName);
                GuildLocal.SetIsBusyFalse(__instance);
                return false;
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[Guild/Online] GetGuildMember: " + ex);
                GuildLocal.SetIsBusyFalse(__instance);
                return false;
            }
        }
    }


    // ==========================================
    // JoinGuild: 自分をメンバーに追加して共有
    // ==========================================
    [HarmonyPatch(typeof(NCMBManager), "JoinGuild")]
    public static class NCMBManager_JoinGuild_Online_Patch
    {
        [HarmonyPriority(Priority.High)]
        static bool Prefix(NCMBManager __instance, string _userID, string _guildName)
        {
            if (!OnlineMode.IsActive) return true;
            try
            {
                var gm = SingletonMonoBehaviour<GameManager>.Instance;
                var rec = GuildStore.Get(_guildName);
                if (rec == null)
                {
                    gm.ShowSystemMessage("ギルドが見つかりません");
                    GuildLocal.SetIsBusyFalse(__instance);
                    return false;
                }

                var info = GuildStore.ToInfo(rec);
                if (!info.guildMemberUserIDList.Contains(_userID))
                    info.guildMemberUserIDList.Add(_userID);
                info.guildMemberCount = info.guildMemberUserIDList.Count;

                GuildLocal.UpsertGuildInfoInGM(info);
                GuildSync.BroadcastUpsert(GuildStore.UpsertFromInfo(info));

                gm.ShowSystemMessage("ギルドに加入しました");
                gm.myGuildName = _guildName;
                gm.isGuildMaster = (info.guildMasterUserID == _userID);
                GuildLocal.SubscribeGuildChatChannel(_guildName);

                foreach (var ui in gm.userInformationList)
                    if (ui.userID == _userID) ui.guildName = _guildName;

                SingletonMonoBehaviour<MenuScreenManager>.Instance.CloseMyCardEditor();

                var list = new List<string> { _userID };
                gm.delegateOnGotUserInformation = SingletonMonoBehaviour<MenuScreenManager>.Instance.ShowMyCardFront;
                gm.GetUserInformation(list);

                if (gm.myPlayerObject != null)
                {
                    var fc = gm.myPlayerObject.GetComponent<FieldCharacterController>();
                    if (fc != null) fc.myGuildName = _guildName;
                }

                gm.IncrementMissionAchievement(MissionData.enumMissionID.Once_JoinGuild, 1);
                OfflineSaveDataManager.SaveAllData();
                GuildLocal.SetIsBusyFalse(__instance);
                return false;
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[Guild/Online] JoinGuild: " + ex);
                GuildLocal.SetIsBusyFalse(__instance);
                return false;
            }
        }
    }


    // ==========================================
    // SendJoinRequest: Multiplayer では承認なしで直接加入 (offline と同じ扱い)
    // ==========================================
    [HarmonyPatch(typeof(NCMBManager), "SendJoinRequest")]
    public static class NCMBManager_SendJoinRequest_Online_Patch
    {
        [HarmonyPriority(Priority.High)]
        static bool Prefix(NCMBManager __instance, string _userID, string _playerName,
            string _guildName, string _guildMasterUserID)
        {
            if (!OnlineMode.IsActive) return true;
            try
            {
                SingletonMonoBehaviour<GameManager>.Instance.ShowSystemMessage("ギルドに加入しました");
                SingletonMonoBehaviour<NCMBManager>.Instance.JoinGuild(_userID, _guildName);
                GuildLocal.SetIsBusyFalse(__instance);
                return false;
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[Guild/Online] SendJoinRequest: " + ex);
                GuildLocal.SetIsBusyFalse(__instance);
                return false;
            }
        }
    }


    // ==========================================
    // LeaveGuild: 自分を外して共有 (最後の1人なら削除、マスターなら委譲)
    // ==========================================
    [HarmonyPatch(typeof(NCMBManager), "LeaveGuild")]
    public static class NCMBManager_LeaveGuild_Online_Patch
    {
        [HarmonyPriority(Priority.High)]
        static bool Prefix(NCMBManager __instance, string _userID, string _guildName)
        {
            if (!OnlineMode.IsActive) return true;
            try
            {
                var gm = SingletonMonoBehaviour<GameManager>.Instance;
                var rec = GuildStore.Get(_guildName);
                if (rec != null)
                {
                    var info = GuildStore.ToInfo(rec);
                    info.guildMemberUserIDList.Remove(_userID);
                    info.guildMemberCount = info.guildMemberUserIDList.Count;

                    if (info.guildMemberUserIDList.Count == 0)
                    {
                        GuildSync.BroadcastUpsert(GuildStore.Tombstone(_guildName));
                    }
                    else
                    {
                        // マスターが抜けたら先頭メンバーへ委譲
                        if (info.guildMasterUserID == _userID)
                        {
                            info.guildMasterUserID = info.guildMemberUserIDList[0];
                            info.guildMasterName = "";
                        }
                        GuildSync.BroadcastUpsert(GuildStore.UpsertFromInfo(info));
                    }
                }

                gm.ShowSystemMessage("ギルドを脱退しました");
                foreach (var ui in gm.userInformationList)
                    if (ui.userID == _userID) ui.guildName = "";

                gm.myGuildName = "";
                gm.isGuildMaster = false;

                SingletonMonoBehaviour<MenuScreenManager>.Instance.CloseGuildCard();
                if ((bool)SingletonMonoBehaviour<GuildScreenManager>.Instance)
                    SingletonMonoBehaviour<GuildScreenManager>.Instance.CloseRootMenu();

                var list = new List<string> { _userID };
                gm.delegateOnGotUserInformation = SingletonMonoBehaviour<MenuScreenManager>.Instance.ShowMyCardFront;
                gm.GetUserInformation(list);

                if (gm.myPlayerObject != null)
                {
                    var fc = gm.myPlayerObject.GetComponent<FieldCharacterController>();
                    if (fc != null) fc.myGuildName = "";
                }

                GuildLocal.UnsubscribeGuildChatChannel(_guildName);
                GuildLocal.RemoveGuildInfoInGM(_guildName); // 自分の表示リストからは外す
                OfflineSaveDataManager.SaveAllData();
                GuildLocal.SetIsBusyFalse(__instance);
                return false;
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[Guild/Online] LeaveGuild: " + ex);
                GuildLocal.SetIsBusyFalse(__instance);
                return false;
            }
        }
    }


    // ==========================================
    // BanishGuildMember: マスターがメンバーを追放して共有
    // ==========================================
    [HarmonyPatch(typeof(NCMBManager), "BanishGuildMember")]
    public static class NCMBManager_BanishGuildMember_Online_Patch
    {
        [HarmonyPriority(Priority.High)]
        static bool Prefix(NCMBManager __instance, string _userID, string _guildName)
        {
            if (!OnlineMode.IsActive) return true;
            try
            {
                var gm = SingletonMonoBehaviour<GameManager>.Instance;
                var rec = GuildStore.Get(_guildName);
                if (rec != null)
                {
                    var info = GuildStore.ToInfo(rec);
                    info.guildMemberUserIDList.Remove(_userID);
                    info.guildMemberCount = Math.Max(1, info.guildMemberUserIDList.Count);
                    GuildLocal.UpsertGuildInfoInGM(info);
                    GuildSync.BroadcastUpsert(GuildStore.UpsertFromInfo(info));
                }

                gm.ShowSystemMessage("ギルドから追放しました");
                foreach (var ui in gm.userInformationList)
                    if (ui.userID == _userID) ui.guildName = "";

                // 追放された本人へバニラ互換の "BanishGuild" プライベートメッセージを送る。
                // 受信側は PhotonChatManager の既存ハンドラが myGuildName クリアと
                // ギルドチャンネルの Unsubscribe を行う (EV_GUILD_UPSERT だけだと
                // ApplyRecordToGM の自己修復が本人をメンバーに戻してしまい追放が伝わらない)。
                try
                {
                    var chatManager = SingletonMonoBehaviour<PhotonChatManager>.Instance;
                    if (chatManager != null && chatManager.chatClient != null && chatManager.chatClient.CanChat)
                    {
                        string[] banishMsg = new string[3] { "BanishGuild", _userID, _guildName };
                        chatManager.chatClient.SendPrivateMessage(_userID, banishMsg);
                    }
                }
                catch (Exception ex)
                {
                    LogHelper.LogWarning("[Guild/Online] BanishGuild 通知失敗: " + ex.Message);
                }

                SingletonMonoBehaviour<MenuScreenManager>.Instance.CloseGuildCard();
                var list = new List<string> { _userID };
                gm.delegateOnGotUserInformation = SingletonMonoBehaviour<MenuScreenManager>.Instance.ShowMyCardFront;
                gm.GetUserInformation(list);

                GuildLocal.SetIsBusyFalse(__instance);
                return false;
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[Guild/Online] BanishGuildMember: " + ex);
                GuildLocal.SetIsBusyFalse(__instance);
                return false;
            }
        }
    }


    // ==========================================
    // SearchGuild: 共有ストアを検索 → GetGuildInformation で結果表示
    // ==========================================
    [HarmonyPatch(typeof(NCMBManager), "SearchGuild")]
    public static class NCMBManager_SearchGuild_Online_Patch
    {
        [HarmonyPriority(Priority.High)]
        static bool Prefix(NCMBManager __instance, int _skip, List<string> _list,
            string _policy, string _apploval, int _memberCountMin, int _memberCountMax)
        {
            if (!OnlineMode.IsActive) return true;
            try
            {
                var gm = SingletonMonoBehaviour<GameManager>.Instance;
                var names = GuildStore.Search(_policy, _apploval, _memberCountMin, _memberCountMax);

                if (names.Count == 0)
                {
                    gm.ShowSystemMessage("条件に合うギルドが存在しません");
                    GuildLocal.SetIsBusyFalse(__instance);
                    return false;
                }

                foreach (var n in names)
                    if (!_list.Contains(n)) _list.Add(n);

                gm.delegateOnGotGuildInformation = SingletonMonoBehaviour<GuildScreenManager>.Instance.OutputGuildSearchResult;
                gm.GetGuildInformation(_list); // online パッチが処理し isBusy を落とす
                return false;
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[Guild/Online] SearchGuild: " + ex);
                GuildLocal.SetIsBusyFalse(__instance);
                return false;
            }
        }
    }


    // ==========================================
    // SaveGuildCardEditResult: ギルドカード編集を共有
    // ==========================================
    [HarmonyPatch(typeof(NCMBManager), "SaveGuildCardEditResult")]
    public static class NCMBManager_SaveGuildCardEditResult_Online_Patch
    {
        [HarmonyPriority(Priority.High)]
        static bool Prefix(NCMBManager __instance, string _guildName, string _policy,
            string _approval, string _comment)
        {
            if (!OnlineMode.IsActive) return true;
            try
            {
                var gm = SingletonMonoBehaviour<GameManager>.Instance;
                var rec = GuildStore.Get(_guildName);
                if (rec != null)
                {
                    var info = GuildStore.ToInfo(rec);
                    info.guildPolicy = _policy;
                    info.guildApproval = _approval;
                    info.guildComment = _comment;
                    GuildLocal.UpsertGuildInfoInGM(info);
                    GuildSync.BroadcastUpsert(GuildStore.UpsertFromInfo(info));
                }

                gm.ShowSystemMessage("ギルド情報を更新しました");
                SingletonMonoBehaviour<MenuScreenManager>.Instance.CloseGuildCardEditor();
                var list = new List<string> { _guildName };
                gm.delegateOnGotGuildInformation = SingletonMonoBehaviour<MenuScreenManager>.Instance.ShowGuildCardFront;
                gm.GetGuildInformation(list);
                GuildLocal.SetIsBusyFalse(__instance);
                return false;
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[Guild/Online] SaveGuildCardEditResult: " + ex);
                GuildLocal.SetIsBusyFalse(__instance);
                return false;
            }
        }
    }


    // ==========================================
    // UpdateGuildInformation: ギルド情報更新を共有 (policy/approval は int)
    // ==========================================
    [HarmonyPatch(typeof(NCMBManager), "UpdateGuildInformation")]
    public static class NCMBManager_UpdateGuildInformation_Online_Patch
    {
        [HarmonyPriority(Priority.High)]
        static bool Prefix(NCMBManager __instance, string _guildName, int _policy,
            int _approval, string _comment)
        {
            if (!OnlineMode.IsActive) return true;
            try
            {
                var gm = SingletonMonoBehaviour<GameManager>.Instance;
                var rec = GuildStore.Get(_guildName);
                if (rec != null)
                {
                    var info = GuildStore.ToInfo(rec);
                    info.guildPolicy = _policy.ToString();
                    info.guildApproval = _approval.ToString();
                    info.guildComment = _comment;
                    GuildLocal.UpsertGuildInfoInGM(info);
                    GuildSync.BroadcastUpsert(GuildStore.UpsertFromInfo(info));
                }

                gm.ShowSystemMessage("ギルド[" + _guildName + "]\n情報を更新しました");
                SingletonMonoBehaviour<MenuScreenManager>.Instance.myCardGuildName = _guildName;
                var list = new List<string> { _guildName };
                gm.delegateOnGotGuildInformation = SingletonMonoBehaviour<MenuScreenManager>.Instance.ShowGuildCardFront;
                gm.GetGuildInformation(list);
                GuildLocal.SetIsBusyFalse(__instance);
                return false;
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[Guild/Online] UpdateGuildInformation: " + ex);
                GuildLocal.SetIsBusyFalse(__instance);
                return false;
            }
        }
    }


    // ==========================================
    // UpdateGuildMemberCount / UpdateGuildMemberCount2: no-op
    // (メンバー数は Join/Leave/Banish で常にストアに反映済み。offline も no-op)
    // ==========================================
    [HarmonyPatch(typeof(NCMBManager), "UpdateGuildMemberCount", new Type[] { typeof(string) })]
    public static class NCMBManager_UpdateGuildMemberCount_Online_Patch
    {
        [HarmonyPriority(Priority.High)]
        static bool Prefix()
        {
            if (!OnlineMode.IsActive) return true;
            return false;
        }
    }

    [HarmonyPatch(typeof(NCMBManager), "UpdateGuildMemberCount2")]
    public static class NCMBManager_UpdateGuildMemberCount2_Online_Patch
    {
        [HarmonyPriority(Priority.High)]
        static bool Prefix()
        {
            if (!OnlineMode.IsActive) return true;
            return false;
        }
    }


    // ==========================================
    // CheckGuildMemberCount: 常に加入可能 (capacity チェックを通す)
    // ==========================================
    [HarmonyPatch(typeof(NCMBManager), "CheckGuildMemberCount")]
    public static class NCMBManager_CheckGuildMemberCount_Online_Patch
    {
        [HarmonyPriority(Priority.High)]
        static bool Prefix(NCMBManager __instance, string _guildName)
        {
            if (!OnlineMode.IsActive) return true;
            try
            {
                MyCardLocal.RunFinishedDelegate(__instance, true);
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[Guild/Online] CheckGuildMemberCount: " + ex);
            }
            return false;
        }
    }


    // ==========================================
    // EraceGuild: ギルド削除を共有 (tombstone)
    // ==========================================
    [HarmonyPatch(typeof(NCMBManager), "EraceGuild")]
    public static class NCMBManager_EraceGuild_Online_Patch
    {
        [HarmonyPriority(Priority.High)]
        static bool Prefix(NCMBManager __instance, string _guildName)
        {
            if (!OnlineMode.IsActive) return true;
            try
            {
                GuildSync.BroadcastUpsert(GuildStore.Tombstone(_guildName));
                GuildLocal.RemoveGuildInfoInGM(_guildName);
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[Guild/Online] EraceGuild: " + ex);
            }
            return false;
        }
    }
}
