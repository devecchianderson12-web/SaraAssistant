/* Anillo de Lucy: la burbuja de siempre (un anillo en arte ASCII que gira en 3D, fucsia → dorado,
 * con «L U C Y» abajo), llevada al formato de los visuales. Late con la voz. */
(function () {
  "use strict";
  var RAMPA = " .,-~:;=!*#$@";
  var DOS_PI = Math.PI * 2;
  var TUBO = 1, ANILLO = 2;

  function mezcla(a, b, k) { return Math.round(a + (b - a) * k); }

  function criar() {
    var filas = 40;
    var prof = new Float32Array(filas * filas);
    var luz = new Float32Array(filas * filas);
    var tono = new Float32Array(filas * filas);
    var nivelSuave = 0;

    function color(t, alfa, desvio) {
      var k = 0.5 + 0.5 * Math.sin(t * 0.9 + (desvio || 0) * 3);
      return "rgba(" + mezcla(255, 255, k) + "," + mezcla(46, 180, k) + "," + mezcla(166, 46, k) + "," + alfa.toFixed(3) + ")";
    }

    function desenhar(ctx, q) {
      var t = q.t || 0;
      var estado = q.estado || "idle";
      var energia = estado === "listening" ? 1 : estado === "speaking" ? 0.9 : estado === "thinking" ? 0.75 : estado === "offline" ? 0.2 : 0.4;
      var voz = estado === "speaking" ? Math.max(q.nivel || 0, 0.35 + 0.25 * Math.sin(t * 9) * Math.sin(t * 3.3)) : (q.nivel || 0);
      nivelSuave += (voz - nivelSuave) * 0.25;
      var pulso = Math.max(0, Math.min(1, nivelSuave * energia));
      filas = q.previa ? 28 : 40;
      var radio = Math.min(q.w, q.h) * 0.36;
      if (!(radio > 0)) return;
      var r = radio * (1 + pulso * 0.16 + 0.015 * Math.sin(t * 2.2));
      var cx = q.x + q.w / 2, cy = q.y + q.h / 2 - r * 0.12;

      var g = ctx.createRadialGradient(cx, cy, 0, cx, cy, r * 1.5);
      g.addColorStop(0, color(t, (50 + 120 * pulso + 40 * energia) / 255));
      g.addColorStop(1, "rgba(0,0,0,0)");
      ctx.fillStyle = g;
      ctx.beginPath(); ctx.arc(cx, cy, r * 1.5, 0, DOS_PI); ctx.fill();

      var n = filas * filas;
      for (var z0 = 0; z0 < n; z0++) prof[z0] = 0;
      var A = t * (0.55 + 1.1 * energia + 1.4 * pulso), B = t * (0.3 + 0.6 * energia);
      var cA = Math.cos(A), sA = Math.sin(A), cB = Math.cos(B), sB = Math.sin(B);
      var k2 = 5, k1 = filas * k2 * 3 / (8 * (TUBO + ANILLO));
      for (var th = 0; th < DOS_PI; th += 0.11) {
        var ct = Math.cos(th), st = Math.sin(th);
        for (var ph = 0; ph < DOS_PI; ph += 0.045) {
          var cp = Math.cos(ph), sp = Math.sin(ph);
          var ccx = ANILLO + TUBO * ct, ccy = TUBO * st;
          var x = ccx * (cB * cp + sA * sB * sp) - ccy * cA * sB;
          var y = ccx * (sB * cp - sA * cB * sp) + ccy * cA * cB;
          var ooz = 1 / (k2 + cA * ccx * sp + ccy * sA);
          var col = Math.floor(filas / 2 + k1 * ooz * x), fil = Math.floor(filas / 2 - k1 * ooz * y);
          if (col >= 0 && col < filas && fil >= 0 && fil < filas) {
            var i = fil * filas + col;
            if (ooz > prof[i]) {
              prof[i] = ooz;
              luz[i] = cp * ct * sB - cA * ct * sp - sA * st + cB * (cA * st - ct * sA * sp);
              tono[i] = ph / DOS_PI;
            }
          }
        }
      }
      var celda = 2 * r / filas;
      ctx.font = "bold " + (celda * 1.25).toFixed(1) + "px Consolas, 'Cascadia Mono', monospace";
      ctx.textAlign = "center";
      ctx.textBaseline = "middle";
      var tenue = 0.5 + 0.5 * energia;
      for (var f = 0; f < filas; f++) {
        for (var c = 0; c < filas; c++) {
          var j = f * filas + c;
          if (prof[j] === 0) continue;
          var onda = pulso * (0.5 + 0.5 * Math.sin(tono[j] * 18 - t * 10));
          var v = Math.max(0, Math.min(1, (Math.max(0, luz[j]) / 1.42) * 0.8 + 0.2 + onda * 0.45)) * tenue;
          var ind = Math.max(1, Math.min(RAMPA.length - 1, Math.floor(v * (RAMPA.length - 1))));
          ctx.fillStyle = estado === "offline" ? "rgba(255,92,122," + (0.35 + 0.65 * v).toFixed(3) + ")" : color(t, (90 + 165 * v) / 255, tono[j]);
          ctx.fillText(RAMPA[ind], cx + ((c + 0.5) / filas * 2 - 1) * r, cy + ((f + 0.5) / filas * 2 - 1) * r);
        }
      }
      ctx.font = "bold " + (r * 0.26).toFixed(1) + "px Consolas, 'Cascadia Mono', monospace";
      ctx.shadowColor = color(t, 0.8);
      ctx.shadowBlur = r * 0.08;
      ctx.fillStyle = color(t + 1.5, (170 + 85 * energia) / 255);
      ctx.fillText((window.LucyNombre || "Lucy").toUpperCase().split("").join(" "), cx, cy + r * 1.12);
      ctx.shadowBlur = 0;
    }

    return { desenhar: desenhar };
  }

  window.LucyVisuales.registrar({
    id: "anillo",
    nome: "Anillo de Lucy",
    descricao: "La burbuja de siempre: un anillo de letras que gira, fucsia y dorado.",
    paleta: "lucy",
    hud: false,
    criar: criar,
  });
})();
