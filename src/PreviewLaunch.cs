using System;
using System.IO;
using System.Security.Principal;
using System.Threading;
using Microsoft.Win32;

static class PreviewLaunch
{
    internal static bool SupportedFramework(int release) { return release >= 460798; }

    public static void Run(string[] args, string directory)
    {
        object release = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full", "Release", null);
        if (release is int && !SupportedFramework((int)release))
            throw new PlatformNotSupportedException("Установите .NET Framework 4.7 или более поздней версии и запустите BSL Live Review снова.");
        int designerPid = 0;
        if (args.Length > 3 || (args.Length > 0 && (!int.TryParse(args[0], out designerPid) || designerPid < 0)))
            throw new ArgumentException("Укажите PID Конфигуратора, путь к java.exe и при необходимости путь к JSON-профилю.");

        string instanceName;
        using (var identity = WindowsIdentity.GetCurrent())
            instanceName = @"Local\BslLiveReview." + identity.User.Value;

        using (var activation = new EventWaitHandle(false, EventResetMode.AutoReset, instanceName + ".ShowStatus"))
        using (var single = new Mutex(false, instanceName))
        {
            bool acquired;
            try { acquired = single.WaitOne(0); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired)
            {
                activation.Set();
                return;
            }

            try
            {

                string java = ResolveJava(args.Length > 1 ? args[1] : null, directory);
                string configuration = args.Length > 2 && args[2].Length > 0 ? Path.GetFullPath(args[2]) : null;
                if (configuration != null && !string.Equals(Path.GetExtension(configuration), ".json", StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException("Профиль BSL Language Server должен быть файлом JSON.");
                using (var session = new PreviewSession(java, configuration, activation))
                    if (session.Start(designerPid)) System.Windows.Forms.Application.Run(session);
            }
            finally { single.ReleaseMutex(); }
        }
    }

    internal static string ResolveJava(string explicitPath, string directory)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            string executable = Path.GetFullPath(explicitPath);
            if (File.Exists(executable)) return executable;
            throw new FileNotFoundException("Java не найдена по указанному пути: " + executable);
        }

        string savedJava = null;
        using (var key = Registry.CurrentUser.OpenSubKey(JavaRuntime.ProductKey))
        {
            string installed = key == null ? null : key.GetValue("InstallFolder") as string;
            if (!string.IsNullOrEmpty(installed) &&
                string.Equals(installed.TrimEnd('\\'), directory.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                savedJava = key.GetValue(JavaRuntime.ExternalJavaValue) as string;
        }
        string java = JavaRuntime.Select(directory, savedJava, JavaRuntime.SystemCandidates());
        if (java != null) return java;
        throw new FileNotFoundException("Java 25 x64 не найдена. Для MSI выполните восстановление установки. Для Portable распакуйте архив полностью.");
    }
}
