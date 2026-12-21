#!/usr/bin/env bash
# build-linux-appimage.sh — 在 Linux 上构建 AIChat 图形版 AppImage
# 用法: bash scripts/build-linux-appimage.sh
# 依赖: dotnet SDK 8（本机安装或 build-env/.dotnet），appimagetool（首次自动下载）
set -euo pipefail

REPO_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
BUILDS_DIR="$REPO_DIR/../builds/linux"
PUBLISH_DIR="$BUILDS_DIR/publish"
APPDIR="$BUILDS_DIR/AIChat.AppDir"

echo "== 发布 linux-x64 =="
dotnet publish "$REPO_DIR/linux/AIChat.Linux/AIChat.Linux.csproj" \
  -c Release -r linux-x64 --self-contained true \
  -o "$PUBLISH_DIR" -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=false

echo "== 组装 AppDir =="
rm -rf "$APPDIR"
mkdir -p "$APPDIR/usr/bin" "$APPDIR/usr/share/applications" "$APPDIR/usr/share/icons/hicolor/256x256/apps"
cp -r "$PUBLISH_DIR"/. "$APPDIR/usr/bin/"
cp "$REPO_DIR/assets/AI.png" "$APPDIR/usr/share/icons/hicolor/256x256/apps/aichat.png" 2>/dev/null || true
cp "$APPDIR/usr/bin/aichat-gui" "$APPDIR/AppRun" 2>/dev/null || true
chmod +x "$APPDIR/AppRun"

cat > "$APPDIR/usr/share/applications/aichat.desktop" <<'EOF'
[Desktop Entry]
Name=AIChat
Comment=AIChat cross-platform agent host
Exec=AppRun
Icon=aichat
Type=Application
Categories=Utility;
EOF

cat > "$APPDIR/aichat.desktop" <<'EOF'
[Desktop Entry]
Name=AIChat
Exec=AppRun
Icon=aichat
Type=Application
Categories=Utility;
EOF

echo "== 下载 appimagetool（如无） =="
APPIMAGETOOL="$BUILDS_DIR/appimagetool-x86_64.AppImage"
if [ ! -x "$APPIMAGETOOL" ]; then
  curl -L -o "$APPIMAGETOOL" \
    "https://github.com/AppImage/AppImageKit/releases/download/continuous/appimagetool-x86_64.AppImage"
  chmod +x "$APPIMAGETOOL"
fi

echo "== 生成 AppImage =="
ARCH=x86_64 "$APPIMAGETOOL" "$APPDIR" "$BUILDS_DIR/AIChat-x86_64.AppImage"
echo "完成: $BUILDS_DIR/AIChat-x86_64.AppImage"
