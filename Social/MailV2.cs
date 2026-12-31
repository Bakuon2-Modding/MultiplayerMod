using System;
using System.Collections.Generic;
using NCMB;

namespace PrivateServerMod
{
    // ==========================================
    // ソーシャル同期 v2: 手紙 (設計書 3.4)
    //
    //  ・mail コレクション: 本文は暗号文。宛先と差出人だけが読める。作成後は不変 (owner=差出人)
    //  ・mailstate コレクション: 既読・削除は当事者がそれぞれ自分の分だけ書く (owner=本人)
    //    → readUserList = 差出人 + 既読にした人、isVisible* = その側が削除していないか
    //  ・双方が削除した手紙は、誰の PC でも同じ規則で削除印に置き換える
    //  ・v2 以前の手紙 (平文) は MailStore に自分が当事者の分だけ残し、配布しない
    // ==========================================
    internal static class MailV2
    {
        internal const string Category = "ユーザーメッセージ";

        // 送信。失敗時は false と表示用のメッセージを返す
        internal static bool Send(string src, string srcName, string dst, string dstName, string title, string body, out string error)
        {
            error = null;
            if (string.IsNullOrEmpty(src) || string.IsNullOrEmpty(dst)) { error = "宛先が不正です"; return false; }
            if (!MailCrypto.HasKey) { error = "暗号鍵を準備中です。しばらくしてからもう一度お試しください"; return false; }
            var store = ReplicaStore.Current;
            Rec dstKey = store.Get(Coll.PubKey, dst);
            if (dstKey == null || dstKey.Deleted || string.IsNullOrEmpty(dstKey.Payload))
            {
                error = "宛先の情報を同期中です。しばらくしてからもう一度お試しください";
                return false;
            }

            MailData d;
            try { d = MailCrypto.Encrypt(title, body, dstKey.Payload, MailCrypto.PublicKeyXml); }
            catch (Exception ex)
            {
                LogHelper.LogError("[MailV2] 暗号化に失敗: " + ex);
                error = "メッセージを暗号化できませんでした";
                return false;
            }
            d.sourcePlayerName = srcName ?? "";
            d.destinationPlayerName = dstName ?? "";
            d.createdMs = Clock.NowMs();

            string id = Guid.NewGuid().ToString("N");
            var rec = new Rec(id, src, d.createdMs, false, MailData.MakeTag(src, dst), d.Encode());
            store.Apply(Coll.Mail, rec);
            ReplicaSync.Push(Coll.Mail, rec);
            // 差出人は送った時点で既読
            WriteState(id, src, true, false);
            SocialV2.RequestDigestPublish();
            return true;
        }

        internal static bool IsV2(string messageId)
        {
            return !string.IsNullOrEmpty(messageId) && ReplicaStore.Current.Get(Coll.Mail, messageId) != null;
        }

        internal static void MarkRead(string messageId, string userId)
        {
            if (!IsV2(messageId))
            {
                MailStore.MarkRead(messageId, userId);
                return;
            }
            bool read, hidden;
            GetState(messageId, userId, out read, out hidden);
            if (!read) WriteState(messageId, userId, true, hidden);
        }

        internal static void SetHidden(string messageId, string userId, bool isSourceUser)
        {
            if (!IsV2(messageId))
            {
                MailStore.SetInvisible(messageId, isSourceUser);
                return;
            }
            bool read, hidden;
            GetState(messageId, userId, out read, out hidden);
            if (!hidden) WriteState(messageId, userId, read, true);
        }

        private static void GetState(string messageId, string userId, out bool read, out bool hidden)
        {
            Rec s = ReplicaStore.Current.Get(Coll.MailState, MailStateCodec.Key(messageId, userId));
            MailStateCodec.Decode(s != null ? s.Payload : "", out read, out hidden);
        }

        private static void WriteState(string messageId, string userId, bool read, bool hidden)
        {
            var store = ReplicaStore.Current;
            Rec r = store.WriteOwn(Coll.MailState, MailStateCodec.Key(messageId, userId), userId, false, messageId, MailStateCodec.Encode(read, hidden));
            ReplicaSync.Push(Coll.MailState, r);
            SocialV2.RequestDigestPublish();
        }

        // 双方が削除した手紙を削除印にする (誰の PC でも同じ版・同じ結果になる決定的な置き換え)
        internal static void MaybeTombstone(string messageId)
        {
            var store = ReplicaStore.Current;
            Rec m = store.Get(Coll.Mail, messageId);
            if (m == null || m.Deleted) return;
            string src, dst;
            MailData.ParseTag(m.Tag, out src, out dst);
            bool r1, h1, r2, h2;
            GetState(messageId, src, out r1, out h1);
            GetState(messageId, dst, out r2, out h2);
            if (h1 && h2) store.Apply(Coll.Mail, new Rec(m.Key, m.Owner, m.Version, true, m.Tag, ""));
        }

