using System;
using System.Collections.Generic;
using BakuonOfflinePatch;
using HarmonyLib;

namespace PrivateServerMod
{
    // ==========================================
    // ギルド共有化パッチ群 (マルチプレイ中)
    // ==========================================
    //
    // OfflinePatch の GuildPatches は `if (!PhotonNetwork.offlineMode) return true;` でガードして
    // いるため、マルチ接続中は素通りして実 NCMB を叩いてしまう (= 事実上機能しない)。
    // 本パッチ群は OnlineMode.IsActive のとき NCMB 呼び出しをローカル処理に差し替え、
    // ソーシャル同期 v2 の GuildStore (guild コレクション) で共有ギルドを実現する。
    //
    //  ・加入/脱退 = 自分のカードのギルド名を書き換えるだけ (メンバーはカードから導出)
    //  ・説明/方針の編集・追放・解散・マスター譲渡 = ギルドマスターだけがギルドのレコードを書き換える
    //
    // OfflinePatch の Prefix より先に走らせるため [HarmonyPriority(Priority.High)] を付け、
    // すべて return false で元メソッド (=NCMB) の実行を止める。
    //
    // 承認制ギルド: SendJoinRequest は「直接加入」で扱う (非同期承認は常駐サーバー前提のため省略)。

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

        // 自分の所属ギルドを変える (カードのギルド名 = メンバーシップ)。複製と同室者へ配る
        internal static void SetMyGuild(GameManager gm, string guildName, bool isMaster)
        {
            gm.myGuildName = guildName ?? "";
            gm.isGuildMaster = isMaster && !string.IsNullOrEmpty(guildName);
            foreach (var ui in gm.userInformationList)
                if (ui.userID == gm.userID) ui.guildName = gm.myGuildName;
            if (gm.myPlayerObject != null)
            {
                var fc = gm.myPlayerObject.GetComponent<FieldCharacterController>();
                if (fc != null) fc.myGuildName = gm.myGuildName;
            }
            MyCardBroadcast.PublishSelf(gm);
        }

        // 複製でギルドのレコードが変わったとき (自分の操作・受信の両方)
        internal static void OnGuildRecordChanged(Rec rec)
        {
            var gm = SingletonMonoBehaviour<GameManager>.Instance;
            if (gm == null || rec == null) return;
            try
            {
                if (rec.Deleted)
                {
                    RemoveGuildInfoInGM(rec.Key);
                    if (gm.myGuildName == rec.Key)
                    {
                        UnsubscribeGuildChatChannel(rec.Key);
                        SetMyGuild(gm, "", false);
                        gm.ShowSystemMessage("ギルド[" + rec.Key + "]は解散しました");
                    }
                    return;
                }

                if (gm.myGuildName == rec.Key)
                {
                    // 追放されていたら所属を外す (カードの版が上がるので、後で再加入すれば戻れる)
                    var d = GuildData.Decode(rec.Payload);
                    if (GuildStore.IsBanned(d, gm.userID, KnownPlayersStore.CardVersion(gm.userID)) && rec.Owner != gm.userID)
                    {
                        UnsubscribeGuildChatChannel(rec.Key);
                        SetMyGuild(gm, "", false);
                        RemoveGuildInfoInGM(rec.Key);
                        gm.ShowSystemMessage("ギルド[" + rec.Key + "]から追放されました");
                        return;
                    }
                    gm.isGuildMaster = rec.Owner == gm.userID;
                }

                // gm に載っているギルドだけ表示を更新する (全ギルドを載せる必要はない)
                foreach (var g in gm.guildInformationList)
                {
                    if (g.guildName == rec.Key) { UpsertGuildInfoInGM(GuildStore.ToInfo(rec)); break; }
                }
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[Guild/Online] ギルド変更の反映に失敗: " + ex.Message);
            }
        }

