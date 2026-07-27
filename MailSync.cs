using System;
using System.Collections;
using System.Collections.Generic;
using BakuonOfflinePatch;
using UnityEngine;

namespace PrivateServerMod
{
    // 共有メールDB(MailStore)をクライアント間で同期する (GuildSync と同じ方式)。
    //
    //  ・入室時: 新規参加者が master にメールレジストリを要求し、master が全レコードを返す。
    //            → 宛先が不在の間に送られたメールも、master 経由で後から届く (store-and-forward)。
    //  ・変更時: 送信/既読/削除のたびに、変更されたレコード 1 件を全員へ配信。
    //            受信側は MailStore のフィールド単位マージ (和集合/AND) で取り込む。
    internal static class MailSync
    {
        // RegistrySync(199/198) / GuildSync(197/196/195) / HomeSync(194/193) と衝突しない番号。
        private const byte EV_MAIL_UPSERT  = 192; // any → others : 単一レコード配信
        private const byte EV_MAIL_REQUEST = 191; // joiner → master : レジストリ要求
        private const byte EV_MAIL_CHUNK   = 190; // master → 要求元 : レジストリ断片

        private const int RecordsPerChunk = 20;
        private const float RequestThrottleSec = 30f;

        private static bool registered = false;
        private static float lastRequestTime = -999f;
        private static int lastSyncMasterActor = -1;

        internal static void Register()
        {
            if (registered) return;
            PhotonNetwork.OnEventCall += OnEvent;
            registered = true;
            LogHelper.LogInfo("[MailSync] OnEventCall registered");
        }

        internal static void ResetSession()
        {
            lastSyncMasterActor = -1;
            lastRequestTime = -999f;
        }

        internal static void RequestOnJoin()
        {
            try
            {
                if (!OnlineMode.IsActive) return;
                if (!PhotonNetwork.inRoom) return;
                if (PhotonNetwork.isMasterClient) return;

                PhotonPlayer master = PhotonNetwork.masterClient;
                if (master == null) return;

                float now = Time.realtimeSinceStartup;
                if (master.ID == lastSyncMasterActor && now - lastRequestTime < RequestThrottleSec)
                    return;

                lastRequestTime = now;
                lastSyncMasterActor = master.ID;

                var opts = new RaiseEventOptions { TargetActors = new int[] { master.ID } };
                PhotonNetwork.RaiseEvent(EV_MAIL_REQUEST, null, true, opts);
                LogHelper.LogInfo("[MailSync] requested mail registry from master actor=" + master.ID);
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[MailSync] RequestOnJoin failed: " + ex.Message);
            }
        }

        // ローカルで変更されたメールレコードを他クライアントへ配信 (自分は適用済みなので Others)。
        internal static void BroadcastUpsert(MailRecord rec)
        {
            try
            {
                if (rec == null) return;
                if (!OnlineMode.IsActive || !PhotonNetwork.inRoom) return;
                string json = JsonUtility.ToJson(rec);
                PhotonNetwork.RaiseEvent(EV_MAIL_UPSERT, json, true, RaiseEventOptions.Default);
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[MailSync] BroadcastUpsert failed: " + ex.Message);
            }
        }

        private static void OnEvent(byte code, object content, int senderId)
        {
            if (!OnlineMode.IsActive) return;
            try
            {
                if (code == EV_MAIL_UPSERT) HandleUpsert(content, senderId);
                else if (code == EV_MAIL_REQUEST) HandleRequest(senderId);
                else if (code == EV_MAIL_CHUNK) HandleChunk(content);
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[MailSync] OnEvent(" + code + ") failed: " + ex.Message);
            }
        }

        private static void HandleRequest(int requesterActor)
        {
            if (!PhotonNetwork.isMasterClient || requesterActor <= 0) return;
            CoroutineRunner.Instance.StartCoroutine(SendMailRegistryCoroutine(requesterActor));
        }

        private static IEnumerator SendMailRegistryCoroutine(int requesterActor)
        {
            List<string> entries = MailStore.ExportAll();
            if (entries.Count == 0) yield break;

            var opts = new RaiseEventOptions { TargetActors = new int[] { requesterActor } };
            for (int i = 0; i < entries.Count; i += RecordsPerChunk)
            {
                int count = Math.Min(RecordsPerChunk, entries.Count - i);
                var slice = entries.GetRange(i, count);
                PhotonNetwork.RaiseEvent(EV_MAIL_CHUNK, string.Join("\n", slice.ToArray()), true, opts);

                yield return null;
                while (!HitchMonitor.IsFrameLight(Time.unscaledDeltaTime)) yield return null;
            }
            LogHelper.LogInfo("[MailSync] sent " + entries.Count + " mail records to actor=" + requesterActor);
        }

        private static void HandleChunk(object content)
        {
            string joined = content as string;
            if (string.IsNullOrEmpty(joined)) return;
            int changed = MailStore.ImportEntries(joined.Split('\n'));
            if (changed > 0)
                LogHelper.LogInfo("[MailSync] メール同期: " + changed + " 件取り込み");
        }

        private static void HandleUpsert(object content, int senderId)
        {
            string json = content as string;
            if (string.IsNullOrEmpty(json)) return;

            // 送信者の userID (= NickName) を解決し、メールの当事者かを検証してから取り込む。
            // 送信直後に退室した等で解決できない場合は可用性優先で検証なし (null) とする。
            string senderUid = FindSenderUserId(senderId);

            string myUserId = null;
            try
            {
                var gm = SingletonMonoBehaviour<GameManager>.Instance;
                if (gm != null) myUserId = gm.userID;
            }
            catch { }

            // 通知判定用: マージ前に既知かどうかを見ておく (新着のみ通知する)。
            bool wasKnown;
            try
            {
                var probe = JsonUtility.FromJson<MailRecord>(json);
                wasKnown = probe == null || MailStore.Contains(probe.messageID);
            }
            catch { wasKnown = true; }

            var rec = MailStore.MergeFromNetwork(json, senderUid);
            if (rec == null) return;

            // 自分宛の新着メールなら通知する (既読/削除の伝播では通知しない)。
            if (!wasKnown && myUserId != null
                && rec.destinationUserID == myUserId && rec.sourceUserID != myUserId)
            {
                try
                {
                    SingletonMonoBehaviour<GameManager>.Instance.ShowSystemMessage(
                        rec.sourcePlayerName + " さんからメッセージが届きました");
                }
                catch { }
            }
        }

        private static string FindSenderUserId(int senderId)
        {
            try
            {
                var list = PhotonNetwork.playerList;
                if (list != null)
                {
                    foreach (var p in list)
                    {
                        if (p != null && p.ID == senderId) return p.NickName;
                    }
                }
            }
            catch { }
            return null;
        }
    }
}
