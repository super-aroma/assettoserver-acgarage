# ACGarage リレー: 自宅のポートを開けずに AssettoServer を公開する

自宅の Windows PC で動かしている AssettoServer を、**自宅ルーターのポート開放なし**でインターネットに公開するためのキットです。
安い VPS(Oracle Cloud の Always Free など)を「中継役」にして、VPS と自宅 PC を WireGuard(VPN)でつなぎます。

- 自宅ルーターの設定は一切変えません(ポート開放・DMZ なし)。
- 自宅 PC から VPS へ「外向き」に接続するので、v6プラス / transix などの IPv4 over IPv6(MAP-E / DS-Lite)回線でも使えます。
- ルーターの再起動や回線の瞬断があっても、トンネルは自動で復旧します。
- プレイヤーやロビーに見えるのは VPS の IP だけで、自宅の IP は公開されません。

> 用語: **VPS** = クラウド上の小さな Linux サーバー。**トンネル** = VPS と自宅 PC を結ぶ暗号化された通信路(WireGuard)。**ポート** = 通信の入口番号(ゲーム 9600、HTTP 8081 など)。

## しくみ

```
                     インターネット
   プレイヤー / Content Manager / Kunos ロビー
                         |
                         |  TCP+UDP 9600(ゲーム)、TCP 8081(HTTP)
                         v
   +---------------------------------------------+
   | VPS(Oracle Cloud Always Free, Ubuntu)      |
   |   公開IP: <VPS の公開IP>                    |
   |   受け取ったゲーム/HTTP の通信を            |
   |   トンネルの先(10.96.0.2)へ転送            |
   +---------------------------------------------+
                         ^
                         |  WireGuard トンネル(UDP 51820)
                         |  ※自宅 PC から VPS へ接続する(外向き)ので
                         |    ルーターのポート開放は不要
   +---------------------------------------------+
   | 自宅ルーター(ポート開放なし)                |
   +---------------------------------------------+
                         |  LAN(有線 / Wi-Fi)
   +---------------------------------------------+
   | 自宅 Windows PC                             |
   |   トンネル上のアドレス: 10.96.0.2           |
   |   AssettoServer(ゲーム 9600 / HTTP 8081)   |
   +---------------------------------------------+
```

AssettoServer は起動時に Kunos ロビー(`93.57.10.21`)へ登録します。ロビーは**登録してきた通信の送信元 IP** をサーバーの住所として一覧に載せるので、この通信は必ず VPS 経由で出す必要があります(そうしないと、ロビーに自宅 IP が載り、誰も接続できないうえに自宅 IP が公開されます)。このキットはそれも含めて設定します。

## 2つのモード(おすすめは full)

| | **full**(既定・おすすめ) | **snat** |
|---|---|---|
| プレイヤーの本当の IP | サーバーから見える(ログ、IP BAN、GeoIP が使える) | 見えない(全員 `10.96.0.1` に見える) |
| 自宅 PC の普段のネット通信 | **IPv4 はすべて VPS 経由**になる | 今まで通り直接 |
| VPS が止まったとき | 自宅 PC の IPv4 インターネットが使えなくなる(LAN と IPv6 は使える) | 影響なし(サーバーだけ見えなくなる) |
| PC の設定(AllowedIPs) | `0.0.0.0/1, 128.0.0.0/1` | `10.96.0.0/24, 93.57.10.21/32, 208.95.112.1/32` |

- **サーバー専用 PC なら full** を選んでください。管理に必要なプレイヤー IP が残ります。
- サーバー PC でゲームのダウンロードや配信など重い通信もする場合や、VPS が止まったときに PC のネットが切れるのが困る場合は snat を検討してください。
- なぜ full では PC の通信がすべて VPS 経由になるのか: プレイヤーへの返事を VPS 経由で返すには、プレイヤーの IP(=インターネットのどこか)宛ての通信をトンネルに流す必要があるからです。
- `0.0.0.0/0` ではなく `0.0.0.0/1, 128.0.0.0/1` を使うのは、家の LAN(192.168.x.x など)への経路を優先させたまま、WireGuard for Windows の「キルスイッチ」(トンネル以外の通信を全部止める機能)を発動させないためです(WireGuard for Windows の公式ドキュメントの記述に基づく。実機では未検証)。
- snat モードの `208.95.112.1` は ip-api.com です。AssettoServer は起動時に ip-api.com に自分の IP を問い合わせ、その結果を `/INFO` の `ip` 欄として**誰でも見られる形で公開**します。これを VPS 経由にしないと自宅 IP が公開されてしまうため、snat モードでもここだけトンネルに流します(2026-11-30 時点の DNS で ip-api.com は `208.95.112.1` のみ、IPv6 なし。変わる可能性があるので `Test-Relay.ps1` が毎回確認します)。
- IPv6 の通信はどちらのモードでもトンネルを通りません(自宅回線から直接出ます)。ロビー登録・ip-api.com・プレイヤーの接続はすべて IPv4 なので、サーバーの公開には影響しません。

