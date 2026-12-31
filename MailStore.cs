using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using BakuonOfflinePatch;
using UnityEngine;

namespace PrivateServerMod
{
    // ==========================================
    // v2 以前の手紙 (平文) の置き場。自分の PC にだけ残し、配布しない。
    //
    // 旧実装は手紙を平文のまま同室者全員の PC に保存して中継していた。
    // ソーシャル同期 v2 (設計書 3.4 / 8章) で手紙は暗号化して MailV2 が扱うようになったため、
    // ここは移行前の手紙の閲覧・既読・削除だけを受け持つ。
    //   ・初回 (サーバーごとに1回) に自分が当事者でない手紙を削除する (PurgeNonParticipants)
    //   ・ネットワークとの送受信は一切しない
    // ==========================================
    internal static class MailStore
    {
        private static readonly Dictionary<string, Dictionary<string, MailRecord>> cache =
            new Dictionary<string, Dictionary<string, MailRecord>>();

        private static Dictionary<string, MailRecord> CurrentMap()
        {
            string key = SocialStore.GetCurrentNamespaceKey();
            Dictionary<string, MailRecord> map;
            if (!cache.TryGetValue(key, out map))
            {
                map = Load(key);
                cache[key] = map;
            }
            return map;
        }

        // 自分が当事者でない手紙を削除する (他人の手紙を自分の PC に残さない)
        internal static void PurgeNonParticipants(string myUserId)
        {
            if (string.IsNullOrEmpty(myUserId)) return;
            var map = CurrentMap();
            var remove = new List<string>();
            foreach (var kv in map)
            {
                var r = kv.Value;
                if (r == null || (r.sourceUserID != myUserId && r.destinationUserID != myUserId)) remove.Add(kv.Key);
            }
            if (remove.Count == 0) return;
            foreach (var k in remove) map.Remove(k);
            SaveNow();
            LogHelper.LogInfo("[MailStore] 自分が当事者でない旧形式の手紙を " + remove.Count + " 件削除しました");
        }

        internal static MailRecord MarkRead(string messageID, string userID)
        {
            if (string.IsNullOrEmpty(messageID) || string.IsNullOrEmpty(userID)) return null;
            MailRecord rec;
            if (!CurrentMap().TryGetValue(messageID, out rec) || rec == null) return null;
            if (rec.readUserList == null) rec.readUserList = new List<string>();
            if (rec.readUserList.Contains(userID)) return null;
            rec.readUserList.Add(userID);
            rec.lastModifiedTicks = DateTime.UtcNow.Ticks;
            SaveNow();
            return rec;
        }

        internal static MailRecord SetInvisible(string messageID, bool isSourceUser)
        {
            if (string.IsNullOrEmpty(messageID)) return null;
            MailRecord rec;
            if (!CurrentMap().TryGetValue(messageID, out rec) || rec == null) return null;
            if (isSourceUser)
            {
                if (!rec.isVisibleSourceUser) return null;
                rec.isVisibleSourceUser = false;
            }
            else
            {
                if (!rec.isVisibleDestinationUser) return null;
                rec.isVisibleDestinationUser = false;
            }
            rec.lastModifiedTicks = DateTime.UtcNow.Ticks;
            if (!rec.isVisibleSourceUser && !rec.isVisibleDestinationUser) CurrentMap().Remove(messageID);
            SaveNow();
            return rec;
        }

        // 自分が差出人または宛先の手紙
        internal static List<MailRecord> GetForUser(string userID)
        {
            var result = new List<MailRecord>();
            if (string.IsNullOrEmpty(userID)) return result;
            foreach (var kv in CurrentMap())
            {
                var r = kv.Value;
                if (r == null) continue;
                if (r.sourceUserID == userID || r.destinationUserID == userID) result.Add(r);
            }
            result.Sort((a, b) => a.createdTicks.CompareTo(b.createdTicks));
            return result;
        }

        // ---- 永続化 ----

        private static string GetFilePath(string key)
        {
            string dir = Path.Combine(Application.persistentDataPath, "PrivateServerMod");
            dir = Path.Combine(dir, "social");
            return Path.Combine(dir, "mail_" + key + ".json");
        }

        private static Dictionary<string, MailRecord> Load(string key)
        {
            var map = new Dictionary<string, MailRecord>();
            string path = GetFilePath(key);
            try
            {
                if (!File.Exists(path)) return map;
                string json = File.ReadAllText(path, Encoding.UTF8);
                var file = JsonUtility.FromJson<MailFile>(json);
                if (file != null && file.entries != null)
                {
                    foreach (string ej in file.entries)
                    {
                        if (string.IsNullOrEmpty(ej)) continue;
                        try
                        {
                            var r = JsonUtility.FromJson<MailRecord>(ej);
                            if (r == null || string.IsNullOrEmpty(r.messageID)) continue;
                            if (r.readUserList == null) r.readUserList = new List<string>();
                            if (!r.isVisibleSourceUser && !r.isVisibleDestinationUser) continue;
                            map[r.messageID] = r;
                        }
                        catch { /* 破損エントリはスキップ */ }
                    }
                }
                LogHelper.LogInfo("[MailStore] 旧形式の手紙を読み込み " + key + " (" + map.Count + " 件)");
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[MailStore] Load failed for " + key + ": " + ex.Message);
                StoreFileUtil.BackupCorruptFile(path, "[MailStore]");
            }
            return map;
        }

        private static void SaveNow()
        {
            string key = SocialStore.GetCurrentNamespaceKey();
            Dictionary<string, MailRecord> map;
            if (!cache.TryGetValue(key, out map)) return;
            string path = GetFilePath(key);
            try
            {
                string dir = Path.GetDirectoryName(path);
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                var file = new MailFile();
                foreach (var kv in map)
                {
                    if (kv.Value != null) file.entries.Add(JsonUtility.ToJson(kv.Value));
                }
                File.WriteAllText(path, JsonUtility.ToJson(file, true), Encoding.UTF8);
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[MailStore] Save failed for " + key + ": " + ex.Message);
            }
        }
    }

    [Serializable]
    internal class MailRecord
    {
        public string messageID = "";
        public string sourceUserID = "";
        public string sourcePlayerName = "";
        public string destinationUserID = "";
        public string destinationPlayerName = "";
        public string title = "";
        public string mainText = "";
        public List<string> readUserList = new List<string>();
        public bool isVisibleSourceUser = true;
        public bool isVisibleDestinationUser = true;
        public long createdTicks = 0;
        public long lastModifiedTicks = 0;
    }

    [Serializable]
    internal class MailFile
    {
        public List<string> entries = new List<string>();
    }
}
