using System;
using System.IO;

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
            last.X = 310;
            Check(LivePreview.InlineArea(last, mark, clip, 12).IsEmpty, "narrow editor");
            last.X = 110;
            last.Y = 30;
            Check(LivePreview.InlineArea(last, mark, clip, 12).IsEmpty, "different row");
            Check(LivePreview.InlinePriority(1) < LivePreview.InlinePriority("Warning"), "severity order");
            Console.WriteLine("Java discovery passed.");
            return 0;
        }
        finally { Directory.Delete(root, true); }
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
        if (!condition) throw new Exception("Java discovery failed for " + scenario);
    }
}
