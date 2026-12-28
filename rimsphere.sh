#!/usr/bin/env bash
set -e
export PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin
command -v python3 >/dev/null || { echo '需要 Python 3.9 或更高版本' >&2; exit 1; }
# Reserve stdin for the menu. The program itself can also arrive via a pipe.
exec python3 -I - "${BASH_SOURCE[0]:-}" "$@" 3<&0 <<'RIMSPHERE_PY'
"""RimSphere Linux x64 installer and service manager. Bash + Python standard library."""
import argparse
import fcntl
from contextlib import contextmanager
import getpass
import ipaddress
import unicodedata
import warnings
import hashlib
import json
import os
from pathlib import Path
import platform
import pwd
import re
import shutil
import socket
import subprocess
import sys
import tarfile
import tempfile
import time
from urllib.parse import urlsplit
import urllib.request
import urllib.error

ROOT = Path("/opt/rimsphere")
DATA = Path("/var/lib/rimsphere")
UNIT = Path("/etc/systemd/system/rimsphere.service")
BIN = Path("/usr/local/bin/rimsphere")
if __name__ == "__main__":
    script_path = sys.argv.pop(1)
    SCRIPT = Path(script_path).resolve() if script_path else None
    sys.stdin = os.fdopen(3, "r", encoding="utf-8")
else:
    SCRIPT = Path(__file__).resolve()
REPO = "GuYuan-V/RimSphere"
ACCEL = "https://gh-proxy.com/"
NAME = "rimsphere"
ASSET = re.compile(r"RimSphere-Server-CLI-v([0-9]+(?:\.[0-9]+){1,3})-linux-x64\.tar\.gz")
LIMIT = 256 * 1024 * 1024
MANAGED = "# Managed by RimSphere"
EXECUTABLE = {"RimSphere.Server", "rimsphere.sh", "start-server.sh", "createdump"}
REQUIRED = {"RimSphere.Server", "RimSphere.Server.dll", "RimSphere.Protocol.dll", "RimSphere.Transport.dll",
            "start-server.sh", "server.example.json", "libcoreclr.so", "libe_sqlite3.so", "VERSION", "rimsphere.sh"}


def check(ok, message):
    if not ok:
        raise ValueError(message)


def saved_source():
    path = ROOT / "source"
    return path.read_text().strip() if path.exists() else "direct"


def source(mode, custom=None):
    if mode == "custom":
        mode = custom or input("输入 HTTPS 加速前缀，以 / 结尾 > ").strip()
    if mode in ("direct", "fast"):
        return mode
    u = urlsplit(mode)
    check(u.scheme == "https" and u.hostname and not (u.username or u.password or u.query or u.fragment)
          and mode.endswith("/") and not re.search(r"[\s\\?#@]", mode),
          "加速前缀应为不含账号、参数的 HTTPS 地址，以 / 结尾")
    return mode


def ask_source():
    print("1 官方直连    2 默认加速 gh-proxy.com    3 自定义加速    回车沿用当前")
    choice = input("> ").strip()
    check(choice in ("", "1", "2", "3"), "无效选择")
    return source({"": saved_source(), "1": "direct", "2": "fast", "3": "custom"}[choice])


class SecureRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        check(urlsplit(newurl).scheme == "https", "拒绝明文重定向")
        return super().redirect_request(req, fp, code, msg, headers, newurl)


def fetch(url, output, maximum, accept="application/octet-stream"):
    req = urllib.request.Request(url, headers={"User-Agent": "RimSphere-Installer", "Accept": accept})
    # Unredirected headers never follow a GitHub asset redirect or go to a mirror.
    if url.startswith("https://api.github.com/") and os.environ.get("GH_TOKEN"):
        req.add_unredirected_header("Authorization", "Bearer " + os.environ["GH_TOKEN"])
    with urllib.request.build_opener(SecureRedirect()).open(req, timeout=45) as stream:
        total = 0
        while chunk := stream.read(1024 * 256):
            total += len(chunk)
            check(total <= maximum, "下载文件超过大小限制")
            output.write(chunk)