## 用意するもの

- サーバー用の Windows 10/11 PC(標準の Windows PowerShell 5.1 で動きます)と AssettoServer
- Oracle Cloud のアカウント(Always Free)。または Ubuntu 22.04/24.04 が使える国内の格安 VPS
- このキット(リポジトリの `deploy/relay/` フォルダ)

```
deploy/relay/
  README.md                     このファイル
  vps/setup-relay.sh            VPS 側のセットアップ(root で実行)
  vps/relay-status.sh           VPS 側の状態確認
  windows/Install-RelayClient.ps1   PC にトンネルを入れる(管理者で実行)
  windows/Test-Relay.ps1            PC 側の状態確認(管理者で実行)
  windows/Register-ServerTask.ps1   (任意)AssettoServer の自動起動・毎日再起動
  windows/AcgarageRelay.psm1        上の3つが使う共通部品(同じフォルダに置く)
  tests/                        開発用の自動テスト(Linux で実行)
```

---

## 手順

### 1. Oracle Cloud でインスタンス(VPS)を作る

画面の名前は Oracle 側の変更で変わることがあります。見当たらない場合は近い名前の項目を探してください。

1. Oracle Cloud にサインインし、メニューから **コンピュート → インスタンス → インスタンスの作成**。
2. **名前**: 例 `acgarage-relay`。
3. **リージョン**: 東京(ap-tokyo-1)または大阪(ap-osaka-1)。Always Free のリソースはアカウント作成時に選んだ「ホーム・リージョン」でしか作れないとされています(要確認)。
4. **イメージ**: 「イメージの変更」→ **Canonical Ubuntu 24.04**(または 22.04)。
5. **シェイプ**: 「シェイプの変更」→ **VM.Standard.E2.1.Micro**(AMD、Always Free 対象)。
   - Ampere A1(VM.Standard.A1.Flex)も Always Free ですが、東京・大阪では「容量不足(Out of capacity)」で作れないことが多いと言われています。E2.1.Micro のほうが取りやすいことが多いです(要確認)。
   - リレーは CPU をほとんど使わないので E2.1.Micro で十分です。
6. **ネットワーキング**: 新しい VCN とパブリック・サブネットを作成し、**パブリック IPv4 アドレスを割り当てる**を有効にします。
7. **SSH キー**: 「秘密キーの保存」で鍵ファイルをダウンロードして大切に保管します(例 `C:\Users\<あなた>\.ssh\oci-relay.key`)。
8. **作成**。数分後、インスタンスの詳細画面に **パブリック IP アドレス** が表示されます。以下 `<VPS の公開IP>` と書きます。

> **Always Free の注意(要確認)**: Oracle は、7日間ほとんど使われていない(CPU 使用率などが低い)Always Free インスタンスを「アイドル」とみなして回収(停止)することがある、とされています。リレーは CPU をほぼ使わないので対象になりやすいです。よく挙げられる対策は、アカウントを **従量課金(Pay As You Go)にアップグレード**することです(Always Free 枠内の利用なら料金は発生しないとされています)。条件や料金は変わることがあるので、必ず Oracle の公式ドキュメントで確認し、念のため予算アラートも設定してください。

### 2. Security List に受信ルールを追加する(Oracle Cloud の画面で)

Oracle Cloud は VPS の外側にもファイアウォールがあります。ここで開けないと、VPS の設定が正しくても通信が届きません。

