using HarmonyLib;
using System;
using BakuonOfflinePatch;

namespace PrivateServerMod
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

                var gm = SingletonMonoBehaviour<GameManager>.Instance;

                // Chat がまだ接続中なら currentRoomChatChannel を先にセット。
                // OnConnected 時に inRoom == true になっているので購読は OnConnected に任せる。
                gm.currentRoomChatChannel = roomName;

                // Chat がすでに接続済みなら即座に購読する。
                if (!chatManager.chatClient.CanChat) return;

                // GMMode 切替などで gm.userID が UserName と乖離していたら、
                // ここ（エリア切替時のシーンロード待ち中）で再接続する。
                // OnDisconnected → Connect で新しい userID 値で接続し直され、
                // OnConnected_SubscribeFix が currentRoomChatChannel を購読する。
                if (!string.IsNullOrEmpty(gm.userID) && chatManager.UserName != gm.userID)
                {
                    LogHelper.LogInfo(
                        $"[ChatFix] userID mismatch on area change: " +
                        $"UserName='{chatManager.UserName}' vs gm.userID='{gm.userID}' → reconnecting Photon Chat");
                    try { chatManager.chatClient.Disconnect(); } catch { }
                    return;
                }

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
    // OnConnected で currentRoomChatChannel を再購読（保険）
    // ==========================================
    // オリジナルの OnConnected は PhotonNetwork.inRoom を見て購読するが、
    // ルーム参加直後に OnConnected が走ると inRoom が間に合わない場合がある。
    // currentRoomChatChannel（OnJoinedRoom で事前セット済み）を必ず購読する。
    [HarmonyPatch(typeof(PhotonChatManager), "OnConnected")]
    public static class PhotonChatManager_OnConnected_SubscribeFix_Patch
    {
        static void Postfix()
        {
            if (!OnlineMode.IsActive) return;
            try
            {
                var chatManager = SingletonMonoBehaviour<PhotonChatManager>.Instance;
                var gm = SingletonMonoBehaviour<GameManager>.Instance;
                if (chatManager == null || chatManager.chatClient == null || gm == null) return;

                string channel = gm.currentRoomChatChannel;
                LogHelper.LogInfo(
                    $"[ChatFix] Chat OnConnected: inRoom={PhotonNetwork.inRoom}, " +
                    $"roomName='{(PhotonNetwork.room != null ? PhotonNetwork.room.Name : "null")}', " +
                    $"currentRoomChatChannel='{channel}'");

                if (string.IsNullOrEmpty(channel)) return;
                if (!chatManager.chatClient.CanChat) return;

                if (!chatManager.chatClient.CanChatInChannel(channel))
                {
                    chatManager.chatClient.Subscribe(new string[] { channel });
                    LogHelper.LogInfo($"[ChatFix] OnConnected Subscribe requested: '{channel}'");
                }
            }
            catch (Exception ex)
            {
                LogHelper.LogError($"[ChatFix] OnConnected SubscribeFix error: {ex}");
            }
        }
    }

    // ==========================================
    // OnSubscribed 診断ログ（購読応答確認用）
    // ==========================================
    [HarmonyPatch(typeof(PhotonChatManager), "OnSubscribed")]
    public static class PhotonChatManager_OnSubscribed_Log_Patch
    {
        static void Postfix(string[] channels, bool[] results)
        {
            if (!OnlineMode.IsActive) return;
            try
            {
                if (channels == null) return;
                for (int i = 0; i < channels.Length; i++)
                {
                    bool ok = results != null && i < results.Length && results[i];
                    LogHelper.LogInfo($"[ChatFix] OnSubscribed: '{channels[i]}' result={ok}");
                }
            }
            catch { }
        }
    }

    // ==========================================
    // フレンドの在席通知で疑似DBの観測時刻を更新
    // ==========================================
    // チャットの在席通知 (OnStatusUpdate) はルームをまたいで届くため、
    // 同室にならなかったログインも「最後にオンラインを観測した時刻」として
    // KnownPlayersStore に反映できる (フレンド一覧の最終ログイン表示の元値)。
    // status==2 (オンライン) のときだけ更新する。status==0 (オフライン) は
    // 購読直後にサーバーが押してくる過去状態の可能性があるため触らない。
    [HarmonyPatch(typeof(PhotonChatManager), "OnStatusUpdate")]
    public static class PhotonChatManager_OnStatusUpdate_LastSeen_Patch
    {
        static void Postfix(string user, int status)
        {
            if (!OnlineMode.IsActive) return;
            try
            {
                if (status == 2) KnownPlayersStore.TouchLastSeen(user);
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning($"[ChatFix] OnStatusUpdate LastSeen error: {ex.Message}");
            }
        }
    }

    // ==========================================
    // PhotonChatManager.Connect() を Photon Master 接続後まで遅延
    // ==========================================
    // PhotonChatManager.Update のタイマーは userID != "" になった瞬間に
    // Connect() を呼ぶため、GMMode が userID を確定する前
    // （例: "@Master_local_anon" の中間状態）でも Photon Chat 接続が
    // 走ってしまう。chatClient.UserName はその時の userID で固定され、
    // 後から GMMode が "@Master_local_レモンキャンディ" に上書きしても
    // UserName は変わらない。echo の sender と myPlayerObject.myUserID が
    // 不一致になり、吹き出し/チャットログが表示されない。
    // → Photon Master 接続後まで Connect を抑止し、最終形 userID で
    //   Photon Chat に接続させる。
    [HarmonyPatch(typeof(PhotonChatManager), "Connect")]
    [HarmonyPriority(Priority.High)]
    public static class PhotonChatManager_Connect_Gate_Patch
    {
        static bool Prefix()
        {
            if (!OnlineMode.IsActive) return true;
            if (!PhotonNetwork.connected)
            {
                // Master 未接続中は Connect しない。
                // 次の Update タイマー（5秒後）で再評価される。
                return false;
            }
            return true;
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
