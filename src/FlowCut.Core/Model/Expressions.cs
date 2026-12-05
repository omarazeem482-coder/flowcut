using System.Collections.Concurrent;
using System.Globalization;
using FlowCut.Core.Rendering;
using FlowCut.Core.Time;

namespace FlowCut.Core.Model;

/// <summary>
/// After-Effects-style expressions on any property, e.g. <c>wiggle(2, 30)</c>, <c>loopOut("pingpong")</c>,
/// <c>value + time * 90</c>, <c>layer("Logo").x + 200</c>. A small, safe language: numbers, strings,
/// + − * / %, comparisons, <c>a ? b : c</c>, and the functions listed in <see cref="FunctionNames"/>.
/// Errors fall back to the keyframed value; the message is available from <see cref="ErrorFor"/>.
/// </summary>
public static class Expressions
{
    /// <summary>The sequence used by <c>layer("Name")</c> links; set by the frame evaluator while it renders.</summary>
    [ThreadStatic] public static Sequence? CurrentSequence;
    [ThreadStatic] private static int _depth;

    private static readonly ConcurrentDictionary<string, Node> Cache = new();
    private static readonly ConcurrentDictionary<(Guid, string), string> Errors = new();

    public static readonly string[] FunctionNames =
    {
        "wiggle(freq, amount[, octaves, ampMult])", "loopOut(\"cycle\"|\"pingpong\"|\"offset\"|\"continue\")", "loopIn(…)",
        "valueAtTime(t)", "layer(\"Name\").x / .y / .scale / .rotation / .opacity", "prop(\"x\")",
        "linear(t, tMin, tMax, v1, v2)", "ease(…)", "easeIn(…)", "easeOut(…)", "clamp(v, lo, hi)",
        "sin cos tan asin acos atan atan2 abs min max round floor ceil sqrt pow exp log",
        "random(seed[, min, max])", "noise(x)", "degreesToRadians(d)", "radiansToDegrees(r)",
    };

    /// <summary>Variables: value, time (clip seconds), comptime (timeline seconds), duration, PI, E.</summary>
    public static string? ErrorFor(Guid clipId, string prop) => Errors.TryGetValue((clipId, prop), out var e) ? e : null;

    /// <summary>Checks an expression without running it. Returns null when it parses.</summary>
    public static string? Validate(string expr)
    {
        try { Parse(expr); return null; }
        catch (ExprException e) { return e.Message; }
    }

    public static double Evaluate(Clip c, string prop, string expr, long lt)
    {
        double keyed = Animation.KeyedValue(c, prop, lt);
        if (_depth > 8) return keyed; // links that point back at each other
        _depth++;
        try
        {
            var node = Cache.GetOrAdd(expr, Parse);
            var r = node.Eval(new Ctx(c, prop, lt, keyed));
            double v = r is double d ? d : throw new ExprException("The expression must give a number.");
            if (double.IsNaN(v) || double.IsInfinity(v)) throw new ExprException("The result isn't a number (divide by zero?).");
            Errors.TryRemove((c.Id, prop), out _);
            return v;
        }
        catch (NoContext) { return keyed; } // e.g. the Inspector showing a value: not an error in the expression
        catch (ExprException e)
        {
            Errors[(c.Id, prop)] = e.Message;
            return keyed;
        }
        finally { _depth--; }
    }

    public class ExprException(string message) : Exception(message);
    private sealed class NoContext() : ExprException("No sequence");

    private sealed record Ctx(Clip Clip, string Prop, long Lt, double Value)
    {
        public double Time => Flicks.ToSeconds(Lt);
    }

    // ---------------------------------------------------------------- parser

