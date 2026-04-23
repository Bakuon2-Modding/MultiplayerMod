using System.Collections.Generic;
using ExitGames.Client.Photon;

namespace BakuonPrivateServerMod
{
    internal static class AnonymousMode
    {
        internal static bool IsActive = false;

        // 自分の匿名表示名（例: "通りすがり剣客"）
        internal static string AssignedName = null;

        // Connect() 前の本来の playerName（切断時に復元するために保存）
        internal static string OriginalPlayerName = null;

        // 匿名モード開始前の isAccessoryEnabled 値（切断時に復元してセーブデータを壊さない）
        internal static bool? OriginalAccessoryEnabled = null;

        // 匿名名候補を Fisher-Yates でシャッフルするための乱数生成器
        private static readonly System.Random rng = new System.Random();

        internal static void Activate()
        {
            IsActive = true;
        }

        internal static void Deactivate()
        {
            IsActive = false;
        }

        // OnJoinedRoom で呼ぶ: 他プレイヤーの使用中匿名名と衝突しない組み合わせを採用する。
        // 全候補が使用中の場合は false を返して呼び出し側で接続を中止させる。
        internal static bool OnJoinedRoom(GameManager gm)
        {
            if (!IsActive) return true;

            // OriginalPlayerName は最初のルーム参加時のみ保存する（複数ルーム移動でも保持）
            if (OriginalPlayerName == null)
                OriginalPlayerName = gm.playerName;

            // ルーム内の他プレイヤーが使用中の匿名名を収集
            var used = new HashSet<string>();
            if (PhotonNetwork.playerList != null)
            {
                foreach (PhotonPlayer p in PhotonNetwork.playerList)
                {
                    if (p == null || p == PhotonNetwork.player) continue;
                    object val;
                    if (p.CustomProperties.TryGetValue("AnonName", out val) && val is string)
                    {
                        string s = (string)val;
                        if (!string.IsNullOrEmpty(s)) used.Add(s);
                    }
                }
            }

            // 全候補を列挙してランダム順に試す
            string[] prefixes = SplitConfig(PrivateServerPlugin.ConfigAnonymousPrefixes?.Value, "名無し");
            string[] suffixes = SplitConfig(PrivateServerPlugin.ConfigAnonymousSuffixes?.Value, "志士");

            var candidates = new List<string>(prefixes.Length * suffixes.Length);
            foreach (var pref in prefixes)
                foreach (var suf in suffixes)
                    candidates.Add(pref + suf);

            // Fisher-Yates シャッフル
            for (int i = candidates.Count - 1; i > 0; i--)
            {
                int j = rng.Next(i + 1);
                var tmp = candidates[i]; candidates[i] = candidates[j]; candidates[j] = tmp;
            }

            string chosen = null;
            foreach (var cand in candidates)
            {
                if (!used.Contains(cand)) { chosen = cand; break; }
            }

            if (chosen == null)
            {
                LogHelper.LogWarning(string.Format(
                    "[AnonymousMode] すべての匿名名が使用中 ({0}件) のため接続を中止",
                    candidates.Count));
                return false;
            }

            AssignedName = chosen;
            gm.playerName = AssignedName;

            // ゲーム本来の設定 isAccessoryEnabled を強制 OFF
            if (OriginalAccessoryEnabled == null)
                OriginalAccessoryEnabled = gm.isAccessoryEnabled;
            gm.isAccessoryEnabled = false;

            // Photon プレイヤーカスタムプロパティに匿名フラグと名前を設定
            var props = new Hashtable();
            props["IsAnon"] = true;
            props["AnonName"] = AssignedName;
            PhotonNetwork.player.SetCustomProperties(props);

            LogHelper.LogInfo(string.Format("[AnonymousMode] 匿名モード有効: {0}", AssignedName));
            return true;
        }

        // 切断時に元の playerName と isAccessoryEnabled を復元する
        internal static void OnDisconnected(GameManager gm)
        {
            if (OriginalAccessoryEnabled.HasValue)
            {
                gm.isAccessoryEnabled = OriginalAccessoryEnabled.Value;
                LogHelper.LogInfo(string.Format("[AnonymousMode] isAccessoryEnabled を復元: {0}", OriginalAccessoryEnabled.Value));
                OriginalAccessoryEnabled = null;
            }

            if (OriginalPlayerName == null) return;
            gm.playerName = OriginalPlayerName;
            LogHelper.LogInfo(string.Format("[AnonymousMode] playerName を復元: {0}", OriginalPlayerName));
            OriginalPlayerName = null;
            AssignedName = null;
        }

        // "a,b,c" → ["a", "b", "c"]。空要素・空白を除外、空なら fallback を返す
        private static string[] SplitConfig(string csv, string fallback)
        {
            if (string.IsNullOrEmpty(csv)) return new[] { fallback };
            var parts = csv.Split(',');
            var result = new List<string>(parts.Length);
            foreach (var raw in parts)
            {
                var s = raw.Trim();
                if (s.Length > 0) result.Add(s);
            }
            return result.Count > 0 ? result.ToArray() : new[] { fallback };
        }

        // 指定 userID が匿名プレイヤーかどうかを Photon プレイヤープロパティで判定
        internal static bool IsAnonymousPlayer(string userId)
        {
            if (PhotonNetwork.playerList == null) return false;
            foreach (PhotonPlayer player in PhotonNetwork.playerList)
            {
                if (player.NickName != userId) continue;
                object val;
                if (player.CustomProperties.TryGetValue("IsAnon", out val) && val is bool && (bool)val)
                    return true;
            }
            return false;
        }
    }
}
