using System.Runtime.InteropServices;
using FlowCut.Core.Text;
using Microsoft.Win32;

namespace FlowCut.App.Services;

/// <summary>
/// Installs FlowCut's bundled fonts for the current Windows user (no admin needed), so they show up in
/// FlowCut's text tools — and in every other app. Fonts live in the app's Fonts folder; licences are in Fonts\licenses.
/// </summary>
public static class FontInstaller
{
    private static string BundleDir => Path.Combine(AppContext.BaseDirectory, "Fonts");
    private static string UserFontsDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Windows", "Fonts");
    private const string RegKey = @"Software\Microsoft\Windows NT\CurrentVersion\Fonts";

    private static IReadOnlyList<string>? _families;

    /// <summary>Fonts this run installed; the preview's font list only refreshes after a restart.</summary>
    public static int InstalledThisSession { get; private set; }

    /// <summary>Family names of the bundled fonts, sorted (for the "FlowCut fonts" group in pickers).</summary>
    public static IReadOnlyList<string> BundledFamilies => _families ??=
        (Directory.Exists(BundleDir) ? Directory.GetFiles(BundleDir, "*.ttf") : Array.Empty<string>())
            .Select(FontNames.Read).Where(n => n != null).Select(n => n!.Family).Distinct().OrderBy(f => f).ToList();

    /// <summary>Installs downloaded font files for this user. Returns how many were newly installed.</summary>
    public static int InstallFiles(IEnumerable<string> files) => Install(files.ToList());

    /// <summary>Copies and registers any bundled font that isn't installed yet. Returns how many were newly installed.</summary>
    public static int InstallBundled()
    {
        if (!OperatingSystem.IsWindows() || !Directory.Exists(BundleDir)) return 0;
        return Install(Directory.GetFiles(BundleDir, "*.ttf").ToList());
    }

    private static int Install(List<string> sources)
    {
        if (!OperatingSystem.IsWindows()) return 0;
        int added = 0;
        try
        {
            Directory.CreateDirectory(UserFontsDir);
            using var key = Registry.CurrentUser.CreateSubKey(RegKey);
            foreach (var src in sources)
            {
                var names = FontNames.Read(src);
                if (names == null) continue;
                var dest = Path.Combine(UserFontsDir, "FlowCut_" + Path.GetFileName(src));
                string value = names.FullName + " (TrueType)";
                bool registered = key.GetValue(value) is string p && File.Exists(p);
                if (registered && File.Exists(dest)) continue;
                try
                {
                    if (!File.Exists(dest) || new FileInfo(dest).Length != new FileInfo(src).Length) File.Copy(src, dest, true);
                    key.SetValue(value, dest);
                    AddFontResourceW(dest);
                    added++;
                }
                catch (IOException e) { AppLog.Write($"Font {names.FullName}: {e.Message}"); }
                catch (UnauthorizedAccessException e) { AppLog.Write($"Font {names.FullName}: {e.Message}"); }
            }
            if (added > 0) SendMessageTimeoutW(new IntPtr(0xFFFF), 0x001D /* WM_FONTCHANGE */, IntPtr.Zero, IntPtr.Zero, 2 /* SMTO_ABORTIFHUNG */, 1000, out _);
        }
        catch (Exception e) { AppLog.Write("Font install: " + e.Message); }
        if (added > 0) AppLog.Write($"Installed {added} fonts.");
        InstalledThisSession += added;
        return added;
    }

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern int AddFontResourceW(string file);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageTimeoutW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);
}
