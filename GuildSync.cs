using System;
using System.Collections;
using System.Collections.Generic;
using BakuonOfflinePatch;
using UnityEngine;

namespace PrivateServerMod
{
    // 共有ギルドDB(GuildStore)をクライアント間で同期する (RaiseEvent ベース、PhotonView 不要)。
    //
    //  ・入室時: 新規参加者が master にギルドレジストリを要求し、master が全レコードを返す
    //            (RegistrySync と同じ master 集約方式。O(N²) gossip 回避)。
    //  ・変更時: 作成/加入/脱退/追放/編集/削除のたびに、変更されたレコード 1 件を全員へ配信。
    //            受信側は lastModifiedTicks で新しい方を採用し、GuildStore と GameManager に反映。
    //
    // ギルド数は少ないので単一レコードは文字列のまま送信し、レジストリは 40 件ずつチャンク化する
    // (GZip 不要)。GuildRecord の JSON は単一行 (JsonUtility は改行を出さない) なので '\n' 区切り可。
    internal static class GuildSync
    {
        // RegistrySync が 199/198 を使用。ギルドは 197/196/195 を使う (いずれもユーザー範囲・未使用)。
        private const byte EV_GUILD_UPSERT  = 197; // any → others : 単一レコード配信
        private const byte EV_GUILD_REQUEST = 196; // joiner → master : レジストリ要求
        private const byte EV_GUILD_CHUNK   = 195; // master → 要求元 : レジストリ断片

        private const int RecordsPerChunk = 40;
        private const float RequestThrottleSec = 30f;

        private static bool registered = false;
        private static float lastRequestTime = -999f;
        private static int lastSyncMasterActor = -1;

        internal static void Register()
        {
            if (registered) return;
            PhotonNetwork.OnEventCall += OnEvent;
            registered = true;
            LogHelper.LogInfo("[GuildSync] OnEventCall registered");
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

                // 自分のレジストリを要求に同梱 (piggyback)。同期が master→参加者の一方向だけだと、
                // 参加者しか知らないギルド (単独プレイ中に作成された等) が部屋に永久に伝播しない。
                // master 側は差分をマージし、変化したレコードを全員へ再配信して部屋全体を収束させる。
                // ギルド数は少ない前提で 1 イベントにまとめる (数百件でも数十KB。Photon の上限 ~500KB に収まる)。
                string payload = null;
                List<string> mine = GuildStore.ExportAll();
                if (mine.Count > 0) payload = string.Join("\n", mine.ToArray());

                var opts = new RaiseEventOptions { TargetActors = new int[] { master.ID } };
                PhotonNetwork.RaiseEvent(EV_GUILD_REQUEST, payload, true, opts);
                LogHelper.LogInfo("[GuildSync] requested guild registry from master actor=" + master.ID
                    + " (piggyback " + mine.Count + " records)");
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[GuildSync] RequestOnJoin failed: " + ex.Message);
            }
        }

        // ローカルで変更されたギルドレコードを他クライアントへ配信 (自分は適用済みなので Others)。
        internal static void BroadcastUpsert(GuildRecord rec)
        {
            try
            {
                if (rec == null) return;
                if (!OnlineMode.IsActive || !PhotonNetwork.inRoom) return;
                string json = JsonUtility.ToJson(rec);
                PhotonNetwork.RaiseEvent(EV_GUILD_UPSERT, json, true, RaiseEventOptions.Default);
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[GuildSync] BroadcastUpsert failed: " + ex.Message);
            }
        }

        private static void OnEvent(byte code, object content, int senderId)
        {
            if (!OnlineMode.IsActive) return;
            try
            {
                if (code == EV_GUILD_UPSERT) HandleUpsert(content, senderId);
                else if (code == EV_GUILD_REQUEST) HandleRequest(content, senderId);
                else if (code == EV_GUILD_CHUNK) HandleChunk(content);
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[GuildSync] OnEvent(" + code + ") failed: " + ex.Message);
            }
        }

        private static void HandleRequest(object content, int requesterActor)
        {
            if (!PhotonNetwork.isMasterClient || requesterActor <= 0) return;

            // 参加者が同梱してきたレジストリをマージし、新しかったレコードは全員へ再配信する
            // (単一レコード検証 MergeJson とは異なり、自分が所属しないギルドのレコードを
            //  正当に運搬しているケースなので送信者検証は掛けない。ticks LWW と未来値クランプで防御)。
            string joined = content as string;
            if (!string.IsNullOrEmpty(joined))
            {
                var changed = GuildStore.ImportEntries(joined.Split('\n'));
                foreach (var rec in changed)
                {
                    GuildLocal.ApplyRecordToGM(rec);
                    BroadcastUpsert(rec);
                }
                if (changed.Count > 0)
                    LogHelper.LogInfo("[GuildSync] 参加者レジストリから " + changed.Count + " 件取り込み → 再配信");
            }

            // master のヒッチを避けるためチャンクごとにフレーム分散する。
            CoroutineRunner.Instance.StartCoroutine(SendGuildRegistryCoroutine(requesterActor));
        }

        private static IEnumerator SendGuildRegistryCoroutine(int requesterActor)
        {
            List<string> entries = GuildStore.ExportAll();
            if (entries.Count == 0) yield break;

            var opts = new RaiseEventOptions { TargetActors = new int[] { requesterActor } };
            for (int i = 0; i < entries.Count; i += RecordsPerChunk)
            {
                int count = Math.Min(RecordsPerChunk, entries.Count - i);
                var slice = entries.GetRange(i, count);
                PhotonNetwork.RaiseEvent(EV_GUILD_CHUNK, string.Join("\n", slice.ToArray()), true, opts);

                yield return null;
                while (!HitchMonitor.IsFrameLight(Time.unscaledDeltaTime)) yield return null;
            }
            LogHelper.LogInfo("[GuildSync] sent " + entries.Count + " guild records to actor=" + requesterActor);
        }

        private static void HandleChunk(object content)
        {
            string joined = content as string;
            if (string.IsNullOrEmpty(joined)) return;
            var changed = GuildStore.ImportEntries(joined.Split('\n'));
            foreach (var rec in changed) GuildLocal.ApplyRecordToGM(rec);
            if (changed.Count > 0)
                LogHelper.LogInfo("[GuildSync] ギルド同期: " + changed.Count + " 件取り込み");
        }

        private static void HandleUpsert(object content, int senderId)
        {
            string json = content as string;
            if (string.IsNullOrEmpty(json)) return;
            // 送信者の userID (= NickName) を解決し、対象ギルドの関係者かを検証してから取り込む。
            // 送信直後に退室した等で解決できない場合は可用性優先で検証なし (null) とする。
            string senderUid = FindSenderUserId(senderId);
            var rec = GuildStore.MergeJson(json, senderUid);
            if (rec != null) GuildLocal.ApplyRecordToGM(rec);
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