def get_archive(work, mode, file, pin):
    # Always authenticate a mirrored archive against metadata fetched directly.
    if file:
        path = Path(file).expanduser().resolve(strict=True)
        check(path.is_file() and path.stat().st_size <= LIMIT, "离线包不可用")
        match = ASSET.fullmatch(path.name)
        check(match, "请选择 RimSphere-Server-CLI-v版本-linux-x64.tar.gz")
        expected = pin
        side = Path(str(path) + ".sha256")
        if not expected and side.is_file():
            expected = side.read_text().split()[0]
        if expected:
            check(re.fullmatch(r"[a-fA-F0-9]{64}", expected), "SHA-256 格式错误")
        dest = work / path.name
        shutil.copyfile(path, dest)
    else:
        import io
        buf = io.BytesIO()
        try:
            fetch("https://api.github.com/repos/" + REPO + "/releases/latest", buf, 4 * 1024 * 1024,
                  "application/vnd.github+json")
        except urllib.error.HTTPError as ex:
            if ex.code == 404:
                raise ValueError("没有可访问的正式发行包。可用 --file 指定本地 Linux CLI 包。") from None
            raise
        meta = json.loads(buf.getvalue())
        assets = [a for a in meta["assets"] if ASSET.fullmatch(a["name"])]
        check(len(assets) == 1, "最新发行版缺少唯一的 Linux x64 CLI 包")
        asset = assets[0]
        match = ASSET.fullmatch(asset["name"])
        check(meta["tag_name"].lstrip("v") == match[1], "发行标签与包版本不匹配")
        expected = asset.get("digest") or ""
        check(re.fullmatch(r"sha256:[a-fA-F0-9]{64}", expected), "发行包缺少 GitHub SHA-256，已中止更新")
        expected = expected[7:]
        dest = work / asset["name"]
        url = asset["browser_download_url"]
        check(url.startswith("https://github.com/" + REPO + "/releases/download/"), "发行来源不匹配")
        if mode == "direct":
            url = "https://api.github.com/repos/" + REPO + "/releases/assets/" + str(int(asset["id"]))
        else:
            url = (ACCEL if mode == "fast" else mode) + url
        with dest.open("xb") as out:
            fetch(url, out, LIMIT)
    sha = hashlib.sha256()
    with dest.open("rb") as stream:
        while block := stream.read(1024 * 1024):
            sha.update(block)
    if expected or not file:
        check(sha.hexdigest() == expected.lower(), "SHA-256 校验失败，原服务未改动")
    else:
        print("离线包未提供独立校验值，请仅使用可信文件。SHA-256", sha.hexdigest())
    return dest, match[1]


def unpack(archive, dst, version):
    dst.mkdir(mode=0o755)
    seen, total = set(), 0
    with tarfile.open(archive, "r:gz") as tf:
        for entry in tf:
            name = entry.name.removeprefix("RimSphere-Server/")
            check(entry.name == "RimSphere-Server/" + name and re.fullmatch(r"[\w.-]+", name)
                  and name not in (".", "..", "server.json") and entry.isfile() and name not in seen,
                  "归档存在异常路径、链接或重复项")
            total += entry.size
            check(total <= LIMIT * 3 and len(seen) < 1500, "解压大小异常")
            seen.add(name)
            with tf.extractfile(entry) as src, (dst / name).open("xb") as out:
                shutil.copyfileobj(src, out)
            (dst / name).chmod(0o755 if name in EXECUTABLE else 0o644)
    check(REQUIRED <= seen and (dst / "VERSION").read_text().strip() == version, "服务包不完整或版本不符")
    check((dst / "rimsphere.sh").read_text().startswith("#!/usr/bin/env bash"), "管理脚本格式异常")
    subprocess.run(["bash", "-n", str(dst / "start-server.sh")], check=True)
    subprocess.run(["bash", "-n", str(dst / "rimsphere.sh")], check=True)
    code = (dst / "rimsphere.sh").read_text().split("<<'RIMSPHERE_PY'\n", 1)[1]
    compile(code.rsplit("\nRIMSPHERE_PY", 1)[0], "rimsphere.sh", "exec")