    private abstract record Node { public abstract object Eval(Ctx c); }
    private sealed record Num(double V) : Node { public override object Eval(Ctx c) => V; }
    private sealed record Str(string V) : Node { public override object Eval(Ctx c) => V; }
    private sealed record Var(string Name) : Node
    {
        public override object Eval(Ctx c) => Name switch
        {
            "value" => c.Value,
            "time" => c.Time,
            "comptime" => Flicks.ToSeconds(c.Clip.Start + c.Lt),
            "duration" => Flicks.ToSeconds(c.Clip.Duration),
            "PI" => Math.PI,
            "E" => Math.E,
            _ => throw new ExprException($"Unknown name '{Name}'."),
        };
    }
    private sealed record Unary(char Op, Node A) : Node
    {
        public override object Eval(Ctx c) => Op == '-' ? -D(A.Eval(c)) : (D(A.Eval(c)) == 0 ? 1.0 : 0.0);
    }
    private sealed record Bin(string Op, Node A, Node B) : Node
    {
        public override object Eval(Ctx c)
        {
            var a = A.Eval(c); var b = B.Eval(c);
            if (Op == "+" && (a is string || b is string)) return Convert.ToString(a, CultureInfo.InvariantCulture) + Convert.ToString(b, CultureInfo.InvariantCulture);
            double x = D(a), y = D(b);
            return Op switch
            {
                "+" => x + y, "-" => x - y, "*" => x * y, "/" => x / y, "%" => x % y,
                "<" => x < y ? 1.0 : 0.0, ">" => x > y ? 1.0 : 0.0, "<=" => x <= y ? 1.0 : 0.0, ">=" => x >= y ? 1.0 : 0.0,
                "==" => x == y ? 1.0 : 0.0, "!=" => x != y ? 1.0 : 0.0, "&&" => x != 0 && y != 0 ? 1.0 : 0.0, "||" => x != 0 || y != 0 ? 1.0 : 0.0,
                _ => throw new ExprException("Unknown operator " + Op),
            };
        }
    }
    private sealed record Cond(Node Test, Node A, Node B) : Node { public override object Eval(Ctx c) => D(Test.Eval(c)) != 0 ? A.Eval(c) : B.Eval(c); }
    private sealed record Member(Node Target, string Name) : Node
    {
        public override object Eval(Ctx c) => Target.Eval(c) is LayerRef l ? l.Get(Name) : throw new ExprException($"'.{Name}' only works on layer(\"…\").");
    }
    private sealed record Call(string Name, Node[] Args) : Node
    {
        public override object Eval(Ctx c) => Functions.Call(Name, Args, c);
    }

    private sealed record LayerRef(Clip Other, long Lt)
    {
        public object Get(string name)
        {
            string prop = name switch
            {
                "x" or "positionX" => Model.Prop.X, "y" or "positionY" => Model.Prop.Y, "scale" => Model.Prop.Scale,
                "rotation" => Model.Prop.Rotation, "opacity" => Model.Prop.Opacity, "volume" => Model.Prop.Volume,
                _ => throw new ExprException($"Layers have x, y, scale, rotation, opacity and volume, not '{name}'."),
            };
            return Animation.Value(Other, prop, Math.Clamp(Lt, 0, Math.Max(0, Other.Duration - 1)));
        }
    }

    private static double D(object o) => o switch
    {
        double d => d,
        string s => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : throw new ExprException($"\"{s}\" isn't a number."),
        _ => throw new ExprException("Expected a number."),
    };

    private static Node Parse(string src)
    {
        var p = new Parser(src);
        var n = p.Expr();
        p.SkipWs();
        if (!p.End) throw new ExprException($"Unexpected '{src[p.Pos]}' at position {p.Pos + 1}.");
        return n;
    }

    private sealed class Parser(string s)
    {
        public int Pos;
        public bool End => Pos >= s.Length;
        public void SkipWs()
        {
            while (!End)
            {
                if (char.IsWhiteSpace(s[Pos]) || s[Pos] == ';') Pos++;
                else if (s[Pos] == '/' && Pos + 1 < s.Length && s[Pos + 1] == '*') { int e = s.IndexOf("*/", Pos + 2, StringComparison.Ordinal); Pos = e < 0 ? s.Length : e + 2; }
                else if (s[Pos] == '/' && Pos + 1 < s.Length && s[Pos + 1] == '/') { int e = s.IndexOf('\n', Pos); Pos = e < 0 ? s.Length : e + 1; }
                else break;
            }
        }
        private bool Eat(string t) { SkipWs(); if (string.CompareOrdinal(s, Pos, t, 0, t.Length) == 0) { Pos += t.Length; return true; } return false; }
        private void Need(string t) { if (!Eat(t)) throw new ExprException($"Expected '{t}' at position {Pos + 1}."); }

