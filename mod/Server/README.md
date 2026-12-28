# 星环共境独立服务端

独立服务端可以运行在另一台电脑或云主机上。它负责玩家连接、地图信息、交易和数据保存。共管同一个殖民地时，拥有该存档的玩家仍需在游戏里载入地图、保持在线并开放共管。

选用与你系统匹配的 **x64 独立服务端包**。这两个包已带上 .NET 运行环境和 SQLite，服务器无需安装游戏、模组或 Steam。玩家仍需安装相同版本的星环共境和适用的游戏模组。

## Linux 托管安装

适用于 Linux x86-64（glibc、systemd），需要 Bash、curl、tar、sha256sum 和 Python 3.9+。新服务器任选一条命令执行。脚本直接下载 v0.1.0 服务端，校验 SHA-256 后安装，无需查询 GitHub API。

**GitHub 直连**

```bash
curl -fsSL https://raw.githubusercontent.com/GuYuan-V/RimSphere/main/install.sh -o rimsphere-install.sh && sudo bash rimsphere-install.sh
```

**加速下载**

```bash
curl -fsSL --retry 2 https://gh-proxy.com/https://raw.githubusercontent.com/GuYuan-V/RimSphere/6a5af2d17e173c9d15c6783bbed902ad62907f7f/install.sh -o rimsphere-install.sh && echo "5bde4515d3744a5dbd7174e3dbba04842a024b0b048f4575e2534132d8da60e0  rimsphere-install.sh" | sha256sum -c - && sudo bash rimsphere-install.sh install fast
```

安装后输入 `sudo rimsphere` 打开全局菜单。选 **4** 管理游戏端口和上传人数，选 **5 → 1** 开启网页面板并设置用户名、密码和端口。日后用 `sudo rimsphere update` 检查更新。在线检查依赖 GitHub API，若遇限流可在菜单中选离线更新。

程序装在 `/opt/rimsphere`，配置和数据放在 `/var/lib/rimsphere`。默认只监听 `127.0.0.1:25670`，网页面板和公开展示默认关闭。请先完成管理员首登并设置房间密码，再开放外部访问。

### 从 v6.33 升级

已装 v6.33 或 v6.34 的服务器先备份配置和数据。首个公开版重新从 v0.1.0 编号，旧菜单按数字比较版本时会跳过本次更新。请用以下命令获取新版脚本并执行一次迁移。后续可以直接运行 `sudo rimsphere update`。

```bash
curl -fsSL https://raw.githubusercontent.com/GuYuan-V/RimSphere/6a5af2d17e173c9d15c6783bbed902ad62907f7f/install.sh -o rimsphere-install.sh && sudo bash rimsphere-install.sh update direct
```

也可以离线升级。将 v0.1.0 Linux CLI 包和对应的 `.sha256` 放在同一目录，从该目录运行以下命令。更新会短暂停服、备份数据并切换全局菜单，原配置和存档保留。

```sh
sudo rimsphere update --file ./RimSphere-Server-CLI-v0.1.0-linux-x64.tar.gz
sudo rimsphere
```

### 分组菜单与网页账户

首页显示服务状态、游戏监听地址、面板监听地址、用户名、密码设置状态及下载源。输入编号执行操作，回车返回，输入 0 退出。

- **4 游戏服务** 可修改监听 IP、端口、房间名称、房间密码和人数上限。子菜单选 5 可调整同时上传人数，保存会按提示重启服务。也可以执行 `sudo rimsphere game`。
- **5 网页面板** 可开关面板、修改监听 IP 和端口、修改用户名或重设密码。也可执行 `sudo rimsphere panel`。首次进入选 1，按提示设置地址、端口、用户名和密码。终端密码输入不回显。确认保存后，运行中的服务器会重启，已停止的服务保持停止。启动检查失败时脚本尝试恢复原配置。
- **7 至 10 版本维护** 提供在线和离线更新、下载加速与回退。已安装公开版的服务器可直接选在线更新。

面板默认关闭。托管安装默认将面板绑定到 `127.0.0.1:25673`。如果仅需自己管理，可以在电脑上运行 `ssh -N -L 25673:127.0.0.1:25673 用户名@服务器地址`，再访问 `http://127.0.0.1:25673`。也可沿用现有 HTTPS 反向代理。监听所有网卡时显示的是本机网卡地址，公网地址仍取决于网络配置。脚本不自动更改防火墙、DNS 或网站。

