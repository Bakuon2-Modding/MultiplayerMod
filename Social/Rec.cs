using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace PrivateServerMod
{
    // ==========================================
    // ソーシャル同期 v2: レコードと共通ユーティリティ (docs/social-sync-v2-design.md 3章)
    //
    // 全データ (カード・最終ログイン・ギルド・手紙・手紙の状態・公開鍵) を Rec という
    // 共通の形で持つ。Rec は不変オブジェクトで、更新は差し替え。別スレッドへは参照を渡すだけ。
    // Unity API を一切使わないので、どのスレッドからでも読める。
    // ==========================================

    // コレクション番号 (通信・ファイル名・要約の並びに使う。値は変えないこと)
    internal enum Coll : byte
    {
        Card = 0,       // key=userID, owner=本人
        Presence = 1,   // key=userID, owner=本人, version=最終ログイン (UNIX ms)
        Guild = 2,      // key=ギルド名, owner=ギルドマスター, tag=作成ms|作成者 (名前衝突の判定用)
        Mail = 3,       // key=messageID, owner=差出人, tag=差出人\x1f宛先, payload=暗号化本文
        MailState = 4,  // key=messageID/userID, owner=userID, payload=既読/削除フラグ
        PubKey = 5,     // key=userID, owner=本人, payload=手紙用 RSA 公開鍵 (低速で複製)
        Home = 6,       // key=userID, owner=本人, payload=マイホーム内装 (GZip+Base64。低速で複製)
    }

    internal static class Colls
    {
        internal const int Count = 7;

        // 入室時にすぐ揃える「通常」コレクション
        internal static readonly Coll[] Normal = { Coll.Card, Coll.Presence, Coll.Guild, Coll.Mail, Coll.MailState };
        // 手が空いているときに少しずつ揃える「低速」コレクション
        internal static readonly Coll[] Slow = { Coll.PubKey, Coll.Home };

        internal static string FileName(Coll c)
        {
            switch (c)
            {
                case Coll.Card: return "card";
                case Coll.Presence: return "presence";
                case Coll.Guild: return "guild";
                case Coll.Mail: return "mail";
                case Coll.MailState: return "mailstate";
                case Coll.PubKey: return "pubkey";
                case Coll.Home: return "home";
            }
            return "c" + (int)c;
        }

        // 件数上限 (破棄規則 5.5。全員が同じ規則で破棄するので送り直しが起きない)
        internal static int Cap(Coll c)
        {
            switch (c)
            {
                case Coll.Mail: return 1000;
                case Coll.MailState: return 3000;
                case Coll.Guild: return 2000;
                case Coll.Home: return 2000; // 1軒 数KB。保持メモリを抑えるため少なめ (内装を長く変えていない人から破棄)
                default: return 5000;
            }
        }

        internal static bool IsValid(byte b) { return b < Count; }
    }

    internal sealed class Rec
    {
        public readonly string Key;
        public readonly string Owner;
        public readonly long Version;
        public readonly bool Deleted;
        public readonly string Tag;      // マージ・検索用の見出し (JSON 解析なしで引ける)
        public readonly string Payload;  // 中身 (Codec で符号化した文字列)
        public readonly ulong KeyHash;
        public readonly ulong Fp;        // 指紋 = hash(keyHash, version, deleted, tag)

        public Rec(string key, string owner, long version, bool deleted, string tag, string payload)
        {
            Key = key ?? "";
            Owner = owner ?? "";
            Version = version;
            Deleted = deleted;
            Tag = tag ?? "";
            Payload = payload ?? "";
            KeyHash = Hash64.Of(Key);
            Fp = Hash64.Final(Hash64.Mix(Hash64.Mix(Hash64.Mix(KeyHash, (ulong)Version), deleted ? 1UL : 0UL), Hash64.Of(Tag)));
        }

        public int Bucket { get { return (int)(KeyHash & 63UL); } }

        // 中身だけ差し替えた同じレコード (指紋は中身を含まないので変わらない)
        public Rec WithPayload(string payload) { return new Rec(Key, Owner, Version, Deleted, Tag, payload); }

        // 通信量の見積もり (圧縮前のおおよそのバイト数)
        public int ApproxSize { get { return 24 + 2 * (Key.Length + Owner.Length + Tag.Length + Payload.Length); } }

        public void Write(BinaryWriter w)
        {
            w.Write(Key);
            w.Write(Owner);
            w.Write(Version);
            w.Write(Deleted);
            w.Write(Tag);
            w.Write(Payload);
        }

        public static Rec Read(BinaryReader r)
        {
            string key = r.ReadString();
            string owner = r.ReadString();
            long ver = r.ReadInt64();
            bool del = r.ReadBoolean();
            string tag = r.ReadString();
            string payload = r.ReadString();
            return new Rec(key, owner, ver, del, tag, payload);
        }

        // ディスク保存用の1行 (タブ区切り。各欄はエスケープ済み)
        public string ToLine()
        {
            var sb = new StringBuilder(64 + Payload.Length);
            Esc.Append(sb, Key); sb.Append('\t');
            Esc.Append(sb, Owner); sb.Append('\t');
            sb.Append(Version); sb.Append('\t');
            sb.Append(Deleted ? '1' : '0'); sb.Append('\t');
            Esc.Append(sb, Tag); sb.Append('\t');
            Esc.Append(sb, Payload);
            return sb.ToString();
        }

        public static Rec FromLine(string line)
        {
            if (string.IsNullOrEmpty(line)) return null;
            string[] a = line.Split('\t');
            if (a.Length < 6) return null;
            long ver;
            if (!long.TryParse(a[2], out ver)) return null;
            return new Rec(Esc.Unescape(a[0]), Esc.Unescape(a[1]), ver, a[3] == "1", Esc.Unescape(a[4]), Esc.Unescape(a[5]));
        }
    }

    // 64bit FNV-1a + splitmix64 仕上げ (XOR 要約の偏りを避けるため最後に攪拌する)
    internal static class Hash64
    {
        private const ulong Offset = 14695981039346656037UL;
        private const ulong Prime = 1099511628211UL;

        internal static ulong Of(string s)
        {
            ulong h = Offset;
            if (s != null)
            {
                for (int i = 0; i < s.Length; i++)
                {
                    char c = s[i];
                    h ^= (byte)c; h *= Prime;
                    h ^= (byte)(c >> 8); h *= Prime;
                }
            }
            return Final(h);
        }

        internal static ulong Mix(ulong h, ulong v)
        {
            for (int i = 0; i < 8; i++)
            {
                h ^= (byte)(v >> (i * 8));
                h *= Prime;
            }
            return h;
        }

        internal static ulong Final(ulong z)
        {
            z += 0x9E3779B97F4A7C15UL;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return z ^ (z >> 31);
        }
    }

    // ディスク保存用の簡易エスケープ (\\ \t \n \r)
    internal static class Esc
    {
        internal static void Append(StringBuilder sb, string s)
        {
            if (string.IsNullOrEmpty(s)) return;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                switch (c)
                {
                    case '\\': sb.Append("\\\\"); break;
                    case '\t': sb.Append("\\t"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    default: sb.Append(c); break;
                }
            }
        }

        internal static string Unescape(string s)
        {
            if (string.IsNullOrEmpty(s) || s.IndexOf('\\') < 0) return s ?? "";
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '\\' && i + 1 < s.Length)
                {
                    char n = s[++i];
                    switch (n)
                    {
                        case 't': sb.Append('\t'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        default: sb.Append(n); break;
                    }
                }
                else sb.Append(c);
            }
            return sb.ToString();
        }
    }

    // payload / tag の符号化 (JsonUtility を使わない=どのスレッドでも解析できる)。
    // 欄は \x1f、リストの要素は \x1e で区切る。ユーザー入力からはこの2文字を取り除く。
    internal static class Fields
    {
        internal const char FS = '\x1f';
        internal const char LS = '\x1e';

        internal static string Clean(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            if (s.IndexOf(FS) < 0 && s.IndexOf(LS) < 0) return s;
            return s.Replace(FS.ToString(), "").Replace(LS.ToString(), "");
        }

        // 欄を連結する。欄の中の FS だけ取り除く (リスト欄は JoinList 済みで LS を含むので残す)
        internal static string Join(params string[] fields)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < fields.Length; i++)
            {
                if (i > 0) sb.Append(FS);
                string f = fields[i] ?? "";
                sb.Append(f.IndexOf(FS) < 0 ? f : f.Replace(FS.ToString(), ""));
            }
            return sb.ToString();
        }

        internal static string JoinList(IEnumerable<string> items)
        {
            if (items == null) return "";
            var sb = new StringBuilder();
            bool first = true;
            foreach (var it in items)
            {
                if (string.IsNullOrEmpty(it)) continue;
                if (!first) sb.Append(LS);
                sb.Append(Clean(it));
                first = false;
            }
            return sb.ToString();
        }

        internal static string[] Split(string s, int minCount)
        {
            string[] a = (s ?? "").Split(FS);
            if (a.Length >= minCount) return a;
            var b = new string[minCount];
            for (int i = 0; i < minCount; i++) b[i] = i < a.Length ? a[i] : "";
            return b;
        }

        internal static List<string> SplitList(string s)
        {
            var r = new List<string>();
            if (string.IsNullOrEmpty(s)) return r;
            foreach (var x in s.Split(LS)) if (!string.IsNullOrEmpty(x)) r.Add(x);
            return r;
        }
    }

    internal static class Clock
    {
        private static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        internal static long NowMs()
        {
            return (long)(DateTime.UtcNow - Epoch).TotalMilliseconds;
        }

        // 本人が書き換えるときの新しい version = max(前回+1, 現在時刻)
        internal static long NextVersion(long prev)
        {
            long now = NowMs();
            return prev + 1 > now ? prev + 1 : now;
        }

        internal static DateTime ToLocal(long ms)
        {
            try { return Epoch.AddMilliseconds(ms).ToLocalTime(); }
            catch { return DateTime.MinValue; }
        }

        internal static long FromUtcTicks(long ticks)
        {
            try { return (long)(new DateTime(ticks, DateTimeKind.Utc) - Epoch).TotalMilliseconds; }
            catch { return 0; }
        }
    }
}
