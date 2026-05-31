using System;
using System.Collections.Generic;
using System.Reflection;
using BakuonOfflinePatch;
using HarmonyLib;

namespace BakuonPrivateServerMod
{
    // ==========================================
    // Friend / Block 永続化（PrivateServer モード）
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
    // OnJoinedRoom: 初回参加時に SocialStore → GameManager
    // ==========================================
    [HarmonyPatch(typeof(PUNController), "OnJoinedRoom")]
    public static class PUNController_OnJoinedRoom_Friend_Patch
    {
        static void Postfix()
        {
            if (!OnlineMode.IsActive) return;
            if (FriendSync.LoadedThisSession) return;

            var gm = SingletonMonoBehaviour<GameManager>.Instance;
            if (gm == null) return;

            try
            {
                FriendSync.LoadFromStore(gm);
                FriendSync.LoadedThisSession = true;

                // 自分の MyCard を Photon に公開（他クライアントがタップで読めるように）
                MyCardBroadcast.PublishSelf(gm);
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[FriendSync] LoadFromStore failed: " + ex);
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
                    var followers = MyCardBroadcast.FindFollowersFor(gm.userID);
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
}