登录网页后，在「账户设置」输入当前密码。只改用户名可将新密码留空，修改密码需输入两遍。保存成功后面板所有会话失效，游戏服务无需重启。面板密码与游戏房间密码互相独立。登录页和管理页右上角均可选择亮色、深色或跟随系统，偏好按浏览器保存。服务端配置和备份含登录信息，请勿公开。

### 新安装

适用于使用 systemd 的 glibc x86-64 Linux，需要 Bash 和 Python 3.9+。从可信来源取得 Linux CLI 包，核对 SHA-256。只传一个压缩包就可以从包中运行安装脚本。

```sh
pkg=RimSphere-Server-CLI-v0.1.0-linux-x64.tar.gz
tar -xOzf "$pkg" RimSphere-Server/rimsphere.sh | sudo bash -s -- install --file "$pkg"
```

也可以将独立的 `rimsphere.sh`、Linux CLI 压缩包、对应的 `.tar.gz.sha256` 放在同一个目录。只放一个版本时可直接执行 `sudo bash rimsphere.sh`，也可指定文件。

```sh
sudo bash rimsphere.sh install --file ./RimSphere-Server-CLI-v0.1.0-linux-x64.tar.gz
sudo rimsphere
```

安装新服务时，脚本创建专用系统用户、开机启动的 `rimsphere.service` 和全局命令。程序在 `/opt/rimsphere`。配置在 `/var/lib/rimsphere/server.json`，默认数据库在同目录下的 `server_data`。初次只监听本机 25670，网页面板和公开展示关闭。先按下文通过 SSH 转发完成管理员首登，再设置密码、监听地址或反代，执行 `sudo rimsphere restart` 生效。已有手动服务请勿重复启动或直接覆盖。托管模式可从游戏内管理，命令行交互需使用下文的前台启动方式。

| 操作 | 命令 |
| --- | --- |
| 管理菜单 | `sudo rimsphere` |
| 查看状态、日志、版本、配置路径 | `sudo rimsphere status`、`logs`、`version`、`config` |
| 启动、停止、重启 | `sudo rimsphere start`、`stop`、`restart` |
| 离线更新 | `sudo rimsphere update --file ./RimSphere-Server-CLI-v0.1.0-linux-x64.tar.gz` |
| 选择官方直连、默认加速或自定义前缀 | `sudo rimsphere source direct`、`sudo rimsphere source fast`、`sudo rimsphere source https://mirror.example/` |
| 从 GitHub 正式发行包更新 | `sudo rimsphere update` |
| 回退到上次程序 | `sudo rimsphere rollback` |

一键安装会下载指定版本并核对包的 SHA-256。使用全局菜单在线更新时，需要 GitHub API 提供最新版本和 SHA-256。默认加速使用 gh-proxy.com，自定义加速服务需支持在前缀后拼接完整 GitHub 下载链接。私有资源请用直连，脚本不会把 GitHub 令牌转给加速站。使用加速安装命令时，脚本和发行包都经加速站下载，并分别校验 SHA-256。

更新和回退前会备份数据目录到 `/opt/rimsphere/backup-*`。运行中的服务会短暂停止，新程序未通过启动检查时恢复原程序，已停止的服务保持停止。回退不覆盖当前数据库。自定义在数据目录外的文件需另行备份。程序和备份会保留，请留意磁盘空间。

## 首次启动

**Windows** 解压 `win-x64.zip`，进入 `RimSphere-Server` 文件夹，双击 `start-server.cmd`。请完整解压并保留目录中的其他文件。

**Linux** 使用常见的 glibc x86-64 系统。用普通用户在可写目录中解压，以下命令中的文件名以实际下载的版本为准。

```sh
tar -xzf RimSphere-Server-CLI-v0.1.0-linux-x64.tar.gz
cd RimSphere-Server
./start-server.sh
```

如果复制文件后丢失了权限，运行 `chmod +x start-server.sh RimSphere.Server`。建议使用发行版提供的 ICU 和 OpenSSL 系统库。精简 Linux 缺少 ICU 时，启动脚本会仅为本次服务端进程启用固定区域格式，按语言排序等行为会受限。Alpine 与 ARM 主机需要不同的构建。

## 联机存档

