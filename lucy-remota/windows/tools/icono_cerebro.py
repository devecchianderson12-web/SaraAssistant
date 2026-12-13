"""Logo de Lucy PC: un cerebro visto desde arriba hecho con letras ASCII (fucsia, violeta y dorado).

Uso: python3 icono_cerebro.py salida.ico [vista.png]
Necesita Pillow y una fuente monoespaciada (DejaVu Sans Mono o JetBrains Mono).
"""
import math
import sys

from PIL import Image, ImageDraw, ImageFilter, ImageFont

RAMP = " .:-=+*#%@"
FUCSIA, VIOLETA, DORADO = (255, 46, 166), (150, 95, 255), (255, 180, 46)
FONDO = (16, 10, 28)
FUENTES = [
    "/usr/share/fonts/truetype/jetbrains-mono/JetBrainsMono-Bold.ttf",
    "/usr/share/fonts/truetype/dejavu/DejaVuSansMono-Bold.ttf",
    "C:/Windows/Fonts/consolab.ttf",
]


def fuente(size):
    for f in FUENTES:
        try:
            return ImageFont.truetype(f, size)
        except OSError:
            pass
    return ImageFont.load_default()


def mezcla(a, b, k):
    return tuple(int(a[i] + (b[i] - a[i]) * k) for i in range(3))


def cerebro(x, y, cols=40):
    """Intensidad 0..1 en (x, y) de -1..1 (y negativo = frente). 0 fuera del cerebro."""
    # Contorno: óvalo algo más ancho atrás, con los dos hemisferios redondeados.
    ancho = 0.80 + 0.08 * y
    lado = abs(x)
    d = (lado / ancho) ** 2 + (y / 0.95) ** 2
    if d > 1:
        return 0.0
    # Cisura central (entre hemisferios): un surco oscuro que se abre adelante y atrás.
    if lado < 0.05 + 0.03 * abs(y) ** 3:
        return 0.08
    # Circunvoluciones: anillos ondulados alrededor del centro de cada hemisferio (como surcos).
    s = 1 if x > 0 else -1
    lx, ly = (lado - 0.42) * 1.25, y * 0.95
    r = math.hypot(lx, ly)
    ang = math.atan2(ly, lx)
    onda = math.sin(r * 17 + 2.2 * math.sin(ang * 3 + s) + 1.1 * math.sin(ang * 7 - 2 * s))
    surco = (0.5 + 0.5 * onda) ** 1.6
    borde = 1 - d ** 4  # se oscurece justo en el contorno (volumen)
    if d > (0.80 if cols < 20 else 0.88):
        return 0.95  # contorno marcado: se ve la forma del cerebro
    return max(0.1, min(1.0, (0.15 + 0.85 * surco) * (0.55 + 0.45 * borde)))


def capa(size, cols, con_nombre):
    """Dibuja el logo a [size] px con [cols] columnas de letras."""
    img = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    d = ImageDraw.Draw(img)
    m = size * 0.02
    d.ellipse([m, m, size - m, size - m], fill=FONDO + (255,))
    # Brillo detrás del cerebro.
    glow = Image.new("RGBA", (size, size), (0, 0, 0, 0))
    ImageDraw.Draw(glow).ellipse([size * 0.22, size * 0.18, size * 0.78, size * 0.74], fill=VIOLETA + (55,))
    img.alpha_composite(glow.filter(ImageFilter.GaussianBlur(size * 0.09)))

    area = size * (0.66 if con_nombre else 0.74)
    top = size * (0.10 if con_nombre else 0.13)
    celda = area / cols
    f = fuente(max(6, int(celda * 1.15)))
    filas = int(cols * 1.0)
    d = ImageDraw.Draw(img)
    for r in range(filas):
        for c in range(cols):
            x = (c + 0.5) / cols * 2 - 1
            y = (r + 0.5) / filas * 2 - 1
            v = cerebro(x, y * 1.02, cols)
            if v <= 0:
                continue
            ch = RAMP[min(len(RAMP) - 1, int(v * (len(RAMP) - 1) + 0.5))]
            if ch == " ":
                continue
            # Frente fucsia → centro violeta → nuca dorada.
            k = (y + 1) / 2
            col = mezcla(FUCSIA, VIOLETA, k * 2) if k < 0.5 else mezcla(VIOLETA, DORADO, (k - 0.5) * 2)
            col = mezcla((70, 35, 100), col, 0.7 + 0.3 * v)
            px = (size - area) / 2 + c * celda + celda / 2
            py = top + r * celda + celda / 2
            d.text((px, py), ch, font=f, fill=col + (255,), anchor="mm")
    if con_nombre:
        fn = fuente(int(size * 0.085))
        d.text((size / 2, size * 0.86), "L U C Y", font=fn, fill=DORADO + (255,), anchor="mm")
    return img


def main():
    salida = sys.argv[1] if len(sys.argv) > 1 else "lucy-remota.ico"
    # Se dibuja grande y se achica (más prolijo); menos letras en los tamaños chicos.
    planes = {256: (40, True), 128: (30, True), 64: (20, False), 48: (16, False), 32: (13, False), 24: (11, False), 16: (9, False)}
    capas = []
    for s, (cols, nombre) in planes.items():
        grande = capa(1024, cols, nombre)
        capas.append(grande.resize((s, s), Image.LANCZOS))
    capas[0].save(salida, format="ICO", sizes=[(c.width, c.height) for c in capas], append_images=capas[1:])
    if len(sys.argv) > 2:
        capas[0].save(sys.argv[2])


if __name__ == "__main__":
    main()
