namespace LucyRemota.Core.Commands;

/// <summary>Un programa que se puede abrir: nombre visible, id para abrirlo y de dónde salió.</summary>
public sealed record ProgramHit(string Name, string Id, string Kind, int Score);

/// <summary>
/// Buscador de programas como el de Google o el de Windows: a medida que se escribe (o se dicta)
/// va filtrando. Orden: igual &gt; empieza con &gt; una palabra empieza con &gt; iniciales («vsc» →
/// Visual Studio Code) &gt; contiene &gt; letras en orden &gt; parecido (errores de dictado).
/// </summary>
public static class ProgramSearch
{
    /// <summary>Puntaje desde el que se abre directo (por debajo sólo se sugiere).</summary>
    public const int OpenThreshold = 400;

    public static int Score(string query, string name, string? file = null)
    {
        var q = NameMatcher.Normalize(query);
        var n = NameMatcher.Normalize(name);
        if (q.Length == 0 || n.Length == 0) return 0;
        var best = ScoreOne(q, n);
        if (file != null)
        {
            var f = NameMatcher.Normalize(Path.GetFileNameWithoutExtension(file));
            if (f.Length > 0) best = Math.Max(best, ScoreOne(q, f) - 60);
        }
        return best;
    }

    static int ScoreOne(string q, string n)
    {
        if (n == q) return 1000;
        var qc = q.Replace(" ", "");
        var nc = n.Replace(" ", "");
        if (nc == qc) return 980;
        var words = n.Split(' ');
        var qt = q.Split(' ');
        if (n.StartsWith(q, StringComparison.Ordinal)) return 900 - Math.Min(100, n.Length - q.Length);
        if (qt.Length == 1 && words.Any(w => w.StartsWith(q, StringComparison.Ordinal))) return 820 - Math.Min(100, n.Length - q.Length);
        if (qt.Length > 1 && PrefixesInOrder(qt, words)) return 780 - Math.Min(100, n.Length - q.Length);
        if (qc.Length >= 2 && words.Length >= 2 && Initials(words).StartsWith(qc, StringComparison.Ordinal)) return 720;
        if (qc.Length >= 2 && nc.Contains(qc, StringComparison.Ordinal)) return 640 - Math.Min(100, nc.Length - qc.Length);
        // Errores de dictado («fotochop» → Photoshop): parecido palabra por palabra.
        var fuzzy = NameMatcher.Score(q, n);
        var prefixFuzzy = qc.Length >= 4 ? Similarity(qc, nc[..Math.Min(nc.Length, qc.Length)]) : 0;
        var f = Math.Max(fuzzy, prefixFuzzy * 0.9);
        if (f >= 0.72) return (int)(f * 600);
        // Letras en orden, empezando por el comienzo de una palabra («ptshp» → Photoshop).
        if (qc.Length >= 3 && words.Any(w => w.Length > 0 && w[0] == qc[0] && Subsequence(qc, string.Concat(words.SkipWhile(x => x != w)))))
            return 380 - Math.Min(100, nc.Length - qc.Length);
        return f >= 0.6 ? (int)(f * 500) : 0;
    }

    static string Initials(string[] words) => string.Concat(words.Where(w => w.Length > 0).Select(w => w[0]));

    static bool PrefixesInOrder(string[] qt, string[] words)
    {
        var i = 0;
        foreach (var w in words)
            if (i < qt.Length && w.StartsWith(qt[i], StringComparison.Ordinal)) i++;
        return i == qt.Length;
    }

    static bool Subsequence(string q, string n)
    {
        var i = 0;
        foreach (var c in n) if (i < q.Length && c == q[i]) i++;
        return i == q.Length;
    }

    static double Similarity(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0) return 0;
        var prev = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) prev[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            var cur = new int[b.Length + 1];
            cur[0] = i;
            for (var j = 1; j <= b.Length; j++)
                cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            prev = cur;
        }
        return 1.0 - (double)prev[b.Length] / Math.Max(a.Length, b.Length);
    }

    /// <summary>
    /// Los mejores [limit] para lo escrito hasta ahora. [boost]: puntos extra (programas del menú
    /// Inicio, los que más se abren). Incluye los sinónimos («navegador» → Chrome, Edge…).
    /// </summary>
    public static List<ProgramHit> Search<T>(string query, IEnumerable<T> items, Func<T, string> name, Func<T, string> id, Func<T, string> kind,
        Func<T, string?>? file = null, Func<T, int>? boost = null, int limit = 8)
    {
        var variants = new List<string> { query };
        var q = NameMatcher.Normalize(query);
        if (NameMatcher.Synonyms.TryGetValue(q, out var syn)) variants.AddRange(syn);
        var items2 = items as IList<T> ?? items.ToList();
        var ranked = Rank(variants);
        // Si con lo pedido no aparece nada seguro, se prueba el grupo al revés: «notepad» (el nombre
        // de Windows) encuentra el editor de Linux. Sólo entonces: «firefox» no tiene que abrir Chrome.
        if (ranked.Count == 0 || ranked[0].score < OpenThreshold)
        {
            var more = NameMatcher.Synonyms.Where(g => g.Value.Any(v => NameMatcher.Normalize(v) == q))
                .SelectMany(g => g.Value.Prepend(g.Key)).Except(variants).ToList();
            if (more.Count > 0)
            {
                var wider = Rank(variants.Concat(more).ToList());
                if (wider.Count > 0 && (ranked.Count == 0 || wider[0].score > ranked[0].score)) ranked = wider;
            }
        }
        List<(T item, int score)> Rank(List<string> vs) => items2
            .Select(i =>
            {
                var s = vs.Max(v => Score(v, name(i), file?.Invoke(i)));
                return (item: i, score: s > 0 ? s + (boost?.Invoke(i) ?? 0) : 0);
            })
            .Where(x => x.score > 0)
            .OrderByDescending(x => x.score).ThenBy(x => name(x.item).Length)
            .ToList();
        if (ranked.Count == 0) return [];
        // Lo que queda muy por debajo del mejor es ruido (como hace el buscador de Windows).
        var floor = ranked[0].score / 2;
        return ranked
            .Where(x => x.score >= floor)
            .DistinctBy(x => NameMatcher.Normalize(name(x.item)))
            .Take(limit)
            .Select(x => new ProgramHit(name(x.item), id(x.item), kind(x.item), x.score))
            .ToList();
    }
}
