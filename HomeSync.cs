using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using BakuonOfflinePatch;
using UnityEngine;

namespace PrivateServerMod
{
    // ==========================================
    // 他プレイヤーのマイホーム内装 (ソーシャル同期 v2 の home コレクション。設計書 3.5 / 8.1)
    //
    // 旧方式 (訪問時に持ち主本人へ問い合わせる, EV 194/193) は、訪問先の部屋に本人がまずいないため
    // 実質見られなかった。v2 では各自の内装を「本人が保存するたびに版を上げるレコード」として複製し、
    // 持ち主がオフラインでも最終同期時点の内装を表示する (ユーザー決定 2026-11-23)。
    //
    //  ・自分の内装: 保存 (SaveEditMapData) のたびに書いて同室者へ即時配信。入室時にも保存済みファイルと揃える
    //  ・配布: 低速コレクションとして、手が空いているときに少しずつ (16KB/秒以下、戦闘中は止まる)
    //  ・訪問: 手元の複製があれば即表示。持ち主が同室にいれば持ち主が入室者へ最新を直接送る
    //          (届いたら表示し直す)。どちらも無ければ、同期で届いた時点で表示する
    //  ・訪問した家の内装を visited_*.json に書き出す既存機能 (自室へのコピー用) は維持
    //
    // payload は内装行 (改行区切り) を GZip して Base64 にしたもの (複製の保持メモリを抑えるため)。
    // ==========================================
    internal static class HomeSync
    {
        // 訪問中の家 (持ち主の表示名と userID)
        private static string visitingName = "";
        private static string visitingId = "";
        private static long shownVersion = -1;

        // 訪問先ルーム名から所有者表示名を切り出す ("{名前}のマイホーム:ver" → "{名前}")。
        internal static string ExtractOwnerName(string roomName)
        {
            if (string.IsNullOrEmpty(roomName)) return "";
            int idx = roomName.IndexOf("のマイホーム", StringComparison.Ordinal);
            if (idx <= 0) return "";
            return roomName.Substring(0, idx);
        }

        // =========================================================
        // 自分の内装
        // =========================================================

        // 保存したとき (SaveEditMapData の後)
        internal static void OnSaved(GameManager gm)
        {
            if (gm == null) return;
            WriteOwn(gm, gm.editMapList);
        }

        private static bool ownChecked;

        // 入室時: 自分の内装の複製が保存済みファイルと揃っているか確かめる (接続ごとに1回)
        internal static void OnJoinedRoom(GameManager gm)
        {
            visitingName = "";
            visitingId = "";
            shownVersion = -1;
            if (ownChecked || gm == null) return;
            ownChecked = true;
            List<string> lines = ReadMyRoomFile();
            if (lines != null) WriteOwn(gm, lines);
        }

        internal static void OnDisconnected() { ownChecked = false; }

        private static void WriteOwn(GameManager gm, List<string> lines)
        {
            try
            {
                if (string.IsNullOrEmpty(gm.userID) || AnonymousMode.IsActive) return;
                string payload = Encode(lines);
                string tag = HomeBlobs.Tag(payload); // tag = 中身のハッシュ (中身はディスク、メモリには見出しだけ)
                var store = ReplicaStore.Current;
                Rec before = store.Get(Coll.Home, gm.userID);
                if (before != null && !before.Deleted && before.Tag == tag) return;
                Rec r = store.WriteOwn(Coll.Home, gm.userID, gm.userID, false, tag, payload);
                ReplicaSync.Push(Coll.Home, r);
                SocialV2.RequestDigestPublish();
                LogHelper.LogInfo("[HomeSync] 自分の内装を複製へ反映 (" + (lines != null ? lines.Count : 0) + "件, " + payload.Length + "文字)");
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[HomeSync] 自分の内装の反映に失敗: " + ex.Message);
            }
        }

        // OfflinePatch の HomeLayoutStore が保存する <persistentDataPath>/MyRoomLayouts/myroom.json
        // (内部クラスなので同じ形式を直接読む)
        [Serializable]
        private class LayoutFile
        {
            public List<string> lines = new List<string>();
        }

        private static List<string> ReadMyRoomFile()
        {
            try
            {
                string path = Path.Combine(Path.Combine(Application.persistentDataPath, "MyRoomLayouts"), "myroom.json");
                if (!File.Exists(path)) return null;
                var file = JsonUtility.FromJson<LayoutFile>(File.ReadAllText(path, new UTF8Encoding(false)));
                return file != null && file.lines != null ? file.lines : new List<string>();
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[HomeSync] myroom.json の読み込みに失敗: " + ex.Message);
                return null;
            }
        }

        // 自分の家に誰かが入ってきたら、その人へ最新の内装を直接送る (同期を待たずに見られるように)
        internal static void OnPlayerConnected(PhotonPlayer p)
        {
            try
            {
                if (p == null || !PhotonNetwork.inRoom || PhotonNetwork.room == null) return;
                var gm = SingletonMonoBehaviour<GameManager>.Instance;
                if (gm == null || string.IsNullOrEmpty(gm.userID)) return;
                if (ExtractOwnerName(PhotonNetwork.room.Name) != gm.playerName) return;
                var store = ReplicaStore.Current;
                Rec r = store.Get(Coll.Home, gm.userID);
                if (r == null || r.Deleted) return;
                int actor = p.ID;
                // 中身はディスクにあるので別スレッドで読んでから送る
                HomeBlobs.ReadAsync(store.Dir, r.Key, payload =>
                {
                    if (payload != null && HomeBlobs.Tag(payload) == r.Tag) ReplicaSync.PushTo(actor, Coll.Home, r.WithPayload(payload));
                });
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[HomeSync] 訪問者への内装送信に失敗: " + ex.Message);
            }
        }