def service(*args, quiet=False):
    return subprocess.run(["systemctl", *args], check=not quiet, capture_output=quiet).returncode == 0


def active():
    return service("is-active", "--quiet", NAME, quiet=True)


def main_pid():
    result = subprocess.run(["systemctl", "show", "--property=MainPID", "--value", NAME],
                            capture_output=True, text=True, check=True)
    return int(result.stdout.strip() or "0")


def listening(pid, port):
    # Avoid a fake game connection in the operator's log. Check socket ownership
    # too, since another service listening on this port doesn't mean we started.
    if pid <= 0:
        return False
    proc = Path("/proc") / str(pid)
    sockets = set()
    for fd in (proc / "fd").iterdir():
        try:
            link = os.readlink(fd)
        except FileNotFoundError:
            continue
        if link.startswith("socket:["):
            sockets.add(link[8:-1])
    for family in ("tcp", "tcp6"):
        table = proc / "net" / family
        if table.exists():
            for line in table.read_text().splitlines()[1:]:
                fields = line.split()
                if (len(fields) > 9 and fields[3] == "0A" and fields[9] in sockets
                        and int(fields[1].rsplit(":", 1)[-1], 16) == port):
                    return True
    return False


def running():
    for _ in range(30):
        if active():
            try:
                config = json.loads((DATA / "server.json").read_text(encoding="utf-8-sig"))
                pid = main_pid()
                if listening(pid, int(config["Port"])) and (not config.get("EnableWebPanel") or
                        listening(pid, int(config.get("WebPanelPort", 25673)))):
                    time.sleep(.4)
                    if active() and pid == main_pid():
                        return
            except (OSError, ValueError):
                pass
        time.sleep(.4)
    raise RuntimeError("服务未通过启动检查，请查看 rimsphere logs")


def unit_text():
    return f"""{MANAGED}
[Unit]
Description=RimSphere dedicated server
After=network.target

[Service]
User={NAME}
WorkingDirectory={DATA}
ExecStart={ROOT}/current/start-server.sh --config {DATA}/server.json
Restart=on-failure
RestartSec=5
TimeoutStopSec=60
KillSignal=SIGTERM
UMask=0077
NoNewPrivileges=true
ProtectHome=true
ProtectSystem=strict
ReadWritePaths={DATA}
PrivateTmp=true

[Install]
WantedBy=multi-user.target
"""


def switch(link, target):
    with tempfile.TemporaryDirectory(dir=link.parent) as tmp:
        new = Path(tmp) / "link"
        new.symlink_to(target)
        os.replace(new, link)


def init_service(release):
    check(not any(os.path.lexists(p) for p in (UNIT, BIN, DATA)), "已有同名服务、命令或数据，拒绝覆盖")
    check(not service("cat", NAME, quiet=True), "已有同名 systemd 服务")
    try:
        account = pwd.getpwnam(NAME)
        check(account.pw_dir == str(DATA) and account.pw_shell.endswith("/nologin"),
              "已有同名系统用户，请核对")
    except KeyError:
        subprocess.run(["useradd", "--system", "--no-create-home", "--home-dir", str(DATA),
                        "--shell", "/usr/sbin/nologin", NAME], check=True)
        account = pwd.getpwnam(NAME)
    cfg = json.loads((release / "server.example.json").read_text(encoding="utf-8-sig"))
    cfg.update(BindAddress="127.0.0.1", WebPanelBindAddress="127.0.0.1", EnableWebPanel=False,
               EnableLanDiscovery=False, AdvertiseToPublicDirectory=False)
    DATA.mkdir(mode=0o700)
    config = DATA / "server.json"
    config.write_text(json.dumps(cfg, indent=2, ensure_ascii=False) + "\n")
    config.chmod(0o600)
    os.chown(config, account.pw_uid, account.pw_gid)
    os.chown(DATA, account.pw_uid, account.pw_gid)
    UNIT.write_text(unit_text())
    UNIT.chmod(0o644)
    BIN.parent.mkdir(parents=True, exist_ok=True)
    BIN.symlink_to(ROOT / "current/rimsphere.sh")
    service("daemon-reload")
    service("enable", NAME)


