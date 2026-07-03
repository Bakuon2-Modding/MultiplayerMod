using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;
using BakuonOfflinePatch;

namespace PrivateServerMod
{
    /// <summary>
    /// タイトル画面に「マルチプレイ接続」UIを表示する。
    /// DontDestroyOnLoad のGameObjectにアタッチされ、タイトルシーン中のみ表示。
    ///
    /// レイアウト:
    ///   - リストモード: 保存済みプロファイル一覧 + 各行 [接続][編集][×]、+追加ボタン、状態行、[切断][閉じる]
    ///   - 編集モード:   Name / AppId / ChatAppId / Region のテキストフィールド + [保存][キャンセル]
    /// </summary>
    public class ConnectWindow : MonoBehaviour
    {
        internal static ConnectWindow Instance { get; private set; }

        private bool showDialog = false;
        private bool onTitleScene = false;

        // 編集モード関連
        private enum Mode { List, Edit }
        private Mode mode = Mode.List;
        private string editingId = null; // null = 新規追加
        private string editName = "";
        private string editAppId = "";
        private string editChatAppId = "";

        // スクロール位置
        private Vector2 listScroll = Vector2.zero;

        // GUILayout.Window 用
        private const int WindowId = 98764;
        private Rect dialogRect = new Rect(0, 0, 720, 440);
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

            if (!showDialog)
            {
                DrawMainButton(vw, vh);
                return;
            }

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

            string title = mode == Mode.List
                ? "マルチプレイ接続 (Photon Cloud)"
                : (editingId == null ? "サーバー追加" : "サーバー編集");
            dialogRect = GUILayout.Window(WindowId, dialogRect, DrawDialogWindow, title);

            GUI.backgroundColor = prevBg;
            GUI.contentColor = prevContent;
            GUI.color = prevGuiColor;
        }

        private void DrawMainButton(float vw, float vh)
        {
            const float btnW = 210f;
            const float btnH = 40f;
            const float statusW = 260f;
            const float statusH = 28f;
            float btnX = (vw - btnW) / 2f;

            if (OnlineMode.IsActive)
            {
                var sel = ServerProfileStore.Selected;
                string label = sel != null
                    ? "マルチプレイ: 接続中 (" + sel.Name + ")"
                    : "マルチプレイ: 接続中";
                float statusX = (vw - statusW) / 2f;
                GUI.Box(new Rect(statusX, vh - 96, statusW, statusH), "");
                GUI.Label(new Rect(statusX + 5, vh - 93, statusW - 10, 22), label);
            }

            if (GUI.Button(new Rect(btnX, vh - 60, btnW, btnH), "マルチプレイ接続"))
            {
                mode = Mode.List;
                dialogRectInitialized = false;
                showDialog = true;
            }
        }

        private void DrawDialogWindow(int id)
        {
            if (mode == Mode.List) DrawListMode();
            else DrawEditMode();

            GUI.DragWindow(new Rect(0, 0, dialogRect.width, 20));
        }

        // ---------- リストモード ----------
        private void DrawListMode()
        {
            GUILayout.Space(6);
            GUILayout.Label("保存済みサーバープロファイル:");
            GUILayout.Space(2);

            var profiles = ServerProfileStore.Profiles;
            string selectedId = ServerProfileStore.SelectedId;

            listScroll = GUILayout.BeginScrollView(listScroll, GUILayout.Height(240));
            {
                for (int i = 0; i < profiles.Count; i++)
                {
                    var p = profiles[i];
                    bool isSelected = p.Id == selectedId;
                    bool isOnline = isSelected && OnlineMode.IsActive;

                    GUILayout.BeginHorizontal(GUI.skin.box);

                    string marker = isOnline ? "● " : (isSelected ? "★ " : "  ");
                    GUILayout.Label(marker, GUILayout.Width(22));
                    GUILayout.Label(p.Name, GUILayout.ExpandWidth(true));

                    // 不備警告 (正常時は何も表示しない)
                    string warning = null;
                    if (string.IsNullOrEmpty(p.AppId)) warning = "⚠ AppId未設定";
                    else if (string.IsNullOrEmpty(p.ChatAppId)) warning = "⚠ チャット未設定";
                    if (warning != null)
                    {
                        var prevC = GUI.contentColor;
                        GUI.contentColor = new Color(1f, 0.7f, 0.3f);
                        GUILayout.Label(warning, GUILayout.Width(130));
                        GUI.contentColor = prevC;
                    }

                    // 操作ボタン群 (削除は編集ダイアログ内に配置)
                    GUI.enabled = !isOnline;
                    if (GUILayout.Button("接続", GUILayout.Width(54)))
                    {
                        ConnectProfile(p.Id);
                    }
                    GUI.enabled = true;
                    if (GUILayout.Button("編集", GUILayout.Width(54)))
                    {
                        BeginEdit(p);
                    }

                    GUILayout.EndHorizontal();
                }
            }
            GUILayout.EndScrollView();

            GUILayout.Space(4);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("+ 新規追加", GUILayout.Width(160), GUILayout.Height(26)))
            {
                BeginEditNew();
            }
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();

