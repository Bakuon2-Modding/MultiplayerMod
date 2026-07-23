using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using System;
using System.IO;
using UnityEngine;
using BakuonOfflinePatch;

namespace MultiplayerMod
{
    [BepInPlugin(PluginInfo.PLUGIN_GUID, PluginInfo.PLUGIN_NAME, PluginInfo.PLUGIN_VERSION)]
    [BepInDependency("com.bakuon.offlinepatch")]
    public class MultiplayerPlugin : BaseUnityPlugin
    {
        internal static new ManualLogSource Logger;
        private Harmony harmony;

        // 接続リージョン (UI 非公開のグローバル設定)。全プロファイル共通で接続時に使用される。
        internal static ConfigEntry<string> ConfigRegion;

        // Photon Chat 用のプレイヤー固有 ID（初回起動時に自動生成・永続化）
        internal static ConfigEntry<string> ConfigUniquePlayerId;

        // 匿名モード時の名前バリエーション（カンマ区切り、前半＋後半＋番号で合成される）
        internal static ConfigEntry<string> ConfigAnonymousPrefixes;
        internal static ConfigEntry<string> ConfigAnonymousSuffixes;

        private void Awake()
        {
            Logger = base.Logger;

            // 旧名 (PrivateServerMod / com.bakuon.privateserver) 時代の設定・データを引き継ぐ。
            // Config.Bind と ServerProfileStore.Initialize より前に実行すること。
            MigrateLegacyData();

            ConfigRegion = Config.Bind(
                "Server",
                "Region",
                "jp",
                "接続する Photon Cloud リージョン。全員同じ値にする必要がある。例: jp, asia, eu, us");

            ServerProfileStore.Initialize();

            ConfigUniquePlayerId = Config.Bind(
                "Server",
                "UniquePlayerId",
                "",
                "Photon Chat 用のプレイヤー固有 ID（自動生成）。変更不要。");

            ConfigAnonymousPrefixes = Config.Bind(
                "Anonymous",
                "Prefixes",
                "名無し,匿名の,一般通過,謎の,通りすがりの,流浪の,正体不明の,無名の,影の",
                "匿名名の前半バリエーション（カンマ区切り）。前半×後半×番号で名前が決まる。");

            ConfigAnonymousSuffixes = Config.Bind(
                "Anonymous",
                "Suffixes",
                "志士,侍,浪人,脱藩野郎,刺客,剣豪,探偵,脱走兵",
                "匿名名の後半バリエーション（カンマ区切り）。前半×後半×番号で名前が決まる。");

            // 初回起動時のみ固有 ID を生成して保存する
            if (string.IsNullOrEmpty(ConfigUniquePlayerId.Value))
            {
                ConfigUniquePlayerId.Value = "P_" + Guid.NewGuid().ToString("N").Substring(0, 12);
                Logger.LogInfo($"[MultiplayerMod] 固有 ID を生成しました: {ConfigUniquePlayerId.Value}");
            }

            harmony = new Harmony(PluginInfo.PLUGIN_GUID);
            harmony.PatchAll();

            // 疑似DBレジストリ同期の Photon イベント受信を登録。
            RegistrySync.Register();
            GuildSync.Register();
            HomeSync.Register();
            MailSync.Register();
            // アプリ終了時に保留中の既知プレイヤーキャッシュを確実に書き出す。
            Application.quitting += KnownPlayersStore.ForceFlush;

            // タイトル画面に接続UIを表示するGameObjectを生成
            var go = new GameObject("MultiplayerMod_UI");
            DontDestroyOnLoad(go);
            go.AddComponent<ConnectWindow>();

            Logger.LogInfo($"[MultiplayerMod] v{PluginInfo.PLUGIN_VERSION} loaded");
        }

        private void OnDestroy()
        {
            harmony?.UnpatchSelf();
        }

        // 旧名 (PrivateServerMod) からの一回限りの移行。
        //   - BepInEx 設定: com.bakuon.privateserver.cfg → com.bakuon.multiplayer.cfg
        //   - データフォルダ: persistentDataPath/PrivateServerMod → /MultiplayerMod
        // 新側が未作成のときだけコピー/リネームするため、以後の起動では何もしない。
        private void MigrateLegacyData()
        {
            // --- 設定ファイル ---
            try
            {
                string newCfg = Config.ConfigFilePath;
                string dir = Path.GetDirectoryName(newCfg);
                string oldCfg = Path.Combine(dir, "com.bakuon.privateserver.cfg");
                if (File.Exists(oldCfg) && !File.Exists(newCfg))
                {
                    File.Copy(oldCfg, newCfg);
                    Config.Reload(); // コピー後に読み直して移行値を反映
                    Logger.LogInfo($"[MultiplayerMod] 旧設定を移行しました: {oldCfg} → {newCfg}");
                }
            }
            catch (Exception ex)
            {
                Logger.LogWarning($"[MultiplayerMod] 設定移行に失敗: {ex.Message}");
            }

            // --- データフォルダ (servers.json / social/) ---
            try
            {
                string baseDir = Application.persistentDataPath;
                string oldDir = Path.Combine(baseDir, "PrivateServerMod");
                string newDir = Path.Combine(baseDir, "MultiplayerMod");
                if (Directory.Exists(oldDir) && !Directory.Exists(newDir))
                {
                    Directory.Move(oldDir, newDir);
                    Logger.LogInfo($"[MultiplayerMod] 旧データフォルダを移行しました: {oldDir} → {newDir}");
                }
            }
            catch (Exception ex)
            {
                Logger.LogWarning($"[MultiplayerMod] データフォルダ移行に失敗: {ex.Message}");
            }
        }
    }

    public static class PluginInfo
    {
        public const string PLUGIN_GUID = "com.bakuon.multiplayer";
        public const string PLUGIN_NAME = "MultiplayerMod";
        public const string PLUGIN_VERSION = "0.2.0";
    }

    internal static class LogHelper
    {
        internal static void LogInfo(string message)
        {
            MultiplayerPlugin.Logger.LogInfo($"[{DateTime.Now:HH:mm:ss.fff}] {message}");
        }

        internal static void LogWarning(string message)
        {
            MultiplayerPlugin.Logger.LogWarning($"[{DateTime.Now:HH:mm:ss.fff}] {message}");
        }

        internal static void LogError(string message)
        {
            MultiplayerPlugin.Logger.LogError($"[{DateTime.Now:HH:mm:ss.fff}] {message}");
        }
    }
}