def activate(release, initial=False):
    current = ROOT / "current"
    old = None if initial else current.resolve(strict=True)
    start = initial or active()
    if not initial:
        if start:
            service("stop", NAME)
        try:
            backup = Path(tempfile.mkdtemp(prefix="backup-", dir=ROOT))
            shutil.copytree(DATA, backup / "data", symlinks=True)
            print("已备份配置和数据", backup)
        except BaseException:
            if start:
                service("start", NAME)
            raise
    try:
        switch(current, release)
        if initial:
            init_service(release)
        if start:
            service("start", NAME)
            running()
        if old:
            switch(ROOT / "previous", old)
    except BaseException:
        if old:
            service("stop", NAME, quiet=True)
            switch(current, old)
            if start:
                service("start", NAME)
                running()
            print("已恢复原程序，数据备份单独保留", file=sys.stderr)
        raise
    print("已切换到", release.name, "运行中" if start else "保持停止")


def managed():
    check(UNIT.is_file() and UNIT.read_text().startswith(MANAGED + "\n")
          and BIN.is_symlink() and os.readlink(BIN) == str(ROOT / "current/rimsphere.sh")
          and (ROOT / "current").is_symlink() and (ROOT / "current").resolve().parent == ROOT
          and DATA.is_dir() and not DATA.is_symlink(), "未找到完整的托管安装，请检查安装目录和 systemd 服务")


def upgrade_available(installed, latest):
    # The private builds shipped with 6.33 / 6.34 before public semantic versioning began.
    if installed in ("6.33", "6.34", "6.35") and latest.startswith("0."):
        return True
    return tuple(map(int, latest.split("."))) > tuple(map(int, installed.split(".")))


def install(args):
    initial = args.command == "install"
    if initial:
        check(not any(os.path.lexists(p) for p in (UNIT, BIN, DATA, ROOT / "current"))
              and not service("cat", NAME, quiet=True), "已有同名服务、命令或数据，拒绝覆盖。升级请用 update")
        if not args.file and not args.source and SCRIPT:
            local = list(SCRIPT.parent.glob("RimSphere-Server-CLI-v*-linux-x64.tar.gz"))
            check(len(local) <= 1, "找到多个包，请用 --file 指定")
            if local:
                args.file = str(local[0])
        with socket.socket() as probe:
            probe.bind(("127.0.0.1", 25670))
    else:
        managed()
    mode = source(args.source or saved_source())
    check(not args.sha256 or args.file, "--sha256 仅用于离线包")
    with tempfile.TemporaryDirectory(dir=ROOT) as tmp:
        work = Path(tmp)
        archive, version = get_archive(work, mode, args.file, args.sha256)
        if not initial and not args.file:
            installed = (ROOT / "current/VERSION").read_text().strip()
            if not upgrade_available(installed, version):
                print("已安装", installed, "未发现更新版本")
                return
        unpack(archive, work / "app", version)
        release = ROOT / ("v" + version + "-" + work.name)
        os.replace(work / "app", release)
    activate(release, initial)
    (ROOT / "source").write_text(mode + "\n")
    if initial:
        print("已安装。仅监听 127.0.0.1:25670，未开放网页面板。")
        print("管理菜单使用 sudo rimsphere，选择 5 配置面板，或直接执行 sudo rimsphere panel。")


def read_config():
    path = DATA / "server.json"
    check(path.is_file() and not path.is_symlink(), "找不到可用的 server.json")
    cfg = json.loads(path.read_text(encoding="utf-8-sig"))
    check(isinstance(cfg, dict) and "Port" in cfg, "配置缺少游戏端口")
    return cfg


def address(ip, port):
    return f"[{ip}]:{port}" if ":" in ip else f"{ip}:{port}"


