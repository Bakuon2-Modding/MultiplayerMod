using BepInEx;
using ExitGames.Client.Photon;
using HarmonyLib;
using System;
using System.IO;
using System.Reflection;
using System.Text;
using UnityEngine;
using BakuonOfflinePatch;

namespace PrivateServerMod
{
    // =========================================================================
    // 通信切断の診断ログ (2026-12-09)
    //
    // 複数グループで Photon Cloud 接続中の切断が多発している件の原因切り分け用。
    // 切断の瞬間に「理由 (StatusCode)・相手サーバー・直前30秒の通信状態」を
    // BepInEx/PrivateServerMod_net.log へ追記する (起動ごとに上書きされない)。
    //
    //  - ClientTimeout (TimeoutDisconnect): こちらが相手の応答を受け取れなくなった
    //  - DisconnectByServer / ServerTimeout: サーバーがこちらの応答を受け取れなくなった・切った
    //  - ExceptionOnReceive / Exception: ソケットのエラー (回線断・ポート等)
    //
    // 部屋にいる間、通信が乱れた1分 (RTT 300ms 以上・無受信 1.5秒以上・1秒以上の固まり) だけ要約を1行残す。
    // 同室の他プレイヤーの退室時刻も残す (全員同時に切れたかの判断用)。
    // 通信には一切干渉しない (読むだけ)。
    // =========================================================================
    internal sealed class NetDiag : MonoBehaviour
    {
        private const int HistorySize = 30;     // 直前30秒
        private const float SampleInterval = 1f;
        private const float SummaryInterval = 60f;
        private const long MaxLogBytes = 2 * 1024 * 1024;

        private struct Sample
        {
            public DateTime Time;
            public int Rtt, RttVar, SinceRecv, QueuedOut, QueuedIn, InFlight;
            public float MaxFrameMs;
        }

        private static NetDiag instance;
        private static string logPath;
        private static readonly Sample[] history = new Sample[HistorySize];
        private static int historyCount, historyNext;

        private float nextSample, nextSummary;
        private float frameMaxSec;          // 1サンプル区間の最大フレーム時間
        private float summaryFrameMaxSec;   // 要約区間の最大フレーム時間
        private int summaryRttMax, summarySilenceMax, summaryRttSum, summarySamples;
        private float joinedAt = -1f;

        private static FieldInfo peerField;
        private static PropertyInfo stateProp, serverProp;

        internal static void Init()
        {
            try
            {
                logPath = Path.Combine(Paths.BepInExRootPath, "PrivateServerMod_net.log");
                peerField = AccessTools.Field(typeof(PhotonNetwork), "networkingPeer");
                Type np = AccessTools.TypeByName("NetworkingPeer");
                if (np != null)
                {
                    stateProp = AccessTools.Property(np, "State");
                    serverProp = AccessTools.Property(np, "Server");
                }

                var go = new GameObject("PrivateServerMod_NetDiag");
                DontDestroyOnLoad(go);
                instance = go.AddComponent<NetDiag>();

                Write("==== 起動 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") +
                      " PrivateServerMod " + PluginInfo.PLUGIN_VERSION +
                      " / PUN " + PhotonNetwork.versionPUN +
                      " / Photon " + SafePeerVersion() + " ====");
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[NetDiag] 初期化に失敗: " + ex.Message);
            }
        }

        private static string SafePeerVersion()
        {
            try { var p = Peer; return p != null ? p.ClientVersion : "?"; } catch { return "?"; }
        }

        private static PhotonPeer Peer
        {
            get { return peerField != null ? peerField.GetValue(null) as PhotonPeer : null; }
        }

        private static bool Active
        {
            get { return OnlineMode.IsActive && !PhotonNetwork.offlineMode && PhotonNetwork.connected; }
        }

        // -------------------------------------------------------------------
        // 定期サンプル
        // -------------------------------------------------------------------

        private void Update()
        {
            float dt = Time.unscaledDeltaTime;
            if (dt > frameMaxSec) frameMaxSec = dt;
            if (dt > summaryFrameMaxSec) summaryFrameMaxSec = dt;

            float now = Time.realtimeSinceStartup;
            if (now < nextSample) return;
            nextSample = now + SampleInterval;

            if (!Active) { frameMaxSec = 0f; return; }

            try
            {
                var p = Peer;
                if (p == null) return;
                var s = new Sample
                {
                    Time = DateTime.Now,
                    Rtt = p.RoundTripTime,
                    RttVar = p.RoundTripTimeVariance,
                    SinceRecv = SinceReceive(p),
                    QueuedOut = p.QueuedOutgoingCommands,
                    QueuedIn = p.QueuedIncomingCommands,
                    InFlight = p.SentReliableCommandsCount,
                    MaxFrameMs = frameMaxSec * 1000f,
                };
                frameMaxSec = 0f;
                history[historyNext] = s;
                historyNext = (historyNext + 1) % HistorySize;
                if (historyCount < HistorySize) historyCount++;

                if (PhotonNetwork.inRoom)
                {
                    summarySamples++;
                    summaryRttSum += s.Rtt;
                    if (s.Rtt > summaryRttMax) summaryRttMax = s.Rtt;
                    if (s.SinceRecv > summarySilenceMax) summarySilenceMax = s.SinceRecv;
                    if (now >= nextSummary) WriteSummary(now);
                }
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[NetDiag] サンプル取得に失敗: " + ex.Message);
                nextSample = now + 30f;
            }
        }

