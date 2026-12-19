using System.Globalization;

namespace Haa.Core.Formation;

public sealed record FormulaEvalResult(
    bool IsValid,
    double Score,
    string Error,
    IReadOnlySet<string> UsedVariables);

/// <summary>
/// Safe recursive-descent arithmetic evaluator for custom support ranking formulas
/// (e.g. "0.4 * HP + 0.6 * ATK", "ATK + 500 * ARLV", "max(HP, ATK)").
/// Unified semantics with Python support_rules.eval_score_expression:
/// - Shared 23-entry case-insensitive alias table (including underscore aliases:
///   AR_Lv, SA_Lv, S_A_Lv, is_friend). Dotted identifiers like S.A.Lv are rejected.
/// - Binary operators: +, -, *, /, % (Python floored modulo).
/// - Division and modulo by zero (and non-finite results) are rejected.
/// - Functions: min/max require >= 2 args; abs requires exactly 1 arg.
/// </summary>
public static class SupportFormulaEvaluator
{
    public const string VariableLegend =
        "HP(生命) / ATK(攻击) / LV(等级) / SKL(技能) / SA(神器) / ARLV(AR等级) / SHP(种子HP) / SATK(种子ATK) / SLV(种子等级) / SSKL(种子技能) / FRD(战友1或0)";