def host_ip(ip):
    if ip not in ("0.0.0.0", "::"):
        return ip
    try:
        result = subprocess.run(["hostname", "-I"], capture_output=True, text=True, timeout=2)
        for addr in result.stdout.split():
            parsed = ipaddress.ip_address(addr)
            if parsed.version == (6 if ip == "::" else 4) and not parsed.is_loopback and not parsed.is_link_local:
                return addr
    except (OSError, ValueError, subprocess.TimeoutExpired):
        pass
    return "::1" if ip == "::" else "127.0.0.1"


def safe_text(value):
    return "".join(c if c.isprintable() else " " for c in str(value))


def fit(text, width):
    chars, used = [], 0
    for c in safe_text(text):
        size = 2 if unicodedata.east_asian_width(c) in "FW" else (0 if unicodedata.combining(c) else 1)
        if used + size > width:
            if chars:
                last = chars.pop()
                used -= 2 if unicodedata.east_asian_width(last) in "FW" else 1
            chars.append("…")
            used += 1
            break
        chars.append(c)
        used += size
    return "".join(chars) + " " * (width - used)


def summary(cfg=None):
    cfg = cfg if cfg is not None else read_config()
    live = active()
    version = (ROOT / "current/VERSION").read_text().strip()
    ip, port = cfg.get("BindAddress", "0.0.0.0"), int(cfg["Port"])
    web_ip = cfg.get("WebPanelBindAddress", "0.0.0.0")
    web_port = int(cfg.get("WebPanelPort", 25673))
    enabled = cfg.get("EnableWebPanel", False)
    game_status = "运行中" if live else "已停止"
    web_status = "已关闭" if not enabled else "已启用，服务已停止"
    if live:
        try:
            pid = main_pid()
            if port and not listening(pid, port):
                game_status = "服务活动，游戏端口未监听"
            if enabled:
                web_status = "监听中" if listening(pid, web_port) else "已启用，端口未监听"
        except (OSError, ValueError, subprocess.CalledProcessError):
            game_status = "运行中，监听状态未知"
            if enabled:
                web_status = "已启用，监听状态未知"
    show = lambda key: "已设置" if cfg.get(key) else "未设置"
    mode = saved_source()
    source_name = {"direct": "GitHub 直连", "fast": "默认加速 · gh-proxy.com"}.get(mode, "自定义加速")
    lines = [f"星环共境  RimSphere v{version}    {game_status}",
             f"房间名称  {cfg.get('ServerName', '星环共境')}",
             f"游戏监听  {address(ip, port)}    房间密码 {show('Password')}",
             "联机存档  " + ("严格模式" if cfg.get("StrictSaves") else "自由模式") +
                 "    同时上传 " + str(cfg.get("SaveUploadSlots", 1)) + " 人" +
                 "    配额 " + (str(cfg["SaveQuotaMiB"]) + " MiB" if cfg.get("SaveQuotaMiB") else "不限"),
             f"网页面板  {web_status}",
             f"面板监听  {address(web_ip, web_port)}"]
    if enabled:
        local = "  (仅本机)" if web_ip in ("127.0.0.1", "::1") else ""
        lines.append(f"面板地址  http://{address(host_ip(web_ip), web_port)}{local}")
    lines += [f"面板用户  {cfg.get('WebPanelUsername') or 'admin'}",
              f"面板密码  {show('WebPanelPassword')}    下载源  {source_name}"]
    w = min(62, max(26, shutil.get_terminal_size().columns - 5))
    print("┌" + "─" * (w + 2) + "┐")
    for i, line in enumerate(lines):
        print("│ " + fit(line, w) + " │")
        if i == 0:
            print("├" + "─" * (w + 2) + "┤")
    print("└" + "─" * (w + 2) + "┘")


def secret(label):
    check(sys.stdin.isatty(), "请在交互终端中设置密码，禁止明文管道输入")
    with warnings.catch_warnings():
        warnings.simplefilter("error", getpass.GetPassWarning)
        value = getpass.getpass(label + "（输入隐藏）> ")
        check(value.strip() and value.isprintable() and len(value.encode("utf-16-le")) <= 512,
              "密码不可为空、含控制字符或超过 256 个字符")
        check(value == getpass.getpass("再次输入确认 > "), "两次密码不一致，未保存")
    return value


