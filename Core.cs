using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using System;
using UnityEngine;
using BakuonOfflinePatch;

namespace BakuonPrivateServerMod
{
    [BepInPlugin(PluginInfo.PLUGIN_GUID, PluginInfo.PLUGIN_NAME, PluginInfo.PLUGIN_VERSION)]
    [BepInDependency("com.bakuon.offlinepatch")]
    public class PrivateServerPlugin : BaseUnityPlugin
    {
        internal static new ManualLogSource Logger;
        private Harmony harmony;

        // Photon Cloud の App ID（自動保存）
        internal static ConfigEntry<string> ConfigAppId;

        // Photon Chat の App ID（自動保存）
        internal static ConfigEntry<string> ConfigChatAppId;

        // 接続リージョン（固定）
        internal static ConfigEntry<string> ConfigRegion;

        // Photon Chat 用のプレイヤー固有 ID（初回起動時に自動生成・永続化）
        internal static ConfigEntry<string> ConfigUniquePlayerId;

        // 匿名モード時の名前バリエーション（カンマ区切り、前半＋後半＋番号で合成される）
        internal static ConfigEntry<string> ConfigAnonymousPrefixes;
        internal static ConfigEntry<string> ConfigAnonymousSuffixes;

        private void Awake()
        {
            Logger = base.Logger;

            ConfigAppId = Config.Bind(
                "Server",
                "AppId",
                "",
                "Photon Cloud の App ID (PUN)。photonengine.com で取得したものを設定する。");

            ConfigChatAppId = Config.Bind(
                "Server",
                "ChatAppId",
                "",
                "Photon Chat の App ID。photonengine.com の Chat アプリから取得したものを設定する。");

            ConfigRegion = Config.Bind(
                "Server",
                "Region",
                "jp",
                "接続する Photon Cloud リージョン。全員同じ値にする必要がある。例: jp, asia, eu, us");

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
                Logger.LogInfo($"[PrivateServerMod] 固有 ID を生成しました: {ConfigUniquePlayerId.Value}");
            }

            harmony = new Harmony(PluginInfo.PLUGIN_GUID);
            harmony.PatchAll();

            // タイトル画面に接続UIを表示するGameObjectを生成
            var go = new GameObject("BakuonPrivateServerMod_UI");
            DontDestroyOnLoad(go);
            go.AddComponent<ConnectWindow>();

            Logger.LogInfo($"[PrivateServerMod] v{PluginInfo.PLUGIN_VERSION} loaded");
        }

        private void OnDestroy()
        {
            harmony?.UnpatchSelf();
        }
    }

    public static class PluginInfo
    {
        public const string PLUGIN_GUID = "com.bakuon.privateserver";
        public const string PLUGIN_NAME = "BakuonPrivateServerMod";
        public const string PLUGIN_VERSION = "0.1.0";
    }

    internal static class LogHelper
    {
        internal static void LogInfo(string message)
        {
            PrivateServerPlugin.Logger.LogInfo($"[{DateTime.Now:HH:mm:ss.fff}] {message}");
        }

        internal static void LogWarning(string message)
        {
            PrivateServerPlugin.Logger.LogWarning($"[{DateTime.Now:HH:mm:ss.fff}] {message}");
        }

        internal static void LogError(string message)
        {
            PrivateServerPlugin.Logger.LogError($"[{DateTime.Now:HH:mm:ss.fff}] {message}");
        }
    }
}
