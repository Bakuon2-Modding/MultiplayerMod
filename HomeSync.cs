using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using BakuonOfflinePatch;
using UnityEngine;

namespace PrivateServerMod
{
    // Multiplayer モードで「他プレイヤーのマイホーム内装」をオンデマンドに取得する仕組み。
    //
    // 本来は NCMB(UserData.EditMap)から取得するが、Multiplayer には中央DBが無い。
    // そこで、家を訪問した瞬間に所有者本人へ内装を直接要求し、本人が同室に居れば
    // 自分の editMapList を返信する (RaiseEvent ベース、PhotonView 不要)。
    //
    // 性能/設計方針:
    //   ・要求は「家を訪問した時」だけ。常時配信や全件同期は行わない (軽量)。
    //   ・所有者は訪問先ルーム名から表示名で識別し、本人だけが返信する (重複応答なし)。
    //   ・所有者が同室に居ない (オフライン/別エリア) 場合は取得できない (許容する制約)。
    //   ・受信した内装は visited_{所有者名}.json にも出力し、ゲーム外で自室へコピーできる(要件3)。
    internal static class HomeSync
    {
        // RegistrySync(199/198) / GuildSync(197/196/195) と衝突しない未使用番号を使う。
        // REQUEST content = object[]{ 所有者表示名, seq } (旧版は string のみ)
        // RESPONSE content = object[]{ seq, byte[] GZip }  (旧版は byte[] のみ, null=空部屋)
        private const byte EV_HOME_REQUEST  = 194; // 訪問者 → 同室全員 : 内装要求
        private const byte EV_HOME_RESPONSE = 193; // 所有者 → 訪問者   : 内装本体

        private const float ResponseTimeoutSec = 6f;

        private static bool registered = false;

        // 訪問中の待ち状態
        private static bool waiting = false;
        private static int requestSeq = 0;
        private static string pendingOwnerName = "";

        // プラグイン Awake から 1 度だけ登録する。
        internal static void Register()
        {
            if (registered) return;
            PhotonNetwork.OnEventCall += OnEvent;
            registered = true;
            LogHelper.LogInfo("[HomeSync] OnEventCall registered");
        }

        // 訪問先ルーム名から所有者表示名を切り出す ("{名前}のマイホーム:ver" → "{名前}")。
        internal static string ExtractOwnerName(string roomName)
        {
            if (string.IsNullOrEmpty(roomName)) return "";
            int idx = roomName.IndexOf("のマイホーム", StringComparison.Ordinal);
            if (idx <= 0) return "";
            return roomName.Substring(0, idx);
        }

        // 家を訪問したときに呼ぶ。所有者に内装を要求する。
        internal static void RequestHome(string ownerName)
        {
            try
            {
                if (!OnlineMode.IsActive) return;
                if (!PhotonNetwork.inRoom) return;
                if (string.IsNullOrEmpty(ownerName)) return;

                pendingOwnerName = ownerName;
                waiting = true;
                int seq = ++requestSeq;

                // 同室の他者へブロードキャスト (所有者本人だけが応答する)。
                // seq を往復させ、遅延応答(別の家の内装)の誤適用を防ぐ。
                PhotonNetwork.RaiseEvent(EV_HOME_REQUEST, new object[] { ownerName, seq }, true, RaiseEventOptions.Default);
                LogHelper.LogInfo("[HomeSync] requested home layout of '" + ownerName + "'");

                CoroutineRunner.Instance.StartCoroutine(TimeoutCoroutine(seq, ownerName));
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[HomeSync] RequestHome failed: " + ex.Message);
            }
        }

        private static IEnumerator TimeoutCoroutine(int seq, string ownerName)
        {
            float deadline = Time.realtimeSinceStartup + ResponseTimeoutSec;
            while (Time.realtimeSinceStartup < deadline)
            {
                if (!waiting || seq != requestSeq) yield break; // 応答済み or 新しい要求で上書き
                yield return null;
            }
            if (waiting && seq == requestSeq)
            {
                waiting = false;
                SingletonMonoBehaviour<GameManager>.Instance?.ShowSystemMessage(
                    ownerName + " さんがこの場に居ないため内装を取得できませんでした");
                LogHelper.LogInfo("[HomeSync] request timeout for '" + ownerName + "'");
            }
        }