def ask_value(label, default):
    return input(f"{label} [{safe_text(default)}] > ").strip() or str(default)


def network(cfg, web):
    key, port = ("WebPanelBindAddress", "WebPanelPort") if web else ("BindAddress", "Port")
    print("127.0.0.1 仅本机，0.0.0.0 所有 IPv4 网卡。可输入服务器实际网卡 IP。")
    current = cfg.get(key, "0.0.0.0")
    try:
        cfg[key] = str(ipaddress.ip_address(ask_value("监听地址", current)))
    except ValueError:
        raise ValueError("请输入有效 IP 地址") from None
    cfg[port] = int(ask_value("面板端口" if web else "游戏端口", cfg.get(port, 25673 if web else 25670)))


def validate_config(cfg):
    game, web = int(cfg["Port"]), int(cfg.get("WebPanelPort", 25673))
    check(1 <= game <= 65535 and 1 <= web <= 65535, "端口应为 1 至 65535")
    check(game != web, "面板端口和游戏端口不能相同")
    if cfg.get("EnablePublicDirectoryHost"):
        check(int(cfg.get("PublicDirectoryPort", 25672)) not in (game, web), "端口与目录服务冲突")
    if cfg.get("EnableWebPanel"):
        check((cfg.get("WebPanelPassword") or "").strip(), "请先设置面板密码")
    if cfg.get("WebPanelUsername"):
        name = cfg["WebPanelUsername"]
        check(name.strip() and name.isprintable() and len(name.encode("utf-16-le")) <= 128, "用户名需为 1 至 64 个可见字符")


def write_config(content):
    # The daemon runs under a dedicated account and must retain access.
    account = pwd.getpwnam(NAME)
    with tempfile.NamedTemporaryFile(dir=DATA, delete=False) as handle:
        temp = Path(handle.name)
        try:
            handle.write(content)
            handle.flush()
            os.fsync(handle.fileno())
            os.fchmod(handle.fileno(), 0o600)
            os.fchown(handle.fileno(), account.pw_uid, account.pw_gid)
            os.replace(temp, DATA / "server.json")
        finally:
            temp.unlink(missing_ok=True)


def apply_config(before, after, restart):
    validate_config(after)
    check(read_config() == before and active() == restart, "配置或服务状态已变化，请重新进入设置")
    if restart:
        service("stop", NAME)
    changed = False
    try:
        check(read_config() == before, "服务停止时配置已更新，请重试")
        original = (DATA / "server.json").read_bytes()
        with tempfile.NamedTemporaryFile(prefix="config-", suffix=".bak", dir=ROOT, delete=False) as backup:
            backup.write(original)
            print("原配置备份", backup.name)
        write_config((json.dumps(after, indent=2, ensure_ascii=False) + "\n").encode())
        changed = True
        if restart:
            service("start", NAME)
            running()
    except BaseException:
        if changed:
            if restart:
                service("stop", NAME)
            write_config(original)
            print("已恢复原配置。")
        if restart:
            service("start", NAME)
            running()
        raise
    print("已保存并重启。" if restart else "已保存，服务保持停止。")


