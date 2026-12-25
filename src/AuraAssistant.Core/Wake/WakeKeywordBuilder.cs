using System.Reflection;
using System.Text;

namespace AuraAssistant.Core;

/// <summary>
/// 把任意中文唤醒词转换成 sherpa-onnx KWS 需要的 ppinyin 音素关键词文件。
/// 音素表由 tools/gen_pinyin_table.py 调用 sherpa_onnx.text2token(tokens_type='ppinyin') 预先生成并内嵌在程序集里。
/// 多音字取常用读音；如果个别名字读不准，可以手工编辑 data/keywords.txt 并在设置里点“重新加载唤醒”。
/// </summary>
public static class WakeKeywordBuilder
{
    public static readonly string[] BuiltinKeywords =
    {
        "小豆同学", "你好小豆", "小爱同学", "小艺小艺", "小米小米", "你好问问"
    };

    private static readonly Lazy<Dictionary<char, string>> Table = new(LoadTable);

    private static Dictionary<char, string> LoadTable()
    {
        var dict = new Dictionary<char, string>(22000);
        var asm = typeof(WakeKeywordBuilder).Assembly;
        using var stream = asm.GetManifestResourceStream("AuraAssistant.Core.Resources.pinyin_ppinyin.txt");
        if (stream == null) return dict;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            if (line.Length < 3) continue;
            int tab = line.IndexOf('\t');
            if (tab != 1) continue;
            var tokens = line[(tab + 1)..].Trim();
            if (tokens.Length == 0) continue;
            dict[line[0]] = tokens;
        }
        return dict;
    }

    /// <summary>把单个唤醒词转换为一行 keywords.txt 内容，例如「x iǎo d òu t óng x ué @小豆同学」。</summary>
    public static bool TryBuildLine(string? word, out string line, out string error)
    {
        line = string.Empty;
        error = string.Empty;
        var w = (word ?? string.Empty).Trim();
        if (w.Length == 0)
        {
            error = "唤醒词为空";
            return false;
        }
        if (w.Length > 12)
        {
            error = $"唤醒词「{w}」太长（最多 12 个字）";
            return false;
        }
        var parts = new List<string>();
        foreach (char c in w)
        {
            if (char.IsWhiteSpace(c)) continue;
            if (c > 127 && !char.IsLetterOrDigit(c))
            {
                // 标点、表情等：跳过
                continue;
            }
            if (c < 128)
            {
                // 唤醒模型音素表是中文拼音，不支持英文单词
                error = $"唤醒词「{w}」包含暂不支持的英文或符号「{c}」，请使用中文唤醒词";
                return false;
            }
            if (!Table.Value.TryGetValue(c, out var tok))
            {
                error = $"无法识别唤醒词「{w}」中的字「{c}」（该字不在常用字表里）";
                return false;
            }
            parts.Add(tok);
        }
        if (parts.Count == 0)
        {
            error = "唤醒词里没有可识别的中文";
            return false;
        }
        line = string.Join(" ", parts) + " @" + w;
        return true;
    }

    /// <summary>收集生效的唤醒词列表（去重）：主唤醒词 + 自定义唤醒词 + 可选内置词。</summary>
    public static List<string> CollectWords(AppConfig cfg, out List<string> skipped)
    {
        skipped = new List<string>();
        var ordered = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? raw)
        {
            var w = (raw ?? string.Empty).Trim();
            if (w.Length == 0 || !seen.Add(w)) return;
            ordered.Add(w);
        }

        Add(cfg.Wake.Keyword);
        foreach (var w in cfg.Wake.CustomKeywords) Add(w);
        if (cfg.Wake.IncludeBuiltinKeywords)
            foreach (var w in BuiltinKeywords) Add(w);
        return ordered;
    }

    /// <summary>生成完整的 keywords.txt 文本；无法合成音素的词会放进 skipped。</summary>
    public static string BuildFileContents(AppConfig cfg, out List<string> written, out List<string> skipped)
    {
        written = new List<string>();
        skipped = new List<string>();
        var sb = new StringBuilder();
        foreach (var w in CollectWords(cfg, out _))
        {
            if (TryBuildLine(w, out var line, out var error))
            {
                sb.Append(line).Append('\n');
                written.Add(w);
            }
            else
            {
                skipped.Add(w + "（" + error + "）");
            }
        }
        return sb.ToString();
    }
}