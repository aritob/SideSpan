#!/usr/bin/env bash
set -euo pipefail

# Builds release macOS SideSpan-<VERSION>-x86_64.dmg with /Applications symlink,
# first-launch instructions, GPL-3.0 LICENSE, and THIRD_PARTY_NOTICES.md.
SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/../../.." && pwd)"
cd "$REPO_ROOT"

VERSION_FILE="$REPO_ROOT/VERSION"
SIDESPAN_VERSION="$(tr -d '[:space:]' < "$VERSION_FILE")"
[ -n "$SIDESPAN_VERSION" ] || { echo "ERROR: empty VERSION" >&2; exit 1; }

echo "=== 1. Building release SideSpan.app v${SIDESPAN_VERSION} ==="
bash "$REPO_ROOT/src/macos/build-app.sh" release

APP_DIR="$REPO_ROOT/src/macos/build/SideSpan.app"
[ -d "$APP_DIR" ] || { echo "ERROR: missing $APP_DIR" >&2; exit 1; }
[ -f "$APP_DIR/Contents/Resources/AppIcon.icns" ] || { echo "ERROR: missing AppIcon.icns" >&2; exit 1; }

STAGING_DIR="$REPO_ROOT/.local/tmp/dmg-staging"
OUT_DIR="$REPO_ROOT/dist"
DMG_PATH="$OUT_DIR/SideSpan-${SIDESPAN_VERSION}-x86_64.dmg"

rm -rf "$STAGING_DIR"
mkdir -p "$STAGING_DIR" "$OUT_DIR"

echo "=== 2. Assembling DMG contents ==="
ditto "$APP_DIR" "$STAGING_DIR/SideSpan.app"
ln -s /Applications "$STAGING_DIR/Applications"

cp "$REPO_ROOT/LICENSE" "$STAGING_DIR/LICENSE"
cp "$REPO_ROOT/THIRD_PARTY_NOTICES.md" "$STAGING_DIR/THIRD_PARTY_NOTICES.md"

cat > "$STAGING_DIR/首次打开说明.txt" << EOF
SideSpan v${SIDESPAN_VERSION} (macOS) 安装与首次打开说明
==================================================

1. 安装方式
   - 将 SideSpan.app 拖到右侧的 Applications 快捷方式中完成安装。
   - 如果当前账户不是管理员，可拖入「个人目录/Applications」（~/Applications）运行，无需管理员权限。

2. 首次打开（macOS 13 Gatekeeper 放行）
   - 本开源首发版本采用本地 ad-hoc 签名，未接入付费公证。
   - 首次直接双击如提示“无法验证开发者”，请在 Finder 中【右键点击 SideSpan.app → 打开】，
     在弹窗中再次点击【打开】放行一次即可；之后均可正常双击启动。

3. 本地网络权限
   - 首次启动时请允许访问本地网络（用于直连千兆网线 mDNS 自动发现 Windows 主机）。

4. 常用快捷键（全屏扩展屏状态下）
   - Ctrl + Opt + Shift + Q：断开扩展屏并返回状态窗
   - Ctrl + Opt + Shift + R：刷新解码画面 / 强制关键帧
   - Ctrl + Opt + Shift + S：开关性能统计 HUD（FPS / 延迟 / 编码）

5. 许可证
   - 本软件基于 GNU General Public License v3.0 (GPL-3.0) 开源，详见同目录 LICENSE 与 THIRD_PARTY_NOTICES.md。
EOF

echo "=== 3. Creating compressed UDZO DMG ==="
rm -f "$DMG_PATH"
/usr/bin/hdiutil create \
  -volname "SideSpan ${SIDESPAN_VERSION}" \
  -srcfolder "$STAGING_DIR" \
  -ov \
  -format UDZO \
  "$DMG_PATH"

echo "=== 4. SHA-256 checksum ==="
shasum -a 256 "$DMG_PATH"
ls -lh "$DMG_PATH"
rm -rf "$STAGING_DIR"
echo "=== DMG Build OK: $DMG_PATH ==="