        private static int SinceReceive(PhotonPeer p)
        {
            int v = p.ConnectionTime - p.TimestampOfLastSocketReceive;
            return v < 0 ? 0 : v;
        }

        // 要約は「この1分に通信の乱れがあった」ときだけ残す (平常時は書かない)
        private const int WarnRttMs = 300, WarnSilenceMs = 1500;
        private const float WarnFrameSec = 1f;

        private void WriteSummary(float now)
        {
            nextSummary = now + SummaryInterval;
            bool notable = summaryRttMax >= WarnRttMs || summarySilenceMax >= WarnSilenceMs || summaryFrameMaxSec >= WarnFrameSec;
            if (summarySamples == 0 || !notable)
            {
                summarySamples = 0; summaryRttSum = 0; summaryRttMax = 0; summarySilenceMax = 0; summaryFrameMaxSec = 0f;
                return;
            }
            var room = PhotonNetwork.room;
            Write(string.Format("{0} [乱れ] 部屋={1} 人数={2} RTT平均={3}ms 最大={4}ms 無受信最大={5}ms フレーム最大={6:0}ms",
                Stamp(), room != null ? room.Name : "-", room != null ? room.PlayerCount : 0,
                summaryRttSum / summarySamples, summaryRttMax, summarySilenceMax, summaryFrameMaxSec * 1000f));
            summarySamples = 0; summaryRttSum = 0; summaryRttMax = 0; summarySilenceMax = 0; summaryFrameMaxSec = 0f;
        }

        // -------------------------------------------------------------------
        // Photon のメッセージ (SendMonoMessage で全 MonoBehaviour に届く)
        // -------------------------------------------------------------------

        private void OnJoinedRoom()
        {
            joinedAt = Time.realtimeSinceStartup;
            nextSummary = joinedAt + SummaryInterval;
            if (!OnlineMode.IsActive) return;
            var room = PhotonNetwork.room;
            Write(string.Format("{0} 入室 部屋={1} 人数={2} マスター={3} 鯖={4}",
                Stamp(), room != null ? room.Name : "-", room != null ? room.PlayerCount : 0,
                PhotonNetwork.isMasterClient ? "自分" : "他人", ServerText()));
        }

        private void OnLeftRoom()
        {
            if (!OnlineMode.IsActive) return;
            Write(Stamp() + " 退室 (在室 " + InRoomText() + ")");
            joinedAt = -1f;
        }

        private void OnPhotonPlayerDisconnected(PhotonPlayer other)
        {
            if (!OnlineMode.IsActive || other == null) return;
            var room = PhotonNetwork.room;
            Write(string.Format("{0} 他プレイヤー退室 {1} (残り {2}人)",
                Stamp(), other.NickName, room != null ? room.PlayerCount : 0));
        }

        // -------------------------------------------------------------------
        // 状態変化 (NetworkingPeer.OnStatusChanged の直前に呼ばれる)
        // -------------------------------------------------------------------

        internal static void OnStatus(object peerObj, StatusCode code)
        {
            if (!OnlineMode.IsActive || PhotonNetwork.offlineMode) return;
            try
            {
                switch (code)
                {
                    case StatusCode.Connect:
                        Write(Stamp() + " 接続 " + ServerText());
                        break;

                    case StatusCode.Disconnect:
                    {
                        string state = Prop(stateProp, peerObj);
                        // 自分から切った/サーバー移動の切断は短く残す
                        Write(Stamp() + " 切断完了 状態=" + state + " 鯖=" + Prop(serverProp, peerObj));
                        break;
                    }

                    case StatusCode.TimeoutDisconnect:
                    case StatusCode.DisconnectByServer:
                    case StatusCode.DisconnectByServerUserLimit:
                    case StatusCode.DisconnectByServerLogic:
                    case StatusCode.ExceptionOnReceive:
                    case StatusCode.Exception:
                    case StatusCode.ExceptionOnConnect:
                    case StatusCode.SecurityExceptionOnConnect:
                    case StatusCode.EncryptionFailedToEstablish:
                    case StatusCode.SendError:
                        WriteFailure(peerObj, code);
                        break;
                }
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[NetDiag] 記録に失敗: " + ex.Message);
            }
        }

