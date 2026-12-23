#!/usr/bin/env bash
#
# 校验 --ops 写链报告是否包含全部关键输出（Windows / ubuntu / macOS 共用）。
#
# 用法:
#   scripts/check-ops-report.sh <ops 报告路径>
#
# 统一抽成脚本,避免 Windows 作业与跨平台作业各维护一份断言后发生漂移。
#
set -euo pipefail

report="${1:-}"
if [ -z "$report" ] || [ ! -f "$report" ]; then
    echo "用法: $0 <ops 报告路径>" >&2
    exit 2
fi

patterns=(
    '-> clips=1 (delta=1)'
    'export all: ok=True'
    'backup: ok=True'
    'rename: ok=True'
    'delete: ok=True'
    'rebuild: ok=True'
    'clear: ok=True'
    'exit backup: Backups/OnExit 份数=1(期望 1)'
    'duplicate-key import check: ok=True'
    'reimport into empty check: ok=True'
    'import KM2 db: ok=True'
    'km2 reimport check: ok=True'
)

missing=0
for pattern in "${patterns[@]}"; do
    # `--` 是必须的:第一条模式以 `->` 开头,grep 会把它当成选项(unknown option -- >)。
    if ! grep -qF -- "$pattern" "$report"; then
        echo "::error::--ops 报告里缺少预期输出: $pattern" >&2
        missing=1
    fi
done

if [ "$missing" -ne 0 ]; then
    exit 1
fi

echo "--ops 报告校验通过(12 条写链断言全部命中)"
