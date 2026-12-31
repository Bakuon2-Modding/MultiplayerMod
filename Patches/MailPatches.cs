using System;
using System.Collections.Generic;
using BakuonOfflinePatch;
using HarmonyLib;

namespace PrivateServerMod
{
    // ==========================================
    // 手紙 (ユーザーメッセージ) の疑似DB化 (マルチプレイ中)
    // ==========================================
    //
    // OfflinePatch (RemainingServerPatches.cs / ServerPatches.cs) は SendUserMessage を
    // 「オフラインのため送信不可」で常に失敗させ、GetUserMessage を空成功でスキップする。
    // マルチプレイ中はこれを [HarmonyPriority(Priority.High)] + return false で先取りし、
    // ソーシャル同期 v2 の MailV2 (暗号化した手紙の複製 + 当事者ごとの既読・削除状態) で再現する。
    // 宛先がオフラインでも、同期で人づてに届く (中継者には読めない)。
    //
    // UI (RecieveBoxScreenManager) は RecieveMessage.NCMBobject の CreateDate/ObjectId を
    // 直接参照するため、ネットワークに乗せない疑似 NCMBObject を埋める (MailV2.BuildInbox)。

    // SendUserMessage: 暗号化して保存・配信する
    [HarmonyPatch(typeof(NCMBManager), "SendUserMessage")]
    public static class NCMBManager_SendUserMessage_Online_Patch
    {
        [HarmonyPriority(Priority.High)]
        static bool Prefix(NCMBManager __instance, string _sourceUserID, string _sourcePlayerName,
            string _destinationUserID, string _destinationPlayerName, string _title, string _mainText)
        {
            if (!OnlineMode.IsActive) return true;
            var gm = SingletonMonoBehaviour<GameManager>.Instance;
            try
            {
                string error;
                if (MailV2.Send(_sourceUserID, _sourcePlayerName, _destinationUserID, _destinationPlayerName, _title, _mainText, out error))
                {
                    gm?.ShowSystemMessage("メッセージを送付しました");
                    MyCardLocal.RunFinishedDelegate(__instance, true);
                }
                else
                {
                    gm?.ShowAlartWindow("", error);
                    MyCardLocal.RunFinishedDelegate(__instance, false);
                }
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[SendUserMessage/Online] " + ex);
                MyCardLocal.RunFinishedDelegate(__instance, false);
            }
            finally
            {
                MyCardLocal.SetIsBusyFalse(__instance);
            }
            return false;
        }
    }


    // GetUserMessage: 複製から受信箱を作り直す
    [HarmonyPatch(typeof(NCMBManager), "GetUserMessage")]
    public static class NCMBManager_GetUserMessage_Online_Patch
    {
        [HarmonyPriority(Priority.High)]
        static bool Prefix(NCMBManager __instance)
        {
            if (!OnlineMode.IsActive) return true;
            try
            {
                var gm = SingletonMonoBehaviour<GameManager>.Instance;
                MailV2.BuildInbox(gm);
                if (gm != null && SocialV2.IsSyncing) gm.ShowSystemMessage("同期中のため、まだ届いていない手紙がある可能性があります");
                MyCardLocal.RunFinishedDelegate(__instance, true);
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[GetUserMessage/Online] " + ex);
                MyCardLocal.RunFinishedDelegate(__instance, false);
            }
            finally
            {
                MyCardLocal.SetIsBusyFalse(__instance);
            }
            return false;
        }
    }


    // MarkAsReadUserMessage: 自分の既読状態を保存・配信し、UI を更新する
    [HarmonyPatch(typeof(NCMBManager), "MarkAsReadUserMessage")]
    public static class NCMBManager_MarkAsReadUserMessage_Online_Patch
    {
        [HarmonyPriority(Priority.High)]
        static bool Prefix(string _objectID, string _userID, RecieveMessage _recieveMessage)
        {
            if (!OnlineMode.IsActive) return true;
            try
            {
                MailV2.MarkRead(_objectID, _userID);

                if (_recieveMessage != null)
                {
                    if (_recieveMessage.readUserList == null)
                        _recieveMessage.readUserList = new List<string>();
                    if (!_recieveMessage.readUserList.Contains(_userID))
                        _recieveMessage.readUserList.Add(_userID);
                }

                SingletonMonoBehaviour<GameManager>.Instance?.ShowSystemMessage("メッセージを既読にしました");
                SingletonMonoBehaviour<RecieveBoxScreenManager>.Instance?.ShowRecieveMessage();
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[MarkAsReadUserMessage/Online] " + ex);
            }
            return false;
        }
    }


    // InVisibleUserMessage: 自分の側の削除を保存・配信する
    [HarmonyPatch(typeof(NCMBManager), "InVisibleUserMessage")]
    public static class NCMBManager_InVisibleUserMessage_Online_Patch
    {
        [HarmonyPriority(Priority.High)]
        static bool Prefix(NCMBManager __instance, RecieveMessage _recieveMessage, bool _isSourceUser)
        {
            if (!OnlineMode.IsActive) return true;
            try
            {
                var gm = SingletonMonoBehaviour<GameManager>.Instance;
                string id = _recieveMessage != null ? _recieveMessage.messageID : null;
                if (!string.IsNullOrEmpty(id) && gm != null) MailV2.SetHidden(id, gm.userID, _isSourceUser);

                if (_recieveMessage != null)
                {
                    if (_isSourceUser) _recieveMessage.isVisibleSourceUser = false;
                    else _recieveMessage.isVisibleDestinationUser = false;
                }

                MyCardLocal.RunFinishedDelegate(__instance, true);
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[InVisibleUserMessage/Online] " + ex);
                MyCardLocal.RunFinishedDelegate(__instance, false);
            }
            return false;
        }
    }
}
