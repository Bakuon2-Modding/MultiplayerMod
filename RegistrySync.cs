using System;
using System.Collections;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Collections.Generic;
using BakuonOfflinePatch;
using UnityEngine;

namespace PrivateServerMod
{
    // PrivateServer モードの「疑似DB」を、入室時に MasterClient から新規参加者へ
    // 1 回だけ転送して共有する仕組み (RaiseEvent ベース、PhotonView 不要)。
    //
    // 狙い: KnownPlayersStore は「自分が遭遇した相手」しか貯まらないため、一度も同じ
    // ルームに居合わせていないプレイヤーは表示できない。そこで、ルーム内で最も長く滞在し
    // やすい MasterClient が蓄積したレジストリ全体を新規入室者へ渡すことで、
    // 「直接会っていない相手」も最終既知カードとして見えるようにする。
    // 永続化と合わさり、サーバー全体の既知プレイヤー集合が単調に増えて各クライアントへ
    // 伝播していく (中央DBの近似)。
    //
    // 性能方針:
    //   ・要求は入室時のみ。さらに「同一 master には再要求しない + 30秒スロットル」で抑制。
    //   ・応答は master だけが返す (TargetActors で要求元へ限定送信) → O(N) の重複応答を回避。
    //   ・転送は GZip 圧縮 + チャンク分割 + reliable。最大件数も上限あり。
    //   ・同室の現在プレイヤーは CustomProperties + SweepRoom で取り込まれるため、
    //     変更の都度全員へ中継する live relay は行わない (冗長なので)。
    internal static class RegistrySync
    {
        // ゲーム本体は RaiseEvent をコード未使用 (調査済み)。Photon 予約は 200 以上なので
        // ユーザー範囲の上端を使い、衝突リスクを最小化する。
        private const byte EV_REQUEST = 199; // 新規参加者 → master : レジストリ要求 (内容 null)
        private const byte EV_CHUNK   = 198; // master → 要求元      : レジストリ断片 (byte[] = GZip)

        private const int MaxEntriesShared = 2000; // 転送する最大エントリ数 (新しい順)
        private const int EntriesPerChunk  = 60;   // 1 RaiseEvent あたりのエントリ数
        private const float RequestThrottleSec = 30f;

        private static bool registered = false;
        private static float lastRequestTime = -999f;
        private static int lastSyncMasterActor = -1;

        // プラグイン Awake から 1 度だけ登録する。OnEventCall は static イベント。
        internal static void Register()
        {
            if (registered) return;
            PhotonNetwork.OnEventCall += OnEvent;
            registered = true;
            LogHelper.LogInfo("[RegistrySync] OnEventCall registered");
        }

        // 切断時にセッション状態をリセット (再接続で再同期できるように)。
        internal static void ResetSession()
        {
            lastSyncMasterActor = -1;
            lastRequestTime = -999f;
        }

        // 入室時に呼ぶ。master にレジストリを要求する (自分が master なら不要)。
        internal static void RequestOnJoin()
        {
            try
            {
                if (!OnlineMode.IsActive) return;
                if (!PhotonNetwork.inRoom) return;
                if (PhotonNetwork.isMasterClient) return; // 自分が配る側

                PhotonPlayer master = PhotonNetwork.masterClient;
                if (master == null) return;

                float now = Time.realtimeSinceStartup;
                if (master.ID == lastSyncMasterActor && now - lastRequestTime < RequestThrottleSec)
                    return; // 同一 master に短時間で再要求しない

                lastRequestTime = now;
                lastSyncMasterActor = master.ID;

                var opts = new RaiseEventOptions { TargetActors = new int[] { master.ID } };
                PhotonNetwork.RaiseEvent(EV_REQUEST, null, true, opts);
                LogHelper.LogInfo("[RegistrySync] requested registry from master actor=" + master.ID);
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[RegistrySync] RequestOnJoin failed: " + ex.Message);
            }
        }

