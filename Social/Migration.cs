using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using BakuonOfflinePatch;
using UnityEngine;

namespace PrivateServerMod
{
    // ==========================================
    // ソーシャル同期 v2: 旧データの移行 (設計書 8章)。サーバーごとに初回1回だけ。
    // 旧ファイルは消さずに残す (戻せるように)。
    //
    //  known_players_*.json → card (version 0 = 本人が配る正規版に必ず負ける)
    //                        + presence (version = 旧 lastSeenTicks。見かけた時刻の近似)
    //  known_guilds_*.json  → guild (owner=マスター, version=旧 lastModifiedTicks, 作成時刻不明=0 で最古扱い)。
    //                         メンバーは各カードのギルド名から導出されるので旧メンバー一覧は使わない
    //  mail_*.json          → MailStore (旧形式) にそのまま残し、自分が当事者でない分は SocialV2 が削除する
    // ==========================================
    internal static class SocialMigration
    {
        internal static void Run(ReplicaStore store)
        {
            string dir = Path.Combine(Path.Combine(Application.persistentDataPath, "PrivateServerMod"), "social");
            string ns = store.Namespace;
            int cards = 0, guilds = 0;

            string kp = Path.Combine(dir, "known_players_" + ns + ".json");
            if (File.Exists(kp))
            {
                try
                {
                    var file = JsonUtility.FromJson<LegacyKnownPlayersFile>(File.ReadAllText(kp, Encoding.UTF8));
                    if (file != null && file.entries != null)
                    {
                        foreach (string ej in file.entries)
                        {
                            LegacyKnownPlayer d;
                            try { d = JsonUtility.FromJson<LegacyKnownPlayer>(ej); } catch { continue; }
                            if (d == null || string.IsNullOrEmpty(d.userID)) continue;
                            var card = new CardData
                            {
                                playerName = d.playerName ?? "", subPlayerName = d.subPlayerName ?? "", comment = d.comment ?? "",
                                tapWord = d.tapWord ?? "", tapEmotionID = string.IsNullOrEmpty(d.tapEmotionID) ? "0" : d.tapEmotionID,
                                guildName = d.guildName ?? "", countryID = d.countryID,
                                avaterUnitID = string.IsNullOrEmpty(d.avaterUnitID) ? "0" : d.avaterUnitID,
                                accessories = MyCardBroadcast.SanitizeAccessoryList(d.avaterEquipAccessoryList),
                                follows = d.followList ?? new List<string>(), blocks = d.blockList ?? new List<string>(),
                            };
                            if (store.ImportQuiet(Coll.Card, new Rec(d.userID, d.userID, 0, false, card.Tag(), card.Encode()))) cards++;
                            long seen = Clock.FromUtcTicks(d.lastSeenTicks);
                            if (seen > 0) store.ImportQuiet(Coll.Presence, new Rec(d.userID, d.userID, seen, false, "", ""));
                        }
                    }
                }
                catch (Exception ex) { LogHelper.LogWarning("[Migration] known_players の移行に失敗: " + ex.Message); }
            }

            string kg = Path.Combine(dir, "known_guilds_" + ns + ".json");
            if (File.Exists(kg))
            {
                try
                {
                    var file = JsonUtility.FromJson<LegacyGuildFile>(File.ReadAllText(kg, Encoding.UTF8));
                    if (file != null && file.entries != null)
                    {
                        foreach (string ej in file.entries)
                        {
                            LegacyGuildRecord g;
                            try { g = JsonUtility.FromJson<LegacyGuildRecord>(ej); } catch { continue; }
                            if (g == null || string.IsNullOrEmpty(g.guildName) || g.deleted) continue;
                            string owner = string.IsNullOrEmpty(g.guildMasterUserID) ? "?" : g.guildMasterUserID;
                            var data = new GuildData
                            {
                                level = g.guildLevel, exp = g.guildEXP, comment = g.guildComment ?? "",
                                policy = g.guildPolicy ?? "", approval = g.guildApproval, masterName = g.guildMasterName ?? "",
                            };
                            long ver = Math.Max(1, Clock.FromUtcTicks(g.lastModifiedTicks));
                            if (store.ImportQuiet(Coll.Guild, new Rec(g.guildName, owner, ver, false, GuildData.MakeTag(0, owner), data.Encode()))) guilds++;
                        }
                    }
                }
                catch (Exception ex) { LogHelper.LogWarning("[Migration] known_guilds の移行に失敗: " + ex.Message); }
            }

            if (cards > 0 || guilds > 0)
                LogHelper.LogInfo("[Migration] 旧データを v2 へ移行: カード " + cards + " 件 / ギルド " + guilds + " 件");
        }
    }

    // ---- 旧形式 (読み込み専用) ----

    [Serializable]
    internal class LegacyKnownPlayer
    {
        public string userID = "";
        public string playerName = "";
        public string subPlayerName = "";
        public string comment = "";
        public string tapWord = "";
        public string tapEmotionID = "0";
        public string guildName = "";
        public int countryID = 0;
        public string avaterUnitID = "0";
        public List<string> avaterEquipAccessoryList = new List<string>();
        public List<string> followList = new List<string>();
        public List<string> blockList = new List<string>();
        public long lastSeenTicks = 0;
    }

    [Serializable]
    internal class LegacyKnownPlayersFile
    {
        public List<string> entries = new List<string>();
    }

    [Serializable]
    internal class LegacyGuildRecord
    {
        public string guildName = "";
        public string guildLevel = "1";
        public string guildEXP = "0";
        public string guildComment = "";
        public string guildPolicy = "";
        public string guildApproval = "0";
        public string guildMasterUserID = "";
        public string guildMasterName = "";
        public int guildMemberCount = 0;
        public List<string> guildMemberUserIDList = new List<string>();
        public long lastModifiedTicks = 0;
        public bool deleted = false;
    }

    [Serializable]
    internal class LegacyGuildFile
    {
        public List<string> entries = new List<string>();
    }
}
