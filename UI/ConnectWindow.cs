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
        private bool inputAnonymous = false;

        // GUILayout.Window 用
        private const int WindowId = 98764;
        private Rect dialogRect = new Rect(0, 0, 520, 280);
        private bool dialogRectInitialized = false;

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

            // メインボタン＆接続済みラベルはデフォルトの半透明スタイルのまま
            if (!showDialog)
            {
                DrawMainButton(vw, vh);
                return;
            }

            // ダイアログ表示時のみ、白背景タイトル画面でも読めるよう濃い背景を適用
            var prevBg = GUI.backgroundColor;
            var prevContent = GUI.contentColor;
            var prevGuiColor = GUI.color;

            GUI.backgroundColor = new Color(0.08f, 0.08f, 0.12f, 1f);
            GUI.contentColor = Color.white;

            if (!dialogRectInitialized)
            {
                dialogRect.x = (vw - dialogRect.width) / 2f;
                dialogRect.y = (vh - dialogRect.height) / 2f;
                dialogRectInitialized = true;
            }

            GUI.color = new Color(0f, 0f, 0f, 0.92f);
            GUI.DrawTexture(dialogRect, Texture2D.whiteTexture);
            GUI.color = prevGuiColor;

            dialogRect = GUILayout.Window(WindowId, dialogRect, DrawDialogWindow, "マルチプレイ接続 (Photon Cloud)");

            GUI.backgroundColor = prevBg;
            GUI.contentColor = prevContent;
            GUI.color = prevGuiColor;
        }

        private void DrawMainButton(float vw, float vh)
        {
            const float btnW = 210f;
            const float btnH = 40f;
            const float statusW = 210f;
            const float statusH = 28f;
            float btnX = (vw - btnW) / 2f;

            if (OnlineMode.IsActive)
            {
                float statusX = (vw - statusW) / 2f;
                GUI.Box(new Rect(statusX, vh - 96, statusW, statusH), "");
                GUI.Label(new Rect(statusX + 5, vh - 93, statusW - 10, 22), "マルチプレイ: 接続済み");
            }

            if (GUI.Button(new Rect(btnX, vh - 60, btnW, btnH), "マルチプレイ接続"))
            {
                inputAppId = PrivateServerPlugin.ConfigAppId.Value;
                inputChatAppId = PrivateServerPlugin.ConfigChatAppId.Value;
                dialogRectInitialized = false; // 再センタリング
                showDialog = true;
            }
        }

        private void DrawDialogWindow(int id)
        {
            GUILayout.Space(6);

            GUILayout.BeginHorizontal();
            GUILayout.Label("App ID (PUN):", GUILayout.Width(110));
            inputAppId = GUILayout.TextField(inputAppId, GUILayout.ExpandWidth(true));
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUILayout.Label("App ID (Chat):", GUILayout.Width(110));
            inputChatAppId = GUILayout.TextField(inputChatAppId, GUILayout.ExpandWidth(true));
            GUILayout.EndHorizontal();

            GUILayout.Space(4);

            inputAnonymous = GUILayout.Toggle(inputAnonymous, " 匿名で参加（名前がランダム匿名化されます）");

            GUILayout.Space(4);

            if (OnlineMode.IsActive)
            {
                string status = AnonymousMode.IsActive && AnonymousMode.AssignedName != null
                    ? string.Format("状態: 接続済み（匿名: {0}）", AnonymousMode.AssignedName)
                    : "状態: 接続済み";
                GUILayout.Label(status);
            }

            GUILayout.FlexibleSpace();

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("接続する", GUILayout.Height(30)))
            {
                Connect(inputAppId, inputChatAppId);
            }
            if (OnlineMode.IsActive && GUILayout.Button("切断", GUILayout.Height(30), GUILayout.Width(80)))
            {
                Disconnect();
            }
            if (GUILayout.Button("キャンセル", GUILayout.Height(30), GUILayout.Width(120)))
            {
                showDialog = false;
            }
            GUILayout.EndHorizontal();

            GUI.DragWindow(new Rect(0, 0, dialogRect.width, 20));
        }

        private void Connect(string appId, string chatAppId)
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

            // リージョンは jp 固定（設定ファイルの値はそのまま使う）

            var gm = SingletonMonoBehaviour<GameManager>.Instance;
            if (gm != null)
            {
                gm.userID = PrivateServerPlugin.ConfigUniquePlayerId.Value;
                LogHelper.LogInfo($"[ConnectWindow] userID を固有 ID に設定: {gm.userID}");
            }

            if (inputAnonymous)
                AnonymousMode.Activate();
            else
                AnonymousMode.Deactivate();

            OnlineMode.IsActive = true;
            showDialog = false;

            LogHelper.LogInfo(string.Format("[ConnectWindow] マルチプレイモード有効: AppId={0}... 匿名={1}",
                appId.Substring(0, System.Math.Min(8, appId.Length)), inputAnonymous));
        }

        private void Disconnect()
        {
            var gm = SingletonMonoBehaviour<GameManager>.Instance;
            if (gm != null)
                AnonymousMode.OnDisconnected(gm);
            AnonymousMode.Deactivate();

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
