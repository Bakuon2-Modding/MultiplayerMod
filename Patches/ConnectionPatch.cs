using HarmonyLib;
using System;
using BakuonOfflinePatch;

namespace PrivateServerMod
{
    // ==========================================
    // PUNController.StartConnectToMasterServer
    // オンラインモード時、Photon Cloud に接続する。
    // OfflinePatch の Prefix より先に動くよう Priority.High を指定。
    //
    // フロー（オンライン時）:
    //   TitleSceneManager.StartLogin（元メソッドそのまま）
    //   → NCMBManager.GetUserData（OfflinePatch がローカルデータを読み込み）
    //   → コールバックチェーン → FinishedGetUserData
    //   → PUNController.StartJoinMyHome → StartPhotonProcess
    //   → StartConnectToMasterServer ← ここで Photon Cloud に接続
    //   → OnConnectedToMaster → StartJoinOrCreateRoom → LoadScene
    // ==========================================
    [HarmonyPatch(typeof(PUNController), "StartConnectToMasterServer")]
    [HarmonyPriority(Priority.High)]
    public static class PUNController_StartConnectToMasterServer_Online_Patch
    {
        static bool Prefix()
        {
            if (!OnlineMode.IsActive) return true; // オフライン時はOfflinePatchに委ねる

            try
            {
                var profile = ServerProfileStore.Selected;
                if (profile == null || string.IsNullOrEmpty(profile.AppId))
                {
                    LogHelper.LogError("[ConnectionPatch] サーバープロファイルが未選択または App ID が空です。タイトル画面でプロファイルを選択してください。");
                    return false;
                }

                string appId = profile.AppId;

                // CCUチェック不要
                SingletonMonoBehaviour<GameManager>.Instance.isCheckedOverCCU = true;

                PhotonNetwork.offlineMode = false;

                // Chat App ID を設定（PhotonChatManager.Connect で使用される）
                string chatAppId = profile.ChatAppId;
                if (!string.IsNullOrEmpty(chatAppId))
                {
                    PhotonNetwork.PhotonServerSettings.ChatAppID = chatAppId;
                    LogHelper.LogInfo($"[ConnectionPatch] ChatAppID set: {chatAppId.Substring(0, System.Math.Min(8, chatAppId.Length))}...");
                }
                else
                {
                    LogHelper.LogWarning("[ConnectionPatch] Chat App ID が未設定です。チャットは使用できません。");
                }

                // 固定リージョンで接続（BestRegionだと場所によって異なるリージョンに振られる）
                // Region はサーバープロファイルには含めず、グローバル config (ConfigRegion) を全プロファイル共通で使う。
                string regionStr = PrivateServerPlugin.ConfigRegion.Value;
                if (string.IsNullOrEmpty(regionStr)) regionStr = "jp";

                CloudRegionCode regionCode;
                try
                {
                    regionCode = (CloudRegionCode)Enum.Parse(typeof(CloudRegionCode), regionStr, true);
                }
                catch
                {
                    LogHelper.LogWarning($"[ConnectionPatch] 不明なリージョン '{regionStr}'、jp を使用します");
                    regionCode = CloudRegionCode.jp;
                }

                PhotonNetwork.PhotonServerSettings.UseCloud(appId, regionCode);
                bool result = PhotonNetwork.ConnectToRegion(regionCode,
                    SingletonMonoBehaviour<GameManager>.Instance.gameVersion);

                LogHelper.LogInfo($"[ConnectionPatch] ConnectToRegion({regionCode}) → {result}");
            }
            catch (Exception ex)
            {
                LogHelper.LogError($"[ConnectionPatch] 接続エラー: {ex}");
            }

            return false; // 元の空メソッドはスキップ
        }
    }
}