服务器默认使用**自由模式**，玩家保留自己的本地进度。要防止普通客户端将离线修改带回联机，先升级服务端和 Mod，停服备份配置与数据库，再启动服务端，让所有玩家保持离线。在网页「联机存档」开启严格模式。切回自由模式也需要全员离线，已有联机档会保留。单纯加入共管的队友无需上传自己的独立殖民地。

**从游戏首页继续**。在「我的殖民地（继续或新建）」连接原服。自由模式按相同连接地址、端口和玩家标识列出本地存档，最新的排在前面。旧版只有服务器地址的文件也会显示。换了设备、换了域名或存档没记录地址时，可点「手动选择本地存档」。新电脑需先取得原存档。自由模式下只有登记信息的服务器无法找回缺失的游戏文件。

**存档范围**。严格模式下，一个独立玩家在本服有一组历史版本，每次都是完整的 `.rws`。同一个存档下的多个据点一起备份、一起恢复。共管队友不重复上传。面板按玩家名和 ID 区分历史，不能单独回退某一个据点。若 10 人各有独立存档，最多保留 50 个版本。若 10 人共管一个存档，只保留 5 个版本。

1. 严格模式首次进入而服务器尚无该玩家的联机档时，可以选本地存档或新建，进图后确认将当前完整存档上传到可信服务器。存档可能含模组数据，公网建议用 WSS。服主在网页核对玩家并批准或驳回。批准前的等待期间产生的进度不会合并。
2. 玩家确认载入批准版后才能登记殖民地、交易和转移物资。重连同样从服务器版本继续。如果当前有正在游玩的地图，载入前会另存一份 `RimSphere-Offline-…`。切换本地游戏需重连。
3. 有游戏进度时，约每 5 分钟申请一次自动备份。排队时仍可玩，获得名额后才调用游戏存档，写盘可能短暂停顿，压缩在后台进行。退出前请在游戏联机面板点「立即保存到服务器」并等到同步成功。掉线只能恢复最近成功的版本。已落盘的上传快照保存在游戏数据目录的 `RimSphere/Recovery` 下。
4. 存档标识不符或时间异常回退时会暂停联机档，服主核查后可解除。要回退，先让该玩家下线，选择「恢复此版本」。恢复会生成新版本，交易和其他玩家的进度不会一起回退。每位玩家保留最近 5 个版本。

### 同时上传人数和容量

在网页「联机存档 → 上传与空间」修改并保存人数，无需重启。页面显示上传名额占用数和排队人数。自动、手动和首次导入共用名额。调低上限时，已获名额的玩家可继续传完。手动保存可利用自动批次间的空闲名额。离线编辑 `server.json` 时可以修改下列字段。

| 字段 | 默认值 | 作用 |
| --- | --- | --- |
| `StrictSaves` | `false` | 启用后独立玩家需从服务器批准版本进入 |
| `SaveUploadSlots` | `1` | 同时上传 1 至 256 人，限制人数，不限制每条连接的速率 |
| `SaveQuotaMiB` | `0` | 全服压缩存档总量不限。可设置 1 至 131072 MiB，达到 80% 提醒，写入超额时保留旧版本 |

例如有 10 名已载入联机档的独立玩家同时申请自动保存，设为 1 人时大约每 30 秒放行一人，设为 2 人时大约每分钟放行一批。实际时间取决于排队、网络和写盘耗时。名额用满时后续玩家继续等待。断线、取消或上传超时会释放名额。

单份原始存档上限 256 MiB，压缩后上限 32 MiB。数据库、日志和系统备份还会占用额外空间，建议监控磁盘余量。严格模式会核查版本、文件完整性、存档标识和游戏时间。首次导入内容仍需服主自行判断。游戏在玩家电脑上运行，改造客户端和在线作弊仍有风险。

## 离线据点与攻防

独立服务器会保留离线玩家的据点记录和世界地图标记，并关闭该据点的共管入口与遇袭提示。内置房间只列出本次会话中仍在托管的殖民地。离线后服务器不会继续模拟完整地图。