        // ---- 受信箱 ----

        // gm.recieveMessageList の「ユーザーメッセージ」を作り直す
        internal static void BuildInbox(GameManager gm)
        {
            if (gm == null || gm.recieveMessageList == null) return;
            for (int i = gm.recieveMessageList.Count - 1; i >= 0; i--)
                if (gm.recieveMessageList[i].categoly == Category) gm.recieveMessageList.RemoveAt(i);

            string me = gm.userID;
            if (string.IsNullOrEmpty(me)) return;
            var store = ReplicaStore.Current;

            foreach (var r in store[Coll.Mail].All())
            {
                if (r.Deleted) continue;
                string src, dst;
                MailData.ParseTag(r.Tag, out src, out dst);
                if (src != me && dst != me) continue;
                var d = MailData.Decode(r.Payload);
                if (d == null) continue;

                bool srcRead, srcHidden, dstRead, dstHidden;
                GetState(r.Key, src, out srcRead, out srcHidden);
                GetState(r.Key, dst, out dstRead, out dstHidden);

                string[] plain = MailCrypto.TryGetPlain(r.Key, d, src == me);
                var msg = new RecieveMessage { categoly = Category };
                msg.userMessageSourceUserID = src;
                msg.userMessageSourcePlayerName = d.sourcePlayerName;
                msg.userMessageDestinationUserID = dst;
                msg.userMessageDestinationPlayerName = d.destinationPlayerName;
                msg.userMessageTitle = plain != null ? plain[0] : "（復号中…）";
                msg.userMessageMainText = plain != null ? plain[1] : "（復号中です。しばらくお待ちください）";
                msg.isVisibleSourceUser = !srcHidden;
                msg.isVisibleDestinationUser = !dstHidden;
                msg.readUserList = new List<string> { src };
                if (dstRead && dst != src) msg.readUserList.Add(dst);
                Fill(msg, r.Key, d.createdMs > 0 ? Clock.ToLocal(d.createdMs) : Clock.ToLocal(r.Version));
                gm.recieveMessageList.Add(msg);
            }

            // v2 以前の手紙 (自分の PC にだけ残っている平文)
            foreach (var rec in MailStore.GetForUser(me))
            {
                var msg = new RecieveMessage { categoly = Category };
                msg.userMessageSourceUserID = rec.sourceUserID;
                msg.userMessageSourcePlayerName = rec.sourcePlayerName;
                msg.userMessageDestinationUserID = rec.destinationUserID;
                msg.userMessageDestinationPlayerName = rec.destinationPlayerName;
                msg.userMessageTitle = rec.title;
                msg.userMessageMainText = rec.mainText;
                msg.isVisibleSourceUser = rec.isVisibleSourceUser;
                msg.isVisibleDestinationUser = rec.isVisibleDestinationUser;
                msg.readUserList = rec.readUserList != null ? new List<string>(rec.readUserList) : new List<string>();
                DateTime created;
                try { created = new DateTime(rec.createdTicks, DateTimeKind.Utc).ToLocalTime(); }
                catch { created = DateTime.Now; }
                Fill(msg, rec.messageID, created);
                gm.recieveMessageList.Add(msg);
            }
        }

        // UI が CreateDate/ObjectId を直接参照するため、通信しない疑似 NCMBObject を埋める
        private static void Fill(RecieveMessage msg, string id, DateTime created)
        {
            var stub = new NCMBObject("UserMessage");
            stub.ObjectId = id;
            stub.CreateDate = created;
            msg.NCMBobject = stub;
            msg.messageID = id;
            msg.isVisible = true;
        }

        // 受信箱を作り直し、開いていれば表示も更新する
        internal static void RefreshInbox()
        {
            try
            {
                var gm = SingletonMonoBehaviour<GameManager>.Instance;
                if (gm == null) return;
                BuildInbox(gm);
                var box = SingletonMonoBehaviour<RecieveBoxScreenManager>.Instance;
                if (box != null && box.gameObject.activeInHierarchy && box.messageWindow != null && box.messageWindow.activeInHierarchy)
                    box.ShowRecieveMessage();
            }
            catch (Exception ex) { LogHelper.LogWarning("[MailV2] 受信箱の更新に失敗: " + ex.Message); }
        }
    }
}