1. インスタンスの詳細 → **プライマリ VNIC** の **サブネット** のリンク → **セキュリティ・リスト** → `Default Security List for ...`(または、インスタンスに付けたネットワーク・セキュリティ・グループ(NSG))。
2. **イングレス・ルールの追加** で、次のルールを1つずつ追加します。どれも **ソース CIDR `0.0.0.0/0`**、「ステートレス」は**チェックしない**:

| IP プロトコル | 宛先ポート範囲 | 用途 |
|---|---|---|
| UDP | `51820` | WireGuard(自宅 PC からのトンネル) |
| TCP | `9600` | ゲーム |
| UDP | `9600` | ゲーム |
| TCP | `8081` | HTTP(Content Manager がサーバー情報を読む) |

サーバー2台(ゲーム 9600, 9601 / HTTP 8081, 8082)なら、ポート範囲を `9600-9601`、`8081-8082` にします。

SSH(TCP 22)は最初から開いています。それ以外のポートを開ける必要はありません。

### 3. VPS で `setup-relay.sh` を実行する

自宅 PC の PowerShell から、キットの `vps` フォルダを VPS に送ってログインします(Windows 10/11 には `ssh`・`scp` が入っています)。

```powershell
scp -i $env:USERPROFILE\.ssh\oci-relay.key -r .\deploy\relay\vps ubuntu@<VPS の公開IP>:
ssh -i $env:USERPROFILE\.ssh\oci-relay.key ubuntu@<VPS の公開IP>
```

> `UNPROTECTED PRIVATE KEY FILE` と言われたら、鍵ファイルを自分だけが読めるようにします:
> `icacls $env:USERPROFILE\.ssh\oci-relay.key /inheritance:r /grant:r "$($env:USERNAME):R"`

VPS にログインしたら:

```bash
# サーバー1台(ゲーム 9600 / HTTP 8081)、full モード
sudo bash vps/setup-relay.sh --endpoint <VPS の公開IP>

# サーバー2台の例
sudo bash vps/setup-relay.sh --endpoint <VPS の公開IP> --game-ports 9600,9601 --http-ports 8081,8082

# snat モードにしたい場合は --mode snat を付ける
```

スクリプトがすること:

- `wireguard-tools` などが無ければインストール
- VPS の鍵を作る(**初回だけ**。2回目以降は既存の鍵をそのまま使う)、自宅 PC 用の鍵を作る
- `/etc/wireguard/wg0.conf` と転送ルールを作り、`wg-quick@wg0` を有効化(VPS 再起動後も自動で立ち上がる)
- 自宅 PC 用の設定ファイル `~/acgarage-relay/home-peer.conf` を作る
- 最後に、Oracle Cloud で開けるべきポートと次の手順を表示

主なオプション(何度実行しても安全です。前回の設定が既定値として引き継がれます):

| オプション | 既定値 | 意味 |
|---|---|---|
| `--game-ports` | `9600` | ゲームポート(TCP+UDP)。カンマ区切り |
| `--http-ports` | `8081` | HTTP ポート(TCP)。カンマ区切り |
| `--mode` | `full` | `full` か `snat` |
| `--endpoint` | 自動検出 | VPS の公開 IP。省略すると第三者サービス api.ipify.org に問い合わせて調べます |
| `--mtu` | `1380` | トンネルの MTU(IPv4 over IPv6 回線向けの値) |
| `--subnet` | `10.96.0` | トンネル内のアドレス(VPS = .1、自宅 = .2)。自宅 LAN と重ならないこと |
| `--wg-port` | `51820` | WireGuard の UDP ポート |
| `--rotate-home-key` | | 自宅 PC 用の鍵を作り直す(PC 側の入れ直しが必要) |
| `--uninstall` | | 全部消す(後述) |
| `--dry-run --root DIR` | | 何も変更せず、生成ファイルを DIR に書き、実行予定のコマンドを表示(テスト用) |

### 4. `home-peer.conf` を自宅 PC へ安全に移す

`home-peer.conf` には**自宅 PC の秘密鍵**が入っています。メール、Discord、クラウドストレージなどには絶対に貼らないでください。SSH(scp)でコピーし、コピー後は VPS から消します。

自宅 PC の PowerShell で:

```powershell
scp -i $env:USERPROFILE\.ssh\oci-relay.key ubuntu@<VPS の公開IP>:acgarage-relay/home-peer.conf $env:USERPROFILE\Downloads\
ssh -i $env:USERPROFILE\.ssh\oci-relay.key ubuntu@<VPS の公開IP> "shred -u ~/acgarage-relay/home-peer.conf"
```

