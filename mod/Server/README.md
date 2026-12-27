# 星环共境独立服务端

独立服务端可以运行在另一台电脑或云主机上。它负责玩家连接、地图信息、交易和数据保存。共管同一个殖民地时，拥有该存档的玩家仍需在游戏里载入地图、保持在线并开放共管。

选用与你系统匹配的 **x64 独立服务端包**。这两个包已带上 .NET 运行环境和 SQLite，服务器无需安装游戏、模组或 Steam。玩家仍需安装相同版本的星环共境和适用的游戏模组。

## 首次启动

**Windows** 解压 `win-x64.zip`，进入 `RimSphere-Server` 文件夹，双击 `start-server.cmd`。请完整解压并保留目录中的其他文件。

**Linux** 使用常见的 glibc x86-64 系统。用普通用户在可写目录中解压，以下命令中的文件名以实际下载的版本为准。

```sh
tar -xzf RimSphere-Server-CLI-v6.32-linux-x64.tar.gz
cd RimSphere-Server
./start-server.sh
```

如果复制文件后丢失了权限，运行 `chmod +x start-server.sh RimSphere.Server`。建议使用发行版提供的 ICU 和 OpenSSL 系统库。精简 Linux 缺少 ICU 时，启动脚本会仅为本次服务端进程启用固定区域格式，按语言排序等行为会受限。Alpine 与 ARM 主机需要不同的构建。

## 先让服主登录，再邀请朋友

1. 运行启动脚本。首次启动会把 `server.example.json` 复制为 `server.json`，只允许本机通过 `127.0.0.1:25670` 进入。看到 `Listening` 后，在服务器控制台输入 `/status` 检查状态。
2. **新数据库没有指定管理员时，第一位成功登录的玩家会成为超级管理员。** 如果游戏就在本机，先在游戏的连接窗口填入上面的地址。远程服务器可先通过 SSH 转发端口，在自己的电脑上运行 `ssh -N -L 25670:127.0.0.1:25670 用户名@服务器地址`，再让游戏连接本机地址。也可先限制仅服主的来源地址能访问并设置专用房间密码，待服主从最终地址登录后再邀请朋友。
3. 输入 `/players` 核对玩家和权限，输入 `/quit` 停服。在解压目录编辑 **server.json**，将 `BindAddress` 改为服务器网卡的地址，或用 `0.0.0.0` 监听全部 IPv4 网卡。把 `Password` 改成专用房间密码。如果希望其他玩家在同一局域网内搜到，设 `EnableLanDiscovery` 为 `true`。
4. 重新运行启动脚本。朋友在游戏中填入服务器能从外部访问的地址和端口，或在列表里找到房间并点「连接」。有密码的房间需要输入房间密码。不能用 `0.0.0.0` 作为连接地址。服务器已运行时，玩家无需在游戏里再次开服。

如果更换连接地址后出现新的玩家身份，可在控制台用 `/players` 核对，再用 `/role 玩家ID superadmin` 授予自己新身份权限。使用不同地址连接前先记下原管理员的身份和登录方式。

## 域名与快传

房主、共管玩家与独立服务端均建议用 v6.32。直连仍用 `IP:25670` 或 `域名:端口`。服务端在游戏 TCP 端口上同时接受普通数据和 WebSocket 升级请求。公网 WSS 需要前置 TLS 终端，管理面板与公网目录端口不能代替游戏端口。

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

拥有殖民地的玩家可在批准时选择「仅观看」或分别开放小人、建造和后勤。玩家加入后，点在线列表中该玩家旁边的「权限」可随时调整。开发者工具需要单独允许，再次加入后需重新授权。若希望整个服务器拒绝已开启开发者模式的玩家登录并禁止授权，可在停服后把 `BlockDevMode` 改为 `true`。客户端工具控制适用于正常使用本模组的玩家，游戏内远程操作另由服务端检查权限。

## 管理和更新（CLI 与 GUI 版本说明）

- **命令行版本（CLI）**：通过编辑解压目录下的 `server.json` 进行配置，也支持在控制台实时输入 `/config get`、`/config set <json>`、`/modban list|add|remove <packageId>`、`/modallow list|add|remove <packageId>`、`/devmode on|off` 即时生效并自动写回 `server.json`。
- **图形界面版本（GUI）**：Windows（`RimSphere.ServerGui.exe`）与 Linux（`RimSphere.ServerGui`）双击或执行启动脚本即可可视化启停服务端、管理禁用模组（内置神之手 `palpha.godhands` 与角色编辑器 `void.charactereditor` 快捷禁用）、编辑可选白名单/管理员、查看在线玩家并踢人、执行控制台命令。Linux GUI 需要桌面环境（X11/Wayland）及常见的 fontconfig/libICE/libSM/libX11 等库。
- **游戏内设置**：管理员连接服务器后，可在星环面板「总览」或「多 Mod 兼容状态」页点击 **「服务器设置」** 实时修改房间配置与模组禁用列表。

在控制台输入 `/help` 查看指令。`/players` 可查看玩家 ID 和角色，`/status` 显示在线状态，`/quit` 正常停服。Linux 后台运行时，可通过系统发出 SIGTERM 正常停服。

默认数据库位于 `server_data/rimsphere.db`。先停服并备份整个 `server_data` 文件夹和 `server.json`。更新时解压到新目录，将备份复制到新目录后再启动。不要同时用两个进程打开同一个数据库。游戏中的殖民地存档由各房主另外保存。

## 从源码构建

需要 .NET 10 SDK 和 PowerShell 7.3 或更高版本。在源码仓库根目录运行 `pwsh -NoProfile -File mod/Package-Servers.ps1`，两种自带运行环境的服务端包生成在 `dist`。用 `-Platform linux-x64` 或 `-Platform win-x64` 单独构建。已有同名包时请换用新的 `-Version` 或 `-OutDir`。游戏模组内部的 Server 子目录用于内嵌开服，不提供这两个包的启动脚本和完整运行环境。
