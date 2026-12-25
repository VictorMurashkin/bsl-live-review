using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

static class ReviewLog
{
    internal static volatile bool Detailed = Environment.GetEnvironmentVariable("BSL_REVIEW_BENCHMARK") == "1";
    static readonly BlockingCollection<string> queue = new BlockingCollection<string>(1024);
    static readonly Thread worker = new Thread(Drain) { IsBackground = true, Name = "Review log" };
    static readonly string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "bsl-live-review.log");
    static ReviewLog() { worker.Start(); }

    internal static string Summary(int revision, int pid, long milliseconds, Diagnostic[] items, bool detail)
    {
        string summary = "report r" + revision + " server=" + pid + " count=" + items.Length + " ms=" + milliseconds;
        return detail ? summary + " rules=" + string.Join(",", items.Select(item => item.code)) : summary;
    }

    internal static void Write(string value)
    {
        try { queue.TryAdd(DateTimeOffset.Now.ToString("O") + " " + value); }
        catch (InvalidOperationException) { } // application shutdown
    }

    internal static void Finish()
    {
        queue.CompleteAdding();
        worker.Join(1500);
    }

    internal static void Append(string file, string value, int limit)
    {
        var info = new FileInfo(file);
        if (info.Exists && info.Length + Encoding.UTF8.GetByteCount(value) > limit)
        {
            if (File.Exists(file + ".2")) File.Delete(file + ".2");
            if (File.Exists(file + ".1")) File.Move(file + ".1", file + ".2");
            File.Move(file, file + ".1");
        }
        File.AppendAllText(file, value);
    }

    static void Drain()
    {
        const int limit = 5 * 1024 * 1024;
        var batch = new StringBuilder();
        foreach (string first in queue.GetConsumingEnumerable())
        {
            batch.Clear();
            batch.AppendLine(first);
            string line;
            while (batch.Length < 32768 && queue.TryTake(out line)) batch.AppendLine(line);
            try { Append(path, batch.ToString(), limit); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
