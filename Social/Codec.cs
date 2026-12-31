using System;
using System.Collections.Generic;

namespace PrivateServerMod
{
    // ==========================================
    // ソーシャル同期 v2: 各コレクションの payload / tag の符号化
    // (Fields の区切り文字方式。JsonUtility を使わないのでどのスレッドでも扱える)
    // ==========================================

    // ---- カード ----
    internal sealed class CardData
    {
        public string playerName = "";
        public string subPlayerName = "";
        public string comment = "";
        public string tapWord = "";
        public string tapEmotionID = "0";
        public string guildName = "";
        public int countryID;
        public string avaterUnitID = "0";
        public List<string> accessories = new List<string>();
        public List<string> follows = new List<string>();
        public List<string> blocks = new List<string>();

        // 版の互換のため先頭に形式番号を置く
        private const string Format = "c1";

        internal string Encode()
        {
            return Fields.Join(Format, playerName, subPlayerName, comment, tapWord, tapEmotionID, guildName,
                countryID.ToString(), avaterUnitID, Fields.JoinList(accessories), Fields.JoinList(follows), Fields.JoinList(blocks));
        }

        internal static CardData Decode(string payload)
        {
            string[] a = Fields.Split(payload, 12);
            if (a[0] != Format) return null;
            var d = new CardData
            {
                playerName = a[1], subPlayerName = a[2], comment = a[3], tapWord = a[4],
                tapEmotionID = string.IsNullOrEmpty(a[5]) ? "0" : a[5], guildName = a[6],
                avaterUnitID = string.IsNullOrEmpty(a[8]) ? "0" : a[8],
                accessories = Fields.SplitList(a[9]), follows = Fields.SplitList(a[10]), blocks = Fields.SplitList(a[11]),
            };
            int.TryParse(a[7], out d.countryID);
            return d;
        }

        // tag = プレイヤー名 \x1f ギルド名 (検索・メンバー導出を payload 解析なしで行うため)
        internal string Tag() { return Fields.Join(playerName, guildName); }

        internal static string TagName(string tag)
        {
            int i = (tag ?? "").IndexOf(Fields.FS);
            return i < 0 ? (tag ?? "") : tag.Substring(0, i);
        }

        internal static string TagGuild(string tag)
        {
            int i = (tag ?? "").IndexOf(Fields.FS);
            return i < 0 ? "" : tag.Substring(i + 1);
        }

        internal static CardData FromUserInformation(UserInformation ui)
        {
            return new CardData
            {
                playerName = ui.playerName ?? "",
                subPlayerName = ui.subPlayerName ?? "",
                comment = ui.comment ?? "",
                tapWord = ui.tapWord ?? "",
                tapEmotionID = string.IsNullOrEmpty(ui.tapEmotionID) ? "0" : ui.tapEmotionID,
                guildName = ui.guildName ?? "",
                countryID = ui.countryID,
                avaterUnitID = string.IsNullOrEmpty(ui.avaterUnitID) ? "0" : ui.avaterUnitID,
                accessories = MyCardBroadcast.SanitizeAccessoryList(ui.avaterEquipAccessoryList),
                follows = ui.followList != null ? new List<string>(ui.followList) : new List<string>(),
                blocks = ui.blockList != null ? new List<string>(ui.blockList) : new List<string>(),
            };
        }

        internal UserInformation ToUserInformation(string userId)
        {
            var ui = new UserInformation();
            ui.userID = userId ?? "";
            ui.playerName = playerName ?? "";
            ui.subPlayerName = subPlayerName ?? "";
            ui.comment = comment ?? "";
            ui.tapWord = tapWord ?? "";
            ui.tapEmotionID = string.IsNullOrEmpty(tapEmotionID) ? "0" : tapEmotionID;
            ui.guildName = guildName ?? "";
            ui.countryID = countryID;
            ui.goodCount = 0;
            ui.avaterUnitID = string.IsNullOrEmpty(avaterUnitID) ? "0" : avaterUnitID;
            ui.avaterEquipAccessoryList = MyCardBroadcast.SanitizeAccessoryList(accessories);
            ui.followList = new List<string>(follows);
            ui.blockList = new List<string>(blocks);
            return ui;
        }
    }