        // マスターが抜けるギルドの後始末: 自分以外のメンバー (最終ログインが新しい人) へ譲る。
        // 誰もいなければ、allowDissolve のときだけ解散する (false なら記録を残して後で決める)
        internal static void HandOverOrDissolve(Rec rec, string myUserId, bool allowDissolve)
        {
            var members = GuildStore.Members(rec.Key, GuildData.Decode(rec.Payload));
            string next = null;
            DateTime best = DateTime.MinValue;
            foreach (var uid in members)
            {
                if (uid == myUserId) continue;
                var t = KnownPlayersStore.LastLogin(uid);
                if (next == null || t > best) { next = uid; best = t; }
            }
            if (next != null)
            {
                var card = KnownPlayersStore.TryGet(next);
                GuildStore.Transfer(rec.Key, myUserId, next, card != null ? card.playerName : "");
                LogHelper.LogInfo("[Guild/Online] ギルド[" + rec.Key + "]のマスターを譲渡: " + next);
            }
            else if (allowDissolve)
            {
                GuildStore.Dissolve(rec.Key, myUserId);
                LogHelper.LogInfo("[Guild/Online] ギルド[" + rec.Key + "]を解散 (他のメンバーなし)");
            }
            else
            {
                LogHelper.LogInfo("[Guild/Online] ギルド[" + rec.Key + "]の後始末を同期後に回します (他のメンバーが見当たらず、同期が未完了)");
            }
        }

        // 同期が終わったとき: 「自分がマスターなのに、自分はもう所属していないギルド」の後始末をする
        // (同期前に脱退して決められなかった分。メンバーがいれば譲り、いなければ解散)
        internal static void SettleLeftGuilds()
        {
            try
            {
                var gm = SingletonMonoBehaviour<GameManager>.Instance;
                if (gm == null || string.IsNullOrEmpty(gm.userID) || !ReplicaSync.EverSynced) return;
                // 所属の判定は、複製に書いた自分のカード (入室時に書く) でも確かめる。
                // 所属の読み込み前などで gm.myGuildName が空のまま、今いるギルドを手放してしまわないように
                Rec myCard = ReplicaStore.Current.Get(Coll.Card, gm.userID);
                if (myCard == null) return;
                string cardGuild = CardData.TagGuild(myCard.Tag);
                var mine = new List<Rec>();
                foreach (var r in ReplicaStore.Current[Coll.Guild].All())
                    if (!r.Deleted && r.Owner == gm.userID && r.Key != gm.myGuildName && r.Key != cardGuild) mine.Add(r);
                foreach (var r in mine) HandOverOrDissolve(r, gm.userID, true);
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[Guild/Online] 脱退済みギルドの後始末に失敗: " + ex.Message);
            }
        }

        internal static void SetIsBusyFalse(NCMBManager mgr) { MyCardLocal.SetIsBusyFalse(mgr); }

        // Photon Chat のギルドチャンネル購読。バニラは加入/作成の直後に Subscribe する
        // (NCMBManager.CreateGuild2/JoinGuild)。Prefix 差し替えでこれが抜けると
        // チャット再接続 (エリア移動) までギルドチャットが送信できない。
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

        // 脱退/追放/解散時のチャンネル購読解除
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