| 场景 | v0.1.0 的处理 |
| --- | --- |
| 另一位玩家也选了同一格 | 服务器按据点标识核对归属。同层同格可以登记不同据点，标记可能重叠，原玩家的存档和归属仍保留。建议开局先约好各自的地块。 |
| 给离线玩家派人支援 | 普通派人支援按玩家和据点投递。服务器先暂存，目标上线并符合接收条件后才投递。 |
| 对方离线时宣战 | 仍受新手保护和停战约束。满足条件时可以宣战，默认 15 分钟的备战时间会继续计算。 |
| 发起新的进攻 | 需要防守方在线且已登记目标殖民地。只有账号登录、尚未载入据点时也会拒绝。防守方回来后仍须满足备战和保护期条件。 |
| 战斗已经开始后断线 | 默认有 180 秒重连时间。防守方超时会判负并默认扣 25 信誉，进攻方超时则防守方获胜。 |

上述支援规则适用于联机面板的「派人支援」。原版穿梭机和其他模组的地图选点各有自己的校验。

## 先让服主登录，再邀请朋友

1. 运行启动脚本。首次启动会把 `server.example.json` 复制为 `server.json`，只允许本机通过 `127.0.0.1:25670` 进入。看到 `Listening` 后，在服务器控制台输入 `/status` 检查状态。
2. **新数据库没有指定管理员时，第一位成功登录的玩家会成为超级管理员。** 如果游戏就在本机，先在游戏的连接窗口填入上面的地址。远程服务器可先通过 SSH 转发端口，在自己的电脑上运行 `ssh -N -L 25670:127.0.0.1:25670 用户名@服务器地址`，再让游戏连接本机地址。也可先限制仅服主的来源地址能访问并设置专用房间密码，待服主从最终地址登录后再邀请朋友。
3. 输入 `/players` 核对玩家和权限，输入 `/quit` 停服。在解压目录编辑 **server.json**，将 `BindAddress` 改为服务器网卡的地址，或用 `0.0.0.0` 监听全部 IPv4 网卡。把 `Password` 改成专用房间密码。如果希望其他玩家在同一局域网内搜到，设 `EnableLanDiscovery` 为 `true`。
4. 重新运行启动脚本。朋友在游戏中填入服务器能从外部访问的地址和端口，或在列表里找到房间并点「连接」。有密码的房间需要输入房间密码。不能用 `0.0.0.0` 作为连接地址。服务器已运行时，玩家无需在游戏里再次开服。

如果更换连接地址后出现新的玩家身份，可在控制台用 `/players` 核对，再用 `/role 玩家ID superadmin` 授予自己新身份权限。使用不同地址连接前先记下原管理员的身份和登录方式。

## 域名与快传

v0.1.0 自由模式兼容旧版的存档流程。严格模式要求独立玩家使用 v0.1.0 或更新的 Mod，建议所有玩家与服务器一起更新。直连仍用 `IP:25670` 或 `域名:端口`。服务端在游戏 TCP 端口上同时接受普通数据和 WebSocket 升级请求。公网 WSS 需要前置 TLS 终端，管理面板与公网目录端口不能代替游戏端口。

### 保留 Cloudflare 橙云