        private static void WriteFailure(object peerObj, StatusCode code)
        {
            var sb = new StringBuilder();
            var p = peerObj as PhotonPeer;
            var room = PhotonNetwork.room;
            sb.AppendLine("----------------------------------------------------------------");
            sb.AppendLine(Stamp() + " ★通信エラー " + code + " (" + Meaning(code) + ")");
            sb.AppendLine("  状態=" + Prop(stateProp, peerObj) + " 接続先=" + Prop(serverProp, peerObj) + " " + ServerText());
            if (p != null)
            {
                sb.AppendLine(string.Format("  RTT={0}ms (揺れ {1}) 最後の受信から={2}ms 送信待ち={3} 受信待ち={4} 未確認の送信={5} 切断判定={6}ms/再送{7}回",
                    p.RoundTripTime, p.RoundTripTimeVariance, SinceReceive(p), p.QueuedOutgoingCommands,
                    p.QueuedIncomingCommands, p.SentReliableCommandsCount, p.DisconnectTimeout, p.SentCountAllowance));
            }
            sb.AppendLine(string.Format("  部屋={0} 人数={1} マスター={2} 在室={3} シーン={4}",
                room != null ? room.Name : "-", room != null ? room.PlayerCount : 0,
                PhotonNetwork.isMasterClient ? "自分" : "他人", InRoomText(),
                UnityEngine.SceneManagement.SceneManager.GetActiveScene().name));
            sb.AppendLine("  PCのネット=" + NetAvailable() + " Unity到達性=" + Application.internetReachability +
                          " 前面=" + Application.isFocused);
            sb.AppendLine("  直前の通信状態 (1秒ごと, 古い順): 時刻 RTT/揺れ 無受信ms 送信待ち/受信待ち/未確認 最大フレームms");
            int start = (historyNext - historyCount + HistorySize) % HistorySize;
            for (int i = 0; i < historyCount; i++)
            {
                var s = history[(start + i) % HistorySize];
                sb.AppendLine(string.Format("    {0:HH:mm:ss} {1}/{2} {3} {4}/{5}/{6} {7:0}",
                    s.Time, s.Rtt, s.RttVar, s.SinceRecv, s.QueuedOut, s.QueuedIn, s.InFlight, s.MaxFrameMs));
            }
            Write(sb.ToString().TrimEnd());
            LogHelper.LogWarning("[NetDiag] 通信エラー " + code + " を記録しました (BepInEx/PrivateServerMod_net.log)");
            historyCount = 0; historyNext = 0;
        }

        private static string Meaning(StatusCode code)
        {
            switch (code)
            {
                case StatusCode.TimeoutDisconnect: return "こちらがサーバーの応答を受け取れなくなった";
                case StatusCode.DisconnectByServer: return "サーバーがこちらの応答を受け取れなくなった";
                case StatusCode.DisconnectByServerLogic: return "サーバーの判断で切断";
                case StatusCode.DisconnectByServerUserLimit: return "同時接続数の上限";
                case StatusCode.ExceptionOnReceive: return "受信中のソケットエラー";
                case StatusCode.Exception: return "ソケットエラー";
                case StatusCode.ExceptionOnConnect: return "接続できない";
                case StatusCode.SendError: return "送信エラー";
                default: return "その他";
            }
        }

        // -------------------------------------------------------------------
        // 補助
        // -------------------------------------------------------------------

        private static string Prop(PropertyInfo pi, object o)
        {
            try { return pi != null && o != null ? Convert.ToString(pi.GetValue(o, null)) : "?"; } catch { return "?"; }
        }

        private static string ServerText()
        {
            try
            {
                var p = Peer;
                if (p == null) return "-";
                return p.ServerAddress + " (" + p.ServerIpAddress + ", " + p.UsedProtocol + ", " +
                       PrivateServerPlugin.ConfigRegion.Value + ")";
            }
            catch { return "?"; }
        }

        private static string InRoomText()
        {
            if (instance == null || instance.joinedAt < 0f) return "-";
            int sec = (int)(Time.realtimeSinceStartup - instance.joinedAt);
            return (sec / 60) + "分" + (sec % 60) + "秒";
        }

        private static string NetAvailable()
        {
            try { return System.Net.NetworkInformation.NetworkInterface.GetIsNetworkAvailable() ? "あり" : "なし"; }
            catch { return "?"; }
        }

        private static string Stamp()
        {
            return DateTime.Now.ToString("MM-dd HH:mm:ss.fff");
        }

        private static readonly object fileLock = new object();

        private static void Write(string text)
        {
            if (logPath == null) return;
            try
            {
                lock (fileLock)
                {
                    var fi = new FileInfo(logPath);
                    if (fi.Exists && fi.Length > MaxLogBytes)
                    {
                        string old = logPath + ".old";
                        if (File.Exists(old)) File.Delete(old);
                        File.Move(logPath, old);
                    }
                    File.AppendAllText(logPath, text + Environment.NewLine, Encoding.UTF8);
                }
            }
            catch (Exception ex)
            {
                LogHelper.LogWarning("[NetDiag] ログ書き込みに失敗: " + ex.Message);
            }
        }
    }

    [HarmonyPatch]
    internal static class NetworkingPeer_OnStatusChanged_Patch
    {
        // 見つからないときに PatchAll 全体を失敗させない
        static bool Prepare() { return TargetMethod() != null; }

        static MethodBase TargetMethod()
        {
            Type np = AccessTools.TypeByName("NetworkingPeer");
            return np != null ? AccessTools.Method(np, "OnStatusChanged", new[] { typeof(StatusCode) }) : null;
        }

        static void Prefix(object __instance, StatusCode statusCode)
        {
            NetDiag.OnStatus(__instance, statusCode);
        }
    }
}
