#!/usr/bin/env bash
# Escribe la descripción del release SaraAssistant con dos secciones: «Móviles» y «PC».
# GitHub no deja renombrar «Assets» ni agregar pestañas, así que las secciones van en la descripción,
# con un enlace directo a cada archivo. Uso: notas-release.sh <tag> <repo>
set -e
TAG="$1"; REPO="$2"
LISTA=$(gh api "repos/$REPO/releases/tags/$TAG" -q '.assets[] | .name + " " + .browser_download_url')
item() { # $1 = patrón, $2 = texto
  echo "$LISTA" | grep -E "^$1 " | while read -r n u; do echo "- **$2**: [$n]($u)"; done
}
{
  echo "## 📱 Móviles (Android)"
  echo
  item 'SaraAssistant-.*\.apk' 'Sara'
  item 'LucyRemota-v.*\.apk' 'Lucy Remota (teléfono)'
  echo
  echo "## 💻 PC"
  echo
  item 'LucyRemota-v.*\.exe' 'Lucy para Windows'
  item 'LucyRemota-Linux-.*\.deb' 'Lucy para Linux (Ubuntu, Debian, Mint…)'
  echo
  echo "En Linux: \`sudo apt install ./LucyRemota-Linux-…deb\` y después abrí «Lucy Remota» desde el menú."
  echo
  echo "_La lista «Assets» de abajo tiene los mismos archivos (GitHub no deja cambiarle el nombre)._"
} > notas.md
gh release edit "$TAG" -R "$REPO" --title "SaraAssistant" --notes-file notas.md
