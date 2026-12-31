using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace PrivateServerMod
{
    // ==========================================
    // ソーシャル同期 v2: マイホーム内装の中身の置き場 (1軒1ファイル)
    //
    // 内装は1軒数KBあり、全員分をメモリに持つと数十MBになるため、メモリ (ReplicaStore) には
    // 見出しだけ (tag = 中身のハッシュ) を置き、中身は social/v2_{ns}/home/{keyHash}.dat に置く。
    // 読み書きはすべて BgWorker 上で行う (同じスレッドで順に処理されるので、書いた直後に読んでも新しい内容が読める)。
    // 中身を読むのは「その家を訪問したとき」と「他の人へ送るとき」だけ。
    // ==========================================
    internal static class HomeBlobs
    {
        internal static string Tag(string payload) { return Hash64.Of(payload ?? "").ToString("x16"); }

        private static string PathOf(string dir, string key)
        {
            return Path.Combine(Path.Combine(dir, "home"), Hash64.Of(key).ToString("x16") + ".dat");
        }

        internal static bool Exists(string dir, string key) { return File.Exists(PathOf(dir, key)); }

        internal static void WriteAsync(string dir, string key, string payload)
        {
            string path = PathOf(dir, key);
            string data = payload ?? "";
            BgWorker.Post(() =>
            {
                try
                {
                    string d = Path.GetDirectoryName(path);
                    if (!Directory.Exists(d)) Directory.CreateDirectory(d);
                    string tmp = path + ".tmp";
                    File.WriteAllText(tmp, data, new UTF8Encoding(false));
                    if (File.Exists(path)) File.Delete(path);
                    File.Move(tmp, path);
                }
                catch (Exception ex) { LogHelper.LogError("[HomeBlobs] 書き込み失敗 " + path + ": " + ex.Message); }
            });
        }

        internal static void DeleteAsync(string dir, string key)
        {
            string path = PathOf(dir, key);
            BgWorker.Post(() =>
            {
                try { if (File.Exists(path)) File.Delete(path); }
                catch (Exception ex) { LogHelper.LogWarning("[HomeBlobs] 削除失敗 " + path + ": " + ex.Message); }
            });
        }

        // 別スレッドから呼ぶ。読めなければ null
        internal static string ReadSync(string dir, string key)
        {
            string path = PathOf(dir, key);
            try { return File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : null; }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[HomeBlobs] 読み込み失敗 " + path + ": " + ex.Message);
                return null;
            }
        }

        // 別スレッドで読み、結果をメインスレッドで受け取る (読めなければ null)
        internal static void ReadAsync(string dir, string key, Action<string> onMain)
        {
            BgWorker.Post(() =>
            {
                string s = ReadSync(dir, key);
                MainPump.Post(() => onMain(s));
            });
        }

        // 送信用: 見出しだけのマイホームのレコードに中身を詰める (別スレッドから呼ぶ)。
        // 中身のファイルが無い・中身が見出しと合わないレコードは送らない
        internal static List<Rec> Hydrate(string dir, List<Rec> recs)
        {
            var result = new List<Rec>(recs.Count);
            foreach (var r in recs)
            {
                if (r.Deleted || r.Payload.Length > 0) { result.Add(r); continue; }
                string p = ReadSync(dir, r.Key);
                if (p == null || Tag(p) != r.Tag) continue;
                result.Add(r.WithPayload(p));
            }
            return result;
        }
    }
}
