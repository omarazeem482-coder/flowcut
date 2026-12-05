namespace FlowCut.Core.Audio;

/// <summary>
/// Built-in sound effects, synthesised by FlowCut itself (so there are no licences to worry about).
/// Each is mono at 48 kHz, deterministic, and normalised to about −1 dBFS.
/// </summary>
public static class SoundEffects
{
    public const int Rate = 48000;

    public static readonly (string Id, string Name, string Hint)[] All =
    {
        ("whoosh", "Whoosh", "Fast pass for transitions"),
        ("swoosh-down", "Swoosh down", "Falling sweep"),
        ("riser", "Riser", "3 s build-up"),
        ("impact", "Impact", "Deep hit for a reveal"),
        ("bass-drop", "Bass drop", "Sub boom"),
        ("pop", "Pop", "Bubbly pop for text"),
        ("click", "Click", "UI tap"),
        ("ding", "Ding", "Bright bell"),
        ("notify", "Notification", "Two-tone ping"),
        ("glitch", "Glitch", "Digital stutter"),
        ("shutter", "Camera shutter", "Photo snap"),
        ("typing", "Typing", "Keyboard taps"),
    };

    public static float[] Generate(string id)
    {
        var rnd = new Random(id.Aggregate(12345, (h, ch) => h * 31 + ch) & 0x7fffffff); // stable across runs (string.GetHashCode is not)
        double Noise() => rnd.NextDouble() * 2 - 1;
        float[] Buf(double seconds) => new float[(int)(seconds * Rate)];
        float[] s;
        switch (id)
        {
            case "whoosh":
            case "swoosh-down":
            {
                bool down = id == "swoosh-down";
                s = Buf(down ? 0.55 : 0.7);
                // Noise through a resonant band-pass whose centre sweeps (state-variable filter).
                double low = 0, band = 0;
                for (int i = 0; i < s.Length; i++)
                {
                    double u = i / (double)s.Length;
                    double f = down ? 4000 * Math.Pow(0.06, u) : 250 + 3200 * Math.Sin(Math.PI * u);
                    double F = 2 * Math.Sin(Math.PI * f / Rate), q = 0.35;
                    double x = Noise();
                    low += F * band; double high = x - low - q * band; band += F * high;
                    double env = down ? Math.Pow(1 - u, 1.5) * Math.Min(1, u * 30) : Math.Pow(Math.Sin(Math.PI * u), 1.6);
                    s[i] = (float)(band * env);
                }
                break;
            }
            case "riser":
            {
                s = Buf(3);
                double ph1 = 0, ph2 = 0, low = 0;
                for (int i = 0; i < s.Length; i++)
                {
                    double u = i / (double)s.Length;
                    double f = 120 * Math.Pow(16, u);
                    ph1 += f / Rate; ph2 += f * 1.01 / Rate;
                    double saw = (ph1 % 1) * 2 - 1 + (ph2 % 1) * 2 - 1;
                    low += (Noise() - low) * (0.02 + 0.5 * u);
                    s[i] = (float)((saw * 0.35 + low * 0.9) * Math.Pow(u, 2) * Math.Min(1, (1 - u) * 60));
                }
                break;
            }
            case "impact":
            case "bass-drop":
            {
                bool drop = id == "bass-drop";
                s = Buf(drop ? 1.4 : 1.6);
                double ph = 0, low = 0;
                for (int i = 0; i < s.Length; i++)
                {
                    double t = i / (double)Rate;
                    double f = drop ? 40 + 90 * Math.Exp(-t * 3) : 45 + 120 * Math.Exp(-t * 18);
                    ph += 2 * Math.PI * f / Rate;
                    low += (Noise() - low) * 0.08;
                    double body = Math.Sin(ph) * Math.Exp(-t * (drop ? 1.6 : 2.6));
                    double crack = drop ? 0 : low * 3 * Math.Exp(-t * 30);
                    s[i] = (float)(Math.Tanh((body + crack) * 1.8) * Math.Min(1, t * 400));
                }
                break;
            }
            case "pop":
            {
                s = Buf(0.12);
                double ph = 0;
                for (int i = 0; i < s.Length; i++)
                {
                    double t = i / (double)Rate;
                    ph += 2 * Math.PI * (180 + 900 * Math.Exp(-t * 70)) / Rate;
                    s[i] = (float)(Math.Sin(ph) * Math.Exp(-t * 45) * Math.Min(1, t * 2000));
                }
                break;
            }
            case "click":
            {
                s = Buf(0.03);
                double hp = 0, prev = 0;
                for (int i = 0; i < s.Length; i++)
                {
                    double x = Noise(); hp = 0.85 * (hp + x - prev); prev = x;
                    s[i] = (float)(hp * Math.Exp(-i / (Rate * 0.004)));
                }
                break;
            }
            case "ding":
            {
                s = Buf(1.8);
                double[] partials = { 1, 2.76, 5.4, 8.93 }, amps = { 1, 0.5, 0.25, 0.12 }, decays = { 2.2, 3.5, 6, 9 };
                for (int i = 0; i < s.Length; i++)
                {
                    double t = i / (double)Rate, v = 0;
                    for (int p = 0; p < partials.Length; p++) v += amps[p] * Math.Sin(2 * Math.PI * 1320 * partials[p] * t) * Math.Exp(-t * decays[p]);
                    s[i] = (float)(v * Math.Min(1, t * 3000));
                }
                break;
            }
            case "notify":
            {
                s = Buf(0.5);
                for (int i = 0; i < s.Length; i++)
                {
                    double t = i / (double)Rate;
                    double f = t < 0.14 ? 880 : 1318.5, t0 = t < 0.14 ? t : t - 0.14;
                    s[i] = (float)(Math.Sin(2 * Math.PI * f * t) * Math.Exp(-t0 * (t < 0.14 ? 14 : 7)) * Math.Min(1, t0 * 2000));
                }
                break;
            }
            case "glitch":
            {
                s = Buf(0.45);
                int pos = 0;
                while (pos < s.Length)
                {
                    int len = rnd.Next(Rate / 200, Rate / 25);
                    int kind = rnd.Next(3);
                    double f = 200 + rnd.Next(4000), ph = 0, held = Noise();
                    for (int i = 0; i < len && pos < s.Length; i++, pos++)
                    {
                        ph += f / Rate;
                        double v = kind switch { 0 => (ph % 1) < 0.5 ? 0.7 : -0.7, 1 => i % 24 == 0 ? (held = Noise()) : held, _ => 0 };
                        s[pos] = (float)(Math.Round(v * 4) / 4); // bit-crushed
                    }
                }
                break;
            }
            case "shutter":
            {
                s = Buf(0.25);
                foreach (var (at, gain) in new[] { (0.0, 1.0), (0.085, 0.7) })
                {
                    int st = (int)(at * Rate);
                    double hp = 0, prev = 0;
                    for (int i = 0; i < Rate / 25 && st + i < s.Length; i++)
                    {
                        double x = Noise(); hp = 0.7 * (hp + x - prev); prev = x;
                        s[st + i] += (float)(hp * gain * Math.Exp(-i / (Rate * 0.008)) + Math.Sin(2 * Math.PI * 2200 * i / Rate) * 0.3 * gain * Math.Exp(-i / (Rate * 0.003)));
                    }
                }
                break;
            }
            case "typing":
            {
                s = Buf(1.3);
                double at = 0.02;
                while (at < 1.2)
                {
                    int st = (int)(at * Rate);
                    double tone = 1800 + rnd.Next(1800), gain = 0.5 + rnd.NextDouble() * 0.5;
                    for (int i = 0; i < Rate / 60 && st + i < s.Length; i++)
                        s[st + i] += (float)((Noise() * 0.6 + Math.Sin(2 * Math.PI * tone * i / Rate)) * gain * Math.Exp(-i / (Rate * 0.0025)));
                    at += 0.06 + rnd.NextDouble() * 0.12;
                }
                break;
            }
            default: throw new ArgumentException("Unknown sound effect: " + id);
        }
        // Normalise to about −1 dBFS.
        float peak = s.Max(Math.Abs);
        if (peak > 1e-6f) { float g = 0.89f / peak; for (int i = 0; i < s.Length; i++) s[i] *= g; }
        return s;
    }

    /// <summary>Writes 16-bit stereo PCM WAV (both channels the same).</summary>
    public static void WriteWav(string path, float[] mono)
    {
        using var bw = new BinaryWriter(File.Create(path));
        int data = mono.Length * 4;
        bw.Write("RIFF"u8); bw.Write(36 + data); bw.Write("WAVE"u8);
        bw.Write("fmt "u8); bw.Write(16); bw.Write((short)1); bw.Write((short)2); bw.Write(Rate); bw.Write(Rate * 4); bw.Write((short)4); bw.Write((short)16);
        bw.Write("data"u8); bw.Write(data);
        foreach (var v in mono) { short q = (short)Math.Clamp((int)Math.Round(v * 32767), -32768, 32767); bw.Write(q); bw.Write(q); }
    }

    /// <summary>The effect's file, made on first use in <paramref name="folder"/>.</summary>
    public static string Ensure(string folder, string id)
    {
        Directory.CreateDirectory(folder);
        var name = All.First(x => x.Id == id).Name;
        var path = Path.Combine(folder, name + ".wav");
        if (!File.Exists(path)) WriteWav(path, Generate(id));
        return path;
    }
}