        // =========================================================
        // 他人の家を訪問
        // =========================================================

        internal static void OnVisit(string roomName, string fallbackName)
        {
            var gm = SingletonMonoBehaviour<GameManager>.Instance;
            if (gm == null) return;
            string ownerName = ExtractOwnerName(roomName);
            if (string.IsNullOrEmpty(ownerName)) ownerName = fallbackName ?? "";
            visitingName = ownerName;
            visitingId = ResolveOwnerId(ownerName);
            shownVersion = -1;

            var store = ReplicaStore.Current;
            Rec r = string.IsNullOrEmpty(visitingId) ? null : store.Get(Coll.Home, visitingId);
            if (r != null && !r.Deleted)
            {
                // 中身はディスクから別スレッドで読む (1軒 数KB)
                string name = ownerName;
                HomeBlobs.ReadAsync(store.Dir, r.Key, payload =>
                {
                    if (payload == null || visitingName != name || r.Version <= shownVersion) return;
                    var g = SingletonMonoBehaviour<GameManager>.Instance;
                    if (g != null) Show(g, r, payload);
                });
                return;
            }
            // まだ届いていない。持ち主が同室なら持ち主から、そうでなければ同期で届いたら表示する
            gm.ShowSystemMessage(ownerName + " さんの内装はまだ届いていません。届きしだい表示します");
            LogHelper.LogInfo("[HomeSync] 内装の複製なし: '" + ownerName + "' (userID=" + (visitingId ?? "不明") + ")");
        }

        // 名前 → userID: 同室にいればその人 (最新)、いなければ複製から (同名なら最終ログインが新しい方)
        private static string ResolveOwnerId(string ownerName)
        {
            if (string.IsNullOrEmpty(ownerName)) return "";
            try
            {
                var live = MyCardBroadcast.FindByPlayerName(ownerName);
                if (live.Count > 0) return live[0].userID;
            }
            catch { }
            return KnownPlayersStore.FindUserIdByName(ownerName) ?? "";
        }

        // 複製で内装が変わった (同期・即時配信で届いた)
        internal static void OnHomeChanged(Rec r)
        {
            if (r == null || r.Deleted || string.IsNullOrEmpty(visitingName)) return;
            if (!OnlineMode.IsActive || !PhotonNetwork.inRoom || PhotonNetwork.room == null) return;
            if (ExtractOwnerName(PhotonNetwork.room.Name) != visitingName) { visitingName = ""; return; }

            // 訪問時に userID が分からなかった場合は、届いたカードから引き直す
            if (string.IsNullOrEmpty(visitingId)) visitingId = ResolveOwnerId(visitingName);
            if (r.Key != visitingId || r.Version <= shownVersion) return;
            // 変更通知のレコードは中身付き (ストアには見出しだけが入る)
            var gm = SingletonMonoBehaviour<GameManager>.Instance;
            if (gm != null) Show(gm, r, r.Payload);
        }

        private static void Show(GameManager gm, Rec r, string payload)
        {
            List<string> lines = Decode(payload);
            gm.editAnotherMyHomeMapList.Clear();
            foreach (var l in lines) gm.editAnotherMyHomeMapList.Add(l);
            try
            {
                var editor = SingletonMonoBehaviour<RiumMapEditorManager>.Instance;
                if (editor != null)
                {
                    // 表示し直すときは置いてある家具を消してから (LoadMapData は追加するだけのため)
                    if (shownVersion >= 0) ClearPlaced();
                    editor.LoadMapData(gm.editAnotherMyHomeMapList);
                }
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[HomeSync] LoadMapData failed: " + ex.Message);
            }
            shownVersion = r.Version;

            // 受け取った内装をファイルに残し、ゲーム外で自室へコピーできるようにする (既存機能)
            if (!string.IsNullOrEmpty(visitingName)) HomeLayoutStore.ExportNamed(visitingName, lines);
            LogHelper.LogInfo("[HomeSync] '" + visitingName + "' の内装を表示 (" + lines.Count + "件, 版 " + r.Version + ")");
        }

        // 置かれている家具 (タグ MapEditorObject のうち親を持たないもの。本体の SaveMapData と同じ数え方)
        private static void ClearPlaced()
        {
            foreach (var go in GameObject.FindGameObjectsWithTag("MapEditorObject"))
                if (go != null && go.transform.parent == null) UnityEngine.Object.Destroy(go);
        }

        // =========================================================
        // 符号化: 内装行を改行で連結 → GZip → Base64
        // =========================================================

        internal static string Encode(List<string> lines)
        {
            var sb = new StringBuilder();
            if (lines != null)
            {
                foreach (var l in lines)
                {
                    if (string.IsNullOrEmpty(l)) continue;
                    if (sb.Length > 0) sb.Append('\n');
                    sb.Append(l);
                }
            }
            if (sb.Length == 0) return "";
            byte[] raw = Encoding.UTF8.GetBytes(sb.ToString());
            using (var ms = new MemoryStream())
            {
                using (var z = new GZipStream(ms, CompressionMode.Compress, true)) z.Write(raw, 0, raw.Length);
                return Convert.ToBase64String(ms.ToArray());
            }
        }

        internal static List<string> Decode(string payload)
        {
            var result = new List<string>();
            if (string.IsNullOrEmpty(payload)) return result;
            try
            {
                using (var ms = new MemoryStream(Convert.FromBase64String(payload)))
                using (var z = new GZipStream(ms, CompressionMode.Decompress))
                using (var rd = new StreamReader(z, Encoding.UTF8))
                {
                    foreach (var s in rd.ReadToEnd().Split('\n'))
                        if (!string.IsNullOrEmpty(s)) result.Add(s);
                }
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[HomeSync] 内装データの展開に失敗: " + ex.Message);
            }
            return result;
        }
    }
}