        public Node Expr()
        {
            var test = Or();
            if (Eat("?")) { var a = Expr(); Need(":"); var b = Expr(); return new Cond(test, a, b); }
            return test;
        }
        private Node Or() { var a = And(); while (Eat("||")) a = new Bin("||", a, And()); return a; }
        private Node And() { var a = Cmp(); while (Eat("&&")) a = new Bin("&&", a, Cmp()); return a; }
        private Node Cmp()
        {
            var a = Add();
            foreach (var op in new[] { "<=", ">=", "==", "!=", "<", ">" })
                if (Eat(op)) return new Bin(op, a, Add());
            return a;
        }
        private Node Add()
        {
            var a = Mul();
            while (true)
            {
                if (Eat("+")) a = new Bin("+", a, Mul());
                else if (Eat("-")) a = new Bin("-", a, Mul());
                else return a;
            }
        }
        private Node Mul()
        {
            var a = Unary();
            while (true)
            {
                if (Eat("*")) a = new Bin("*", a, Unary());
                else if (Eat("/")) a = new Bin("/", a, Unary());
                else if (Eat("%")) a = new Bin("%", a, Unary());
                else return a;
            }
        }
        private Node Unary()
        {
            if (Eat("-")) return new Unary('-', Unary());
            if (Eat("+")) return Unary();
            if (Eat("!")) return new Unary('!', Unary());
            return Postfix();
        }
        private Node Postfix()
        {
            var n = Primary();
            while (Eat(".")) n = new Member(n, Ident() ?? throw new ExprException($"Expected a name after '.' at position {Pos + 1}."));
            return n;
        }
        private string? Ident()
        {
            SkipWs();
            int st = Pos;
            while (!End && (char.IsLetterOrDigit(s[Pos]) || s[Pos] == '_') && (Pos > st || char.IsLetter(s[Pos]) || s[Pos] == '_')) Pos++;
            return Pos > st ? s[st..Pos] : null;
        }
        private Node Primary()
        {
            SkipWs();
            if (End) throw new ExprException("The expression ends too early.");
            char ch = s[Pos];
            if (Eat("(")) { var e = Expr(); Need(")"); return e; }
            if (ch == '"' || ch == '\'')
            {
                int st = ++Pos;
                while (!End && s[Pos] != ch) Pos++;
                if (End) throw new ExprException("A text in quotes isn't closed.");
                return new Str(s[st..Pos++]);
            }
            if (char.IsDigit(ch) || ch == '.')
            {
                int st = Pos;
                while (!End && (char.IsDigit(s[Pos]) || s[Pos] == '.' || s[Pos] == 'e' && Pos + 1 < s.Length && (char.IsDigit(s[Pos + 1]) || s[Pos + 1] == '-'))) { if (s[Pos] == 'e') Pos++; Pos++; }
                if (!double.TryParse(s[st..Pos], NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) throw new ExprException($"Bad number '{s[st..Pos]}'.");
                return new Num(v);
            }
            var id = Ident() ?? throw new ExprException($"Unexpected '{ch}' at position {Pos + 1}.");
            if (id == "Math") { Need("."); id = Ident() ?? throw new ExprException("Expected a Math function."); } // Math.sin(…) like AE
            if (id == "thisComp") { Need("."); id = Ident() ?? ""; }                                              // thisComp.layer("…")
            if (Eat("("))
            {
                var args = new List<Node>();
                if (!Eat(")"))
                {
                    do args.Add(Expr()); while (Eat(","));
                    Need(")");
                }
                if (!Functions.Known.Contains(id)) throw new ExprException($"Unknown function '{id}'.");
                return new Call(id, args.ToArray());
            }
            return new Var(id);
        }
    }

    // ---------------------------------------------------------------- functions

    private static class Functions
    {
        public static readonly HashSet<string> Known = new()
        {
            "wiggle", "loopOut", "loopIn", "valueAtTime", "layer", "prop", "linear", "ease", "easeIn", "easeOut", "clamp",
            "sin", "cos", "tan", "asin", "acos", "atan", "atan2", "abs", "min", "max", "round", "floor", "ceil", "sqrt", "pow",
            "exp", "log", "random", "noise", "degreesToRadians", "radiansToDegrees",
        };

