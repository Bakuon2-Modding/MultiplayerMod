using HarmonyLib;
using BakuonOfflinePatch;
using UnityEngine;

namespace BakuonPrivateServerMod
{
    // ==========================================
    // MatchingRoomController: ルーム情報定期ブロードキャスト修正
    // ==========================================
    // 問題:
    //   SendRoomInformation("MatchingRoomSearch") は「プレイヤー数変化時のみ」呼ばれる。
    //   初回呼び出し時に "MatchingRoomSearch" チャンネル未購読なら Subscribe するが
    //   そのタイミングでは publish しない（CanChatInChannel が false のため）。
    //   その後プレイヤー数変化が起きないと再送されず、ルームが他プレイヤーに見えない。
    //
    // 原因の非対称性:
    //   部屋を探す側は検索UI起動時に "MatchingRoomSearch" を Subscribe 済みのため、
    //   自分がホストになった場合は初回呼び出しで即 publish できる。
    //   一方、最初から部屋を立てた側（メインPC）は Subscribe が完了するまで待機が必要。
    //
    // 修正:
    //   マスタークライアントが 3 秒ごとに強制的に SendRoomInformation("MatchingRoomSearch")
    //   を呼ぶ。Subscribe 完了後の次のタイミングで自動的に publish される。

    [HarmonyPatch(typeof(MatchingRoomController), "Update")]
    public static class MatchingRoomController_Update_BroadcastFix_Patch
    {
        private static float _timer = 0f;

        static void Postfix(MatchingRoomController __instance)
        {
            if (!OnlineMode.IsActive) return;
            if (!PhotonNetwork.isMasterClient) return;
            if (PhotonNetwork.room == null) return;

            _timer -= Time.deltaTime;
            if (_timer <= 0f)
            {
                _timer = 3f;
                var chatMgr = SingletonMonoBehaviour<PhotonChatManager>.Instance;
                bool canChat = chatMgr != null && chatMgr.chatClient != null && chatMgr.chatClient.CanChat;
                bool inChannel = canChat && chatMgr.chatClient.CanChatInChannel("MatchingRoomSearch");
                LogHelper.LogInfo($"[MatchingRoomFix] broadcast: CanChat={canChat}, inChannel={inChannel}, room={PhotonNetwork.room.Name}");
                __instance.SendRoomInformation("MatchingRoomSearch", "Matching");
            }
        }
    }

    // ==========================================
    // RoomSearchScreenManager: ルームリスト自動更新修正
    // ==========================================
    // 問題:
    //   OpenRoomSearchWindow() でウィンドウを開いた時点で RenewRoomList() が呼ばれるが、
    //   その後に "MatchingRoomSearch" のブロードキャストを受信しても
    //   OnGetMessages は roomDataList を更新するだけで RenewRoomList() を呼ばない。
    //   結果、ウィンドウを開いた後にデータが届いても部屋一覧が空のまま。
    //
    // 修正:
    //   PhotonChatManager.OnGetMessages で "MatchingRoomSearch" データを受信したとき、
    //   RoomSearchScreenManager が開いていれば RenewRoomList()/RenewRoomCount() を呼ぶ。

    [HarmonyPatch(typeof(PhotonChatManager), "OnGetMessages")]
    public static class PhotonChatManager_OnGetMessages_RenewRoomList_Patch
    {
        static void Postfix(string channelName)
        {
            if (!OnlineMode.IsActive) return;
            if (channelName != "MatchingRoomSearch") return;

            var mgr = SingletonMonoBehaviour<RoomSearchScreenManager>.Instance;
            if (mgr != null && mgr.root != null && mgr.root.activeSelf)
            {
                mgr.RenewRoomList();
                mgr.RenewRoomCount();
            }
        }
    }
}
