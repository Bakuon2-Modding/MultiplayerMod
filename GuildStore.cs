using System;
using System.Collections.Generic;

namespace PrivateServerMod
{
    // ==========================================
    // 共有ギルド (ソーシャル同期 v2 の guild コレクションの窓口。設計書 3.3)
    //
    //  ・ギルドのレコードを書き換えられるのはギルドマスター (owner) だけ
    //    (説明・方針・承認制・マスター名・追放リスト・解散)
    //  ・メンバー一覧は持たない。「カードのギルド名がそのギルドの人」をメンバーとして導出する。
    //    加入・脱退は本人が自分のカードを書き換えるだけなので、同時加入でも消えない
    //  ・追放: (userID, 追放時刻) を追放リストに載せる。カードの version がそれ以下の人はメンバーとみなさない
    //    (追放後に本人が再加入すればカードの version が上がるので正しく戻る)
    //  ・同名ギルドがほぼ同時に作られたら、作成時刻が早い方 (同時なら userID の小さい方) が勝つ
    // ==========================================
    internal static class GuildStore
    {
        private static ReplicaStore Store { get { return ReplicaStore.Current; } }

        internal static Rec GetRec(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            Rec r = Store.Get(Coll.Guild, name);
            return r != null && !r.Deleted ? r : null;
        }

        internal static bool Exists(string name) { return GetRec(name) != null; }

        // 非削除のギルドを GuildInformation で返す。無ければ null
        internal static GuildInformation GetInfo(string name)
        {
            Rec r = GetRec(name);
            return r != null ? ToInfo(r) : null;
        }

        internal static GuildInformation ToInfo(Rec r)
        {
            var d = GuildData.Decode(r.Payload);
            var members = Members(r.Key, d);
            return new GuildInformation
            {
                guildName = r.Key,
                guildLevel = d.level,
                guildEXP = d.exp,
                guildComment = d.comment,
                guildPolicy = d.policy,
                guildApproval = d.approval,
                guildMasterUserID = r.Owner,
                guildMasterName = d.masterName,
                guildMemberCount = Math.Max(1, members.Count),
                guildMemberUserIDList = members,
            };
        }

        // メンバー (カードのギルド名から導出し、追放された人を除く。マスターは必ず含める)
        internal static List<string> Members(string name, GuildData d)
        {
            var result = new List<string>();
            foreach (var kv in KnownPlayersStore.CardsInGuild(name))
                if (!IsBanned(d, kv.Key, kv.Value)) result.Add(kv.Key);
            // マスターは、カードがまだ手元に無い場合に限り補う (旧データからの移行直後など)。
            // カードがあって別のギルド/無所属になっていれば、脱退済みなので含めない
            Rec r = GetRec(name);
            if (r != null && !result.Contains(r.Owner) && Store.Get(Coll.Card, r.Owner) == null) result.Insert(0, r.Owner);
            return result;
        }

        internal static bool IsBanned(GuildData d, string userId, long cardVersion)
        {
            long banVer;
            return d != null && d.bans.TryGetValue(userId, out banVer) && cardVersion <= banVer;
        }

        // 元の SearchGuild と同じ比較 (MemberCount は min より大きく max 未満)
        internal static List<string> Search(string policy, string approval, int memberCountMin, int memberCountMax)
        {
            var result = new List<string>();
            foreach (var r in Store[Coll.Guild].All())
            {
                if (r.Deleted) continue;
                var d = GuildData.Decode(r.Payload);
                if (!string.IsNullOrEmpty(policy) && d.policy != policy) continue;
                if (!string.IsNullOrEmpty(approval) && d.approval != approval) continue;
                int c = Math.Max(1, KnownPlayersStore.CardCountInGuild(r.Key));
                if (!(c > memberCountMin && c < memberCountMax)) continue;
                result.Add(r.Key);
            }
            return result;
        }

        // ---- マスターの操作 (自分が owner のときだけ書ける) ----

        internal static Rec Create(string name, string policy, string approval, string comment, string myUserId, string myName)
        {
            var d = new GuildData { level = "1", exp = "0", policy = policy ?? "", approval = approval ?? "0", comment = comment ?? "", masterName = myName ?? "" };
            long now = Clock.NowMs();
            Rec old = Store.Get(Coll.Guild, name);
            long ver = Clock.NextVersion(old != null ? old.Version : 0);
            var r = new Rec(name, myUserId, ver, false, GuildData.MakeTag(now, myUserId), d.Encode());
            if (!Store.Apply(Coll.Guild, r)) return null;
            ReplicaSync.Push(Coll.Guild, r);
            SocialV2.RequestDigestPublish();
            return r;
        }

        // 中身を書き換える (説明・方針・承認制・追放・マスター名)。自分が owner でなければ null
        internal static Rec Edit(string name, string myUserId, Action<GuildData> change)
        {
            Rec cur = GetRec(name);
            if (cur == null || cur.Owner != myUserId) return null;
            var d = GuildData.Decode(cur.Payload);
            change(d);
            Rec r = Store.WriteOwn(Coll.Guild, name, myUserId, false, cur.Tag, d.Encode());
            ReplicaSync.Push(Coll.Guild, r);
            SocialV2.RequestDigestPublish();
            return r;
        }

        // マスターを譲る (譲った後は新マスターだけが書ける)
        internal static Rec Transfer(string name, string myUserId, string newMasterId, string newMasterName)
        {
            Rec cur = GetRec(name);
            if (cur == null || cur.Owner != myUserId) return null;
            var d = GuildData.Decode(cur.Payload);
            d.masterName = newMasterName ?? "";
            var r = new Rec(name, newMasterId, Clock.NextVersion(cur.Version), false, cur.Tag, d.Encode());
            Store.Apply(Coll.Guild, r);
            ReplicaSync.Push(Coll.Guild, r);
            SocialV2.RequestDigestPublish();
            return r;
        }

        // 解散 (削除印)
        internal static Rec Dissolve(string name, string myUserId)
        {
            Rec cur = GetRec(name);
            if (cur == null || cur.Owner != myUserId) return null;
            Rec r = Store.WriteOwn(Coll.Guild, name, myUserId, true, cur.Tag, "");
            ReplicaSync.Push(Coll.Guild, r);
            SocialV2.RequestDigestPublish();
            return r;
        }
    }
}
