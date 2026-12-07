using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security;
using System.Text.RegularExpressions;
using Microsoft.Win32;

internal static class JavaRuntime
{
    internal const string ProductKey = @"Software\BslLiveReview";
    internal const string PrivateBin = @"java\bin\java.exe";
    internal const string ExternalJavaValue = "ExternalJava";

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern bool GetBinaryType(string executable, out uint type);

    public static string Select(string installation, string savedJava, IEnumerable<string> candidates)
    {
        string bundled = Path.Combine(installation, PrivateBin);
        string vendor;
        if (TryRead(bundled, out vendor)) return bundled;
        if (TryRead(savedJava, out vendor)) return savedJava;
        return FindCompatible(candidates);
    }

    public static string FindCompatible(IEnumerable<string> candidates, string installation = null)
    {
        string fallback = null;
        string privateRoot = string.IsNullOrEmpty(installation)
            ? null : Path.Combine(Path.GetFullPath(installation), "java") + Path.DirectorySeparatorChar;
        foreach (string path in candidates.Where(path => path != null).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (privateRoot != null && path.StartsWith(privateRoot, StringComparison.OrdinalIgnoreCase)) continue;
            string vendor;
            if (!TryRead(path, out vendor)) continue;
            if (vendor.IndexOf("Axiom", StringComparison.OrdinalIgnoreCase) >= 0) return path;
            if (fallback == null) fallback = path;
        }
        return fallback;
    }

    public static IEnumerable<string> SystemCandidates()
    {
        yield return Executable(Environment.GetEnvironmentVariable("JAVA_HOME"), @"bin\java.exe");
        foreach (string entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            yield return Executable(entry, "java.exe");

        foreach (RegistryHive hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        {
            using (var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64))
            {
                foreach (string key in new[] {
                    @"SOFTWARE\JavaSoft\JDK", @"SOFTWARE\JavaSoft\JRE",
                    @"SOFTWARE\Eclipse Adoptium\JDK", @"SOFTWARE\Eclipse Adoptium\JRE"
                })
                {
                    using (var vendor = root.OpenSubKey(key))
                        foreach (string path in RegisteredHomes(vendor, 2))
                            yield return Executable(path, @"bin\java.exe");
                }
            }
        }

        foreach (string directory in new[] {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs")
        })
        {
            foreach (string vendor in new[] { "Axiom", "Eclipse Adoptium", "Java", "Zulu", "BellSoft", "Microsoft" })
            {
                string root = Path.Combine(directory, vendor);
                foreach (string home in InstalledDirectories(root))
                    yield return Executable(home, @"bin\java.exe");
            }
        }
    }

    static IEnumerable<string> RegisteredHomes(RegistryKey key, int levels)
    {
        if (key == null) yield break;
        yield return key.GetValue("JavaHome") as string;
        yield return key.GetValue("Path") as string;
        if (levels == 0) yield break;
        foreach (string child in key.GetSubKeyNames())
            using (var subkey = key.OpenSubKey(child))
                foreach (string home in RegisteredHomes(subkey, levels - 1))
                    yield return home;
    }

    static IEnumerable<string> InstalledDirectories(string path)
    {
        try { return Directory.GetDirectories(path).OrderBy(name => name, StringComparer.OrdinalIgnoreCase); }
        catch (IOException) { return new string[0]; }
        catch (UnauthorizedAccessException) { return new string[0]; }
    }

    static string Executable(string directory, string relative)
    {
        if (string.IsNullOrWhiteSpace(directory)) return null;
        try
        {
            directory = Environment.ExpandEnvironmentVariables(directory.Trim().Trim('"'));
            string root = Path.GetPathRoot(directory);
            if (string.IsNullOrEmpty(root) || root.Length < 3) return null;
            return Path.GetFullPath(Path.Combine(directory, relative));
        }
        catch (ArgumentException) { return null; }
        catch (NotSupportedException) { return null; }
        catch (PathTooLongException) { return null; }
    }

    static bool TryRead(string path, out string vendor)
    {
        vendor = "";
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            string root = Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(root) || root.Length < 3 ||
                !string.Equals(Path.GetFileName(path), "java.exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
                return false;
            string home = Path.GetDirectoryName(Path.GetDirectoryName(path));
            if (string.IsNullOrEmpty(home)) return false;
            string manifest = Path.Combine(home, "release");
            var info = new FileInfo(manifest);
            if (!info.Exists || info.Length > 65536) return false;
            string release = File.ReadAllText(manifest);
            string version = ReadProperty(release, "JAVA_VERSION");
            string architecture = ReadProperty(release, "OS_ARCH");
            uint binaryType;
            if (!Regex.IsMatch(version, @"^25(?:$|[.+])") ||
                !(architecture == "x86_64" || architecture == "amd64") ||
                !GetBinaryType(path, out binaryType) || binaryType != 6)
                return false;
            vendor = ReadProperty(release, "IMPLEMENTOR");
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        catch (ArgumentException) { return false; }
        catch (NotSupportedException) { return false; }
        catch (SecurityException) { return false; }
    }

    static string ReadProperty(string release, string key)
    {
        return Regex.Match(release, "^" + key + "=\u0022([^\u0022\\r\\n]*)\u0022", RegexOptions.Multiline).Groups[1].Value;
    }
}
