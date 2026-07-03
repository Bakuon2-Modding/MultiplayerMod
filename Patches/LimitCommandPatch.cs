using System;
using HarmonyLib;
using UnityEngine;
using BakuonOfflinePatch;

namespace PrivateServerMod
{
    // ──────────────────────────────────────────────────────────────────────
    // チャットコマンド /limit <n> でマッチング最大人数（遺跡/ボス/協力）を変更する。
    //   /limit      … 現在値を表示
    //   /limit 6    … 最大6人に（0=ゲーム標準4人）
    //
    // 【オンライン（プライベートサーバー接続中）専用】。
    // ・現在の部屋にいてマスタークライアント（＝部屋を立てた人）の場合:
    //     PhotonNetwork.room.MaxPlayers を直接書き換え、今いる待合所/部屋の枠を即拡張する。
    //     （Photon の仕様上、部屋プロパティを変更できるのはマスターのみ）
    // ・部屋にいない（タイトル/マイホーム等）場合:
    //     GameManager.matchingLimit を更新し、次に作る部屋へ反映する。
    // ・他人の部屋に参加中（非マスター）の場合:
    //     変更できない旨を通知（部屋を立てた人だけが変えられる）。
    //
    // オフライン時の /limit は CheatMod の GM パッチが担当するため、ここは
    // OnlineMode.IsActive のときだけ処理する（二重処理を回避）。GM 権限は不要。
    // OfflinePatch のスラッシュコマンド握りつぶしより先に走るよう Priority.High。
    // ──────────────────────────────────────────────────────────────────────
    [HarmonyPatch(typeof(ChatInputManager), "InputText")]
    public static class ChatInputManager_InputText_LimitCommand_Patch
    {
        [HarmonyPriority(Priority.High)]
        static bool Prefix(ChatInputManager __instance, string _inputString)
        {
            try
            {
                if (string.IsNullOrEmpty(_inputString)) return true;
                if (_inputString != "/limit" && !_inputString.StartsWith("/limit ")) return true;
                if (__instance.address != ChatInputManager.enumAddress.Normal) return true;
                if (!OnlineMode.IsActive) return true; // オフラインは CheatMod に委譲

                var gm = SingletonMonoBehaviour<GameManager>.Instance;
                if (gm == null) return true;

                string arg = _inputString.Length > 6 ? _inputString.Substring(6).Trim() : "";

                // 引数なし: 現在値を表示
                if (string.IsNullOrEmpty(arg))
                {
                    int shown = (PhotonNetwork.inRoom && PhotonNetwork.room != null)
                        ? PhotonNetwork.room.MaxPlayers
                        : gm.matchingLimit;
                    gm.ShowSystemMessage("最大人数: " + (shown > 0 ? shown + "人" : "標準(4人)") + "。 /limit 6 等で変更");
                    return false;
                }

                if (!int.TryParse(arg, out int n))
                {
                    gm.ShowSystemMessage("使い方: /limit <0-24>  例) /limit 6  (0=標準4人)");
                    return false;
                }
                n = Mathf.Clamp(n, 0, 24);

                bool inRoom = PhotonNetwork.inRoom && PhotonNetwork.room != null;

                // 他人の部屋に参加中（非マスター）は変更不可
                if (inRoom && !PhotonNetwork.isMasterClient)
                {
                    gm.ShowSystemMessage("最大人数を変更できるのは部屋を立てた人だけです");
                    return false;
                }

                // 次に作る部屋にも反映（セッション中のみ。ゲーム再起動では保持しない）
                gm.matchingLimit = n;

                if (inRoom && PhotonNetwork.isMasterClient)
                {
                    // 現在の部屋の枠を即変更（0=標準4人扱い。Photonでは0=無制限のため明示的に4へ）
                    int liveMax = n <= 0 ? 4 : n;
                    PhotonNetwork.room.MaxPlayers = liveMax;
                    gm.ShowAlartWindow("マッチング設定", "現在の部屋の最大人数を" + liveMax + "人に変更しました");
                    LogHelper.LogInfo("[LimitCommand] room.MaxPlayers = " + liveMax);
                }
                else
                {
                    gm.ShowAlartWindow("マッチング設定", n <= 0
                        ? "募集最大人数を標準(4人)に戻しました（次に作る部屋から有効）"
                        : "募集最大人数を" + n + "人にしました（次に作る部屋から有効）");
                    LogHelper.LogInfo("[LimitCommand] matchingLimit = " + n);
                }
                return false;
            }
            catch (Exception ex)
            {
                LogHelper.LogError("[LimitCommand] " + ex);
                return true;
            }
        }
    }
}