    // Keep 100% identical to Python support_rules._VAR_ALIASES (23 entries).
    private static readonly Dictionary<string, string> VariableAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["hp"] = "HP",
        ["atk"] = "ATK",
        ["lv"] = "Level",
        ["level"] = "Level",
        ["skl"] = "Skill",
        ["skill"] = "Skill",
        ["sa"] = "S.A.Lv",
        ["sal"] = "S.A.Lv",
        ["salv"] = "S.A.Lv",
        ["sa_lv"] = "S.A.Lv",
        ["s_a_lv"] = "S.A.Lv",
        ["arlv"] = "AR_Lv",
        ["ar_lv"] = "AR_Lv",
        ["slv"] = "SLevel",
        ["slevel"] = "SLevel",
        ["sskl"] = "SSkill",
        ["sskill"] = "SSkill",
        ["shp"] = "SHP",
        ["satk"] = "SATK",
        ["frd"] = "is_friend",
        ["friend"] = "is_friend",
        ["isfriend"] = "is_friend",
        ["is_friend"] = "is_friend",
    };

    public static IReadOnlyDictionary<string, string> Aliases => VariableAliases;

    public static readonly IReadOnlyDictionary<string, double> SampleStats = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
    {
        ["Level"] = 80,
        ["Skill"] = 100,
        ["S.A.Lv"] = 21,
        ["HP"] = 9000,
        ["ATK"] = 8000,
        ["AR_Lv"] = 50,
        ["SLevel"] = 10,
        ["SSkill"] = 10,
        ["SHP"] = 1000,
        ["SATK"] = 1000,
        ["is_friend"] = 1,
    };

    public static FormulaEvalResult Evaluate(string? expression, IReadOnlyDictionary<string, double>? stats = null)
    {
        var expr = (expression ?? "").Trim();
        if (string.IsNullOrEmpty(expr))
            return new FormulaEvalResult(false, 0, "公式不能为空", new HashSet<string>());

        var values = stats ?? SampleStats;
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var parser = new Parser(expr, values, used);
            var score = parser.ParseExpression();
            parser.EnsureEnd();
            if (!double.IsFinite(score))
                return new FormulaEvalResult(false, 0, "公式结果无效", used);
            return new FormulaEvalResult(true, score == 0.0 ? 0.0 : score, "", used);
        }
        catch (FormatException ex)
        {
            return new FormulaEvalResult(false, 0, ex.Message, used);
        }
    }

    private sealed class Parser
    {
        private readonly string _s;
        private readonly IReadOnlyDictionary<string, double> _values;
        private readonly HashSet<string> _used;
        private int _pos;

        public Parser(string s, IReadOnlyDictionary<string, double> values, HashSet<string> used)
        {
            _s = s;
            _values = values;
            _used = used;
        }

        public void EnsureEnd()
        {
            SkipWs();
            if (_pos < _s.Length)
                throw new FormatException($"多余字符: '{_s[_pos..]}'");
        }

        public double ParseExpression()
        {
            var left = ParseTerm();
            while (true)
            {
                SkipWs();
                if (Match('+')) left += ParseTerm();
                else if (Match('-')) left -= ParseTerm();
                else break;
            }
            return left;
        }

        private double ParseTerm()
        {
            var left = ParseUnary();
            while (true)
            {
                SkipWs();
                if (Match('*')) left *= ParseUnary();
                else if (Match('/'))
                {
                    var right = ParseUnary();
                    if (right == 0.0)
                        throw new FormatException("除数不能为零");
                    left /= right;
                }
                else if (Match('%'))
                {
                    var right = ParseUnary();
                    if (right == 0.0)
                        throw new FormatException("取模除数不能为零");
                    left = FloorModulo(left, right);
                }
                else break;
            }
            return left;
        }

        private static double FloorModulo(double a, double b)
        {
            // Match Python's floored modulo semantics (sign follows divisor b).
            var r = a % b;
            if (r != 0.0 && (r < 0.0) != (b < 0.0))
                r += b;
            return r == 0.0 ? 0.0 : r;
        }

        private double ParseUnary()
        {
            SkipWs();
            if (Match('+')) return ParseUnary();
            if (Match('-')) return -ParseUnary();
            return ParsePrimary();
        }

        private double ParsePrimary()
        {
            SkipWs();
            if (_pos >= _s.Length)
                throw new FormatException("公式不完整");

            if (Match('('))
            {
                var v = ParseExpression();
                SkipWs();
                if (!Match(')'))
                    throw new FormatException("缺少右括号 ')'");
                return v;
            }

            if (char.IsDigit(_s[_pos]) || _s[_pos] == '.')
                return ParseNumber();

            if (char.IsLetter(_s[_pos]) || _s[_pos] == '_')
                return ParseIdentifierOrCall();

            throw new FormatException($"无法识别的字符: '{_s[_pos]}'");
        }

        private double ParseNumber()
        {
            var start = _pos;
            var hasDot = false;
            while (_pos < _s.Length)
            {
                var ch = _s[_pos];
                if (char.IsDigit(ch)) _pos++;
                else if (ch == '.' && !hasDot)
                {
                    hasDot = true;
                    _pos++;
                }
                else break;
            }
            var token = _s[start.._pos];
            if (!double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var val))
                throw new FormatException($"无效数字: '{token}'");
            return val;
        }

        private double ParseIdentifierOrCall()
        {
            var start = _pos;
            while (_pos < _s.Length && (char.IsLetterOrDigit(_s[_pos]) || _s[_pos] == '_'))
                _pos++;
            var ident = _s[start.._pos];
            SkipWs();

            if (_pos < _s.Length && _s[_pos] == '.')
                throw new FormatException("变量名禁止包含 '.'，请使用标准别名（如 SA / SA_Lv / S_A_Lv / AR_Lv / ARLV）");

            if (Match('('))
            {
                var args = new List<double>();
                SkipWs();
                if (!Match(')'))
                {
                    while (true)
                    {
                        args.Add(ParseExpression());
                        SkipWs();
                        if (Match(',')) continue;
                        if (Match(')')) break;
                        throw new FormatException($"函数 {ident} 缺少右括号 ')'");
                    }
                }

                return ident.ToLowerInvariant() switch
                {
                    "min" when args.Count >= 2 => args.Min(),
                    "min" => throw new FormatException($"函数 {ident} 至少需要 2 个参数"),
                    "max" when args.Count >= 2 => args.Max(),
                    "max" => throw new FormatException($"函数 {ident} 至少需要 2 个参数"),
                    "abs" when args.Count == 1 => Math.Abs(args[0]),
                    "abs" => throw new FormatException($"函数 {ident} 需要且仅需要 1 个参数"),
                    _ => throw new FormatException($"不支持的函数: {ident}（仅支持 min / max / abs）"),
                };
            }

            if (!VariableAliases.TryGetValue(ident, out var canonical))
                throw new FormatException($"未知变量: {ident}（可用: HP, ATK, LV, SKL, SA, ARLV, SHP, SATK, SLV, SSKL, FRD；兼容 AR_Lv / SA_Lv / S_A_Lv / is_friend）");

            _used.Add(canonical);
            return _values.TryGetValue(canonical, out var num) ? num : 0.0;
        }

        private void SkipWs()
        {
            while (_pos < _s.Length && char.IsWhiteSpace(_s[_pos])) _pos++;
        }

        private bool Match(char expected)
        {
            if (_pos < _s.Length && _s[_pos] == expected)
            {
                _pos++;
                return true;
            }
            return false;
        }
    }
}