    // ---- ギルド ----
    // メンバー一覧は持たない (カードのギルド名から導出。設計書 3.3)
    internal sealed class GuildData
    {
        public string level = "1";
        public string exp = "0";
        public string comment = "";
        public string policy = "";
        public string approval = "0";
        public string masterName = "";
        // 追放: userID → 追放時のカード version。カードの version がこれ以下ならメンバーとみなさない
        public Dictionary<string, long> bans = new Dictionary<string, long>();

        private const string Format = "g1";

        internal string Encode()
        {
            var bl = new List<string>();
            foreach (var kv in bans) bl.Add(kv.Key + ":" + kv.Value);
            bl.Sort(StringComparer.Ordinal);
            return Fields.Join(Format, level, exp, comment, policy, approval, masterName, Fields.JoinList(bl));
        }

        internal static GuildData Decode(string payload)
        {
            string[] a = Fields.Split(payload, 8);
            if (a[0] != Format) return new GuildData();
            var d = new GuildData
            {
                level = string.IsNullOrEmpty(a[1]) ? "1" : a[1],
                exp = string.IsNullOrEmpty(a[2]) ? "0" : a[2],
                comment = a[3], policy = a[4],
                approval = string.IsNullOrEmpty(a[5]) ? "0" : a[5],
                masterName = a[6],
            };
            foreach (var s in Fields.SplitList(a[7]))
            {
                int i = s.LastIndexOf(':');
                long v;
                if (i > 0 && long.TryParse(s.Substring(i + 1), out v)) d.bans[s.Substring(0, i)] = v;
            }
            return d;
        }

        internal GuildData Clone() { return Decode(Encode()); }

        internal static string MakeTag(long createdMs, string creator) { return createdMs + "|" + (creator ?? ""); }
    }

    // ---- 手紙 (本文は暗号文。MailCrypto 参照) ----
    internal sealed class MailData
    {
        public string sourcePlayerName = "";
        public string destinationPlayerName = "";
        public long createdMs;
        public string keyForDst = ""; // 宛先の公開鍵で暗号化した AES 鍵 (Base64)
        public string keyForSrc = ""; // 差出人の公開鍵で暗号化した AES 鍵 (Base64)
        public string iv = "";
        public string cipher = "";    // AES 暗号文 (Base64)。平文 = 件名 \x1f 本文

        private const string Format = "m1";

        internal string Encode()
        {
            return Fields.Join(Format, sourcePlayerName, destinationPlayerName, createdMs.ToString(), keyForDst, keyForSrc, iv, cipher);
        }

        internal static MailData Decode(string payload)
        {
            string[] a = Fields.Split(payload, 8);
            if (a[0] != Format) return null;
            var d = new MailData
            {
                sourcePlayerName = a[1], destinationPlayerName = a[2],
                keyForDst = a[4], keyForSrc = a[5], iv = a[6], cipher = a[7],
            };
            long.TryParse(a[3], out d.createdMs);
            return d;
        }

        // tag = 差出人 \x1f 宛先
        internal static string MakeTag(string src, string dst) { return Fields.Join(src, dst); }

        internal static void ParseTag(string tag, out string src, out string dst)
        {
            string[] a = Fields.Split(tag, 2);
            src = a[0]; dst = a[1];
        }
    }

    // ---- 手紙の状態 (既読・削除。当事者それぞれが自分の分だけを持つ) ----
    internal static class MailStateCodec
    {
        internal static string Key(string messageId, string userId) { return messageId + "/" + userId; }

        internal static string Encode(bool read, bool hidden) { return (read ? "1" : "0") + (hidden ? "1" : "0"); }

        internal static void Decode(string payload, out bool read, out bool hidden)
        {
            read = payload != null && payload.Length > 0 && payload[0] == '1';
            hidden = payload != null && payload.Length > 1 && payload[1] == '1';
        }
    }
}
