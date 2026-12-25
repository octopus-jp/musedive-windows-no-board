# MuseDivePc — Windows PCをESP32基板代わりにして、iPhoneのMuseDiveを基板なしで使う

**v0.1.3**

MuseDive（MuseがiPhoneを操作できる非公式アプリ）は通常、ESP32基板が
Bluetoothマウス／キーボード役を担当します。このプログラムは、その基板役を
**Windows PC**にやらせます。基板を買わなくて大丈夫です。無料です。

> ⚠️ これは非公式の互換実装です。Meta、Apple、MuseDive作者とは関係ありません。
> 自己責任で使ってください。

## 仕組み（ざっくり）

PCがBluetooth Low Energy（BLE）で3つのサービスを公開します。

- **AdvLink**：MuseDiveアプリからのコマンド受信・応答・状態通知
- **HID over GATT**：マウス／キーボード／コンシューマキー。iOSが物理入力として受け取ります
- **Battery**：残量100%固定

コマンド仕様はMuseDiveファームウェアと同じで、プロトコル詳細は
MuseDiveリポジトリの `docs/BOARD-PROTOCOL.md` にあります。
画面データはPCを通りません。PCが受け取るのは「どこをタップ」等のコマンドだけです（基板と同じ）。

## 必要なもの

- **Windows PC**（Windows 10 2004以降、Windows 11想定）
  - **LEペリフェラルロール対応のBluetoothアダプタ**が必要です。ここが最大の関門で、
    起動時ログに `Peripheral=True` と出なければ、そのPCでは動きません。
- **iPhone**（iOS 27以降）
  - **MuseDiveアプリ**（App Store）
  - **AssistiveTouch** オン（設定 > アクセシビリティ > タッチ > AssistiveTouch）
- **Muse Pair**（PC用。MuseとiPhoneのペアリングに使います）
- ビルドする場合のみ .NET 8 SDK（配布exeを使う場合は不要）

## セットアップ手順

### 1. MuseDivePcを起動する

配布zipを展開して `MuseDivePc.exe` を実行します。
自己完結型なので.NETのインストールは不要です。
未署名のためSmartScreen警告が出たら「詳細情報」→「実行」を選んでください。

ログに次の3行が出ることを確認します。

```
[ble] adapter LE=True Peripheral=True
[adv] AdvLink status=Started error=Success
[adv] HID status=Started error=Success
```

`Peripheral=False` の場合は、そのPCのBluetoothアダプタが対応していません。

### 2. iPhoneでAssistiveTouchをオンにする

設定 > アクセシビリティ > タッチ > AssistiveTouch をオンにします
（マウスポインタの表示に必要です）。

### 3. MuseDiveアプリでボードを検索する

iPhoneでMuseDiveアプリを開き、ボード検索でこのPCを選びます。
PCはコンピュータ名で表示されます（名前は変更できません）。
状態が「接続済み」になり、`hid` が `ok` になれば入力経路は準備完了です。

一覧に出ない場合は、iPhoneの設定 > Bluetooth でPC名をタップして
ペアリングしてから、もう一度アプリで検索してください。
PC側にペアリング確認が出たら許可します。

### 4. 画面共有とポインタキャリブレーション

MuseDiveアプリの案内に従って、画面共有をオンにし、
ポインタのキャリブレーションを完了させます。

### 5. Museとペアリングする

初回ペアリングは、公式のMuse Pair Windows版が使えます。
PCでMuse Pairを起動し、Museアプリ／MuseDiveアプリの案内に従って
QRコードまたはペアリング用JSONでペアリングします。
（注：Muse PairのWindows版は、公式も実機未検証と明記しています。
うまくいかない場合はMac版等、公式の案内を確認してください。）

> ⚠️ **Muse PairとMuseDivePcは同時にBluetooth広告できません。**
> Muse Pairが「Bluetoothの電波を出せませんでした」と言う場合は、
> MuseDivePcを一度終了してからペアリングし、終わったら再起動してください。

### 6. 日本語入力を有効にする（任意）

日本語入力にはMuseDiveキーボードが必要です。
iPhoneの設定 > 一般 > キーボード > キーボード > 新しいキーボードを追加… で
MuseDiveを追加し、フルアクセスを許可してください
（設定 > MuseDive > キーボード からでも同じ設定に辿れます）。

これで、Museにテキストで指示すればiPhoneを操作できます。

## 使い方

- MuseDivePcはPCで起動したままにします（終了すると操作できなくなります）。
- 実行中のコンソールでコマンドが打てます。

