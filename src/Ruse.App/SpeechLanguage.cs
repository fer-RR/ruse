namespace Ruse.App;

/// <summary>Small, dependency-free language hints for TTS model selection.</summary>
internal static class SpeechLanguage
{
    public const string Auto = "auto";

    public static readonly (string Code, string Label)[] Options =
    {
        (Auto, "Auto"),
        ("en", "English"),
        ("pt", "Português (Brasil)"),
        ("es", "Español"),
        ("fr", "Français"),
        ("de", "Deutsch"),
        ("it", "Italiano"),
        ("ja", "日本語"),
        ("ko", "한국어"),
        ("zh", "简体中文"),
    };

    private static readonly HashSet<string> Supertonic = new(StringComparer.Ordinal)
    {
        "ar", "bg", "cs", "da", "de", "el", "en", "es", "et", "fi", "fr", "hi", "hr",
        "hu", "id", "it", "ja", "ko", "lt", "lv", "nl", "pl", "pt", "ro", "ru", "sk",
        "sl", "sv", "tr", "uk", "vi",
    };

    private static readonly HashSet<string> KokoroSharp = new(StringComparer.Ordinal)
    {
        "en", "es", "fr", "hi", "it", "ja", "pt", "zh",
    };

    public static string Normalize(string? code)
    {
        string value = (code ?? "").Trim().ToLowerInvariant();
        if (value.Length == 0 || value == Auto) return Auto;
        int separator = value.IndexOf('-');
        if (separator > 0) value = value[..separator];
        if (value == "pt") return "pt";
        if (value == "zh") return "zh";
        return value;
    }

    public static bool IsSupported(string? family, string? language)
    {
        string code = Normalize(language);
        if (code == Auto) return true;
        return family switch
        {
            "supertonic" => Supertonic.Contains(code),
            "kokoro-sharp" => KokoroSharp.Contains(code),
            "piper" => code == "en",
            "kokoro" => code is "en" or "zh",
            "pocket" => code == "en",
            "kitten" => code == "en",
            _ => false,
        };
    }

    public static List<string> SupportedFor(string? family) =>
        Options
            .Select(option => option.Code)
            .Where(code => code != Auto && IsSupported(family, code))
            .ToList();

    public static string Detect(string text, string fallback = "en")
    {
        if (string.IsNullOrWhiteSpace(text)) return Normalize(fallback);

        bool kana = false;
        bool hangul = false;
        bool han = false;
        foreach (char c in text)
        {
            if ((c >= '\u3040' && c <= '\u30FF')) kana = true;
            else if (c >= '\uAC00' && c <= '\uD7AF') hangul = true;
            else if (c >= '\u4E00' && c <= '\u9FFF') han = true;
        }

        if (kana) return "ja";
        if (hangul) return "ko";
        if (han) return "zh";

        string lower = text.ToLowerInvariant();
        int pt = Score(lower, "ãõç", new[]
        {
            "não", "você", "está", "para", "com", "uma", "ção", "obrigado", "obrigada",
            "olá", "muito", "bom", "dia", "tudo", "bem", "sim", "sou", "meu", "minha",
            "aqui", "agora", "hoje", "também", "então", "porque", "mais", "como",
            "quando", "onde", "quem", "qual", "oi",
        });
        int es = Score(lower, "ñ¿¡", new[] { "que", "para", "con", "una", "los", "las", "está", "muy", "gracias", "hola" });
        int fr = Score(lower, "àèêëîïôûùœ", new[] { "le", "la", "les", "des", "une", "est", "vous", "bonjour", "merci", "avec" });
        int de = Score(lower, "äöüß", new[] { "der", "die", "und", "ist", "nicht", "danke", "hallo", "ein", "eine" });
        int it = Score(lower, "", new[] { "che", "per", "con", "una", "sono", "grazie", "ciao", "questo", "della" });
        int en = Score(lower, "", new[] { "the", "and", "is", "you", "this", "that", "hello", "thanks", "with", "what" });

        int best = Math.Max(Math.Max(Math.Max(pt, es), Math.Max(fr, de)), Math.Max(it, en));
        if (best <= 0) return Normalize(fallback);
        if (best == pt) return "pt";
        if (best == es) return "es";
        if (best == fr) return "fr";
        if (best == de) return "de";
        if (best == it) return "it";
        if (best == en) return "en";
        return Normalize(fallback);
    }

    private static int Score(string text, string characters, string[] words)
    {
        int score = 0;
        foreach (char c in characters)
        {
            if (text.Contains(c)) score += 2;
        }

        var tokens = new HashSet<string>(StringComparer.Ordinal);
        int start = -1;
        for (int i = 0; i <= text.Length; i++)
        {
            bool letter = i < text.Length && char.IsLetter(text[i]);
            if (letter && start < 0)
            {
                start = i;
            }
            else if (!letter && start >= 0)
            {
                tokens.Add(text[start..i]);
                start = -1;
            }
        }

        foreach (string word in words)
        {
            if (tokens.Contains(word)) score++;
        }

        return score;
    }
}
