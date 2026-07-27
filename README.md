# 幕オン2 マルチプレイMOD

幕オン2を、自分で用意した **Photon Cloud アプリ**を使ってマルチプレイできるようにするパッチです。<br>
タイトル画面で Photon の App ID (PUN / Chat) を「サーバー」として登録し、同じ App ID・同じリージョンを使う仲間同士で同時プレイができるようになります。<br>

> ⚠️ 本MODは基盤MOD **[BakuonOfflinePatch](https://github.com/Bakuon2-Modding/OfflinePatch)（オフライン化パッチ）の導入が必須**です。単体では動作しません。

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

[Releases](../../releases) から最新の `PrivateServerMod.zip` をダウンロードして解凍し、`PrivateServerMod.dll` をゲームフォルダの `BepInEx/plugins/` に配置してください。

```
bakuon2/
  BepInEx/
    plugins/
      BakuonOfflinePatch.dll   ← 依存MOD（別途導入）
      PrivateServerMod.dll       ← ここに置く
```

---

## Photon の準備

1. [Photon Engine](https://www.photonengine.com/) でアカウントを作成する
2. **PUN アプリ**を作成し、App ID (PUN) を控える
3. **Photon Chat アプリ**を作成し、App ID (Chat) を控える
4. 参加者全員が同じ App ID・リージョンを使用すること

---

## 使い方

### サーバーを登録する（初回のみ）

1. ゲームを起動してタイトル画面を表示する
2. 画面下部中央の **「マルチプレイ接続」** ボタンをクリックする
3. **「+ 新規追加」** をクリックし、名前・App ID (PUN)・App ID (Chat) を入力して **「保存」** する
   - 登録した内容は保存され、複数のサーバーを一覧で切り替えられます

### 接続

4. 一覧から接続したいサーバーの **「接続」** ボタンをクリックする
5. 状態が **「接続中」** になったら、そのままゲームを開始する
   - 切断するときは同じ画面の **「切断」** ボタンを押す

> **リージョンは UI から設定できません。** 既定は `jp` です。変更する場合は設定ファイル
> `BepInEx/config/com.bakuon.privateserver.cfg` の `Region` を編集してください（全プロファイル共通）。

> 参加者全員が**同じ App ID・同じリージョン**である必要があります。
