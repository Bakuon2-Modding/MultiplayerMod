# 幕オン2 プライベートサーバー接続MOD

幕オン2を Photon Cloud プライベートサーバー経由でマルチプレイできるようにするパッチです。<br>
タイトル画面から Photon App ID を入力するだけで、複数人での同時プレイが可能になります。

---

## 必要環境

- Windows 版の幕末志士の幕末オンライン2 のゲームファイルおよびダウンロードデータ(アセットバンドル)
  - 最新版 (Version 3.2a)
- BepInEx 導入済みの環境
- **BakuonOfflinePatch.dll**（依存MOD・必須）
- Photon Cloud アカウント（PUN アプリ・Chat アプリ各1つ）

> 本パッチは **Windows 限定**です。Mac・モバイル版には対応していません。

> MOD環境のセットアップ方法は [Bakuon2-Modding/SetupGuide](https://github.com/Bakuon2-Modding/SetupGuide) を参照してください。

---

## インストール

[Releases](../../releases) から最新の `BakuonPrivateServerMod.zip` をダウンロードして解凍し、`BakuonPrivateServerMod.dll` をゲームフォルダの `BepInEx/plugins/` に配置してください。

```
bakuon2/
  BepInEx/
    plugins/
      BakuonOfflinePatch.dll       ← 依存MOD（別途導入）
      BakuonPrivateServerMod.dll   ← ここに置く
```

---

## Photon の準備

1. [Photon Engine](https://www.photonengine.com/) でアカウントを作成する
2. **PUN アプリ**を作成し、App ID (PUN) を控える
3. **Photon Chat アプリ**を作成し、App ID (Chat) を控える
4. 参加者全員が同じ App ID・リージョンを使用すること

---

## 使い方

1. ゲームを起動してタイトル画面を表示する
2. 画面右下の **「マルチプレイ接続」** ボタンをクリックする
3. App ID (PUN)・App ID (Chat)・リージョンを入力して **「接続する」** をクリックする
4. 「接続済み」と表示されたら、そのままゲームを開始する

> 参加者全員が**同じ App ID・同じリージョン**を入力する必要があります。

---

## 主な機能

- **マルチプレイ接続** — Photon Cloud 経由で複数人での同時プレイができます
- **フィールド共存** — シティ・MMOフィールドに複数人で入室できます
- **チャット** — Photon Chat によるルームチャット・ショートカットメッセージが使えます
- **ダンジョン募集** — マッチングルームへの招待・合流ができます
- **マスタークライアント切替** — ホストが退出しても他のプレイヤーが残留します

## 制限事項

- 相手プレイヤーのマイカードは相手の実データを取得できません（NCMBサーバー不要のため）
- フォロワーリストはローカル保存のみです
- オフライン版のセーブデータを使用します（オンライン版とは別）

---

## ビルド（MOD開発者向け・通常は不要）

ビルドにはゲームの DLL ファイルが必要です。本リポジトリをゲームフォルダ内の `BakuonPrivateServerMod/` として配置してください。

```
bakuon2/
  OfflinePatch/            ← BakuonOfflinePatch（依存MOD）
  BakuonPrivateServerMod/  ← このリポジトリをここにクローン
  bakuon2_Data/
  BepInEx/
  ...
```

```bash
cd BakuonPrivateServerMod
dotnet build
```

ビルドに成功すると `BepInEx/plugins/BakuonPrivateServerMod.dll` に自動コピーされます。

---

## 設定ファイル

初回起動後、`BepInEx/config/com.bakuon.privateserver.cfg` に設定が保存されます。

| キー | 説明 |
|---|---|
| `AppId` | Photon PUN の App ID |
| `ChatAppId` | Photon Chat の App ID |
| `Region` | 接続リージョン（例: `jp`, `asia`, `eu`, `us`） |
| `UniquePlayerId` | Chat 用プレイヤー固有 ID（自動生成・変更不要） |

---

## 注意

- 本パッチは非公式のファンプロジェクトです。ゲーム開発元・運営とは一切関係ありません。
- 本パッチの利用は自己責任でお願いします。このパッチを使用して発生したいかなる問題についても、開発者は責任を負いません。
- ゲームファイルは含まれていません。お持ちのゲームファイルをご使用ください。