1. 准备一个受代理的主机名，例如 `play.example.com`，确认 Cloudflare 的 [WebSockets](https://developers.cloudflare.com/network/websockets/) 已开启。有 Cloudflare Tunnel 时，将此主机名的 HTTP 服务指向同机的 `http://127.0.0.1:25670`。源站和 Tunnel 不在一台主机时改用受保护的内网连接。
2. 也可使用已有的 HTTPS 反向代理。证书需覆盖游戏域名，Cloudflare 回源推荐使用严格 TLS 验证。在对应的 Nginx HTTPS 虚拟主机内加入下方配置。代理和游戏服务同机时，游戏服务可仅绑定回环地址。
3. 在游戏连接框填 `wss://play.example.com` 即可连接，默认使用 443 和固定路径 `/rimsphere`。配置公网列表或 Steam 列表时，公开地址填 `play.example.com:443`。目录注册和游戏连接各自使用独立的地址与端口。

```nginx
location = /rimsphere {
    proxy_pass http://127.0.0.1:25670;
    proxy_http_version 1.1;
    proxy_set_header Upgrade $http_upgrade;
    proxy_set_header Connection "upgrade";
    proxy_set_header Host $host;
    proxy_read_timeout 120s;
}
```

### 只填域名

使用普通橙云时先完成上面的回源设置。没有主 SRV 记录时，客户端会检查默认端口域名的解析结果。如果所有地址都属于 Cloudflare 公布的代理地址段，则自动用 WSS 443。想明确指定入口时，可以在 DNS 控制台中为 `play.example.com` 添加 [SRV 记录](https://developers.cloudflare.com/dns/manage-dns-records/reference/dns-record-types/)。如果面板自动补上区域名，只填相对名称。优先级和权重均可填 0。

| 用途 | 名称 | 端口 | 目标 |
| --- | --- | ---: | --- |
| 橙云 WSS | `_rimsphere._tcp.play` | 443 | `play.example.com` |
| 可选的 UDP 快传 | `_rimsphere._udp.play` | 25670 | `fast.example.com` |

普通 TCP 服将第一条改为实际游戏端口和能直连的目标域名，例如 `25670 game.example.com`。域名的 443 在本模组中表示 WSS，TLS 校验使用玩家输入的域名。WSS 失败不会回落到明文 TCP。直连 IP、局域网主机名及普通 TCP 的自定义端口沿用原设置。没有主记录的普通域名沿用 TCP 25670。

域名首先使用系统 DNS。对符合公网域名格式、未指定其他端口且只解析到 Fake-IP 的手动连接，客户端通过 Cloudflare DNS over HTTPS 复查该域名的 IPv4 地址以识别橙云，实际连接仍使用本机代理路由。公网列表连接只能使用已验证的公网地址。可以直接填 `wss://play.example.com` 指定传输方式。

### 橙云连接排查

1. 先在服务端确认游戏端口已监听，房间已设置密码。1Panel 上可为游戏域名单独配置 HTTPS 网站，开启 WebSocket，并将上面的配置放入对应的服务器块。若使用容器，`127.0.0.1` 仅在反代与游戏共享网络命名空间时才指向同一台主机。
2. 遇到 [HTTP 522](https://developers.cloudflare.com/support/troubleshooting/http-status-codes/cloudflare-5xx-errors/error-522/) 时，检查该域名实际指向的源站是否能接收来自 Cloudflare 的连接。单加 SRV 无法建立回源转发。使用 Tunnel 时在该服务器上将公开主机名路由到游戏 HTTP 服务，保持管理端口私有。
3. 可在服务端使用官方 [Quick Tunnel](https://developers.cloudflare.com/tunnel/get-started/quick-tunnels/) 做临时验证。运行 `cloudflared tunnel --url http://127.0.0.1:25670`，在模组中填写生成的随机主机名。该入口在进程运行期间可从公网访问，仅用于有密码的测试房间。完成后停止临时隧道，正式房间使用持久入口。
4. 收到 `WrongPassword` 表示游戏服务器已回应，请核对房间密码。服务器面板密码和房间密码是两项独立设置。

### 单独启用 UDP

服务端打开 `EnableMotionPreview`，队友在模组设置打开人物快传。普通 TCP 直连默认尝试相同地址和端口的 UDP。使用 WSS 时需要第二条 SRV。没有这条记录，或 UDP 验证超时，人物位置继续经 WSS 传输。普通[橙云网络端口](https://developers.cloudflare.com/fundamentals/reference/network-ports/)不提供任意 UDP 转发。

需要隐藏源站时，让 `fast.example.com` 的纯 DNS 记录指向独立 UDP 中继。直接指向源站会公开其 IP。下面的 Nginx 示例需要 stream 模块，放在中继服务器的顶层，和 http 块平级。将示例中的内部地址改为中继可以到达的游戏服地址。游戏服需监听该内网接口，防火墙仅允许中继访问游戏 UDP 端口。请勿把管理面板暴露给公网。

```nginx
stream {
    server {
        listen 25670 udp;
        proxy_pass 10.0.0.8:25670;
        proxy_timeout 30s;
    }
}
```

在「网络占用监控」中核对主连接和 UDP 入口。加入共管后，「UDP 就绪」表示双向验证成功，「UDP 快传中」表示近期收到了人物移动。中继断流后会退回主连接并持续探测恢复。只有移动预览走 UDP，指令、快照和必要的位置校准仍走可靠连接。重复移动可省略，实际流量也受移动频率、压缩和探测包影响。

## 端口与服务器列表

| 用途 | 默认端口 | 何时需要 |
| --- | --- | --- |
| 游戏连接 | TCP 25670 | 直连需放行游戏端口。WSS 可由反代或隧道在外部提供 443 入口 |
| 移动快传 | UDP 25670 | 可选。游戏服与 TCP 共用端口号，中继对外端口可通过 UDP SRV 单独指定 |
| 局域网搜索 | UDP 25671 | 仅供同一局域网搜索，不需要开放到公网 |

- `ServerName` 是列表中的服务器名称，最多 48 个字符。`ServerDescription` 是简介，最多 160 个字符。请勿填写登录凭据或个人信息。玩家自己的殖民地名称与服务器名称分开设置。
- `EnableLanDiscovery` 只控制局域网发现，关闭后仍可通过地址直连。隐藏房间不能替代密码。
- 公网专服可以直接连接。独立进程不会自动在 Steam 登记。需要展示时，由超级管理员在已登录 Steam 的游戏端连接本服，在连接服务器界面点「在 Steam 公开」，填写玩家能访问的公网 IPv4 或域名及端口。展示期间保持该客户端在线。点「撤下公开」或断开后会撤下。域名仍能解析到服务器地址。Steam 列表不负责转发连接。
- `MaxPlayers` 限制在线人数，`Port` 指定游戏端口，`EnableMotionPreview` 控制移动快传。`RequiredMods` 默认为空，服务端此时不会校验必需模组清单。开服前请与玩家核对版本和加载顺序。

## 共管权限

拥有殖民地的玩家可在批准时选择「仅观看」或分别开放小人、建造和后勤。玩家加入后，点在线列表中该玩家旁边的「权限」可随时调整。

- `BlockDevMode=true` 时普通玩家须关闭开发者模式。管理员和超级管理员可打开开发者模式登录。显式禁用的模组仍受服务器模组规则限制。
- 要让普通队友使用工具，先关闭服务器的开发者限制，再由殖民地房主勾选「本次共管允许开发者工具和神之手」。管理员操作其他人的存档也需要房主授权，重新加入需重新授权。
- 支持生成物品、即时建造、需求栏增减，以及双方安装并启用神之手后单个小人或物品的抓放。房主锁定的人物受保护。其他模组的任意开发者操作不会自动同步。控制台可用 `/admins` 查看管理员 ID 和已知名称。

## 管理和更新（CLI 与 GUI 版本说明）

- **命令行版本（CLI）**：通过编辑解压目录下的 `server.json` 进行配置，也支持在控制台实时输入 `/config get`、`/config set <json>`、`/modban list|add|remove <packageId>`、`/modallow list|add|remove <packageId>`、`/devmode on|off` 即时生效并自动写回 `server.json`。
- **图形界面版本（GUI）**：Windows（`RimSphere.ServerGui.exe`）与 Linux（`RimSphere.ServerGui`）双击或执行启动脚本即可可视化启停服务端、管理禁用模组（内置神之手 `palpha.godhands` 与角色编辑器 `void.charactereditor` 快捷禁用）、编辑可选白名单/管理员、查看在线玩家并踢人、执行控制台命令。Linux GUI 需要桌面环境（X11/Wayland）及常见的 fontconfig/libICE/libSM/libX11 等库。
- **游戏内设置**：管理员连接服务器后，可在星环面板「总览」或「多 Mod 兼容状态」页点击 **「服务器设置」** 实时修改房间配置与模组禁用列表。

在控制台输入 `/help` 查看指令。`/players` 可查看玩家 ID 和角色，`/status` 显示在线状态，`/quit` 正常停服。Linux 后台运行时，可通过系统发出 SIGTERM 正常停服。

默认数据库位于 `server_data/rimsphere.db`。先停服并备份整个 `server_data` 文件夹和 `server.json`。更新时解压到新目录，将备份复制到新目录后再启动。不要同时用两个进程打开同一个数据库。自由模式下，殖民地存档由各房主另外保存。严格模式的联机版本在数据库中，备份和重置世界时请一并考虑。

## 从源码构建

需要 .NET 10 SDK 和 PowerShell 7.3 或更高版本。在源码仓库根目录运行 `pwsh -NoProfile -File mod/Package-Servers.ps1`，两种自带运行环境的服务端包生成在 `dist`。用 `-Platform linux-x64` 或 `-Platform win-x64` 单独构建。已有同名包时请换用新的 `-Version` 或 `-OutDir`。游戏模组内部的 Server 子目录用于内嵌开服，不提供这两个包的启动脚本和完整运行环境。