        private static void OnEvent(byte code, object content, int senderId)
        {
            if (!OnlineMode.IsActive) return;
            try
            {
                if (code == EV_HOME_REQUEST) HandleRequest(content, senderId);
                else if (code == EV_HOME_RESPONSE) HandleResponse(content);
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[HomeSync] OnEvent(" + code + ") failed: " + ex.Message);
            }
        }

        // 所有者本人だけが自分の内装を返信する。
        private static void HandleRequest(object content, int requesterActor)
        {
            // 新形式 object[]{name, seq} / 旧形式 string の両方を受ける
            string ownerName = null;
            int seq = -1;
            var arr = content as object[];
            if (arr != null && arr.Length >= 2)
            {
                ownerName = arr[0] as string;
                if (arr[1] is int) seq = (int)arr[1];
            }
            else
            {
                ownerName = content as string;
            }

            if (string.IsNullOrEmpty(ownerName) || requesterActor <= 0) return;
            var gm = SingletonMonoBehaviour<GameManager>.Instance;
            if (gm == null) return;
            if (gm.playerName != ownerName) return; // 自分宛でなければ無視

            byte[] payload = Compress(JoinLines(gm.editMapList)); // 空部屋なら null
            var opts = new RaiseEventOptions { TargetActors = new int[] { requesterActor } };
            // seq 付き要求には seq 付きで返す (旧版要求者には旧形式で返す)
            object response = (seq >= 0) ? (object)new object[] { seq, payload } : (object)payload;
            PhotonNetwork.RaiseEvent(EV_HOME_RESPONSE, response, true, opts);
            LogHelper.LogInfo("[HomeSync] sent own layout (" + (payload != null ? payload.Length : 0) +
                "B) to actor=" + requesterActor);
        }

        // 訪問者側で内装を受信して描画する。
        private static void HandleResponse(object content)
        {
            if (!waiting) return; // 要求していない/タイムアウト済みは無視

            byte[] payload;
            var arr = content as object[];
            if (arr != null && arr.Length >= 2)
            {
                // 新形式: seq を照合し、過去の要求への遅延応答(別の家の内装)を捨てる
                int seq = (arr[0] is int) ? (int)arr[0] : -1;
                if (seq != requestSeq)
                {
                    LogHelper.LogInfo("[HomeSync] dropped stale response (seq=" + seq + ", current=" + requestSeq + ")");
                    return;
                }
                payload = arr[1] as byte[];
            }
            else
            {
                // 旧形式 (seq なし): 従来通り waiting のみで判定
                payload = content as byte[];
            }

            waiting = false;

            var gm = SingletonMonoBehaviour<GameManager>.Instance;
            if (gm == null) return;

            var lines = SplitLines(Decompress(payload)); // null/空 → 空リスト(空部屋)

            gm.editAnotherMyHomeMapList.Clear();
            foreach (var l in lines) gm.editAnotherMyHomeMapList.Add(l);

            try
            {
                var editor = SingletonMonoBehaviour<RiumMapEditorManager>.Instance;
                if (editor != null) editor.LoadMapData(gm.editAnotherMyHomeMapList);
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[HomeSync] LoadMapData failed: " + ex.Message);
            }

            // 要件3: 受け取った内装をファイルに残し、ゲーム外で自室へコピーできるようにする。
            if (!string.IsNullOrEmpty(pendingOwnerName))
                HomeLayoutStore.ExportNamed(pendingOwnerName, lines);

            LogHelper.LogInfo("[HomeSync] received layout of '" + pendingOwnerName + "' (" + lines.Count + "件)");
        }

        // ---- 文字列 / GZip ----

        private static string JoinLines(List<string> lines)
        {
            if (lines == null || lines.Count == 0) return "";
            return string.Join("\n", lines.ToArray());
        }

        private static List<string> SplitLines(string joined)
        {
            var result = new List<string>();
            if (string.IsNullOrEmpty(joined)) return result;
            foreach (var s in joined.Split('\n'))
            {
                if (!string.IsNullOrEmpty(s)) result.Add(s);
            }
            return result;
        }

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
                LogHelper.LogWarning("[HomeSync] Compress failed: " + ex.Message);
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
                LogHelper.LogWarning("[HomeSync] Decompress failed: " + ex.Message);
                return null;
            }
        }
    }
}
