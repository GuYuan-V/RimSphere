#!/usr/bin/env bash
# Bootstrap the published Linux CLI directly, without a GitHub API request.
set -euo pipefail
export PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin:$PATH
action=${1:-install}
source_mode=${2:-direct}
version=0.1.9
digest=404b8c62224256d6f08c4bddcafbc2e5827e80dd9a858ad1caf59369ee67afd2
asset="RimSphere-Server-CLI-v$version-linux-x64.tar.gz"
url="https://github.com/GuYuan-V/RimSphere/releases/download/v$version/$asset"

usage() { echo '用法：bash install.sh [install|update|verify] [direct|fast]' >&2; exit 2; }
[[ $# -le 2 ]] || usage
case "$source_mode" in
    direct) ;;
    fast) url="https://gh-proxy.com/$url" ;;
    *) usage ;;
esac
case "$action" in
    verify) ;;
    install|update)
        [[ $(uname -sm) == "Linux x86_64" && -d /run/systemd/system ]] || {
            echo '需要已启动 systemd 的 Linux x86-64。' >&2; exit 1; }
        [[ $EUID == 0 ]] || { echo '请使用 sudo 运行安装或升级。' >&2; exit 1; }
        if [[ $action == update ]]; then
            current=/opt/rimsphere/current/VERSION
            [[ -f $current ]] || { echo '未找到托管安装。' >&2; exit 1; }
            case "$(<"$current")" in
                6.33|6.34|6.35|0.1.0|0.1.1|0.1.2|0.1.3|0.1.3.1|0.1.4|0.1.5|0.1.6|0.1.7|0.1.8) ;;
                "$version") echo "已安装 v$version"; exit 0 ;;
                *) echo '请使用 sudo rimsphere update 更新，避免意外降级。' >&2; exit 1 ;;
            esac
        fi ;;
    *) usage ;;
esac

work=$(mktemp -d /tmp/rimsphere-setup.XXXXXXXX)
trap 'rm -f -- "$work/$asset" "$work/rimsphere.sh"; rmdir -- "$work"' EXIT
cd "$work"
echo "下载并校验 RimSphere v$version ($source_mode)"
curl -fSL --proto '=https' --proto-redir '=https' --connect-timeout 15 --retry 2 "$url" -o "$asset"
printf '%s  %s\n' "$digest" "$asset" | sha256sum -c -
tar -xOzf "$asset" RimSphere-Server/rimsphere.sh > rimsphere.sh
bash -n rimsphere.sh
if [[ $action != verify ]]; then
    bash "$work/rimsphere.sh" "$action" --source "$source_mode" --file "$work/$asset" --sha256 "$digest"
fi
