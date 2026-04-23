using System;
using System.Collections.Generic;
using BakuonOfflinePatch;
using HarmonyLib;

namespace BakuonPrivateServerMod
{
    // ルーム参加時: 匿名名を確定し、GameManager.playerName と isAccessoryEnabled を書き換える。
    // 全匿名名が使用中で確保できなかった場合はユーザーに通知して接続を中止する。
    [HarmonyPatch(typeof(PUNController), "OnJoinedRoom")]
    public static class PUNController_OnJoinedRoom_Anonymous_Patch
    {
        static void Postfix()
        {
            if (!AnonymousMode.IsActive) return;
            var gm = SingletonMonoBehaviour<GameManager>.Instance;
            if (gm == null || !PhotonNetwork.inRoom) return;

            bool ok = AnonymousMode.OnJoinedRoom(gm);
            if (ok) return;

            // すべての匿名名が使用中 → 接続を中止
            gm.ShowAlartWindow("匿名モード",
                "すべての匿名名が使用中です。\n別の名前バリエーションを追加するか、\n時間をおいてからお試しください。");

            AnonymousMode.OnDisconnected(gm); // playerName と isAccessoryEnabled を復元
            AnonymousMode.Deactivate();
            OnlineMode.IsActive = false;
            PhotonNetwork.Disconnect();
        }
    }

    // Photon 切断時: playerName と isAccessoryEnabled を復元する
    [HarmonyPatch(typeof(PUNController), "OnDisconnectedFromPhoton")]
    public static class PUNController_OnDisconnectedFromPhoton_Anonymous_Patch
    {
        static void Postfix()
        {
            var gm = SingletonMonoBehaviour<GameManager>.Instance;
            if (gm != null)
                AnonymousMode.OnDisconnected(gm);
        }
    }

    // マイカード画面のアクセサリ非表示
    //   - 表示対象が匿名プレイヤー（相手が匿名なら見せない）
    //   - 自分が匿名（自分が匿名なら相手のアクセサリも見せない）
    //   - 自分自身のマイカードは常に通常表示
    // データは永続変更せず Prefix で退避 → Postfix で復元する
    [HarmonyPatch(typeof(MyCardScreenController), "ShowMyCardFront")]
    public static class MyCardScreenController_ShowMyCardFront_Anonymous_Patch
    {
        private static List<string> backupList = null;
        private static string backupUserId = null;

        static void Prefix(UserInformation userInformation)
        {
            var gm = SingletonMonoBehaviour<GameManager>.Instance;
            if (gm == null || userInformation == null) return;
            if (userInformation.userID == gm.userID) return;

            bool targetIsAnon = AnonymousMode.IsAnonymousPlayer(userInformation.userID);
            bool selfIsAnon = AnonymousMode.IsActive;

            if (targetIsAnon || selfIsAnon)
            {
                backupList = userInformation.avaterEquipAccessoryList;
                backupUserId = userInformation.userID;
                userInformation.avaterEquipAccessoryList = new List<string>();
            }
        }

        static void Postfix(UserInformation userInformation)
        {
            if (backupUserId != null && userInformation != null && backupUserId == userInformation.userID && backupList != null)
            {
                userInformation.avaterEquipAccessoryList = backupList;
                backupList = null;
                backupUserId = null;
            }
        }
    }

    // ===== フィールドでの自分のアクセサリ RPC 送信を止める =====
    //
    // 匿名者が syncMyAccessory / OnPhotonPlayerConnected から呼ぶ
    //   myPhotonView.RPC("generateAccessoryPrefab", ...)
    // だけを阻止する。ローカル表示や他の RPC 呼び出しには一切影響しない。
    //
    // 受信側で匿名者自身から見たアクセサリの非表示は、GameManager.isAccessoryEnabled
    // を false に強制することでゲーム本来のロジックに任せる（generateAccessoryPrefab
    // 内の isAccessoryEnabled チェックで描画がスキップされる）。

    // PhotonView.RPC(string, PhotonTargets, params object[]) をパッチ
    [HarmonyPatch(typeof(PhotonView), "RPC", new Type[] { typeof(string), typeof(PhotonTargets), typeof(object[]) })]
    public static class PhotonView_RPC_Targets_Anonymous_Patch
    {
        static bool Prefix(string methodName)
        {
            if (AnonymousMode.IsActive && methodName == "generateAccessoryPrefab")
                return false; // 匿名時はアクセサリ情報を他プレイヤーへ送信しない
            return true;
        }
    }

    // PhotonView.RPC(string, PhotonPlayer, params object[]) をパッチ
    [HarmonyPatch(typeof(PhotonView), "RPC", new Type[] { typeof(string), typeof(PhotonPlayer), typeof(object[]) })]
    public static class PhotonView_RPC_Player_Anonymous_Patch
    {
        static bool Prefix(string methodName)
        {
            if (AnonymousMode.IsActive && methodName == "generateAccessoryPrefab")
                return false; // 新規参加者への再送も阻止
            return true;
        }
    }

    // ===== 匿名モード中の設定画面ロック =====

    // 匿名モード中はアクセサリ表示 ON ボタンを無効化する
    // （_flag == true が ON 操作、_flag == false は OFF ダイアログを開く操作）
    [HarmonyPatch(typeof(ConfigScreenManager), "PressedAccessorySettingButton")]
    public static class ConfigScreenManager_PressedAccessorySettingButton_Anonymous_Patch
    {
        static bool Prefix(bool _flag)
        {
            if (!AnonymousMode.IsActive) return true;
            var gm = SingletonMonoBehaviour<GameManager>.Instance;
            if (gm != null)
                gm.ShowAlartWindow("匿名モード", "匿名参加中はアクセサリ表示設定を変更できません。\n切断すると元の設定に戻ります。");
            return false;
        }
    }

    // 匿名モード中は OFF 側の確定処理もブロック（統一的に変更不可とする）
    [HarmonyPatch(typeof(ConfigScreenManager), "ApplyAccessoryOff")]
    public static class ConfigScreenManager_ApplyAccessoryOff_Anonymous_Patch
    {
        static bool Prefix()
        {
            if (AnonymousMode.IsActive) return false;
            return true;
        }
    }

    // ApplyConfig 実行時に ES2 へ現在値(false) が保存されないよう、
    // 一時的にユーザー本来の値へ戻してセーブさせ、終了後に再度 false に戻す。
    [HarmonyPatch(typeof(ConfigScreenManager), "ApplyConfig")]
    public static class ConfigScreenManager_ApplyConfig_Anonymous_Patch
    {
        static void Prefix()
        {
            if (!AnonymousMode.IsActive) return;
            if (!AnonymousMode.OriginalAccessoryEnabled.HasValue) return;
            var gm = SingletonMonoBehaviour<GameManager>.Instance;
            if (gm != null)
                gm.isAccessoryEnabled = AnonymousMode.OriginalAccessoryEnabled.Value;
        }

        static void Postfix()
        {
            if (!AnonymousMode.IsActive) return;
            var gm = SingletonMonoBehaviour<GameManager>.Instance;
            if (gm != null)
                gm.isAccessoryEnabled = false;
        }
    }
}