### 5. 自宅 PC に WireGuard for Windows を入れる

<https://www.wireguard.com/install/> から Windows 用インストーラー(`wireguard-installer.exe`)をダウンロードしてインストールします。WireGuard の画面で操作する必要はありません(次の手順でスクリプトが設定します)。

### 6. `Install-RelayClient.ps1` でトンネルを入れる

**管理者として** PowerShell を開きます(スタートメニューで「PowerShell」を右クリック → 管理者として実行)。

```powershell
cd <キットを置いた場所>\deploy\relay\windows
Get-ChildItem . | Unblock-File                                # ダウンロードしたファイルのブロックを解除
Set-ExecutionPolicy -Scope Process -ExecutionPolicy Bypass    # この画面の間だけスクリプト実行を許可
.\Install-RelayClient.ps1 -ConfigPath $env:USERPROFILE\Downloads\home-peer.conf -RemoveSourceConfig
```

スクリプトがすること:

- WireGuard が入っているか確認(無ければダウンロード先を表示して終了)
- 設定を `C:\ProgramData\ACGarageRelay\acgarage.conf`(SYSTEM と管理者だけが読める場所)にコピー
- `wireguard.exe /installtunnelservice` でトンネルを **Windows サービス**として登録。PC 起動時に(ログオン前でも)自動で接続し、切れても自動で再接続します
- Windows ファイアウォールに、ゲームポート(TCP+UDP)と HTTP ポート(TCP)の受信許可を**すべてのプロファイル**で追加(WireGuard のアダプターは普通「パブリック」扱いになるため)
- `-RemoveSourceConfig` を付けると、ダウンロードフォルダの `home-peer.conf` を削除

ポートは `home-peer.conf` に書かれた値が自動で使われます。手で指定するなら `-GamePorts 9600,9601 -HttpPorts 8081,8082`。

**full モードの注意**: この時点から、PC の IPv4 通信はすべて VPS 経由になります。VPS が止まると PC の IPv4 インターネットが使えなくなります(LAN と IPv6 は使えます)。

### 7. AssettoServer の設定(`server_cfg.ini`)

```ini
[SERVER]
REGISTER_TO_LOBBY=1
TCP_PORT=9600
UDP_PORT=9600
HTTP_PORT=8081
```

- `TCP_PORT` と `UDP_PORT` は同じ番号にしてください(リレーは同じ番号を TCP・UDP 両方転送します)。
- 2台目のサーバーは `TCP_PORT=UDP_PORT=9601`、`HTTP_PORT=8082` のように別の番号にします。

### 8. AssettoServer を起動する(トンネルが繋がってから)

**大事**: AssettoServer は、ロビー登録と ip-api.com への問い合わせを**起動時に1回だけ**行い、失敗しても再試行しません(ソースコード `KunosLobbyRegistration.cs` / `GeoParamsManager.cs` で確認)。トンネルが繋がる前に起動すると、ロビーに載らなかったり、`/INFO` に自宅 IP や空の IP が出たりします。その場合はサーバーを再起動してください。

手で起動しても構いませんが、次の補助スクリプトを使うと楽です(任意):

```powershell
.\Register-ServerTask.ps1 -ServerDir 'D:\AssettoServer'
```

- タスク スケジューラーに `\ACGarage\AssettoServer` を登録し、**PC 起動時に(ログオンしていなくても)**起動します。
- 起動前に VPS(`10.96.0.1`)からの応答を最大5分待ちます(トンネルが繋がってから起動するため)。
- サーバーが終了・クラッシュしたら15秒後に再起動します。
- **毎日 05:10 に再起動**して、ロビーに登録し直します(`-DailyRestartTime '06:00'` で変更、`''` で無効)。ルーターが毎日決まった時刻に再起動する環境なら、その少し後の時刻にします。
- 既定では今のユーザーとして実行します(パスワードは保存しない S4U 方式)。`-RunAsSystem` で SYSTEM 実行。
- ログ: `<ServerDir>\acgarage-runner-<タスク名>.log`
- 停止: `.\Register-ServerTask.ps1 -Stop -TaskName AssettoServer`、削除: `-Unregister`

