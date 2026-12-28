#!/usr/bin/env bash
set -e
export PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin
command -v python3 >/dev/null || { echo '需要 Python 3.9 或更高版本' >&2; exit 1; }
# Reserve stdin for the menu. The program itself can also arrive via a pipe.
exec python3 -I - "${BASH_SOURCE[0]:-}" "$@" 3<&0 <<'RIMSPHERE_PY'
"""RimSphere Linux x64 installer and service manager. Bash + Python standard library."""
import argparse
import fcntl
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
                if listening(pid, int(config["Port"])):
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


def install(args):
    initial = args.command == "install"
    if initial:
        check(not any(os.path.lexists(p) for p in (UNIT, BIN, DATA, ROOT / "current"))
              and not service("cat", NAME, quiet=True), "已有同名服务、命令或数据，拒绝覆盖。升级请用 update")
        if not args.file and SCRIPT:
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
            if tuple(map(int, version.split("."))) <= tuple(map(int, installed.split("."))):
                print("已安装", installed, "未发现更新版本")
                return
        unpack(archive, work / "app", version)
        release = ROOT / ("v" + version + "-" + work.name)
        os.replace(work / "app", release)
    activate(release, initial)
    (ROOT / "source").write_text(mode + "\n")
    if initial:
        print("已安装。仅监听 127.0.0.1:25670，未开放网页面板。")
        print("修改", DATA / "server.json", "后运行 sudo rimsphere restart。管理菜单使用 sudo rimsphere。")


def main():
    parser = argparse.ArgumentParser(prog="rimsphere", description="星环共境 Linux x64 服务管理")
    parser.add_argument("command", nargs="?", choices=["install", "update", "source", "version", "config",
                        "menu", "start", "stop", "restart", "status", "logs", "rollback"])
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
        if args.command == "install" and not args.source and sys.stdin.isatty():
            args.source = ask_source()
    if args.command == "menu":
        managed()
        print("星环共境", (ROOT / "current/VERSION").read_text().strip(), "运行中" if active() else "已停止")
        print("1 状态   2 启动   3 停止   4 重启   5 日志\n6 在线更新   7 下载源   8 回退程序   9 配置路径   10 离线更新   0 退出")
        pick = input("> ").strip()
        if pick in ("", "0"):
            return
        check(pick in [str(i) for i in range(1, 11)], "无效选择")
        args.command = ["status", "start", "stop", "restart", "logs", "update",
                        "source", "rollback", "config", "update"][int(pick) - 1]
        if pick == "10":
            args.file = input("离线包路径 > ").strip()
            check(args.file, "未指定文件")
        if args.command == "source" or pick == "6":
            args.mode = ask_source()
            if pick == "6":
                args.source, args.mode = args.mode, None
    cmd = args.command
    check(not args.mode or cmd == "source", "多余的参数")
    check(cmd in ("install", "update") or not (args.file or args.source or args.sha256), "安装参数只适用于 install 或 update")
    if cmd == "install":
        ROOT.mkdir(mode=0o755, exist_ok=True)
    else:
        managed()
    check(not ROOT.is_symlink() and ROOT.stat().st_uid == 0 and not ROOT.stat().st_mode & 0o022,
          "程序目录必须由 root 管理且其他用户不可写")
    with (ROOT / ".lock").open("a") as lock:
        fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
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
            subprocess.run(["journalctl", "-u", NAME, "--no-pager", "-n", "80"], check=True)
        elif cmd == "config":
            print("配置文件", DATA / "server.json", "\n修改后执行 sudo rimsphere restart")
        elif cmd == "status":
            check(service("status", NAME, "--no-pager"), "服务未运行")
        else:
            service(cmd, NAME)
            if cmd != "stop":
                running()
            print("服务已停止" if cmd == "stop" else "服务运行中")


if __name__ == "__main__":
    try:
        main()
    except (OSError, ValueError, RuntimeError, KeyError, IndexError, EOFError, SyntaxError, tarfile.TarError,
            subprocess.CalledProcessError, KeyboardInterrupt) as error:
        sys.exit("操作未完成：" + str(error))
RIMSPHERE_PY
