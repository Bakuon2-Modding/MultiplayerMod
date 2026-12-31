using System;
using System.Collections.Generic;
using BakuonOfflinePatch;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace PrivateServerMod
{
    // ==========================================
    // ソーシャル同期 v2: 全体のとりまとめ
    //
    //  ・入室時: 自分のレコード (カード・最終ログイン・公開鍵) を書き、要約の指紋 BkDig を公開し、同期を始める
    //  ・複製の変更を受けて、ギルド所属・受信箱・新着通知などゲーム側へ反映する
    //  ・同期中の機能制限 (設計書 5.8) の判定
    // ==========================================
    internal static class SocialV2
    {
        private static bool initialized;
        private static bool presenceWritten;
        private static string legacyPurgedNs;

        internal static void Init()
        {
            if (initialized) return;
            initialized = true;
            MainPump.Ensure();
            ReplicaSync.Register();
            ReplicaStore.Changed += OnChanged;
            ReplicaSync.NormalSyncCompleted += OnNormalSynced;
            MailCrypto.KeyReady += OnKeyReady;
            MailCrypto.Decrypted += id => inboxDirty = true;
            MainPump.Tick += Tick;
            SceneManager.sceneLoaded += (s, m) => SyncGate.OnSceneLoaded();
            Application.quitting += FlushOnQuit;

            // 複製のファイルを起動時に別スレッドで読んでおく (接続して最初に使うときに止まらないように)
            ReplicaStore.Preload();
        }

        private static GameManager GM { get { return SingletonMonoBehaviour<GameManager>.Instance; } }

        internal static string MyUserId
        {
            get { var gm = GM; return gm != null ? gm.userID : null; }
        }

        // =========================================================
        // 入室・切断
        // =========================================================

        internal static void OnJoinedRoom(GameManager gm)
        {
            Init();
            var store = ReplicaStore.Current;
            MailCrypto.EnsureLoaded();
            PurgeLegacyMailOnce(gm);

            // 最終ログイン: 接続ごとに1回だけ本人が上げる (匿名中は書かない=本名と結び付けない)
            if (!presenceWritten && !AnonymousMode.IsActive && !string.IsNullOrEmpty(gm.userID))
            {
                presenceWritten = true;
                Rec cur = store.Get(Coll.Presence, gm.userID);
                var r = new Rec(gm.userID, gm.userID, Clock.NextVersion(cur != null ? cur.Version : 0), false, "", "");
                store.Apply(Coll.Presence, r);
                ReplicaSync.Push(Coll.Presence, r);
            }

            PublishOwnPubKey();
            HomeSync.OnJoinedRoom(gm);       // 自分の内装の複製を保存済みファイルと揃える (接続ごとに1回)
            MyCardBroadcast.PublishSelf(gm); // 自分のカード (複製への書き込みと即時配信を含む)
            PublishDigestNow();
            ReplicaSync.BeginRoom();
        }

        internal static void OnDisconnected()
        {
            presenceWritten = false;
            HomeSync.OnDisconnected();
            ReplicaSync.ResetConnection();
            try { ReplicaStore.FlushIfLoaded(true); }
            catch (Exception ex) { LogHelper.LogWarning("[SocialV2] 切断時の保存に失敗: " + ex.Message); }
        }

        private static void FlushOnQuit()
        {
            try { ReplicaStore.FlushIfLoaded(true); }
            catch { }
        }

        // =========================================================
        // 自分のレコード
        // =========================================================

        // 次に自分のカードを書くときの版の下限 (1回使ったら消える)。
        // ギルドに加入するとき、過去の追放時刻より新しい版にするために使う。追放の基準時刻は
        // マスターの時計、カードの版は自分の時計なので、時計がずれていても確実に上回るようにする
        internal static long MinOwnCardVersion;

        // 自分のカードを複製へ書く。内容が変わっていれば即時配信する。版を返す (匿名中は 0)
        internal static long WriteOwnCard(GameManager gm, CardData card)
        {
            if (gm == null || string.IsNullOrEmpty(gm.userID) || card == null) return 0;
            if (AnonymousMode.IsActive) return 0;
            var store = ReplicaStore.Current;
            Rec before = store.Get(Coll.Card, gm.userID);
            long min = MinOwnCardVersion;
            MinOwnCardVersion = 0;
            Rec r = store.WriteOwn(Coll.Card, gm.userID, gm.userID, false, card.Tag(), card.Encode(), min);
            if (!ReferenceEquals(before, r))
            {
                ReplicaSync.Push(Coll.Card, r);
                RequestDigestPublish();
            }
            return r.Version;
        }

        // 自分の公開鍵を複製へ書き、同室者へ配る。
        // 鍵が変わっていなくても入室のたびに配る (約450バイト): 公開鍵は低速の同期でしか広まらないので、
        // これをしないと後から同じ部屋になった相手が自分宛ての手紙を送れない
        private static void PublishOwnPubKey()
        {
            var gm = GM;
            if (gm == null || string.IsNullOrEmpty(gm.userID) || !MailCrypto.HasKey) return;
            var store = ReplicaStore.Current;
            Rec r = store.WriteOwn(Coll.PubKey, gm.userID, gm.userID, false, "", MailCrypto.PublicKeyXml);
            ReplicaSync.Push(Coll.PubKey, r);
        }

        private static void OnKeyReady()
        {
            if (OnlineMode.IsActive && PhotonNetwork.inRoom) PublishOwnPubKey();
            inboxDirty = true; // 鍵待ちだった手紙の復号を始める
        }

        // =========================================================
        // 要約の指紋 (BkDig) の公開: 入室時は即時、それ以外は最短 30 秒間隔
        // =========================================================

        private static bool digestRequested;
        private static float lastDigestPublish = -999f;
        private const float DigestMinIntervalSec = 30f;

        internal static void RequestDigestPublish() { digestRequested = true; }

        private static void PublishDigestNow()
        {
            digestRequested = false;
            lastDigestPublish = Time.realtimeSinceStartup;
            try
            {
                if (PhotonNetwork.player == null || !PhotonNetwork.inRoom) return;
                string d = ReplicaStore.Current.DigestString();
                var cur = PhotonNetwork.player.CustomProperties[ReplicaSync.PropDigest] as string;
                if (cur == d) return;
                var props = new ExitGames.Client.Photon.Hashtable();
                props[ReplicaSync.PropDigest] = d;
                PhotonNetwork.player.SetCustomProperties(props);
            }
            catch (Exception ex) { LogHelper.LogWarning("[SocialV2] BkDig の公開に失敗: " + ex.Message); }
        }

        // =========================================================
        // 複製の変更をゲーム側へ反映
        // =========================================================

        private static bool inboxDirty;
        private static int newMailCount;
        private static string newMailFrom;
        private static float nextUiTick;

        private static void OnChanged(Coll c, Rec old, Rec r)
        {
            // 複製が変わったら要約の指紋 (BkDig) も変わる。古い指紋のままだと、後から入室した人が
            // 「一致している」と誤判定して同期を飛ばすので、更新を予約する (公開は最短 30 秒間隔)
            RequestDigestPublish();

            string me = MyUserId;
            switch (c)
            {
                case Coll.Guild:
                    GuildLocal.OnGuildRecordChanged(r);
                    break;
                case Coll.Mail:
                    {
                        string src, dst;
                        MailData.ParseTag(r.Tag, out src, out dst);
                        if (me == null || (src != me && dst != me)) break;
                        inboxDirty = true;
                        if (old == null && dst == me && src != me && !r.Deleted)
                        {
                            newMailCount++;
                            var d = MailData.Decode(r.Payload);
                            newMailFrom = d != null ? d.sourcePlayerName : "";
                        }
                    }
                    break;
                case Coll.Home:
                    HomeSync.OnHomeChanged(r);
                    break;
                case Coll.MailState:
                    // tag = messageID
                    MailV2.MaybeTombstone(r.Tag);
                    if (me != null) inboxDirty = true;
                    break;
            }
        }

        private static void Tick()
        {
            float now = Time.realtimeSinceStartup;
            if (digestRequested && now - lastDigestPublish >= DigestMinIntervalSec && PhotonNetwork.inRoom) PublishDigestNow();

            if (now < nextUiTick) return;
            nextUiTick = now + 0.5f;

            if (newMailCount > 0)
            {
                var gm = GM;
                try
                {
                    if (gm != null)
                    {
                        gm.ShowSystemMessage(newMailCount == 1
                            ? newMailFrom + " さんからメッセージが届きました"
                            : newMailCount + " 件のメッセージが届きました");
                        var menu = SingletonMonoBehaviour<MenuScreenManager>.Instance;
                        if (menu != null) menu.ShowExclamationMark("RecieveBox", _isShow: true);
                    }
                }
                catch { }
                newMailCount = 0;
                inboxDirty = true;
            }

            if (inboxDirty && OnlineMode.IsActive)
            {
                inboxDirty = false;
                MailV2.RefreshInbox();
            }
        }

        // =========================================================
        // 同期完了時の画面の更新 (5.8)
        // =========================================================

        internal static bool SearchWasIncomplete;

        private static void OnNormalSynced()
        {
            try
            {
                var friend = SingletonMonoBehaviour<FriendScreenManager>.Instance;
                if (friend != null && friend.gameObject.activeInHierarchy)
                {
                    if (SearchWasIncomplete && friend.playerNameSearchWindow != null && friend.playerNameSearchWindow.activeInHierarchy)
                        friend.SearchPlayerName();
                    else if (friend.followWindow != null && friend.followWindow.activeInHierarchy)
                        friend.OpenFollowWindow();
                    else if (friend.followerWindow != null && friend.followerWindow.activeInHierarchy)
                        friend.OpenFollowerWindow();
                }
            }
            catch (Exception ex) { LogHelper.LogWarning("[SocialV2] 同期後の画面更新に失敗: " + ex.Message); }
            SearchWasIncomplete = false;
            inboxDirty = true;

            // 同期前にマスターとして脱退したギルドの後始末 (譲渡 or 解散)
            GuildLocal.SettleLeftGuilds();
        }

        // =========================================================
        // 同期中の機能制限 (5.8)
        // =========================================================

        internal static bool IsSyncing { get { return ReplicaSync.State == ReplicaSync.SyncState.Syncing && !ReplicaSync.EverSynced; } }

        internal const string SyncingNote = "同期中のため、まだ表示されていないプレイヤーがいる可能性があります";

        // 名前の重複を確かめてから作る操作 (ギルド作成・名前変更) を今してよいか。
        // false なら message を表示して止める。true でも message があれば注意として表示する。
        internal static bool CanCheckUniqueness(out string message)
        {
            message = null;
            if (ReplicaSync.EverSynced) return true;
            if (ReplicaSync.State == ReplicaSync.SyncState.NoPartner)
            {
                message = "他のプレイヤーと会っていないため、重複を確認できません";
                return true;
            }
            if (ReplicaSync.State == ReplicaSync.SyncState.Syncing)
            {
                message = "同期中です。しばらくお待ちください";
                return false;
            }
            message = "他のプレイヤーとの同期が終わっていません。エリアを移動してからもう一度お試しください";
            return false;
        }

        // =========================================================
        // 旧形式の手紙: 自分が当事者でないものを消す (移行。1サーバー1回)
        // =========================================================

        private static void PurgeLegacyMailOnce(GameManager gm)
        {
            string ns = SocialStore.GetCurrentNamespaceKey();
            if (legacyPurgedNs == ns || gm == null || string.IsNullOrEmpty(gm.userID)) return;
            legacyPurgedNs = ns;
            MailStore.PurgeNonParticipants(gm.userID);
        }
    }
}