サーバー2台:

```powershell
.\Register-ServerTask.ps1 -ServerDir 'D:\AssettoServer-TimeAttack' -TaskName timeattack
.\Register-ServerTask.ps1 -ServerDir 'D:\AssettoServer' -TaskName chill -ServerArgs '--preset chill'
```

### 9. 動作確認

1. **VPS 側**: `sudo acgarage-relay-status`(または `sudo bash vps/relay-status.sh`)
   トンネルのハンドシェイク、転送ルールとパケット数、VPS から自宅のゲームポート・`/INFO` に届くかを表示します。出力中の自宅 IP は伏せ字になります。
2. **PC 側**(管理者 PowerShell): `.\Test-Relay.ps1`
   トンネル、経路(ロビーと ip-api.com がトンネル経由か)、ポートの待ち受け、ファイアウォール(AssettoServer.exe をブロックするルールが無いか)、`/INFO` が VPS の IP を公開しているか、full モードなら外から見た PC の IP が VPS の IP か(第三者サービス api.ipify.org を使用。`-SkipPublicIpCheck` で省略)を確認します。
3. **外から**: スマホの Wi-Fi を切ってモバイル回線にし、ブラウザで `http://<VPS の公開IP>:8081/INFO` を開く(またはどこか別の回線から `curl http://<VPS の公開IP>:8081/INFO`)。JSON が表示されれば OK。
4. **Content Manager**: 次のリンクで参加できるか確認します。
   `https://acstuff.ru/s/q:race/online/join?ip=<VPS の公開IP>&httpPort=8081`
5. **ロビー**: 数分後、Content Manager のオンライン一覧にサーバー名で表示されるか確認します。

> サーバー PC 自身から遊ぶときは、VPS の IP ではなく `127.0.0.1`(または PC の LAN IP)に接続してください(full モードでは VPS の IP 宛ての通信がトンネルに入ってしまい、転送されないため。実機未検証)。家の別の PC からは VPS の IP で接続できます。

---

## 設定を変えるとき

- **ポートを増やす・変える**: VPS で `sudo bash vps/setup-relay.sh --game-ports ... --http-ports ...`(鍵はそのまま)、Oracle Cloud の受信ルールを追加し、PC で `.\Install-RelayClient.ps1 -ConfigPath C:\ProgramData\ACGarageRelay\acgarage.conf -GamePorts 9600,9601 -HttpPorts 8081,8082` を実行します(ファイアウォールが更新され、`Test-Relay.ps1` も新しいポートを確認するようになります)。
- **モード(full/snat)を変える**: VPS で `--mode` を付けて再実行し、PC 側の設定も変える必要があります。いちばん簡単なのは `--rotate-home-key` も付けて新しい `home-peer.conf` を作り、手順 4・6 をやり直すことです。
- **MTU や VPS の IP を変える**: VPS で再実行(`--mtu 1360` / `--endpoint <新しいIP>`)し、PC では管理者のメモ帳で `C:\ProgramData\ACGarageRelay\acgarage.conf` の `MTU =` / `Endpoint =` を直して、`.\Install-RelayClient.ps1 -ConfigPath C:\ProgramData\ACGarageRelay\acgarage.conf` を実行します。

## トラブルシューティング

