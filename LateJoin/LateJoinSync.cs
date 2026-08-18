using System;
using BakuonOfflinePatch;
using MBakuon;

namespace PrivateServerMod
{
    // 途中参加者が入室直後に master から SuteageIsekiController の現在ステートを
    // 取得するための RaiseEvent 同期。
    //
    // 背景: ステアゲの状態遷移 (Idle→GameStart→Maingame→GameClear…) は master が
    // RPCTransitionToState を PhotonTargets.All (非バッファ) で送るため、途中参加者は
    // 入室前に送られた遷移を受け取れず Idle のまま取り残される。Idle のままだと
    // GameStart.OnStateEnter の入口ゲート下降 (コライダー無効化含む) が走らず
    // スタート地点に閉じ込められる。BossBattleController は OnPhotonPlayerConnected で
    // 同種の同期を実装済みだが、ステアゲだけ未実装のため MOD 側で補う。
    internal static class LateJoinSync
    {
        // 空き番号は 189〜183 (CLAUDE.md 参照)。189/188 を使用。
        private const byte EV_STATE_REQ = 189; // 途中参加者 → master : 現在ステート要求 (内容 null)
        private const byte EV_STATE_RES = 188; // master → 要求元      : currentStateIndex (int)

        private static bool registered;

        internal static void Register()
        {
            if (registered) return;
            PhotonNetwork.OnEventCall += OnEvent;
            registered = true;
            LogHelper.LogInfo("[LateJoinSync] OnEventCall registered");
        }

        internal static void RequestState()
        {
            if (!OnlineMode.IsActive) return;
            if (!PhotonNetwork.inRoom || PhotonNetwork.isMasterClient) return;
            PhotonPlayer master = PhotonNetwork.masterClient;
            if (master == null) return;
            var opts = new RaiseEventOptions { TargetActors = new int[] { master.ID } };
            PhotonNetwork.RaiseEvent(EV_STATE_REQ, null, true, opts);
        }

        private static void OnEvent(byte code, object content, int senderId)
        {
            if (!OnlineMode.IsActive) return;
            try
            {
                if (code == EV_STATE_REQ)
                {
                    if (!PhotonNetwork.isMasterClient) return;
                    SuteageIsekiController ctrl = SuteageIsekiController.Instance;
                    if (ctrl == null || senderId <= 0) return;
                    var opts = new RaiseEventOptions { TargetActors = new int[] { senderId } };
                    PhotonNetwork.RaiseEvent(EV_STATE_RES, (int)ctrl.currentStateIndex, true, opts);
                }
                else if (code == EV_STATE_RES)
                {
                    ApplyStateChain(Convert.ToInt32(content));
                }
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[LateJoinSync] OnEvent(" + code + ") failed: " + ex.Message);
            }
        }

        // master の現在ステートまで OnStateEnter を順に踏んで追いつく。
        // 直接目標ステートへ飛ぶと GameStart.OnStateEnter (入口ゲート下降) 等が
        // スキップされるため、必ず経路を順番に適用する。
        // RPCTransitionToState を直接呼ぶのでネットワーク送信は発生しない (ローカル適用のみ)。
        internal static void ApplyStateChain(int target)
        {
            SuteageIsekiController ctrl = SuteageIsekiController.Instance;
            if (ctrl == null) return;
            if (ctrl.currentStateIndex != 0) return; // 既に本来の RPC で同期済み
            byte[] chain;
            switch (target)
            {
                case 1: chain = new byte[] { 1 }; break;
                case 2: chain = new byte[] { 1, 2 }; break;
                case 3: chain = new byte[] { 1, 2, 3 }; break;
                case 4: chain = new byte[] { 1, 2, 4 }; break;
                default: return; // 0 = 同じ / 5(リザルト) は合流対象外
            }
            for (int i = 0; i < chain.Length; i++)
            {
                ctrl.RPCTransitionToState(chain[i]);
            }
            LogHelper.LogInfo("[LateJoinSync] ステート追従完了: → " + target);
        }
    }
}
