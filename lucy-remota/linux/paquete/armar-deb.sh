#!/usr/bin/env bash
# Arma LucyRemota-Linux-v<versión>.deb a partir del programa ya compilado.
# Uso: armar-deb.sh <carpeta con lucy-remota compilado> <versión> <carpeta de salida>
set -euo pipefail
BIN="$1"; VER="$2"; OUT="$3"
AQUI="$(cd "$(dirname "$0")" && pwd)"
R="$(mktemp -d)/lucy-remota_${VER}_amd64"

install -d "$R/DEBIAN" "$R/opt/lucy-remota" "$R/usr/bin" "$R/usr/share/applications" \
  "$R/etc/xdg/autostart" "$R/usr/share/icons/hicolor/256x256/apps"
# El programa con todo lo suyo (.NET incluido: no hace falta instalarlo aparte).
cp -a "$BIN/." "$R/opt/lucy-remota/"
chmod 755 "$R/opt/lucy-remota/lucy-remota"
install -m 644 "$AQUI/lucy-remota.png" "$R/opt/lucy-remota/lucy-remota.png"
install -m 644 "$AQUI/lucy-remota.png" "$R/usr/share/icons/hicolor/256x256/apps/lucy-remota.png"
ln -s /opt/lucy-remota/lucy-remota "$R/usr/bin/lucy-remota"

# Menú: abre la ventana de Lucy (la misma que en Windows).
cat > "$R/usr/share/applications/lucy-remota.desktop" <<EOF
[Desktop Entry]
Type=Application
Name=Lucy Remota
Comment=Tu asistente por voz y el receptor de órdenes del teléfono
Exec=lucy-remota
Icon=lucy-remota
Terminal=false
Categories=Utility;
Keywords=Lucy;asistente;voz;
EOF

# Al iniciar sesión: arranca escondida, escuchando y esperando al teléfono.
cat > "$R/etc/xdg/autostart/lucy-remota.desktop" <<EOF
[Desktop Entry]
Type=Application
Name=Lucy Remota
Exec=lucy-remota --minimizada
Icon=lucy-remota
Terminal=false
X-GNOME-Autostart-enabled=true
NoDisplay=true
EOF

KB=$(du -sk "$R" | cut -f1)
cat > "$R/DEBIAN/control" <<EOF
Package: lucy-remota
Version: $VER
Section: utils
Priority: optional
Architecture: amd64
Maintainer: SaraAssistant <noreply@users.noreply.github.com>
Installed-Size: $KB
Depends: libwebkit2gtk-4.1-0, libgtk-3-0, libnotify4, libx11-6, libicu76 | libicu74 | libicu72 | libicu71 | libicu70, libssl3 | libssl3t64, xdg-utils, alsa-utils
Recommends: pulseaudio-utils | pipewire-bin, xdotool, wmctrl, playerctl, libnotify-bin, brightnessctl, adb
Suggests: ydotool, grim
Description: Lucy Remota: asistente por voz para Linux
 El mismo programa que Lucy Remota para Windows: escucha cuando le decís
 «Lucy», abre programas y juegos por su nombre, maneja la música, archivos,
 Word, volumen, pantalla, mouse y teclado, bloquea y apaga, y recibe las
 órdenes del teléfono con Lucy Remota.
EOF

cat > "$R/DEBIAN/postinst" <<'EOF'
#!/bin/sh
set -e
command -v gtk-update-icon-cache >/dev/null 2>&1 && gtk-update-icon-cache -q /usr/share/icons/hicolor || true
command -v update-desktop-database >/dev/null 2>&1 && update-desktop-database -q || true
exit 0
EOF
chmod 755 "$R/DEBIAN/postinst"

# Al desinstalar: cierra la Lucy que esté corriendo (los datos de cada usuario quedan en su carpeta).
cat > "$R/DEBIAN/prerm" <<'EOF'
#!/bin/sh
pkill -TERM -x lucy-remota 2>/dev/null || true
exit 0
EOF
chmod 755 "$R/DEBIAN/prerm"

mkdir -p "$OUT"
dpkg-deb -Zxz --root-owner-group --build "$R" "$OUT/LucyRemota-Linux-v$VER.deb"
ls -la "$OUT/LucyRemota-Linux-v$VER.deb"