| 症状 | 確認すること / 対処 |
|---|---|
| ハンドシェイクしない(`relay-status` で「no handshake」、`Test-Relay` で「no handshake」) | Oracle Cloud の受信ルールに **UDP 51820** があるか。`home-peer.conf` の `Endpoint` が VPS の公開 IP か。VPS で `sudo systemctl status wg-quick@wg0`。PC で `Get-Service 'WireGuardTunnel$acgarage'` が Running か。 |
| ロビーに**自宅の IP** が出る / ロビーに出ない | サーバーをトンネルが繋がる前に起動した → AssettoServer を再起動。`Test-Relay.ps1` の Routing 欄で Kunos lobby が tunnel 経由か。`REGISTER_TO_LOBBY=1` か。ロビーは載せる前にゲームポートへ接続確認をするので、Oracle の受信ルールに TCP・UDP のゲームポートがあるか。 |
| `/INFO` の `ip` が VPS の IP でない | AssettoServer が起動時に ip-api.com をトンネル経由で引けなかった。トンネルが繋がった状態でサーバーを再起動。snat モードで続く場合は ip-api.com の IP が変わった可能性(`--geoip-ip` で指定)。 |
| Content Manager でサーバーが見えない / 詳細が出ない | 外から `http://<VPS の公開IP>:8081/INFO` が開けるか。Oracle の受信ルールに **TCP 8081**。PC で `Test-Relay.ps1`(HTTP ポートの待ち受け、ファイアウォール)。 |
| 接続できない(タイムアウト) | ゲームポートの **TCP と UDP の両方**が Oracle で開いているか。Windows ファイアウォールに AssettoServer.exe を**ブロック**するルールが無いか(初回起動時のダイアログで「キャンセル」すると作られ、許可ルールより優先される。`Test-Relay.ps1` が検出)。VPS と PC でモード(full/snat)が一致しているか(不一致だとプレイヤーの接続がタイムアウトする)。 |
| ルーターの再起動(回線の瞬断)の後に繋がらない | ルーターが戻れば、トンネルは自動で再接続します(Linux での模擬テストでは回線復帰から約15秒)。PC がスリープしない設定か(電源設定でスリープ「なし」)。Wi-Fi なら「自動的に接続」になっているか、Wi-Fi アダプターの「電力の節約のためにこのデバイスの電源をオフにできるようにする」を外しているか。サーバーは `Register-ServerTask.ps1` を使っていれば、毎日の再起動(既定 05:10)でロビーに再登録します。 |
| MTU の問題(一覧には出る・`/INFO` は開けるのに、参加時のロード中に止まる、大きなデータで固まる、full モードで一部のサイトだけ開けない) | MTU を下げる: VPS で `sudo bash vps/setup-relay.sh --mtu 1360`、PC で `acgarage.conf` の `MTU = 1360` に直して再インストール(「設定を変えるとき」参照)。それでもだめなら 1340、1280。VPS は TCP の MSS を自動調整しますが、回線側の制限によってはそれだけでは足りないことがあります。 |
| full モードで PC がネットにつながらない | VPS が止まっている(Oracle に回収された可能性も)。一時的に `Stop-Service 'WireGuardTunnel$acgarage'` でトンネルを止めるとネットが戻ります(戻すときは `Start-Service`)。 |
| VPS 再起動後に転送されない | `sudo systemctl is-enabled wg-quick@wg0` が enabled か。`sudo acgarage-relay-status`。`sudo netfilter-persistent reload` や `ufw reload` などでファイアウォールを読み込み直すと転送ルールが消えることがある(`relay-status` が「no jump」と表示)→ `sudo systemctl restart wg-quick@wg0`。 |

## すべて削除する

**自宅 PC**(管理者 PowerShell、`windows` フォルダで):

```powershell
.\Register-ServerTask.ps1 -Unregister -TaskName AssettoServer   # 使った場合。タスクごとに
.\Install-RelayClient.ps1 -Uninstall                            # トンネル、ファイアウォールルール、保存した設定を削除
```

その後、必要なら「設定 → アプリ」から WireGuard をアンインストールします。

**VPS**:

```bash
sudo bash vps/setup-relay.sh --uninstall
```

トンネルを止め、転送ルール、設定ファイル、鍵を削除します(`wireguard-tools` パッケージは残ります)。最後に Oracle Cloud のコンソールで、追加した受信ルールを削除します(インスタンスごと不要なら「終了(Terminate)」)。

---

## 仕組みの補足(詳しく知りたい人向け)

VPS 側のルールはすべて専用のチェーン(`ACGRELAY-*`)に入れ、組み込みチェーンの**先頭**からジャンプします。Oracle の Ubuntu イメージは `/etc/iptables/rules.v4` に `INPUT` / `FORWARD` の `REJECT` を持っているので、その前に挿入する必要があるためです。ルールは `wg0.conf` の `PostUp` / `PostDown` から `/etc/acgarage-relay/relay-rules.sh up|down` で入れ外しされるので、VPS を再起動しても `wg-quick@wg0` が起動するたびに入り直し、止めれば元の状態に戻ります(`iptables-persistent` での保存は使いません)。内容は `sudo /etc/acgarage-relay/relay-rules.sh print` で確認できます。

