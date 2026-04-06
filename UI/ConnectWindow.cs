using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;
using BakuonOfflinePatch;

namespace BakuonPrivateServerMod
{
    /// <summary>
    /// タイトル画面に「マルチプレイ接続」UIを表示する。
    /// DontDestroyOnLoad のGameObjectにアタッチされ、タイトルシーン中のみ表示。
    /// </summary>
    public class ConnectWindow : MonoBehaviour
    {
        internal static ConnectWindow Instance { get; private set; }

        private bool showDialog = false;
        private bool onTitleScene = false;
        private string inputAppId = "";
        private string inputChatAppId = "";
        private string inputRegion = "jp";

        private void Awake()
        {
            Instance = this;
            SceneManager.activeSceneChanged += OnSceneChanged;
        }

        private void OnDestroy()
        {
            SceneManager.activeSceneChanged -= OnSceneChanged;
            Instance = null;
        }

        private void OnSceneChanged(Scene from, Scene to)
        {
            onTitleScene = to.name.Contains("Title");
            if (!onTitleScene)
                showDialog = false;
        }

        // タイトルシーン開始時にパッチから呼ぶ
        internal void NotifyTitleSceneStarted()
        {
            onTitleScene = true;
        }

        private void OnGUI()
        {
            if (!onTitleScene) return;

            float scale = Screen.height / 1080f;
            GUI.matrix = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, new Vector3(scale, scale, 1f));
            float vw = Screen.width / scale;
            float vh = Screen.height / scale;

            if (!showDialog)
                DrawMainButton(vw, vh);
            else
                DrawDialog(vw, vh);
        }

        private void DrawMainButton(float vw, float vh)
        {
            if (OnlineMode.IsActive)
            {
                GUI.Box(new Rect(vw - 220, vh - 96, 210, 28), "");
                GUI.Label(new Rect(vw - 215, vh - 93, 205, 22), "マルチプレイ: 接続済み");
            }

            if (GUI.Button(new Rect(vw - 220, vh - 60, 210, 40), "マルチプレイ接続"))
            {
                inputAppId = PrivateServerPlugin.ConfigAppId.Value;
                inputChatAppId = PrivateServerPlugin.ConfigChatAppId.Value;
                inputRegion = PrivateServerPlugin.ConfigRegion.Value;
                showDialog = true;
            }
        }

        private void DrawDialog(float vw, float vh)
        {
            const float dw = 500f;
            const float dh = 260f;
            float dx = (vw - dw) / 2f;
            float dy = (vh - dh) / 2f;

            GUI.Box(new Rect(dx, dy, dw, dh), "マルチプレイ接続 (Photon Cloud)");

            GUI.Label(new Rect(dx + 20, dy + 50, 100, 24), "App ID (PUN):");
            inputAppId = GUI.TextField(new Rect(dx + 125, dy + 50, 355, 24), inputAppId);

            GUI.Label(new Rect(dx + 20, dy + 85, 100, 24), "App ID (Chat):");
            inputChatAppId = GUI.TextField(new Rect(dx + 125, dy + 85, 355, 24), inputChatAppId);

            GUI.Label(new Rect(dx + 20, dy + 120, 100, 24), "リージョン:");
            inputRegion = GUI.TextField(new Rect(dx + 125, dy + 120, 120, 24), inputRegion);
            GUI.Label(new Rect(dx + 255, dy + 120, 230, 24), "※全員同じ値にすること");

            if (OnlineMode.IsActive)
            {
                GUI.Label(new Rect(dx + 20, dy + 155, 460, 22), "状態: 接続済み");
            }

            if (GUI.Button(new Rect(dx + 60, dy + 210, 130, 32), "接続する"))
            {
                Connect(inputAppId, inputChatAppId, inputRegion);
            }

            if (OnlineMode.IsActive && GUI.Button(new Rect(dx + 200, dy + 210, 80, 32), "切断"))
            {
                Disconnect();
            }

            if (GUI.Button(new Rect(dx + 350, dy + 210, 130, 32), "キャンセル"))
            {
                showDialog = false;
            }
        }

        private void Connect(string appId, string chatAppId, string region)
        {
            appId = appId.Trim();
            if (string.IsNullOrEmpty(appId))
            {
                LogHelper.LogWarning("[ConnectWindow] App ID が空です");
                return;
            }

            PrivateServerPlugin.ConfigAppId.Value = appId;

            chatAppId = chatAppId.Trim();
            if (!string.IsNullOrEmpty(chatAppId))
            {
                PrivateServerPlugin.ConfigChatAppId.Value = chatAppId;
            }

            region = region.Trim().ToLower();
            if (string.IsNullOrEmpty(region)) region = "jp";
            PrivateServerPlugin.ConfigRegion.Value = region;

            // Photon Chat のユーザー識別に固有 ID を設定する。
            // 全員が "OfflineUser" のままだと Photon Chat が同一ユーザーと判断して
            // 互いをキックし合うため、インストール固有の ID に上書きする。
            var gm = SingletonMonoBehaviour<GameManager>.Instance;
            if (gm != null)
            {
                gm.userID = PrivateServerPlugin.ConfigUniquePlayerId.Value;
                LogHelper.LogInfo($"[ConnectWindow] userID を固有 ID に設定: {gm.userID}");
            }

            OnlineMode.IsActive = true;
            showDialog = false;

            LogHelper.LogInfo($"[ConnectWindow] マルチプレイモード有効: AppId={appId.Substring(0, System.Math.Min(8, appId.Length))}...");
        }

        private void Disconnect()
        {
            OnlineMode.IsActive = false;
            showDialog = false;
            LogHelper.LogInfo("[ConnectWindow] マルチプレイモード無効");
        }
    }

    // SceneManager.activeSceneChanged は初回ロード時に発火しないケースがある。
    // TitleSceneManager.Start の Postfix で確実にタイトルシーン開始を通知する。
    [HarmonyPatch(typeof(TitleSceneManager), "Start")]
    public static class TitleSceneManager_Start_ConnectWindow_Patch
    {
        static void Postfix()
        {
            if (ConnectWindow.Instance != null)
                ConnectWindow.Instance.NotifyTitleSceneStarted();
        }
    }
}
