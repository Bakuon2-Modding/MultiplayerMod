using System;
using System.IO;
using BakuonOfflinePatch;

namespace PrivateServerMod
{
    // ストア永続化ファイルの共通ユーティリティ。
    internal static class StoreFileUtil
    {
        // 読み込みに失敗した (= 破損している) ファイルを .corrupt へ退避する。
        // 退避しないと、次の保存で「正常だった全データ」が空/部分データで上書きされ、
        // 復旧手段が完全に失われるため。既存の .corrupt は最新の破損で上書きする。
        internal static void BackupCorruptFile(string path, string logTag)
        {
            try
            {
                if (!File.Exists(path)) return;
                string backup = path + ".corrupt";
                File.Copy(path, backup, true);
                LogHelper.LogWarning(logTag + " 破損ファイルを退避しました: " + backup);
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning(logTag + " 破損ファイルの退避に失敗: " + ex.Message);
            }
        }
    }
}
