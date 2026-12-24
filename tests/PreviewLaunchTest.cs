using System;
using System.IO;
using System.Drawing;
using System.Windows.Forms;

static class PreviewLaunchTest
{
    static int Main()
    {
        string root = Path.Combine(Path.GetTempPath(), "BSL Java test " + Guid.NewGuid().ToString("N"));
        try
        {
            string explicitJava = Path.Combine(root, "debug java.exe");
            Directory.CreateDirectory(root);
            File.WriteAllText(explicitJava, "");
            Check(PreviewLaunch.ResolveJava(explicitJava, root) == explicitJava, "explicit developer override");
            VerifyJava25(root);
            var clip = new System.Drawing.Rectangle(0, 0, 400, 100);
            var mark = new System.Drawing.Rectangle(20, 10, 50, 20);
            var last = new System.Drawing.Rectangle(110, 10, 10, 20);
            Check(LivePreview.InlineArea(last, mark, clip, 12).Left == 132, "gap after code");
            var rows = new System.Collections.Generic.Dictionary<int, Rectangle>();
            LivePreview.IncludeRow(rows, System.Windows.Rect.Empty);
            LivePreview.IncludeRow(rows, new System.Windows.Rect(-190, 10, 310, 20));
            Check(rows.Count == 1 && LivePreview.InlineArea(rows[10], mark, clip, 12).Left == 132,
                "Whole-row and last-character geometry agree on a secondary monitor");
            LivePreview.IncludeRow(rows, new System.Windows.Rect(130, 10, 10, 20));
            LivePreview.IncludeRow(rows, new System.Windows.Rect(150, 10, 10, 20));
            Check(rows[10].IsEmpty, "Split rows always require exact last-character geometry");
            last.X = 310;
            Check(LivePreview.InlineArea(last, mark, clip, 12).IsEmpty, "narrow editor");
            last.X = 110;
            last.Y = 30;
            Check(LivePreview.InlineArea(last, mark, clip, 12).IsEmpty, "different row");
            Check(LivePreview.InlinePriority(1) < LivePreview.InlinePriority("Warning"), "severity order");
            VerifyInlineText();
            Console.WriteLine("Java discovery and inline label checks passed.");
            return 0;
        }
        finally { Directory.Delete(root, true); }
    }

    static void VerifyInlineText()
    {
        var item = new Diagnostic { message = "Не используйте устаревший метод платформы" };
        using (var bitmap = new Bitmap(900, 80))
        using (var graphics = Graphics.FromImage(bitmap))
        {
            var font = Control.DefaultFont;
            int width = TextRenderer.MeasureText(graphics, item.message, font,
                new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
            foreach (int available in new[] { width + 40, width / 2 })
            {
                graphics.Clear(Color.Magenta);
                Check(LivePreview.DrawInlineLabel(graphics, font, new Rectangle(0, 0, available, 80), item), "label drawn");
                int lastInk = -1;
                for (int x = 0; x < bitmap.Width; x++)
                    for (int y = 0; y < bitmap.Height; y++)
                    {
                        var pixel = bitmap.GetPixel(x, y);
                        if (x >= available) Check(pixel.ToArgb() == Color.Magenta.ToArgb(), "outside label");
                        if (pixel.G < 210 && pixel.R < 210) lastInk = x;
                    }
                Check(lastInk > Math.Min(width, available) * 3 / 4, "inline text truncated to first letter");
            }
        }
    }

    static void VerifyJava25(string root)
    {
        string java25 = CreateRuntime(root, "existing axiom", "25.0.2", "x86_64", "Axiom JSC");
        string other25 = CreateRuntime(root, "existing other", "25.0.5.1", "x86_64", "Eclipse Adoptium");
        string java17 = CreateRuntime(root, "existing java 17", "17.0.18", "x86_64", "Axiom JSC");
        string arm = CreateRuntime(root, "existing arm", "25.0.2", "aarch64", "Axiom JSC");
        Check(JavaRuntime.FindCompatible(new[] { java17, other25, java25 }) == java25, "prefer installed Axiom 25");
        Check(JavaRuntime.FindCompatible(new[] { java17, other25 }) == other25, "reuse compatible Java 25");
        Check(JavaRuntime.FindCompatible(new[] { java17, arm }) == null, "reject wrong version or architecture");
        string privateJava = CreateRuntime(root, "java", "25.0.2", "x86_64", "Axiom JSC");
        Check(JavaRuntime.Select(root, java25, new[] { java17 }) == privateJava, "private Java takes priority");
        Check(JavaRuntime.FindCompatible(new[] { privateJava, java17 }, root) == null, "exclude private Java during upgrades");
        Check(JavaRuntime.Select(Path.Combine(root, "unbundled"), java25, new[] { java17 }) == java25, "remember external Java");
        Check(JavaRuntime.Select(Path.Combine(root, "unbundled"), java17, new[] { other25 }) == other25, "revalidate old selection");
        Check(JavaRuntime.Select(Path.Combine(root, "unbundled"), java17, new[] { arm }) == null, "no fallback to an incompatible runtime");
    }

    static string CreateRuntime(string root, string folder, string version, string arch, string implementor)
    {
        string home = Path.Combine(root, folder);
        string bin = Path.Combine(home, "bin");
        Directory.CreateDirectory(bin);
        string exe = Path.Combine(bin, "java.exe");
        File.Copy(System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName, exe);
        File.WriteAllLines(Path.Combine(home, "release"), new[] {
            "JAVA_VERSION=\"" + version + "\"", "OS_ARCH=\"" + arch + "\"", "IMPLEMENTOR=\"" + implementor + "\""
        });
        return exe;
    }

    static void Check(bool condition, string scenario)
    {
        if (!condition) throw new Exception("Preview check failed for " + scenario);
    }
}