        private static void OnEvent(byte code, object content, int senderId)
        {
            if (!OnlineMode.IsActive) return;
            try
            {
                if (code == EV_REQUEST) HandleRequest(senderId);
                else if (code == EV_CHUNK) HandleChunk(content);
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[RegistrySync] OnEvent(" + code + ") failed: " + ex.Message);
            }
        }

        // master だけがレジストリを応答する。要求元へ限定送信。
        private static void HandleRequest(int requesterActor)
        {
            if (!PhotonNetwork.isMasterClient) return; // 二重応答防止 (本来 master 以外には届かない)
            if (requesterActor <= 0) return;
            // master のヒッチを避けるため、シリアライズ+GZip+送信をチャンク単位でフレーム分散する。
            CoroutineRunner.Instance.StartCoroutine(SendRegistryCoroutine(requesterActor));
        }

        private static IEnumerator SendRegistryCoroutine(int requesterActor)
        {
            // レコード取得は軽い (sort+take のみ、シリアライズしない)。
            List<KnownPlayerData> records = KnownPlayersStore.ExportNewestRecords(MaxEntriesShared);
            if (records.Count == 0) yield break;

            var opts = new RaiseEventOptions { TargetActors = new int[] { requesterActor } };
            int sent = 0;
            for (int i = 0; i < records.Count; i += EntriesPerChunk)
            {
                int count = Math.Min(EntriesPerChunk, records.Count - i);
                byte[] payload = BuildChunkPayload(records, i, count); // シリアライズ+GZip (try 内)
                if (payload != null)
                {
                    PhotonNetwork.RaiseEvent(EV_CHUNK, payload, true, opts);
                    sent += count;
                }

                // 1 チャンク送るごとに 1 フレーム空け、重いフレームでは待つ。
                yield return null;
                while (!HitchMonitor.IsFrameLight(Time.unscaledDeltaTime)) yield return null;
            }
            LogHelper.LogInfo("[RegistrySync] sent " + sent + " entries to actor=" + requesterActor);
        }

        // 指定範囲のレコードを JSON 化 ('\n' 区切り) して GZip 圧縮する。
        private static byte[] BuildChunkPayload(List<KnownPlayerData> records, int start, int count)
        {
            try
            {
                var sb = new StringBuilder();
                for (int k = 0; k < count; k++)
                {
                    if (k > 0) sb.Append('\n');
                    sb.Append(JsonUtility.ToJson(records[start + k])); // JsonUtility.ToJson は単一行
                }
                return Compress(sb.ToString());
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[RegistrySync] BuildChunkPayload failed: " + ex.Message);
                return null;
            }
        }

        private static void HandleChunk(object content)
        {
            byte[] payload = content as byte[];
            if (payload == null) return;
            string joined = Decompress(payload);
            if (string.IsNullOrEmpty(joined)) return;
            string[] arr = joined.Split('\n');
            KnownPlayersStore.ImportEntries(arr);
        }

        // ---- GZip ----

        private static byte[] Compress(string text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            try
            {
                byte[] raw = Encoding.UTF8.GetBytes(text);
                using (var ms = new MemoryStream())
                {
                    using (var gz = new GZipStream(ms, CompressionMode.Compress, true))
                    {
                        gz.Write(raw, 0, raw.Length);
                    }
                    return ms.ToArray();
                }
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[RegistrySync] Compress failed: " + ex.Message);
                return null;
            }
        }

        private static string Decompress(byte[] data)
        {
            if (data == null || data.Length == 0) return null;
            try
            {
                using (var ms = new MemoryStream(data))
                using (var gz = new GZipStream(ms, CompressionMode.Decompress))
                using (var outMs = new MemoryStream())
                {
                    byte[] buf = new byte[4096];
                    int n;
                    while ((n = gz.Read(buf, 0, buf.Length)) > 0) outMs.Write(buf, 0, n);
                    return Encoding.UTF8.GetString(outMs.ToArray());
                }
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[RegistrySync] Decompress failed: " + ex.Message);
                return null;
            }
        }
    }
}