def edit_config(web):
    before = read_config()
    cfg = dict(before)
    if web:
        print("\n【网页面板】\n 1  设置并开启面板\n 2  修改监听地址和端口\n 3  修改面板用户名\n 4  重设面板密码\n 5  关闭面板\n 0  返回")
        choice = input("选择 [0] > ").strip()
        if choice in ("", "0"):
            return
        check(choice in ("1", "2", "3", "4", "5"), "无效选择")
        if choice in ("1", "2"):
            network(cfg, True)
        if choice in ("1", "3"):
            cfg["WebPanelUsername"] = ask_value("面板用户名", cfg.get("WebPanelUsername") or "admin")
        if choice == "4" or (choice == "1" and not (cfg.get("WebPanelPassword") or "").strip()):
            cfg["WebPanelPassword"] = secret("新面板密码")
        if choice == "1":
            cfg["EnableWebPanel"] = True
        if choice == "5":
            cfg["EnableWebPanel"] = False
        print("面板", "开启" if cfg.get("EnableWebPanel") else "关闭",
              address(cfg.get("WebPanelBindAddress", "0.0.0.0"), cfg.get("WebPanelPort", 25673)),
              "用户", safe_text(cfg.get("WebPanelUsername", "admin")))
        if cfg.get("EnableWebPanel") and not ipaddress.ip_address(cfg.get("WebPanelBindAddress", "0.0.0.0")).is_loopback:
            print("面板将监听外部网卡，使用 HTTP。建议绑定本机并通过 HTTPS 反向代理访问。")
    else:
        print("\n【游戏服务】\n 1  修改监听地址和游戏端口\n 2  修改房间名称\n 3  重设房间密码\n 4  设置人数上限\n 5  同时上传人数\n 0  返回")
        choice = input("选择 [0] > ").strip()
        if choice in ("", "0"):
            return
        check(choice in ("1", "2", "3", "4", "5"), "无效选择")
        if choice == "1":
            network(cfg, False)
        elif choice == "2":
            cfg["ServerName"] = ask_value("房间名称", cfg.get("ServerName", "星环共境"))
        elif choice == "3":
            cfg["Password"] = secret("新房间密码")
        elif choice == "4":
            cfg["MaxPlayers"] = int(ask_value("人数上限", cfg.get("MaxPlayers", 16)))
            check(1 <= cfg["MaxPlayers"] <= 256, "人数上限应为 1 至 256")
        elif choice == "5":
            cfg["SaveUploadSlots"] = int(ask_value("同时上传人数", cfg.get("SaveUploadSlots", 1)))
            check(1 <= cfg["SaveUploadSlots"] <= 256, "同时上传人数应为 1 至 256")
            print("同时上传", cfg["SaveUploadSlots"], "人；网页可在线调整，无需重启。")
        print("游戏", address(cfg["BindAddress"], cfg["Port"]), safe_text(cfg.get("ServerName", "")),
              "人数上限", cfg.get("MaxPlayers", 16))
    if cfg == before:
        print("配置未变化。")
        return
    validate_config(cfg)
    restart = active()
    prompt = "保存并重启服务？在线玩家会短暂断开" if restart else "保存设置并保持停服？"
    if input(prompt + " [y/N] > ").strip().lower() in ("y", "yes"):
        with locked():
            apply_config(before, cfg, restart)
    else:
        print("未保存。")


@contextmanager
def locked():
    with (ROOT / ".lock").open("a") as lock:
        fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        yield


def journal():
    # Older versions included a generated credential in one startup line.
    result = subprocess.run(["journalctl", "-u", NAME, "--no-pager", "-n", "80"],
                            check=True, capture_output=True, text=True)
    for line in result.stdout.splitlines():
        if "初始密码" not in line:
            print(line)


def menu():
    while True:
        if sys.stdout.isatty() and os.environ.get("TERM") not in ("", "dumb", None):
            print("\033[2J\033[H", end="")
        summary()
        print("\n 服务管理\n  1  " + ("停止服务" if active() else "启动服务") + "       2  重启服务       3  运行日志")
        print("\n 服务器设置\n  4  游戏服务       5  网页面板       6  配置路径")
        print("\n 版本维护\n  7  在线更新       8  离线更新       9  下载加速\n 10  回退程序\n\n  0  退出")
        pick = input("\n选择 [0] > ").strip()
        if pick in ("", "0"):
            return
        try:
            if pick in ("4", "5"):
                edit_config(pick == "5")
            else:
                options = {"1": "stop" if active() else "start", "2": "restart", "3": "logs", "6": "config",
                           "7": "update", "8": "update", "9": "source", "10": "rollback"}
                check(pick in options, "无效选择")
                job = argparse.Namespace(command=options[pick], mode=None, file=None, sha256=None, source=None)
                if pick == "8":
                    job.file = input("离线包路径 > ").strip()
                    check(job.file, "未指定文件")
                if pick == "9":
                    job.mode = ask_source()
                if job.command in ("stop", "restart", "update", "rollback") and active():
                    if input("操作可能断开在线玩家，继续？ [y/N] > ").strip().lower() not in ("y", "yes"):
                        continue
                execute(job)
                if job.command in ("update", "rollback"):
                    os.dup2(sys.stdin.fileno(), 0)
                    os.execv(str(BIN), [str(BIN)])
        except (OSError, ValueError, RuntimeError, KeyError, IndexError, SyntaxError, tarfile.TarError,
                subprocess.CalledProcessError, getpass.GetPassWarning) as error:
            print("操作未完成：" + str(error))
        input("\n按回车返回主菜单 ")