| テーブル / チェーン | ルール | 目的 |
|---|---|---|
| filter / INPUT | UDP 51820 を許可、トンネルからの ICMP を許可 | WireGuard、ping |
| filter / FORWARD | トンネル → インターネットを許可。インターネット → トンネルは「確立済みの通信の返事」と「DNAT した新規接続」だけ許可 | 転送 |
| mangle / FORWARD | トンネルに入る TCP の MSS を MTU に合わせる | MTU 問題の予防 |
| nat / PREROUTING | ゲームポート(TCP/UDP)と HTTP ポート(TCP)を `10.96.0.2` へ DNAT | 転送 |
| nat / POSTROUTING | トンネル発(`10.96.0.0/24` 発)の通信を MASQUERADE | ロビー登録などが VPS の IP で出る |
| nat / POSTROUTING(snat のみ) | DNAT した接続の送信元を `10.96.0.1` に SNAT | PC は返事をトンネルに返すだけで済む |

- NAT のルールは接続の**最初のパケット**にしか適用されません(以降は conntrack が同じ変換を自動で行う)。そのため full モードで、DNAT したプレイヤー接続への返事が MASQUERADE に引っかかって二重に変換されることはありません。
- UDP のプレイヤーは IP ではなく CarConnect パケット内のセッション ID で識別されるので(`ACUdpServer.cs`、`ACTcpClient.TryAssociateUdp`)、snat モードで全員が同じ IP に見えてもゲームは動きます。IP による BAN、ログ、GeoIP が使えなくなるだけです。
- Oracle の VNIC の「送信元/宛先チェックのスキップ」は不要です(VPS から出るパケットは常に VPS 自身のアドレスになるため)。

## 検証状況

**このキットの自動テスト(`tests/run-all.sh`、Linux)で確認済み:**

- `setup-relay.sh --dry-run` の生成物(full/snat、ポートの組み合わせ、鍵が2回目以降も変わらないこと、入力チェック、`--uninstall`)
- network namespace に Oracle 風の `REJECT` ルールを入れた「VPS」を作り、本物の iptables で full/snat 両モードに実際の通信を流して確認: プレイヤーの TCP/UDP/HTTP が自宅に届き返事が返ること、プレイヤー IP の見え方(full = 本来の IP、snat = `10.96.0.1`)、ロビー・ip-api.com への通信の送信元が VPS になること、転送しないポートは拒否されること、ルールの冪等性、`down` で元のルールに完全に戻ること、モード不一致だと接続できないこと
- 本物の WireGuard(wireguard-go + wg-quick)で、生成された `wg0.conf` と `home-peer.conf` をそのまま使った接続、MTU 1380 での 300 KB 転送、自宅側の IP が変わった後(ルーター再起動の模擬)に PersistentKeepalive だけで自動復旧すること(約15秒)
- PowerShell スクリプトの構文解析、PSScriptAnalyzer による Windows PowerShell 5.1 互換チェック、Pester による内部ロジックのテスト

**未検証(実機で確認してください):**

- Windows 実機での動作全般(WireGuard for Windows のトンネルサービス、ファイアウォール、タスク スケジューラー、icacls)。開発環境に Windows が無いため、構文・互換性チェックとロジックのテストのみです
- WireGuard for Windows で `0.0.0.0/1, 128.0.0.0/1` にするとキルスイッチが働かず、自身の通信が物理アダプターから出ること(公式ドキュメントの記述に基づく)
- 実際の Oracle Cloud(コンソールの画面、`rules.v4` の中身は一般に知られている内容を再現したもの)、Always Free の回収条件・料金・通信量の上限
- 実際の Kunos ロビーと Content Manager の挙動(AssettoServer のソースコードから読み取った仕様に基づく)
- 日本の IPv4 over IPv6 回線で MTU 1380 が最適かどうか
- サーバー PC 自身から VPS の IP で接続できないこと(ルールからの推論)

## テストの実行(開発者向け)

```bash
sudo bash deploy/relay/tests/run-all.sh
```

`shellcheck`、`wireguard-tools`、`wireguard-go`(カーネルに WireGuard が無い場合)、`python3`、`curl`、root 権限(network namespace 用)、PowerShell 7(`pwsh`。無ければ `dotnet tool install --global PowerShell` を試みます)を使います。足りないものがあるテストはスキップされます。