        // 同期中は一覧が欠けている可能性を伝える
        internal static void NoteIfSyncing(GameManager gm)
        {
            if (gm != null && SocialV2.IsSyncing) gm.ShowSystemMessage("同期中のため、まだ表示されていないギルド・メンバーがいる可能性があります");
        }
    }


    // ==========================================
    // CreateGuild: 名前の重複を確かめてから作る (同期中は止める。設計書 5.8)
    // ==========================================
    [HarmonyPatch(typeof(NCMBManager), "CreateGuild")]
    public static class NCMBManager_CreateGuild_Online_Patch
    {
        [HarmonyPriority(Priority.High)]
        static bool Prefix(NCMBManager __instance, string _guildName, string _policy, string _approval, string _comment)
        {
            if (!OnlineMode.IsActive) return true;
            var gm = SingletonMonoBehaviour<GameManager>.Instance;
            try
            {
                if (string.IsNullOrEmpty(_guildName))
                {
                    gm.ShowSystemMessage("ギルド名が空です");
                    return false;
                }

                string note;
                if (!SocialV2.CanCheckUniqueness(out note))
                {
                    gm.ShowAlartWindow("", note);
                    return false;
                }
                if (GuildStore.Exists(_guildName))
                {
                    gm.ShowAlartWindow("", "その名前のギルドは既に存在します");
                    return false;
                }
                if (note != null) gm.ShowSystemMessage(note);

                if (GuildStore.Create(_guildName, _policy, _approval, _comment, gm.userID, gm.playerName) == null)
                {
                    gm.ShowAlartWindow("", "その名前のギルドは既に存在します");
                    return false;
                }

                gm.ShowSystemMessage("ギルド[" + _guildName + "]を作成しました");
                GuildLocal.SetMyGuild(gm, _guildName, true);
                GuildLocal.SubscribeGuildChatChannel(_guildName);
                GuildLocal.UpsertGuildInfoInGM(GuildStore.GetInfo(_guildName));

                if ((bool)SingletonMonoBehaviour<GuildScreenManager>.Instance)
                    SingletonMonoBehaviour<GuildScreenManager>.Instance.CloseRootMenu();

                SingletonMonoBehaviour<MenuScreenManager>.Instance.myCardGuildName = _guildName;

                var list = new List<string> { _guildName };
                gm.delegateOnGotGuildInformation = SingletonMonoBehaviour<MenuScreenManager>.Instance.ShowGuildCardFront;
                gm.GetGuildInformation(list);

                gm.IncrementMissionAchievement(MissionData.enumMissionID.Once_JoinGuild, 1);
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
    // CreateGuild2: ギルド作成/加入後の所属反映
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
                GuildLocal.SetMyGuild(gm, _guildName, _isGuildMaster);
                GuildLocal.SubscribeGuildChatChannel(_guildName);

                if ((bool)SingletonMonoBehaviour<GuildScreenManager>.Instance)
                    SingletonMonoBehaviour<GuildScreenManager>.Instance.CloseRootMenu();

                SingletonMonoBehaviour<MenuScreenManager>.Instance.myCardGuildName = _guildName;

                var list = new List<string> { _guildName };
                gm.delegateOnGotGuildInformation = SingletonMonoBehaviour<MenuScreenManager>.Instance.ShowGuildCardFront;
                gm.GetGuildInformation(list);

                gm.IncrementMissionAchievement(MissionData.enumMissionID.Once_JoinGuild, 1);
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
                    var info = GuildStore.GetInfo(name);
                    if (info != null)
                    {
                        GuildLocal.UpsertGuildInfoInGM(info);
                    }
                    else
                    {
                        // 共有ストアに無い (未同期) → 最小ダミー (名前のみ) を補完
                        GuildLocal.UpsertGuildInfoInGM(new GuildInformation
                        {
                            guildName = name,
                            guildLevel = "1",
                            guildEXP = "0",
                            guildPolicy = "自由",
                            guildApproval = "0",
                            guildComment = "",
                            guildMasterUserID = "",
                            guildMasterName = "",
                            guildMemberCount = 1,
                            guildMemberUserIDList = new List<string>()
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
    // GetGuildMember: メンバー (カードから導出) で埋めて表示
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
                var info = GuildStore.GetInfo(_guildName);
                if (info != null) GuildLocal.UpsertGuildInfoInGM(info);

                gm.ShowSystemMessage("ギルドメンバー取得成功");
                GuildLocal.NoteIfSyncing(gm);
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
    // JoinGuild: 自分のカードのギルド名を書き換えるだけ (メンバーはカードから導出)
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
                Rec rec = GuildStore.GetRec(_guildName);
                if (rec == null)
                {
                    gm.ShowSystemMessage("ギルドが見つかりません");
                    GuildLocal.SetIsBusyFalse(__instance);
                    return false;
                }

                // 過去に追放されていた場合、カードの版を追放時刻より新しくして加入する
                // (追放時刻はマスターの時計。自分の時計が遅れていても確実にメンバーへ戻れるように)
                long banVer;
                if (GuildData.Decode(rec.Payload).bans.TryGetValue(gm.userID, out banVer))
                    SocialV2.MinOwnCardVersion = banVer + 1;

                gm.ShowSystemMessage("ギルドに加入しました");
                GuildLocal.SetMyGuild(gm, _guildName, rec.Owner == _userID);
                GuildLocal.SubscribeGuildChatChannel(_guildName);
                GuildLocal.UpsertGuildInfoInGM(GuildStore.GetInfo(_guildName));

                SingletonMonoBehaviour<MenuScreenManager>.Instance.CloseMyCardEditor();

                var list = new List<string> { _userID };
                gm.delegateOnGotUserInformation = SingletonMonoBehaviour<MenuScreenManager>.Instance.ShowMyCardFront;
                gm.GetUserInformation(list);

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
    // SendJoinRequest: マルチでは承認なしで直接加入 (offline と同じ扱い)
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
    // LeaveGuild: 自分のカードからギルド名を外す。
    // マスターが抜けるときは他のメンバーへ譲り、誰もいなければ解散する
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
                Rec rec = GuildStore.GetRec(_guildName);
                if (rec != null && rec.Owner == _userID)
                {
                    // マスターが抜ける: 他のメンバーへ譲るか、誰もいなければ解散する。
                    // 同期が済んでおらず他のメンバーが見当たらない場合は、ここでは決めずに記録を残し、
                    // 次に同期が終わったときに後始末する (GuildLocal.SettleLeftGuilds)
                    GuildLocal.HandOverOrDissolve(rec, _userID, ReplicaSync.EverSynced);
                }

                gm.ShowSystemMessage("ギルドを脱退しました");
                GuildLocal.SetMyGuild(gm, "", false);

                SingletonMonoBehaviour<MenuScreenManager>.Instance.CloseGuildCard();
                if ((bool)SingletonMonoBehaviour<GuildScreenManager>.Instance)
                    SingletonMonoBehaviour<GuildScreenManager>.Instance.CloseRootMenu();

                var list = new List<string> { _userID };
                gm.delegateOnGotUserInformation = SingletonMonoBehaviour<MenuScreenManager>.Instance.ShowMyCardFront;
                gm.GetUserInformation(list);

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
    // BanishGuildMember: マスターが追放リストに載せる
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
                // 追放時刻を記録する。相手のカードの版がこれ以下の間はメンバーとみなさない
                long banVer = Math.Max(Clock.NowMs(), KnownPlayersStore.CardVersion(_userID));
                if (GuildStore.Edit(_guildName, gm.userID, d => d.bans[_userID] = banVer) == null)
                {
                    gm.ShowSystemMessage("ギルドマスターではないため追放できません");
                    GuildLocal.SetIsBusyFalse(__instance);
                    return false;
                }
                GuildLocal.UpsertGuildInfoInGM(GuildStore.GetInfo(_guildName));

                gm.ShowSystemMessage("ギルドから追放しました");
                foreach (var ui in gm.userInformationList)
                    if (ui.userID == _userID) ui.guildName = "";

                // 追放された本人がオンラインならバニラ互換の "BanishGuild" も送る
                // (受信側の PhotonChatManager が所属を外す。オフラインなら次の同期で追放リストを見て外れる)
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
                GuildLocal.NoteIfSyncing(gm);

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
    // SaveGuildCardEditResult: ギルドカード編集 (マスターのみ)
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
                if (GuildStore.Edit(_guildName, gm.userID, d => { d.policy = _policy ?? ""; d.approval = _approval ?? "0"; d.comment = _comment ?? ""; }) != null)
                {
                    GuildLocal.UpsertGuildInfoInGM(GuildStore.GetInfo(_guildName));
                    gm.ShowSystemMessage("ギルド情報を更新しました");
                }
                else
                {
                    gm.ShowSystemMessage("ギルドマスターではないため更新できません");
                }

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
    // UpdateGuildInformation: ギルド情報更新 (policy/approval は int。マスターのみ)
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
                if (GuildStore.Edit(_guildName, gm.userID, d => { d.policy = _policy.ToString(); d.approval = _approval.ToString(); d.comment = _comment ?? ""; }) != null)
                {
                    GuildLocal.UpsertGuildInfoInGM(GuildStore.GetInfo(_guildName));
                    gm.ShowSystemMessage("ギルド[" + _guildName + "]\n情報を更新しました");
                }
                else
                {
                    gm.ShowSystemMessage("ギルドマスターではないため更新できません");
                }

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
    // (メンバー数はカードから導出するので保存しない。offline も no-op)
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
    // EraceGuild: 解散 (マスターのみ。削除印)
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
                var gm = SingletonMonoBehaviour<GameManager>.Instance;
                GuildStore.Dissolve(_guildName, gm != null ? gm.userID : null);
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
