using System;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace PrivateServerMod
{
    // 途中参加UIのゲーム内uGUI版。
    //
    // 方針: 新規アセットは持ち込まず、本体の部品を実行時に複製して組み立てる。
    //   - ダイアログ: GameManager.yesNoDialog (常駐uGUI、DontDestroyOnLoad配下) を丸ごと複製し、
    //     子参照は「元オブジェクトからの sibling index 経路」で解決する (名前に依存しない)。
    //   - 入力欄: ChatInputManager.chatInputField (TMP_InputField) を複製して伏字化。
    //     フォーカス中の移動入力抑止は GameManager.Update が EventSystem 経由で
    //     全 TMP_InputField に対して行うため、複製欄にも自動で効く。
    //   (待機状況の表示はシステムメッセージのみ。オーバーレイは廃止・2026-08-19)
    //
    // 複製に失敗した場合は false を返し、呼び出し側 (LateJoinManager) が
    // 従来の IMGUI 表示へフォールバックする。
    internal class LateJoinUi
    {
        // ---- 開始ダイアログ ----
        private GameObject startRoot;
        private Transform startWindow;
        private TextMeshProUGUI startCaption;
        private TextMeshProUGUI startMain;
        private TextMeshProUGUI startToggleLabel;
        private GameObject startPassGo;
        private TMP_InputField startPassField;
        private bool startAllow = true;
        private Action<bool, string> startOnStart;
        private Action startOnCancel;
        private bool startBuildFailed;

        internal bool StartDialogActive { get { return startRoot != null && startRoot.activeSelf; } }

        // ---- パスワードダイアログ ----
        private GameObject passRoot;
        private Transform passWindow;
        private TextMeshProUGUI passCaption;
        private TextMeshProUGUI passMain;
        private TMP_InputField passField;
        private string passMainBaseText = "";
        private Func<string, bool> passTry;
        private Action passOnCancel;
        private bool passBuildFailed;

        internal bool PasswordDialogActive { get { return passRoot != null && passRoot.activeSelf; } }

        internal void HideAll()
        {
            if (startRoot != null) startRoot.SetActive(false);
            if (passRoot != null) passRoot.SetActive(false);
        }

        // ================= 共通ヘルパー =================

        private static GameManager Gm()
        {
            return SingletonMonoBehaviour<GameManager>.Instance;
        }

        private static TextMeshProUGUI FontSource()
        {
            GameManager gm = Gm();
            return gm != null ? gm.yesNoDialogMainText : null;
        }

        // 元 (originalRoot 配下の originalTarget) と同じ位置にある複製側の Transform を
        // sibling index の経路で解決する。名前重複に強い。
        private static Transform ResolveByPath(Transform cloneRoot, Transform originalRoot, Transform originalTarget)
        {
            if (originalTarget == null || originalRoot == null || cloneRoot == null) return null;
            if (originalTarget == originalRoot) return cloneRoot;
            var indices = new List<int>();
            Transform t = originalTarget;
            while (t != null && t != originalRoot)
            {
                indices.Add(t.GetSiblingIndex());
                t = t.parent;
            }
            if (t == null) return null; // originalRoot の子孫でない
            Transform cur = cloneRoot;
            for (int i = indices.Count - 1; i >= 0; i--)
            {
                if (indices[i] >= cur.childCount) return null;
                cur = cur.GetChild(indices[i]);
            }
            return cur;
        }

        private static void PlayClickSe()
        {
            try
            {
                var am = SingletonMonoBehaviour<AudioManager>.Instance;
                if (am != null) am.PlaySE("SFX_Button_Yes");
            }
            catch { }
        }

        // ボタンのリスナー (persistent 含む) を張り替え、ラベルを差し替える。
        private static void RewireButton(Button button, string label, Action onClick)
        {
            button.onClick = new Button.ButtonClickedEvent();
            button.onClick.AddListener(delegate
            {
                PlayClickSe();
                try { if (onClick != null) onClick(); }
                catch (Exception ex) { LogHelper.LogError("[LateJoinUi] button handler failed: " + ex); }
            });
            button.interactable = true;
            SetButtonLabel(button, label);
        }

        private static void SetButtonLabel(Button button, string label)
        {
            TextMeshProUGUI tmp = button.GetComponentInChildren<TextMeshProUGUI>(true);
            if (tmp != null)
            {
                tmp.text = label;
                return;
            }
            // ラベルがスプライト画像等の場合: 既存の子を隠して TMP ラベルを重ねる
            foreach (Transform child in button.transform)
            {
                child.gameObject.SetActive(false);
            }
            TextMeshProUGUI made = MakeLabel(button.transform, "LateJoinLabel", 0f, 0f, 22f);
            var rt = (RectTransform)made.transform;
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.pivot = new Vector2(0.5f, 0.5f);
            rt.anchoredPosition = Vector2.zero;
            rt.sizeDelta = Vector2.zero;
            made.alignment = TextAlignmentOptions.Center;
            made.text = label;
        }

        private static TextMeshProUGUI MakeLabel(Transform parent, string name, float y, float height, float fontSize)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, false);
            var rt = (RectTransform)go.transform;
            rt.anchorMin = new Vector2(0f, 1f);
            rt.anchorMax = new Vector2(1f, 1f);
            rt.pivot = new Vector2(0.5f, 1f);
            rt.anchoredPosition = new Vector2(0f, y);
            rt.sizeDelta = new Vector2(-24f, height);
            var tmp = go.AddComponent<TextMeshProUGUI>();
            TextMeshProUGUI src = FontSource();
            if (src != null)
            {
                tmp.font = src.font;
                tmp.fontSharedMaterial = src.fontSharedMaterial;
            }
            tmp.fontSize = fontSize;
            tmp.alignment = TextAlignmentOptions.Center;
            tmp.raycastTarget = false;
            tmp.enableWordWrapping = false;
            return tmp;
        }

        // チャット入力欄 (TMP_InputField) を複製してパスワード欄に仕立てる。
        private static TMP_InputField CloneInputField(Transform parent)
        {
            var chat = SingletonMonoBehaviour<ChatInputManager>.Instance;
            if (chat == null || chat.chatInputField == null) return null;
            GameObject go = UnityEngine.Object.Instantiate(chat.chatInputField.gameObject, parent, false);
            go.name = "LateJoinPasswordField";
            // チャット固有の拡張スクリプトは除去 (空実装だが念のため)
            var exp = go.GetComponent<TMPInputFieldExpansion>();
            if (exp != null) UnityEngine.Object.Destroy(exp);
            TMP_InputField field = go.GetComponent<TMP_InputField>();
            if (field == null)
            {
                UnityEngine.Object.Destroy(go);
                return null;
            }
            field.onValueChanged = new TMP_InputField.OnChangeEvent();
            field.onEndEdit = new TMP_InputField.SubmitEvent();
            field.lineType = TMP_InputField.LineType.SingleLine;
            field.contentType = TMP_InputField.ContentType.Password;
            field.characterLimit = 32;
            field.text = "";
            field.interactable = true;
            var img = go.GetComponent<Image>();
            if (img != null) img.color = Color.white;
            var placeholder = field.placeholder as TMP_Text;
            if (placeholder != null) placeholder.text = "パスワード";
            go.SetActive(true);
            return field;
        }

        // ================= yesNoDialog 複製ダイアログ =================

        private class DialogParts
        {
            public GameObject root;
            public Transform window;
            public TextMeshProUGUI caption;
            public TextMeshProUGUI main;
            public Button ok;
            public Button cancel;
            public Button cancelSub; // 存在しない場合あり
        }

        // yesNoDialog を複製し、各部品参照を経路解決で取り出す。
        private static DialogParts CloneYesNoDialog(string name)
        {
            GameManager gm = Gm();
            if (gm == null || gm.yesNoDialog == null || gm.yesNoDialogWindow == null
                || gm.yesNoDialogCaptionText == null || gm.yesNoDialogMainText == null
                || gm.yesNoDialogOKButton == null || gm.yesNoDialogCancelButton == null)
            {
                return null;
            }
            Transform origRoot = gm.yesNoDialog.transform;
            GameObject clone = UnityEngine.Object.Instantiate(gm.yesNoDialog, origRoot.parent, false);
            clone.name = name;

            var parts = new DialogParts();
            parts.root = clone;
            parts.window = ResolveByPath(clone.transform, origRoot, gm.yesNoDialogWindow.transform);
            Transform capT = ResolveByPath(clone.transform, origRoot, gm.yesNoDialogCaptionText.transform);
            Transform mainT = ResolveByPath(clone.transform, origRoot, gm.yesNoDialogMainText.transform);
            Transform okT = ResolveByPath(clone.transform, origRoot, gm.yesNoDialogOKButton.transform);
            Transform cancelT = ResolveByPath(clone.transform, origRoot, gm.yesNoDialogCancelButton.transform);
            parts.caption = capT != null ? capT.GetComponent<TextMeshProUGUI>() : null;
            parts.main = mainT != null ? mainT.GetComponent<TextMeshProUGUI>() : null;
            parts.ok = okT != null ? okT.GetComponent<Button>() : null;
            parts.cancel = cancelT != null ? cancelT.GetComponent<Button>() : null;
            if (gm.yesNoDialogCancelButtonSub != null)
            {
                Transform subT = ResolveByPath(clone.transform, origRoot, gm.yesNoDialogCancelButtonSub.transform);
                parts.cancelSub = subT != null ? subT.GetComponent<Button>() : null;
            }
            if (parts.window == null || parts.caption == null || parts.main == null
                || parts.ok == null || parts.cancel == null)
            {
                UnityEngine.Object.Destroy(clone);
                return null;
            }
            return parts;
        }

        // OKボタンを基準に、ボタン行の少し上へ複製部品を配置するための座標を得る。
        private static void RowAbove(Button okButton, Button cancelButton, int row,
            out Transform parent, out Vector2 anchorMin, out Vector2 anchorMax, out Vector2 pivot, out Vector2 pos, out float height)
        {
            var okRt = (RectTransform)okButton.transform;
            var cancelRt = (RectTransform)cancelButton.transform;
            parent = okButton.transform.parent;
            anchorMin = okRt.anchorMin;
            anchorMax = okRt.anchorMax;
            pivot = okRt.pivot;
            height = Mathf.Abs(okRt.sizeDelta.y) > 1f ? Mathf.Abs(okRt.sizeDelta.y) : 56f;
            float centerX = okRt.anchoredPosition.x;
            if (cancelButton.transform.parent == okButton.transform.parent
                && cancelRt.anchorMin == okRt.anchorMin && cancelRt.anchorMax == okRt.anchorMax)
            {
                centerX = (okRt.anchoredPosition.x + cancelRt.anchoredPosition.x) / 2f;
            }
            pos = new Vector2(centerX, okRt.anchoredPosition.y + (height + 10f) * row);
        }

        // ---- 開始ダイアログ ----

        internal bool ShowStartDialog(Action<bool, string> onStart, Action onCancel)
        {
            if (!EnsureStartDialog()) return false;
            startOnStart = onStart;
            startOnCancel = onCancel;
            startAllow = true;
            if (startPassField != null) startPassField.text = "";
            RefreshStartToggle();
            startWindow.localScale = Vector3.one;
            startRoot.transform.SetAsLastSibling();
            startRoot.SetActive(true);
            return true;
        }

        private bool EnsureStartDialog()
        {
            if (startRoot != null) return true;
            if (startBuildFailed) return false;
            try
            {
                DialogParts parts = CloneYesNoDialog("LateJoin_StartDialog");
                if (parts == null) return false;
                TMP_InputField pass = null;
                GameObject passGo = null;
                Button toggle = null;
                try
                {
                    // 行1 (ボタン行のすぐ上): パスワード入力欄 / 行2: 許可トグルボタン
                    Transform rowParent; Vector2 aMin, aMax, pivot, pos1; float h;
                    RowAbove(parts.ok, parts.cancel, 1, out rowParent, out aMin, out aMax, out pivot, out pos1, out h);

                    pass = CloneInputField(rowParent);
                    if (pass != null)
                    {
                        passGo = pass.gameObject;
                        var prt = (RectTransform)passGo.transform;
                        prt.anchorMin = aMin;
                        prt.anchorMax = aMax;
                        prt.pivot = pivot;
                        prt.anchoredPosition = pos1;
                        prt.sizeDelta = new Vector2(380f, Mathf.Min(h, 52f));
                        var placeholder = pass.placeholder as TMP_Text;
                        if (placeholder != null) placeholder.text = "パスワード(任意)";
                    }

                    // トグル行は「途中参加:」(テキスト) + ボタン原寸の「許可する ▼」の2部品。
                    // OKボタンの見た目(子スプライト)は root の sizeDelta 変更に追従しないため、
                    // ボタンは複製原寸のまま使い、ラベルが収まる短い文言にする。
                    Transform rowParent2; Vector2 aMin2, aMax2, pivot2, pos2; float h2;
                    RowAbove(parts.ok, parts.cancel, 2, out rowParent2, out aMin2, out aMax2, out pivot2, out pos2, out h2);

                    TextMeshProUGUI toggleCaption = MakeLabel(rowParent2, "LateJoinToggleCaption", 0f, 0f, 30f);
                    var caprt = (RectTransform)toggleCaption.transform;
                    caprt.anchorMin = aMin2;
                    caprt.anchorMax = aMax2;
                    caprt.pivot = pivot2;
                    caprt.anchoredPosition = pos2 + new Vector2(-170f, -20f);
                    caprt.sizeDelta = new Vector2(240f, h2);
                    toggleCaption.alignment = TextAlignmentOptions.Right;
                    // 本文と同じ色・サイズに揃える (既定の白文字はクリーム色の背景に埋もれる)
                    toggleCaption.color = parts.main.color;
                    toggleCaption.fontSize = parts.main.fontSize;
                    toggleCaption.fontSharedMaterial = parts.main.fontSharedMaterial;
                    toggleCaption.text = "途中参加:";

                    GameObject toggleGo = UnityEngine.Object.Instantiate(parts.ok.gameObject, rowParent2, false);
                    toggleGo.name = "LateJoinToggle";
                    var trt = (RectTransform)toggleGo.transform;
                    trt.anchorMin = aMin2;
                    trt.anchorMax = aMax2;
                    trt.pivot = pivot2;
                    trt.anchoredPosition = pos2 + new Vector2(110f, -20f);
                    toggle = toggleGo.GetComponent<Button>();
                    toggleGo.SetActive(true);
                }
                catch (Exception exInner)
                {
                    LogHelper.LogWarning("[LateJoinUi] 追加部品の配置に失敗: " + exInner.Message);
                }
                if (toggle == null)
                {
                    // トグルが作れないと許可選択ができないため IMGUI へ
                    UnityEngine.Object.Destroy(parts.root);
                    startBuildFailed = true;
                    return false;
                }

                startRoot = parts.root;
                startWindow = parts.window;
                startCaption = parts.caption;
                startMain = parts.main;
                startPassField = pass;
                startPassGo = passGo;

                startCaption.text = "ステアゲイル遺跡 マルチプレイ開始";
                // 本文を上寄せにして、中段 (トグル行/パスワード行) と重ならないようにする。
                // 見出し直下に詰まりすぎないよう上マージンを足す。
                startMain.alignment = TextAlignmentOptions.TopLeft;
                startMain.margin = new Vector4(0f, 16f, 0f, 0f);
                // 3行になるとトグル行と重なるため、2行に収まる文言にする
                startMain.text = "途中参加を許可すると、開始後も一覧に残り、\nプレイ中いつでも他の人が合流できます。";

                RewireButton(toggle, "", delegate
                {
                    startAllow = !startAllow;
                    RefreshStartToggle();
                });
                // RewireButton がラベル TMP を生成する場合があるため、張り替え後に取得する
                startToggleLabel = toggle.GetComponentInChildren<TextMeshProUGUI>(true);
                RewireButton(parts.ok, "ゲーム開始", delegate
                {
                    bool allow = startAllow;
                    string password = (allow && startPassField != null) ? startPassField.text.Trim() : "";
                    startRoot.SetActive(false);
                    Action<bool, string> cb = startOnStart;
                    if (cb != null) cb(allow, password);
                });
                Action cancelAction = delegate
                {
                    startRoot.SetActive(false);
                    Action cb = startOnCancel;
                    if (cb != null) cb();
                };
                RewireButton(parts.cancel, "キャンセル", cancelAction);
                if (parts.cancelSub != null)
                {
                    // ×ボタン等はラベルを変えずキャンセル動作だけ張り替える
                    parts.cancelSub.onClick = new Button.ButtonClickedEvent();
                    parts.cancelSub.onClick.AddListener(delegate { PlayClickSe(); cancelAction(); });
                }

                startRoot.SetActive(false);
                LogHelper.LogInfo("[LateJoinUi] 開始ダイアログ(uGUI)を構築しました");
                return true;
            }
            catch (Exception ex)
            {
                startBuildFailed = true;
                if (startRoot != null) { UnityEngine.Object.Destroy(startRoot); startRoot = null; }
                LogHelper.LogWarning("[LateJoinUi] 開始ダイアログ構築失敗 (IMGUIへフォールバック): " + ex.Message);
                return false;
            }
        }

        private void RefreshStartToggle()
        {
            if (startToggleLabel != null)
            {
                startToggleLabel.text = startAllow ? "許可する ▼" : "許可しない ▼";
            }
            if (startPassGo != null) startPassGo.SetActive(startAllow);
        }

        // ---- パスワードダイアログ ----

        internal bool ShowPasswordDialog(string roomLabel, Func<string, bool> tryPassword, Action onCancel)
        {
            if (!EnsurePasswordDialog()) return false;
            passTry = tryPassword;
            passOnCancel = onCancel;
            passField.text = "";
            passMainBaseText = "このルームはパスワードが設定されています。\n" + roomLabel;
            passMain.text = passMainBaseText;
            passWindow.localScale = Vector3.one;
            passRoot.transform.SetAsLastSibling();
            passRoot.SetActive(true);
            return true;
        }

        private bool EnsurePasswordDialog()
        {
            if (passRoot != null) return true;
            if (passBuildFailed) return false;
            try
            {
                DialogParts parts = CloneYesNoDialog("LateJoin_PasswordDialog");
                if (parts == null) return false;

                Transform rowParent; Vector2 aMin, aMax, pivot, pos; float h;
                RowAbove(parts.ok, parts.cancel, 1, out rowParent, out aMin, out aMax, out pivot, out pos, out h);
                TMP_InputField field = CloneInputField(rowParent);
                if (field == null)
                {
                    UnityEngine.Object.Destroy(parts.root);
                    passBuildFailed = true;
                    return false;
                }
                var frt = (RectTransform)field.gameObject.transform;
                frt.anchorMin = aMin;
                frt.anchorMax = aMax;
                frt.pivot = pivot;
                frt.anchoredPosition = pos;
                frt.sizeDelta = new Vector2(380f, Mathf.Min(h, 52f));

                passRoot = parts.root;
                passWindow = parts.window;
                passCaption = parts.caption;
                passMain = parts.main;
                passField = field;

                passCaption.text = "パスワード付きルーム";
                passMain.alignment = TextAlignmentOptions.TopLeft;
                passMain.margin = new Vector4(0f, 16f, 0f, 0f);

                RewireButton(parts.ok, "参加待機する", delegate
                {
                    Func<string, bool> tryCb = passTry;
                    bool ok = tryCb != null && tryCb(passField.text.Trim());
                    if (ok)
                    {
                        passRoot.SetActive(false);
                    }
                    else
                    {
                        passMain.text = passMainBaseText + "\n<color=#FF8888>パスワードが違います</color>";
                    }
                });
                Action cancelAction = delegate
                {
                    passRoot.SetActive(false);
                    Action cb = passOnCancel;
                    if (cb != null) cb();
                };
                RewireButton(parts.cancel, "キャンセル", cancelAction);
                if (parts.cancelSub != null)
                {
                    parts.cancelSub.onClick = new Button.ButtonClickedEvent();
                    parts.cancelSub.onClick.AddListener(delegate { PlayClickSe(); cancelAction(); });
                }

                passRoot.SetActive(false);
                LogHelper.LogInfo("[LateJoinUi] パスワードダイアログ(uGUI)を構築しました");
                return true;
            }
            catch (Exception ex)
            {
                passBuildFailed = true;
                if (passRoot != null) { UnityEngine.Object.Destroy(passRoot); passRoot = null; }
                LogHelper.LogWarning("[LateJoinUi] パスワードダイアログ構築失敗 (IMGUIへフォールバック): " + ex.Message);
                return false;
            }
        }
    }
}