def main():
    parser = argparse.ArgumentParser(prog="rimsphere", description="星环共境 Linux x64 服务管理")
    parser.add_argument("command", nargs="?", choices=["install", "update", "source", "version", "config",
                        "menu", "panel", "game", "start", "stop", "restart", "status", "logs", "rollback"])
    parser.add_argument("mode", nargs="?", help="source direct | fast | custom | https://mirror.example/")
    parser.add_argument("--file", help="本地 Linux x64 CLI 压缩包，可附带同名 .sha256 文件")
    parser.add_argument("--sha256", help="手动指定本地包的 SHA-256")
    parser.add_argument("--source", help="安装或更新使用 direct、fast 或自定义 HTTPS 前缀")
    args = parser.parse_args()
    check(sys.version_info >= (3, 9) and platform.system() == "Linux" and platform.machine() == "x86_64",
          "需要 Linux x86_64 和 Python 3.9+")
    check(os.geteuid() == 0, "请使用 sudo 运行")
    check(Path("/run/systemd/system").is_dir() and shutil.which("systemctl"), "需要正在运行的 systemd")
    os.umask(0o022)
    if not args.command:
        args.command = "menu" if (ROOT / "current").is_symlink() else "install"
        if (args.command == "install" and not args.source and not args.file and sys.stdin.isatty()
                and not (SCRIPT and any(SCRIPT.parent.glob("RimSphere-Server-CLI-v*-linux-x64.tar.gz")))):
            args.source = ask_source()
    execute(args)


def execute(args):
    cmd = args.command
    check(not args.mode or cmd == "source", "多余的参数")
    check(cmd in ("install", "update") or not (args.file or args.source or args.sha256), "安装参数只适用于 install 或 update")
    if cmd == "install":
        ROOT.mkdir(mode=0o755, exist_ok=True)
    else:
        managed()
    check(not ROOT.is_symlink() and ROOT.stat().st_uid == 0 and not ROOT.stat().st_mode & 0o022,
          "程序目录必须由 root 管理且其他用户不可写")
    if cmd == "menu":
        return menu()
    if cmd in ("panel", "game"):
        summary()
        return edit_config(cmd == "panel")
    with locked():
        if cmd in ("install", "update"):
            install(args)
        elif cmd == "rollback":
            previous = ROOT / "previous"
            check(previous.is_symlink() and previous.resolve().parent == ROOT and (previous / "VERSION").is_file(),
                  "没有可回退的程序")
            activate(previous.resolve())
        elif cmd == "source":
            if args.mode:
                (ROOT / "source").write_text(source(args.mode) + "\n")
            print("当前下载源", saved_source())
        elif cmd == "version":
            print("RimSphere", (ROOT / "current/VERSION").read_text().strip())
        elif cmd == "logs":
            journal()
        elif cmd == "config":
            print("配置文件", DATA / "server.json", "\n修改后执行 sudo rimsphere restart")
        elif cmd == "status":
            summary()
        else:
            service(cmd, NAME)
            if cmd != "stop":
                running()
            print("服务已停止" if cmd == "stop" else "服务运行中")


if __name__ == "__main__":
    try:
        main()
    except (OSError, ValueError, RuntimeError, KeyError, IndexError, EOFError, SyntaxError, tarfile.TarError,
            subprocess.CalledProcessError, KeyboardInterrupt, getpass.GetPassWarning) as error:
        sys.exit("操作未完成：" + str(error))
RIMSPHERE_PY