            GUILayout.Space(4);
            if (OnlineMode.IsActive)
            {
                var sel = ServerProfileStore.Selected;
                GUILayout.Label("状態: 接続中" + (sel != null ? " (" + sel.Name + ")" : ""));
            }
            else
            {
                GUILayout.Label("状態: 未接続");
            }

            GUILayout.FlexibleSpace();

            GUILayout.BeginHorizontal();
            if (OnlineMode.IsActive)
            {
                if (GUILayout.Button("切断", GUILayout.Height(30), GUILayout.Width(120)))
                {
                    Disconnect();
                }
            }
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("閉じる", GUILayout.Height(30), GUILayout.Width(120)))
            {
                showDialog = false;
            }
            GUILayout.EndHorizontal();
        }

        // ---------- 編集モード ----------
        private void BeginEditNew()
        {
            mode = Mode.Edit;
            editingId = null;
            editName = "";
            editAppId = "";
            editChatAppId = "";
        }

        private void BeginEdit(ServerProfile p)
        {
            mode = Mode.Edit;
            editingId = p.Id;
            editName = p.Name;
            editAppId = p.AppId;
            editChatAppId = p.ChatAppId;
        }

        private void DrawEditMode()
        {
            GUILayout.Space(6);

            GUILayout.BeginHorizontal();
            GUILayout.Label("名前:", GUILayout.Width(110));
            editName = GUILayout.TextField(editName, GUILayout.ExpandWidth(true));
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUILayout.Label("App ID (PUN):", GUILayout.Width(110));
            editAppId = GUILayout.TextField(editAppId, GUILayout.ExpandWidth(true));
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUILayout.Label("App ID (Chat):", GUILayout.Width(110));
            editChatAppId = GUILayout.TextField(editChatAppId, GUILayout.ExpandWidth(true));
            GUILayout.EndHorizontal();

            GUILayout.FlexibleSpace();

            GUILayout.BeginHorizontal();
            // 削除ボタンは既存編集時のみ。主要操作と離して左端に配置 (誤クリック防止)。
            if (editingId != null)
            {
                var prevBg = GUI.backgroundColor;
                GUI.backgroundColor = new Color(0.5f, 0.15f, 0.15f, 1f);
                if (GUILayout.Button("このサーバーを削除", GUILayout.Height(30), GUILayout.Width(160)))
                {
                    ServerProfileStore.Remove(editingId);
                    mode = Mode.List;
                    GUI.backgroundColor = prevBg;
                    GUILayout.EndHorizontal();
                    return;
                }
                GUI.backgroundColor = prevBg;
            }
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("保存", GUILayout.Height(30), GUILayout.Width(120)))
            {
                SaveEdit();
            }
            if (GUILayout.Button("キャンセル", GUILayout.Height(30), GUILayout.Width(120)))
            {
                mode = Mode.List;
            }
            GUILayout.EndHorizontal();
        }

        private void SaveEdit()
        {
            string name = (editName ?? "").Trim();
            string appId = (editAppId ?? "").Trim();
            string chatAppId = (editChatAppId ?? "").Trim();

            if (string.IsNullOrEmpty(appId))
            {
                LogHelper.LogWarning("[ConnectWindow] App ID が空です");
                return;
            }
            if (string.IsNullOrEmpty(name)) name = "サーバー";

            if (editingId == null)
            {
                var p = ServerProfileStore.Add(name, appId, chatAppId);
                LogHelper.LogInfo("[ConnectWindow] サーバー追加: " + p.Name);
            }
            else
            {
                ServerProfileStore.Update(editingId, name, appId, chatAppId);
                LogHelper.LogInfo("[ConnectWindow] サーバー更新: " + name);
            }
            mode = Mode.List;
        }

        // ---------- 接続/切断 ----------
        private void ConnectProfile(string profileId)
        {
            ServerProfileStore.SetSelected(profileId);
            var profile = ServerProfileStore.Selected;
            if (profile == null || string.IsNullOrEmpty(profile.AppId))
            {
                LogHelper.LogWarning("[ConnectWindow] 接続対象プロファイルが不正です");
                return;
            }

            var gm = SingletonMonoBehaviour<GameManager>.Instance;
            if (gm != null)
            {
                gm.userID = PrivateServerPlugin.ConfigUniquePlayerId.Value;
                LogHelper.LogInfo("[ConnectWindow] userID を固有 ID に設定: " + gm.userID);
            }

            // 匿名モードは UI 非公開のため常に無効化（AnonymousMode 側のコードは残置）
            AnonymousMode.Deactivate();

            OnlineMode.IsActive = true;
            showDialog = false;

            string trimmed = profile.AppId.Substring(0, System.Math.Min(8, profile.AppId.Length));
            LogHelper.LogInfo("[ConnectWindow] マルチプレイモード有効: " + profile.Name + " (AppId=" + trimmed + "...)");
        }

        private void Disconnect()
        {
            var gm = SingletonMonoBehaviour<GameManager>.Instance;
            if (gm != null)
                AnonymousMode.OnDisconnected(gm);
            AnonymousMode.Deactivate();

            OnlineMode.IsActive = false;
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
