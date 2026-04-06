using HarmonyLib;
using System;
using BakuonOfflinePatch;

namespace BakuonPrivateServerMod
{
    // ==========================================
    // チャットチャンネル購読のタイミング修正
    // ==========================================
    // PhotonChatManager.OnConnected() はルームチャンネルを購読するが、
    // Photon Chat の接続が Photon ゲームルーム参加より先に完了した場合、
    // PhotonNetwork.inRoom == false のため購読がスキップされる。
    // → OnJoinedRoom でも購読を試みることで両方のタイミングをカバーする。

    [HarmonyPatch(typeof(PUNController), "OnJoinedRoom")]
    public static class PUNController_OnJoinedRoom_ChatFix_Patch
    {
        static void Postfix()
        {
            if (!OnlineMode.IsActive) return;
            try
            {
                var chatManager = SingletonMonoBehaviour<PhotonChatManager>.Instance;
                if (chatManager == null || chatManager.chatClient == null) return;

                string roomName = PhotonNetwork.room != null ? PhotonNetwork.room.Name : null;
                LogHelper.LogInfo(
                    $"[ChatFix] OnJoinedRoom: room='{roomName}', " +
                    $"chatState={chatManager.chatClient.State}, " +
                    $"CanChat={chatManager.chatClient.CanChat}, " +
                    $"currentRoomChatChannel='{SingletonMonoBehaviour<GameManager>.Instance.currentRoomChatChannel}'");

                if (string.IsNullOrEmpty(roomName)) return;

                // Chat がまだ接続中なら currentRoomChatChannel を先にセット。
                // OnConnected 時に inRoom == true になっているので購読は OnConnected に任せる。
                SingletonMonoBehaviour<GameManager>.Instance.currentRoomChatChannel = roomName;

                // Chat がすでに接続済みなら即座に購読する。
                if (!chatManager.chatClient.CanChat) return;

                if (!chatManager.chatClient.CanChatInChannel(roomName))
                {
                    chatManager.chatClient.Subscribe(new string[] { roomName });
                    LogHelper.LogInfo($"[ChatFix] Subscribed to room channel: '{roomName}'");
                }
                else
                {
                    LogHelper.LogInfo($"[ChatFix] Already subscribed to room channel: '{roomName}'");
                }
            }
            catch (Exception ex)
            {
                LogHelper.LogError($"[ChatFix] OnJoinedRoom error: {ex}");
            }
        }
    }

    // ==========================================
    // OnConnected 診断ログ
    // ==========================================
    [HarmonyPatch(typeof(PhotonChatManager), "OnConnected")]
    public static class PhotonChatManager_OnConnected_Log_Patch
    {
        static void Postfix()
        {
            if (!OnlineMode.IsActive) return;
            try
            {
                string channel = SingletonMonoBehaviour<GameManager>.Instance.currentRoomChatChannel;
                LogHelper.LogInfo(
                    $"[ChatFix] Chat OnConnected: inRoom={PhotonNetwork.inRoom}, " +
                    $"roomName='{(PhotonNetwork.room != null ? PhotonNetwork.room.Name : "null")}', " +
                    $"currentRoomChatChannel='{channel}'");
            }
            catch { }
        }
    }

    // ==========================================
    // PhotonChatManager.Connect() の UserName を固有IDに強制
    // ==========================================
    // Connect() 内で UserName = gm.userID を使う。
    // OfflinePatch が gm.userID = "OfflineUser" にリセットした後に
    // 再接続されると、全プレイヤーが同一 UserName になり
    // Photon Chat が後着クライアントをキックしてしまう。
    // → OnlineMode 時は userID が "OfflineUser" なら UniquePlayerId で上書きする。
    [HarmonyPatch(typeof(PhotonChatManager), "Connect")]
    public static class PhotonChatManager_Connect_UniqueId_Patch
    {
        static void Prefix()
        {
            if (!OnlineMode.IsActive) return;
            try
            {
                var gm = SingletonMonoBehaviour<GameManager>.Instance;
                if (gm == null) return;

                string uniqueId = PrivateServerPlugin.ConfigUniquePlayerId.Value;
                if (string.IsNullOrEmpty(uniqueId)) return;

                // "OfflineUser" または "@Offline_" プレフィックスの場合は UniquePlayerId に上書き。
                // "@Offline_名前" は playerName 依存のため、同名プレイヤーがいると Chat が衝突する。
                bool needsOverwrite = string.IsNullOrEmpty(gm.userID)
                    || gm.userID == "OfflineUser"
                    || gm.userID.StartsWith("@Offline_");

                if (needsOverwrite)
                {
                    gm.userID = uniqueId;
                    LogHelper.LogInfo($"[ChatFix] userID を固有IDに上書き: {uniqueId}");
                }
            }
            catch (Exception ex)
            {
                LogHelper.LogError($"[ChatFix] Connect Prefix error: {ex}");
            }
        }
    }
}
