using System;
using System.Collections.Generic;
using System.Reflection;
using BakuonOfflinePatch;
using HarmonyLib;

namespace PrivateServerMod
{
    // ==========================================
    // Friend / Block 永続化（Multiplayer モード）
    // ==========================================
    //
    // OfflinePatch (RemainingServerPatches.cs) の FollowPlayer/FollowReleasePlayer/
    // BlockPlayer/BlockReleasePlayer は OnlineMode を見ずに常に動作し、gm.followList /
    // gm.blockList をローカル更新して NCMB 通信をスキップする。
    // 本パッチ群はその挙動をそのまま活かしつつ、Postfix で SocialStore に永続化する。
    //
    // 同期タイミング:
    //   ・OnJoinedRoom (初回): SocialStore → gm.followList / gm.blockList
    //   ・FollowPlayer/Release/Block 等の Postfix: gm.followList → SocialStore + save
    //
    // followerList (= 自分をフォローしている他プレイヤー) はサーバー側 DB なしには
    // 再現不可能なため、空のままとする (NCMBManager_GetFollowerList の Online パッチで
    // 即時成功を返してエラーにはならない)。

    internal static class FriendSync
    {
        // OnJoinedRoom 時に一度だけ SocialStore→gm の同期を行うためのフラグ。
        // ルーム移動 (OnJoinedRoom 複数回発火) で何度も上書きしないように。
        internal static bool LoadedThisSession = false;

        internal static void LoadFromStore(GameManager gm)
        {
            var data = SocialStore.Current;
            gm.followList = new List<string>(data.followList ?? new List<string>());
            gm.blockList = new List<string>(data.blockList ?? new List<string>());
            LogHelper.LogInfo("[FriendSync] loaded follow=" + gm.followList.Count
                + ", block=" + gm.blockList.Count);
        }

        internal static void SaveToStore(GameManager gm)
        {
            var data = SocialStore.Current;
            data.followList = gm.followList != null
                ? new List<string>(gm.followList)
                : new List<string>();
            data.blockList = gm.blockList != null
                ? new List<string>(gm.blockList)
                : new List<string>();
            SocialStore.SaveCurrent();
        }
    }


    // ==========================================
    // OnJoinedRoom: 初回参加時に SocialStore → GameManager、
    // 毎回の入室でカード公開・疑似DB取り込み・レジストリ同期
    //
    // 2026-11-22 修正: 以前は全処理が LoadedThisSession ガードの内側にあり、
    // セッション最初のルームでしか SweepRoom/RegistrySync が走らなかった。
    // エリア移動 (= 別 Photon ルーム) 先で会った相手が疑似DBに入らず、
    // プレイヤー名検索で「存在するはずのプレイヤー」が見つからない原因になっていた。
    // 各 RequestOnJoin は「同一 master へ 30 秒以内に再要求しない」スロットル付きで
    // 入室ごとに呼ぶ前提の設計。
    // ==========================================
    [HarmonyPatch(typeof(PUNController), "OnJoinedRoom")]
    public static class PUNController_OnJoinedRoom_Friend_Patch
    {
        static void Postfix()
        {
            if (!OnlineMode.IsActive) return;

            var gm = SingletonMonoBehaviour<GameManager>.Instance;
            if (gm == null) return;

            if (!FriendSync.LoadedThisSession)
            {
                try
                {
                    FriendSync.LoadFromStore(gm);
                    FriendSync.LoadedThisSession = true;
                }
                catch (Exception ex)
                {
                    LogHelper.LogError("[FriendSync] LoadFromStore failed: " + ex);
                }
            }

            try
            {
                // 後から入室してきた相手・カード更新を拾う常駐オブジェクト
                KnownPlayersObserver.Ensure();

                // 自分の MyCard を Photon に公開（他クライアントがタップで読めるように）
                MyCardBroadcast.PublishSelf(gm);

                // 既にルームにいるプレイヤーのカードを疑似DBへ取り込む (パッシブ蓄積)。
                KnownPlayersStore.SweepRoom();

                // master が蓄積したレジストリ全体を要求し、直接会っていない相手も取り込む。
                RegistrySync.RequestOnJoin();
                // 共有ギルドレジストリも master から同期する。
                GuildSync.RequestOnJoin();
                // 共有メールレジストリも master から同期する (不在中に届いた手紙の受信)。
                MailSync.RequestOnJoin();
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[FriendSync] OnJoinedRoom sync failed: " + ex);
            }
        }
    }


