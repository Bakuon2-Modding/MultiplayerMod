using System;
using System.Collections.Generic;
using BakuonOfflinePatch;
using HarmonyLib;
using NCMB;

namespace PrivateServerMod
{
    // ==========================================
    // 手紙 (ユーザーメッセージ) の疑似DB化 (Multiplayer モード)
    // ==========================================
    //
    // OfflinePatch (RemainingServerPatches.cs / ServerPatches.cs) は SendUserMessage を
    // 「オフラインのため送信不可」で常に失敗させ、GetUserMessage を空成功でスキップする。
    // マルチプレイ中はこれを [HarmonyPriority(Priority.High)] + return false で先取りし、
    // MailStore (共有メールDB) + MailSync (RaiseEvent 配信 + 入室時 master 同期) で
    // 実際に届く手紙として再現する。
    //
    // UI (RecieveBoxScreenManager) は RecieveMessage.NCMBobject の CreateDate/ObjectId を
    // 直接参照するため、GetUserMessage ではネットワークに乗せない疑似 NCMBObject を
    // 構築して埋める (SaveAsync は呼ばないので通信は発生しない)。

    // SendUserMessage: メールを作成して保存・配信する
    [HarmonyPatch(typeof(NCMBManager), "SendUserMessage")]
    public static class NCMBManager_SendUserMessage_Online_Patch
    {
        [HarmonyPriority(Priority.High)]
        static bool Prefix(NCMBManager __instance, string _sourceUserID, string _sourcePlayerName,
            string _destinationUserID, string _destinationPlayerName, string _title, string _mainText)
        {
            if (!OnlineMode.IsActive) return true;
            try
            {
                var rec = MailStore.CreateAndStore(_sourceUserID, _sourcePlayerName,
                    _destinationUserID, _destinationPlayerName, _title, _mainText);
                MailSync.BroadcastUpsert(rec);

                SingletonMonoBehaviour<GameManager>.Instance?.ShowSystemMessage("メッセージを送付しました");
                MyCardLocal.RunFinishedDelegate(__instance, true);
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


    // GetUserMessage: MailStore から受信ボックスを再構築する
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
                if (gm != null && gm.recieveMessageList != null)
                {
                    // 元実装と同様: 既存の「ユーザーメッセージ」カテゴリを除去して再構築
                    for (int i = gm.recieveMessageList.Count - 1; i >= 0; i--)
                    {
                        if (gm.recieveMessageList[i].categoly == "ユーザーメッセージ")
                            gm.recieveMessageList.RemoveAt(i);
                    }

                    foreach (var rec in MailStore.GetForUser(gm.userID))
                    {
                        var msg = new RecieveMessage { categoly = "ユーザーメッセージ" };
                        msg.userMessageSourceUserID = rec.sourceUserID;
                        msg.userMessageSourcePlayerName = rec.sourcePlayerName;
                        msg.userMessageDestinationUserID = rec.destinationUserID;
                        msg.userMessageDestinationPlayerName = rec.destinationPlayerName;
                        msg.userMessageTitle = rec.title;
                        msg.userMessageMainText = rec.mainText;
                        msg.isVisibleSourceUser = rec.isVisibleSourceUser;
                        msg.isVisibleDestinationUser = rec.isVisibleDestinationUser;
                        msg.readUserList = rec.readUserList != null
                            ? new List<string>(rec.readUserList)
                            : new List<string>();

                        // UI が CreateDate/ObjectId を直接参照するため疑似オブジェクトを埋める
                        var stub = new NCMBObject("UserMessage");
                        stub.ObjectId = rec.messageID;
                        try { stub.CreateDate = new DateTime(rec.createdTicks, DateTimeKind.Utc).ToLocalTime(); }
                        catch { stub.CreateDate = DateTime.Now; }
                        msg.NCMBobject = stub;
                        msg.messageID = rec.messageID;
                        msg.isVisible = true;

                        gm.recieveMessageList.Add(msg);
                    }
                }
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


    // MarkAsReadUserMessage: 既読を保存・配信し、UI を更新する
    [HarmonyPatch(typeof(NCMBManager), "MarkAsReadUserMessage")]
    public static class NCMBManager_MarkAsReadUserMessage_Online_Patch
    {
        [HarmonyPriority(Priority.High)]
        static bool Prefix(string _objectID, string _userID, RecieveMessage _recieveMessage)
        {
            if (!OnlineMode.IsActive) return true;
            try
            {
                var rec = MailStore.MarkRead(_objectID, _userID);
                if (rec != null) MailSync.BroadcastUpsert(rec);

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


    // InVisibleUserMessage: 片側削除を保存・配信する
    [HarmonyPatch(typeof(NCMBManager), "InVisibleUserMessage")]
    public static class NCMBManager_InVisibleUserMessage_Online_Patch
    {
        [HarmonyPriority(Priority.High)]
        static bool Prefix(NCMBManager __instance, RecieveMessage _recieveMessage, bool _isSourceUser)
        {
            if (!OnlineMode.IsActive) return true;
            try
            {
                string id = _recieveMessage != null ? _recieveMessage.messageID : null;
                var rec = MailStore.SetInvisible(id, _isSourceUser);
                if (rec != null) MailSync.BroadcastUpsert(rec);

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
