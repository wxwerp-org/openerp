#!/bin/bash
# OpenERP 在 WSL 里的开发运行脚本，由 run.ps1 调用（也可以手动执行）。
# 用法：wsl-dev.sh <源码目录（WSL 路径）> <up|restart|stop|status>
#   up       已在运行就只同步文件（前端热更新）；没运行就编译并启动
#   restart  同步 → 编译检查 → 停止 → 启动 → 等待就绪（改了后端后用）
#   stop     停止
#   status   打印当前状态
# 端口固定：前端 5390、后端 5201、Aspire 控制台 17000（见 OpenERP.AppHost/AppHost.cs 的 DevPorts）。
# 注意：不要加 --isolated，加了会随机端口并隔离数据，地址就会变。
set -u
SRC=${1:?缺少源码目录}
ACTION=${2:-up}
DEST="$HOME/openerp"
WEB=https://localhost:5390
API=https://localhost:5201
DASH=https://localhost:17000

export DOTNET_ROOT="$HOME/.dotnet"
export PATH="$HOME/.local/bin:$HOME/.dotnet:$HOME/.dotnet/tools:$HOME/.local/node/bin:$PATH"
export DOTNET_CLI_TELEMETRY_OPTOUT=1

code() { curl -sk -o /dev/null -w '%{http_code}' --max-time 4 "$1" 2>/dev/null; }
healthy() { [ "$(code "$WEB/")" = 200 ] && [ "$(code "$API/health")" = 200 ]; }

report() {
  echo "web:       $WEB  ($(code "$WEB/"))"
  echo "api:       $API  ($(code "$API/health"))"
  echo "dashboard: $DASH  ($(code "$DASH/"))"
}

sync() {
  mkdir -p "$DEST"
  rsync -a --delete --exclude '.git' --exclude 'node_modules' --exclude 'bin' --exclude 'obj' \
    --exclude 'temp' --exclude '.local' --exclude '.openerp' "$SRC/" "$DEST/" || { echo "FAIL 同步文件失败"; exit 1; }
  echo "已同步源码到 $DEST"
}

build_check() {
  echo "编译检查……"
  cd "$DEST" || exit 1
  if ! dotnet build OpenERP.Api -v q 2>&1 | grep -E "error|Build succeeded" | sort -u | tail -5 | grep -q "Build succeeded"; then
    dotnet build OpenERP.Api -v q 2>&1 | grep -E "error" | sort -u | head -10
    echo "FAIL 后端编译失败，请先修复上面的错误"; exit 2
  fi
}

start_app() {
  cd "$DEST" || exit 1
  aspire stop >/dev/null 2>&1
  aspire start >/dev/null 2>&1 || { echo "FAIL aspire start 失败（请确认 Docker 在 WSL 里可用）"; exit 3; }
  echo "等待服务就绪（首次可能要几分钟）……"
  for i in $(seq 1 120); do
    healthy && return 0
    sleep 4
  done
  echo "FAIL 等待超时，服务没有就绪；可在 WSL 里执行 aspire describe / aspire logs api 查看"; exit 4
}

case "$ACTION" in
  status)
    if healthy; then echo "RUNNING"; else echo "STOPPED"; fi
    report
    ;;
  stop)
    cd "$DEST" 2>/dev/null && aspire stop 2>&1 | tail -2
    echo "STOPPED"
    ;;
  up)
    sync
    if healthy; then
      echo "已在运行：前端改动会热更新；改了后端请用 restart。"
    else
      build_check; start_app
    fi
    echo "READY"; report
    ;;
  restart)
    sync; build_check; start_app
    echo "READY"; report
    ;;
  *)
    echo "未知操作：$ACTION（可用：up / restart / stop / status）"; exit 64
    ;;
esac