| コマンド | 意味 |
|---|---|
| `status` | 購読数・hid状態・信頼済み端末数を表示 |
| `speed` / `speed 2.0` | ポインタ速度の倍率を表示／変更（0.5〜3.0、既定1.5、再起動不要） |
| `test move 100 0` | ポインタを右へ100単位動かす（HID単体テスト） |
| `test click` / `test home` / `test type hello` | クリック／左上へ／文字入力のテスト |
| `adv both` / `adv auto` / `adv hid` / `adv advlink` | 広告モード切替（both=同時広告で既定、auto=4秒交代で実験的） |
| `forget` | 信頼したiPhoneを忘れる（再ペアリング前に） |
| `quit` | 終了 |

起動時オプション：`MuseDivePc.exe --speed 2.0`（速度指定）、`--no-trust`（信頼チェック無効、非推奨）

### ポインタ速度について

既定は従来（実機基板）の1.5倍です。遅く感じたら `speed 2.0`〜`speed 2.5`、
タップ位置がずれるようなら `speed 1.0` に戻してください。

### 信頼（trust）の仕組み

ファームウェアと同じく、**最初に接続したiPhoneだけ**がコマンドを送れます。
信頼リストは `%LOCALAPPDATA%\MuseDivePc\trusted-phones.txt` に保存されます。
解除はコンソールの `forget` です。
初回セットアップは、近くに他人の端末が無い環境で行ってください
（先に接続した端末が信頼されてしまいます。間違えたら `forget` でやり直せます）。

## トラブルシューティング

| 症状 | 対処 |
|---|---|
| SmartScreen警告が出る | 未署名のためです。「詳細情報」→「実行」。心配な場合はソースからビルドしてください |
| `Peripheral=False` で終了する | Bluetoothアダプタがペリフェラルロール非対応。そのPCでは動きません。Bluetooth 5.0対応ドングルなら動く可能性があります |
| iPhoneのBluetooth一覧／ボード検索にPCが出ない | ログに `[adv] HID status=Started` と `[adv] AdvLink status=Started` があるか確認。PCとiPhoneを近づける。設定画面を開き直す。それでも駄目ならコンソールで `adv hid`（HID固定）にして探し、終わったら `adv both` に戻す |
| アプリはつながるが `hid` が `off` のまま | AssistiveTouchがオンか、Bluetoothペアリング済みか確認。`status` の `mouseSubs` が0なら未購読です |
| Muse Pairが電波を出せないと言う | MuseDivePcと同時起動できません。MuseDivePcを終了してペアリングし、終わったら再起動 |
| ペアリングがループする／すぐ切れる | 両側の登録を消してやり直す：iPhone設定>BluetoothでPCの登録解除、PC設定>BluetoothでiPhoneを削除、コンソールで `forget`、プログラム再起動 |
| プログラム再起動後に再接続しない | WindowsのGATTサーバー再起動は既知の弱点です。iPhone側でPCをタップして接続し直す。それでも駄目なら登録解除→再ペアリング |
| ポインタが速すぎ／遅すぎ、タップがずれる | コンソールで `speed` を調整（1.0が従来速度） |
| 簡易コントロール（AssistiveTouch）の○がボタンに重なる | ○はドラッグで移動できます |

## 制限（正直に）

- **PCを常時起動しておく必要があります。** 基板と違い、PCが寝る／終了すると操作できません。
- **未署名exeです。** SmartScreen警告が出ます。
- **非公式・自己責任です。** Meta、Apple、MuseDive作者とは無関係で、サポートはありません。
- 実機検証は開発者の環境（Windows 11 + iPhone）で行っています。他のPC／アダプタでは動かない可能性があります。
- PC名はコンピュータ名のまま変更できません。「MuseDive」という名前では表示されません。
- GAP Appearance（マウスという見た目）はWindowsから設定できず、PCは「コンピュータ」として広告されます。
- プログラム再起動後の自動再接続は不安定な場合があります（v0.1.3で広告の自動再開監視を追加）。
- `type` コマンドはASCIIのみです。日本語入力はMuseDiveキーボード経由です。

## ビルド（ソースから）

```powershell
winget install Microsoft.DotNet.SDK.8   # 未導入なら
.\build.ps1
```

`publish\MuseDivePc.exe` ができます。

## ライセンス・謝辞

- 本プロジェクトは [MIT License](LICENSE) です。
- MuseDive作者の**ノトフ**さんに感謝します。プロトコル仕様
  （`docs/BOARD-PROTOCOL.md`、Apache License 2.0）が公開されていたおかげで
  互換実装が作れました。AdvLinkのUUID、状態JSON形式、HIDレポート
  ディスクリプタ、コマンド仕様はMuseDiveに合わせています。
  - MuseDive: https://github.com/notef-neighbor/musedive-iphone
- WindowsをBLE HIDにする手法はBleHid（abhishek-raj/windows-ble-hid、MIT）の
  実機知見を参考にしました（コードは新規作成）。


  わからないことがあったらXで声かけてください！