    // ==========================================
    // OnDisconnectedFromPhoton: 切断時にフラグをリセット
    // (再接続時に最新の SocialStore を読み直すため)
    // ==========================================
    [HarmonyPatch(typeof(PUNController), "OnDisconnectedFromPhoton")]
    public static class PUNController_OnDisconnectedFromPhoton_Friend_Patch
    {
        static void Postfix()
        {
            FriendSync.LoadedThisSession = false;
            RegistrySync.ResetSession();
            GuildSync.ResetSession();
            MailSync.ResetSession();
            // 切断時に保留中の既知プレイヤーキャッシュを確実に書き出す。
            KnownPlayersStore.ForceFlush();
        }
    }


    // ==========================================
    // FollowPlayer: OfflinePatch が gm.followList を更新した後に SocialStore へ書き戻す
    // ==========================================
    [HarmonyPatch(typeof(NCMBManager), "FollowPlayer")]
    public static class NCMBManager_FollowPlayer_Persist_Patch
    {
        // OfflinePatch の Prefix の後に走るよう Priority.Low
        [HarmonyPriority(Priority.Low)]
        static void Postfix(string _userID)
        {
            if (!OnlineMode.IsActive) return;
            try
            {
                var gm = SingletonMonoBehaviour<GameManager>.Instance;
                if (gm == null) return;
                FriendSync.SaveToStore(gm);
                MyCardBroadcast.PublishSelf(gm); // followList を Photon にも反映

                // 本来サーバー側で実行されるカード再表示も再現
                gm.delegateOnGotUserInformation = SingletonMonoBehaviour<MenuScreenManager>.Instance.ShowMyCardFront;
                gm.GetUserInformation(new List<string> { _userID });

                if ((bool)SingletonMonoBehaviour<FriendScreenManager>.Instance)
                {
                    SingletonMonoBehaviour<FriendScreenManager>.Instance.OpenFollowWindow();
                }
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[FollowPlayer/Persist] " + ex);
            }
        }
    }


    // ==========================================
    // FollowReleasePlayer: 同上
    // ==========================================
    [HarmonyPatch(typeof(NCMBManager), "FollowReleasePlayer")]
    public static class NCMBManager_FollowReleasePlayer_Persist_Patch
    {
        [HarmonyPriority(Priority.Low)]
        static void Postfix(string _userID)
        {
            if (!OnlineMode.IsActive) return;
            try
            {
                var gm = SingletonMonoBehaviour<GameManager>.Instance;
                if (gm == null) return;
                FriendSync.SaveToStore(gm);
                MyCardBroadcast.PublishSelf(gm); // followList を Photon にも反映

                gm.delegateOnGotUserInformation = SingletonMonoBehaviour<MenuScreenManager>.Instance.ShowMyCardFront;
                gm.GetUserInformation(new List<string> { _userID });

                if ((bool)SingletonMonoBehaviour<FriendScreenManager>.Instance)
                {
                    SingletonMonoBehaviour<FriendScreenManager>.Instance.OpenFollowerWindow();
                }
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[FollowReleasePlayer/Persist] " + ex);
            }
        }
    }


    // ==========================================
    // BlockPlayer: OfflinePatch はメッセージ表示しか行わないので、
    // ここで gm.blockList の更新と SocialStore への保存を担う
    // ==========================================
    [HarmonyPatch(typeof(NCMBManager), "BlockPlayer")]
    public static class NCMBManager_BlockPlayer_Persist_Patch
    {
        [HarmonyPriority(Priority.Low)]
        static void Postfix(string _userID)
        {
            if (!OnlineMode.IsActive) return;
            if (string.IsNullOrEmpty(_userID)) return;
            try
            {
                var gm = SingletonMonoBehaviour<GameManager>.Instance;
                if (gm == null) return;

                gm.blockList.Remove(_userID);
                gm.blockList.Add(_userID);
                FriendSync.SaveToStore(gm);
                MyCardBroadcast.PublishSelf(gm); // blockList を Photon にも反映 (blocker 逆引き用)
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[BlockPlayer/Persist] " + ex);
            }
        }
    }


