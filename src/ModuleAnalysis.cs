using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

// One instance per immutable editor revision. Lazy values are shared by background workers only.
sealed class ModuleAnalysis
{
    internal readonly string Source;
    readonly CancellationTokenSource life = new CancellationTokenSource();
    readonly Lazy<Match[]> all;
    readonly Lazy<Match[]> code;
    readonly Lazy<int[]> lines;
    readonly Lazy<QueryParameters.Entry[]> queries;
    internal CancellationToken Token { get { return life.Token; } }
    internal Match[] All { get { Token.ThrowIfCancellationRequested(); return all.Value; } }
    internal Match[] Code { get { Token.ThrowIfCancellationRequested(); return code.Value; } }
    internal int[] Lines { get { return lines.Value; } }
    internal QueryParameters.Entry[] Queries { get { Token.ThrowIfCancellationRequested(); return queries.Value; } }
    internal void Cancel() { life.Cancel(); }

    internal ModuleAnalysis(string source)
    {
        Source = source;
        lines = new Lazy<int[]>(() => ModuleText.LineOffsets(source));
        all = new Lazy<Match[]>(() => {
            var items = new List<Match>();
            for (var m = ModuleText.FormattingTokens.Match(source); m.Success; m = m.NextMatch())
            {
                if ((items.Count & 255) == 0) Token.ThrowIfCancellationRequested();
                items.Add(m);
            }
            return items.ToArray();
        });
        code = new Lazy<Match[]>(() => All.Where(t => !t.Value.StartsWith("//", StringComparison.Ordinal)).ToArray());
        queries = new Lazy<QueryParameters.Entry[]>(() => QueryParameters.Browse(source, this));
    }
}
