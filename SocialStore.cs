using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using BakuonOfflinePatch;
using UnityEngine;

namespace PrivateServerMod
{
    // Multiplayer 接続時のソーシャルデータ（マイカード編集内容・フォロー・ブロック）を
    // サーバー固有の JSON ファイルへ永続化する。
    //
    // ストレージ位置:
    //   Application.persistentDataPath/PrivateServerMod/social/server_{hash}.json
    //
    // 名前空間キー: SHA1(AppId + "|" + Region) の上位 12hex
    //   → サーバー (= Photon AppId+Region の組合せ) ごとにデータが分離されるので、
    //      別サーバーへ切り替えると別のフレンドリスト/マイカードがロードされる。
    //
    // データはプロセス内でキャッシュし、SaveCurrent() を呼ぶたびにディスクへ書き戻す。
    internal static class SocialStore
    {
        private static readonly Dictionary<string, SocialData> cache =
            new Dictionary<string, SocialData>();

        // 現在の接続先に対応する SocialData を返す。未ロードなら読み込む。
        internal static SocialData Current
        {
            get
            {
                string key = GetCurrentNamespaceKey();
                SocialData data;
                if (!cache.TryGetValue(key, out data))
                {
                    data = Load(key);
                    cache[key] = data;
                }
                return data;
            }
        }

        // 現在の接続先データをディスクへ書き出す。
        internal static void SaveCurrent()
        {
            string key = GetCurrentNamespaceKey();
            SocialData data;
            if (!cache.TryGetValue(key, out data)) return;
            Save(key, data);
        }

        // 選択中プロファイルの AppId + グローバル Region から 12 文字のキーを生成。
        // 旧バージョンと同じハッシュ計算式 (raw = "{appId}|{region}") にしておくと、
        // 移行後も既存の社交データ (social/server_*.json) がそのままロードできる。
        internal static string GetCurrentNamespaceKey()
        {
            var profile = ServerProfileStore.Selected;
            string app = profile != null ? (profile.AppId ?? "") : "";
            string region = PrivateServerPlugin.ConfigRegion != null
                ? (PrivateServerPlugin.ConfigRegion.Value ?? "")
                : "";
            if (string.IsNullOrEmpty(region)) region = "jp";

            string raw = app + "|" + region;
            using (var sha = SHA1.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(raw));
                var sb = new StringBuilder(12);
                for (int i = 0; i < 6; i++) sb.Append(hash[i].ToString("x2"));
                return sb.ToString();
            }
        }

        private static string GetFilePath(string key)
        {
            string dir = Path.Combine(Application.persistentDataPath, "PrivateServerMod");
            dir = Path.Combine(dir, "social");
            return Path.Combine(dir, "server_" + key + ".json");
        }

        private static SocialData Load(string key)
        {
            string path = GetFilePath(key);
            try
            {
                if (!File.Exists(path))
                {
                    LogHelper.LogInfo("[SocialStore] new namespace " + key + " (file not found)");
                    return new SocialData();
                }
                string json = File.ReadAllText(path, Encoding.UTF8);
                var data = JsonUtility.FromJson<SocialData>(json);
                if (data == null) data = new SocialData();
                if (data.followList == null) data.followList = new List<string>();
                if (data.blockList == null) data.blockList = new List<string>();

                // myCard はネスト型のため JsonUtility では確実に往復できない
                // (Unity 2019 既知の問題。ServerProfileStore と同じく文字列経由で復元する)。
                if (!string.IsNullOrEmpty(data.myCardJson))
                {
                    data.myCard = JsonUtility.FromJson<MyCardData>(data.myCardJson);
                }
                if (data.myCard == null) data.myCard = new MyCardData();
                if (data.myCard.avaterEquipAccessoryList == null)
                    data.myCard.avaterEquipAccessoryList = new List<string>();

                LogHelper.LogInfo("[SocialStore] loaded " + key
                    + " (follow=" + data.followList.Count
                    + ", block=" + data.blockList.Count
                    + ", myCard: sub='" + data.myCard.subPlayerName
                    + "', tap='" + data.myCard.tapWord
                    + "', comment.len=" + (data.myCard.comment ?? "").Length + ")");
                return data;
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[SocialStore] Load failed for " + key + ": " + ex.Message);
                // 次の保存が破損前の正常データを上書きしてしまうため退避しておく
                StoreFileUtil.BackupCorruptFile(path, "[SocialStore]");
                return new SocialData();
            }
        }

        private static void Save(string key, SocialData data)
        {
            string path = GetFilePath(key);
            try
            {
                string dir = Path.GetDirectoryName(path);
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);

                // myCard はネスト型のため JsonUtility.ToJson(data) では取りこぼされることがある。
                // 単一クラスの ToJson は確実に動くので、文字列化してから保存する
                // (ServerProfileStore と同じ回避策)。
                data.myCardJson = JsonUtility.ToJson(data.myCard ?? new MyCardData());

                string json = JsonUtility.ToJson(data, true);
                File.WriteAllText(path, json, Encoding.UTF8);
                LogHelper.LogInfo("[SocialStore] saved " + key
                    + " (myCard: sub='" + (data.myCard != null ? data.myCard.subPlayerName : "")
                    + "', tap='" + (data.myCard != null ? data.myCard.tapWord : "") + "')");
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[SocialStore] Save failed for " + key + ": " + ex.Message);
            }
        }
    }

    // JsonUtility 用なので [Serializable] + public フィールド構成にする。
    [Serializable]
    internal class SocialData
    {
        // 実行時に参照するマイカード本体。JsonUtility はネスト型を確実に往復できないため
        // [NonSerialized] とし、永続化は下の myCardJson (文字列) で行う。
        [NonSerialized] public MyCardData myCard = new MyCardData();

        // myCard を JSON 文字列化したもの (ディスク保存用)。
        public string myCardJson = "";

        public List<string> followList = new List<string>();
        public List<string> blockList = new List<string>();
    }

    [Serializable]
    internal class MyCardData
    {
        public string subPlayerName = "";
        public string comment = "";
        public string tapWord = "";
        public string tapEmotionID = "0";
        public int goodCount = 0;
        // アバター系は GameManager.primaryUnitData をデフォルト値として使うため、空文字なら未編集扱い。
        public string avaterUnitID = "";
        public List<string> avaterEquipAccessoryList = new List<string>();
    }
}