        public static object Call(string name, Node[] a, Ctx c)
        {
            double N(int i, double? def = null) => i < a.Length ? D(a[i].Eval(c)) : def ?? throw new ExprException($"{name}() needs more numbers.");
            string S(int i, string def) => i < a.Length && a[i].Eval(c) is string s ? s : def;
            switch (name)
            {
                case "sin": return Math.Sin(N(0));
                case "cos": return Math.Cos(N(0));
                case "tan": return Math.Tan(N(0));
                case "asin": return Math.Asin(N(0));
                case "acos": return Math.Acos(N(0));
                case "atan": return Math.Atan(N(0));
                case "atan2": return Math.Atan2(N(0), N(1));
                case "abs": return Math.Abs(N(0));
                case "min": return a.Select(x => D(x.Eval(c))).DefaultIfEmpty(0).Min();
                case "max": return a.Select(x => D(x.Eval(c))).DefaultIfEmpty(0).Max();
                case "round": return Math.Round(N(0), (int)N(1, 0), MidpointRounding.AwayFromZero);
                case "floor": return Math.Floor(N(0));
                case "ceil": return Math.Ceiling(N(0));
                case "sqrt": return Math.Sqrt(N(0));
                case "pow": return Math.Pow(N(0), N(1));
                case "exp": return Math.Exp(N(0));
                case "log": return Math.Log(N(0));
                case "clamp": return Math.Clamp(N(0), Math.Min(N(1), N(2)), Math.Max(N(1), N(2)));
                case "degreesToRadians": return N(0) * Math.PI / 180;
                case "radiansToDegrees": return N(0) * 180 / Math.PI;
                case "noise": return Noise.Smooth(N(0), 7);
                case "random":
                {
                    // Deterministic: the same seed gives the same number every frame (and on export).
                    double u = (Noise.Hash((long)(N(0, 0) * 1000) ^ c.Clip.Id.GetHashCode()) + 1) / 2;
                    return a.Length >= 3 ? N(1) + (N(2) - N(1)) * u : a.Length == 2 ? N(1) * u : u;
                }
                case "linear": case "ease": case "easeIn": case "easeOut":
                {
                    double t = N(0), t0 = N(1), t1 = N(2), v0 = N(3), v1 = N(4);
                    double u = t1 == t0 ? (t >= t1 ? 1 : 0) : Math.Clamp((t - t0) / (t1 - t0), 0, 1);
                    u = name switch { "ease" => Animation.Ease(EasingKind.EaseInOut, u), "easeIn" => Animation.Ease(EasingKind.EaseIn, u), "easeOut" => Animation.Ease(EasingKind.EaseOut, u), _ => u };
                    return v0 + (v1 - v0) * u;
                }
                case "wiggle":
                {
                    double freq = N(0), amp = N(1), oct = Math.Clamp(N(2, 1), 1, 6), mult = N(3, 0.5);
                    int seed = (c.Clip.Id.GetHashCode() * 31) ^ c.Prop.GetHashCode();
                    double sum = 0, norm = 0, w = 1, f = freq;
                    for (int o = 0; o < (int)oct; o++) { sum += Noise.Smooth(c.Time * f, seed + o * 101) * w; norm += w; w *= mult; f *= 2; }
                    return c.Value + amp * sum / Math.Max(1e-9, norm);
                }
                case "valueAtTime": return Animation.KeyedValue(c.Clip, c.Prop, Flicks.FromSeconds(N(0)));
                case "prop":
                {
                    var p = S(0, "");
                    var key = p switch { "x" => Prop.X, "y" => Prop.Y, "scale" => Prop.Scale, "rotation" => Prop.Rotation, "opacity" => Prop.Opacity, _ => p };
                    if (key == c.Prop) throw new ExprException("prop() can't read the property it's on.");
                    return Animation.Value(c.Clip, key, c.Lt);
                }
                case "layer":
                {
                    var nm = S(0, "");
                    var seq = CurrentSequence ?? throw new NoContext();
                    var other = seq.Tracks.SelectMany(t => t.Clips).FirstOrDefault(x => string.Equals(x.Name, nm, StringComparison.OrdinalIgnoreCase) && x.Id != c.Clip.Id)
                        ?? throw new ExprException($"No layer named \"{nm}\".");
                    return new LayerRef(other, c.Clip.Start + c.Lt - other.Start);
                }
                case "loopOut": case "loopIn": return Loop(name == "loopOut", S(0, "cycle"), c);
                default: throw new ExprException($"Unknown function '{name}'.");
            }
        }

        /// <summary>Repeats the keyframed animation after the last key (loopOut) or before the first (loopIn).</summary>
        private static double Loop(bool outward, string type, Ctx c)
        {
            if (!c.Clip.Keyframes.TryGetValue(c.Prop, out var keys) || keys.Count < 2) return c.Value;
            long a = keys[0].Time, b = keys[^1].Time, span = b - a;
            if (span <= 0) return c.Value;
            long t = c.Lt;
            if (outward ? t <= b : t >= a) return c.Value;
            long d = outward ? t - b : a - t;
            double va = keys[0].Value, vb = keys[^1].Value;
            switch (type)
            {
                case "pingpong":
                {
                    long n = d / span, r = d % span;
                    bool back = n % 2 == 0;
                    long lt = outward ? (back ? b - r : a + r) : (back ? a + r : b - r);
                    return Animation.KeyedValue(c.Clip, c.Prop, lt);
                }
                case "offset":
                {
                    long n = d / span + 1, r = d % span;
                    double delta = (vb - va) * (outward ? n : -n);
                    return Animation.KeyedValue(c.Clip, c.Prop, outward ? a + r : b - r) + delta;
                }
                case "continue":
                {
                    // Keep going at the speed of the last (or first) segment.
                    var k1 = outward ? keys[^2] : keys[0]; var k2 = outward ? keys[^1] : keys[1];
                    long step = Math.Max(1, Flicks.PerSecond / 100);
                    double v2 = Animation.KeyedValue(c.Clip, c.Prop, outward ? k2.Time : k1.Time);
                    double v1 = Animation.KeyedValue(c.Clip, c.Prop, outward ? k2.Time - step : k1.Time + step);
                    double slope = (v2 - v1) / step * (outward ? 1 : -1);
                    return outward ? v2 + slope * (t - k2.Time) : v2 - slope * (k1.Time - t);
                }
                default: // cycle
                {
                    long r = d % span;
                    return Animation.KeyedValue(c.Clip, c.Prop, outward ? a + r : b - r);
                }
            }
        }
    }
}
