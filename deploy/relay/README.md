# ACGarage リレー

自宅 PC の AssettoServer を、ポート開放なしで VPS 経由で公開するキットです。

- 自宅: Windows 10/11
- VPS: Ubuntu 22.04 / 24.04、公開 IPv4 あり(Oracle Cloud なら `VM.Standard.E2.1.Micro`)
- Windows 実機と Oracle Cloud では未検証です。

## 1. VPS のポートを開ける

クラウドの管理画面(Oracle Cloud はセキュリティ・リスト)で、ソース `0.0.0.0/0` の受信を許可します。

| プロトコル | ポート |
|---|---|
| UDP | 51820 |
| TCP | 9600 |
| UDP | 9600 |
| TCP | 8081 |

## 2. VPS をセットアップする

自宅 PC の PowerShell:

```powershell
scp -i <SSH鍵> -r .\deploy\relay\vps ubuntu@<VPSのIP>:
ssh -i <SSH鍵> ubuntu@<VPSのIP>
```

VPS:

```bash
sudo bash vps/setup-relay.sh --endpoint <VPSのIP>
```

## 3. 設定ファイルを自宅 PC に移す

`home-peer.conf` には秘密鍵が入っています。人に渡さないでください。

```powershell
scp -i <SSH鍵> ubuntu@<VPSのIP>:acgarage-relay/home-peer.conf $env:USERPROFILE\Downloads\
ssh -i <SSH鍵> ubuntu@<VPSのIP> "shred -u ~/acgarage-relay/home-peer.conf"
```

## 4. 自宅 PC をセットアップする

[WireGuard for Windows](https://www.wireguard.com/install/) を入れてから、管理者の PowerShell で実行します。

```powershell
cd <キットの場所>\deploy\relay\windows
Get-ChildItem . | Unblock-File
Set-ExecutionPolicy -Scope Process -ExecutionPolicy Bypass
Disable-NetAdapterBinding -Name '*' -ComponentID ms_tcpip6
.\Install-RelayClient.ps1 -ConfigPath $env:USERPROFILE\Downloads\home-peer.conf -RemoveSourceConfig
```

以後、この PC の通信はすべて VPS を通ります。VPS が止まると、この PC はネットにつながりません。

## 5. サーバーを起動する

`server_cfg.ini`:

```ini
TCP_PORT=9600
UDP_PORT=9600
HTTP_PORT=8081
```

手順 4 のあとに起動します。PC の起動時に自動で立ち上げる場合:

```powershell
.\Register-ServerTask.ps1 -ServerDir 'D:\AssettoServer'
```

## 6. 確認する

- VPS: `sudo acgarage-relay-status`
- 自宅 PC(管理者): `.\Test-Relay.ps1`
- 外の回線: `http://<VPSのIP>:8081/INFO`

サーバーの PC から自分で入るときは `127.0.0.1` を使います。

## ポートを変える・増やす

手順 1 のポートも合わせて開けます。

VPS:

```bash
sudo bash vps/setup-relay.sh --game-ports 9600,9601 --http-ports 8081,8082
```

自宅 PC(管理者):

```powershell
.\Install-RelayClient.ps1 -ConfigPath C:\ProgramData\ACGarageRelay\acgarage.conf -GamePorts 9600,9601 -HttpPorts 8081,8082
```

ほかのオプション: `bash vps/setup-relay.sh --help`

## 困ったとき

| 症状 | 対処 |
|---|---|
| つながらない | 手順 1 のポート(TCP と UDP の両方)を確認 |
| 一覧に出ない、自宅の IP が出る | サーバーを再起動 |
| 参加の途中で止まる | VPS で `sudo bash vps/setup-relay.sh --mtu 1360`、`C:\ProgramData\ACGarageRelay\acgarage.conf` の `MTU` も `1360` にして手順 4 の最後のコマンドを `-ConfigPath C:\ProgramData\ACGarageRelay\acgarage.conf` で再実行 |
| PC がネットにつながらない | サーバーを止めてから `Stop-Service 'WireGuardTunnel$acgarage'`(戻すときは `Start-Service`) |

## 削除する

自宅 PC(管理者):

```powershell
.\Register-ServerTask.ps1 -Unregister -TaskName AssettoServer   # 自動起動を登録した場合
.\Install-RelayClient.ps1 -Uninstall
Enable-NetAdapterBinding -Name '*' -ComponentID ms_tcpip6
```

VPS:

```bash
sudo bash vps/setup-relay.sh --uninstall
```