    // ==========================================
    // BlockReleasePlayer: 同上
    // ==========================================
    [HarmonyPatch(typeof(NCMBManager), "BlockReleasePlayer")]
    public static class NCMBManager_BlockReleasePlayer_Persist_Patch
    {
        [HarmonyPriority(Priority.Low)]
        static void Postfix(string _userID)
        {
            if (!OnlineMode.IsActive) return;
            if (string.IsNullOrEmpty(_userID)) return;
            try
            {
                var gm = SingletonMonoBehaviour<GameManager>.Instance;
                if (gm == null) return;

                gm.blockList.Remove(_userID);
                FriendSync.SaveToStore(gm);
                MyCardBroadcast.PublishSelf(gm); // blockList を Photon にも反映 (blocker 逆引き用)
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[BlockReleasePlayer/Persist] " + ex);
            }
        }
    }


    // ==========================================
    // GetFollowerList: 同一ルーム内のプレイヤーから「自分をフォローしている人」を集計
    //
    // 各クライアントは PublishSelf 時に自身の followList を CustomProperties に乗せている。
    // それを逆引きして、自分の userID を含む followList を持つプレイヤーがフォロワー。
    // 別ルーム / 切断中のフォロワーは再現できないが、同部屋にいる人は正確に表示される。
    //
    // 元コードは _skip でページングして再帰呼び出しするが、Photon playerList は
    // 全件即時取得できるので _skip == 0 のときだけ走査して終わりとする。
    // ==========================================
    [HarmonyPatch(typeof(NCMBManager), "GetFollowerList")]
    public static class NCMBManager_GetFollowerList_Online_Patch
    {
        static bool Prefix(NCMBManager __instance, int _skip)
        {
            if (!OnlineMode.IsActive) return true;
            try
            {
                var gm = SingletonMonoBehaviour<GameManager>.Instance;
                if (gm != null && _skip == 0)
                {
                    gm.followerList.Clear();

                    // 同一ルームの生データ + 疑似DBに蓄積した既知フォロワーを併合。
                    // これにより過去に観測したフォロワーがオフラインでも表示される。
                    var followers = MyCardBroadcast.FindFollowersFor(gm.userID);
                    foreach (var uid in KnownPlayersStore.FindFollowersFor(gm.userID))
                    {
                        if (!followers.Contains(uid)) followers.Add(uid);
                    }

                    foreach (var uid in followers)
                    {
                        if (!gm.followerList.Contains(uid))
                            gm.followerList.Add(uid);
                    }
                }

                var m = typeof(NCMBManager).GetMethod("RunDelegateOnFinishedNetworkProcess",
                    BindingFlags.Public | BindingFlags.Instance);
                if (m != null) m.Invoke(__instance, new object[] { true });

                var f = typeof(NCMBManager).GetField("isBusy",
                    BindingFlags.NonPublic | BindingFlags.Instance);
                if (f != null) f.SetValue(__instance, false);
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[GetFollowerList/Online] " + ex);
            }
            return false;
        }
    }


    // ==========================================
    // GetBlockerList: 同一ルーム内のプレイヤーから「自分をブロックしている人」を集計
    //
    // GetFollowerList のブロック版。各クライアントは PublishSelf 時に自身の blockList を
    // CustomProperties に乗せているので、それを逆引きして自分の userID を含む blockList を
    // 持つプレイヤーが blocker。さらに疑似DB(KnownPlayersStore)の蓄積分も併合する。
    // 元コードはページングなしで gm.blockerList を直接埋めるため、ここも一括で埋める。
    // ==========================================
    [HarmonyPatch(typeof(NCMBManager), "GetBlockerList")]
    public static class NCMBManager_GetBlockerList_Online_Patch
    {
        static bool Prefix(NCMBManager __instance)
        {
            if (!OnlineMode.IsActive) return true;
            try
            {
                var gm = SingletonMonoBehaviour<GameManager>.Instance;
                if (gm != null)
                {
                    gm.blockerList.Clear();

                    // 同一ルームの生データ + 疑似DBに蓄積した既知ブロッカーを併合。
                    var blockers = MyCardBroadcast.FindBlockersFor(gm.userID);
                    foreach (var uid in KnownPlayersStore.FindBlockersFor(gm.userID))
                    {
                        if (!blockers.Contains(uid)) blockers.Add(uid);
                    }

                    foreach (var uid in blockers)
                    {
                        if (!gm.blockerList.Contains(uid))
                            gm.blockerList.Add(uid);
                    }
                }

                MyCardLocal.RunFinishedDelegate(__instance, true);
                MyCardLocal.SetIsBusyFalse(__instance);
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[GetBlockerList/Online] " + ex);
            }
            return false;
        }
    }
}
