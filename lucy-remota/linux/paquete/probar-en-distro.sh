#!/usr/bin/env bash
# Instala el .deb en una distro limpia (contenedor), como lo haría la persona, y prueba Lucy entera
# con una pantalla virtual: autoprueba completa + captura de la ventana + desinstalar.
# Uso: probar-en-distro.sh <imagen, ej. debian:bookworm> <archivo .deb> <carpeta de resultados>
set -euo pipefail
IMG="$1"; DEB="$(realpath "$2")"; OUT="$(realpath -m "$3")"
mkdir -p "$OUT"
EXTRA=()
# Detrás de un proxy (como en la compilación local) se lo pasa al contenedor.
if [ -n "${HTTPS_PROXY:-${https_proxy:-}}" ]; then
  EXTRA+=(--network host -e "https_proxy=${HTTPS_PROXY:-$https_proxy}")
  [ -f /root/.ccr/ca-bundle.crt ] && EXTRA+=(-v /root/.ccr/ca-bundle.crt:/ca.crt)
fi
docker run --rm "${EXTRA[@]}" -v "$DEB:/lucy.deb:ro" -v "$OUT:/out" "$IMG" bash -c '
  set -e
  export DEBIAN_FRONTEND=noninteractive
  [ -f /ca.crt ] && echo "Acquire::https::CAInfo \"/ca.crt\";" > /etc/apt/apt.conf.d/9ca
  apt-get update -qq >/dev/null
  # Ubuntu de escritorio ya trae Firefox (como snap, que en un contenedor no se puede instalar): se simula.
  if grep -q "^ID=ubuntu" /etc/os-release; then
    apt-get install -y -qq --no-install-recommends equivs >/dev/null 2>&1
    printf "Package: firefox\nVersion: 999\nArchitecture: all\nDescription: simula el Firefox de Ubuntu de escritorio\n" > /tmp/ff
    (cd /tmp && equivs-build ff >/dev/null 2>&1 && dpkg -i firefox_999_all.deb >/dev/null)
  fi
  apt-get install -y -qq /lucy.deb > /out/instalar.txt 2>&1 || { tail -30 /out/instalar.txt; exit 1; }
  # Un editor de texto como el de cualquier escritorio (para «abrí el bloc de notas»).
  apt-get install -y -qq xvfb xauth imagemagick mousepad >/dev/null 2>&1
  . /etc/os-release; echo "Sistema: $PRETTY_NAME · glibc $(ldd --version | head -1 | grep -o "[0-9.]*$")" | tee /out/sistema.txt
  lucy-remota --version
  # Todo lo que Lucy usa tiene que haber quedado instalado con el .deb, sin pasos aparte.
  FALTAN=""
  for c in xdotool wmctrl playerctl pactl parecord pacat paplay arecord aplay amixer xrandr xset brightnessctl \
           trash-put locate adb ydotool notify-send dbus-send pkexec sudo xdg-open xdg-user-dirs-update; do
    command -v "$c" >/dev/null 2>&1 || FALTAN="$FALTAN $c"
  done
  command -v i3lock >/dev/null || command -v xscreensaver-command >/dev/null || command -v light-locker-command >/dev/null || FALTAN="$FALTAN (bloqueo)"
  command -v gnome-screenshot >/dev/null || command -v spectacle >/dev/null || command -v grim >/dev/null || FALTAN="$FALTAN (captura en Wayland)"
  [ -f /etc/udev/rules.d/70-lucy-remota-uinput.rules ] || FALTAN="$FALTAN (regla de uinput)"
  [ -f /etc/sudoers.d/lucy-remota ] && visudo -cqf /etc/sudoers.d/lucy-remota || FALTAN="$FALTAN (regla de apagado)"
  if [ -n "$FALTAN" ]; then echo "Faltan:$FALTAN"; exit 1; fi
  echo "Todo lo necesario quedó instalado"
  test -f /usr/share/applications/lucy-remota.desktop && test -f /etc/xdg/autostart/lucy-remota.desktop
  useradd -m prueba && mkdir -p /home/prueba/Documentos /home/prueba/Escritorio && chown -R prueba /home/prueba
  Xvfb :5 -screen 0 1280x800x24 >/dev/null 2>&1 & sleep 2
  export DISPLAY=:5
  timeout 900 su prueba -c "DISPLAY=:5 lucy-remota --autoprueba /tmp/autoprueba" > /out/autoprueba.txt 2>&1 || R=$?
  cp -r /tmp/autoprueba/. /out/ 2>/dev/null || true
  tail -4 /out/autoprueba.txt
  cp /home/prueba/.local/share/LucyRemota/registro.txt /out/ 2>/dev/null || true
  # Si algo falló, lo último del registro de Lucy (qué entendió y qué hizo) a la vista.
  [ "${R:-0}" = 0 ] || { grep -a "FALLA" /out/autoprueba.txt || true; tail -60 /out/registro.txt 2>/dev/null; }
  # La ventana de verdad, para ver que se ve igual que en Windows.
  su prueba -c "DISPLAY=:5 timeout 25 lucy-remota" > /out/ventana.txt 2>&1 &
  V=$!; sleep 15
  import -window root /out/ventana.png || true
  wait $V || true
  apt-get remove -y -qq lucy-remota >/dev/null
  test ! -e /usr/bin/lucy-remota && test ! -e /opt/lucy-remota/lucy-remota
  echo "desinstalada bien"
  exit ${R:-0}'
