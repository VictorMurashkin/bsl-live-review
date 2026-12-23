using System;
using System.IO;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;

static class LspClientProbe
{
    static void CheckParseRanges(BslLanguageClient client)
    {
        const string prefix = "Запрос = Новый Запрос;\r\nЗапрос.Текст = \"ВЫБРАТЬ &Дата\";\r\n" +
            "Запрос.УстановитьПараметр(\"Дата\", Дата);\r\n";
        string[] tails = { "Привет", "Привет\r\n", "Привет();", "Привет\r\nСообщить(1);",
            "Если Тогда\r\nКонецЕсли;", "Привет = ", "Если Истина Тогда\r\nСообщить(1);", "Привет;" };
        string[] expected = { "Привет", "Привет", null, "Сообщить", "Тогда", "=", "Если", ";" };
        for (int i = 0; i < tails.Length; i++)
        {
            string text = prefix + tails[i];
            var errors = client.Analyze(3 + i, text).diagnostics.Where(d => d.code == "ParseError").ToArray();
            if (expected[i] == null && errors.Length == 0) continue;
            int line = i == 3 ? 4 : 3;
            int column = expected[i] == null ? -1 : text.Split('\n')[line].IndexOf(expected[i], StringComparison.Ordinal);
            if (errors.Length != 1 || expected[i] == null || errors[0].range.start.line != line ||
                errors[0].range.end.line != line || errors[0].range.start.character != column ||
                errors[0].range.end.character != column + expected[i].Length)
                throw new InvalidOperationException("Unexpected ParseError range in case " + (i + 1));
        }
        Console.WriteLine("Eight ParseError cases passed.");
    }

    static int Main(string[] args)
    {
        string typoExplanation = BslLanguageClient.ReadExplanation(args[1], "Typo");
        if (!typoExplanation.Contains("LanguageTool") || typoExplanation.Contains("<!--") ||
            typoExplanation.Contains("Описание диагностики заполняется вручную"))
            throw new InvalidOperationException("The Typo explanation must include LanguageTool and omit documentation editor notes.");

        var log = new ConcurrentQueue<string>();
        string platformBin = args.Length > 5 ? args[5] : null;
        using (var client = new BslLanguageClient(args[0], args[1], args[2], message =>
        {
            log.Enqueue(message);
            Console.Error.WriteLine(message);
        }, platformBin))
        {
            client.Initialize();
            var start = log.Single(message => message.StartsWith("Java started pid="));
            if (!log.Contains("LSP initialized"))
                throw new InvalidOperationException("No LSP initialization before opening a module.");
            int serverPid = int.Parse(start.Substring("Java started pid=".Length));
            string firstText = platformBin == null ? File.ReadAllText(args[3]) :
                "#Область Проверки\r\nПроцедура Проверка()\r\n    Сообщить(\"Выполнин расчот Incorect calcuation\");\r\n    Результат=1+2;\r\nКонецПроцедуры\r\n#КонецОбласти\r\n";
            string secondText = platformBin == null ? File.ReadAllText(args[4]) :
                firstText.Replace("Проверка()", "ПроверкаДанных()") +
                "Функция СуммаДляПодсказки(Первое, Второе)\r\nВозврат Первое+Второе;\r\nКонецФункции\r\n" +
                "ПроверкаДанных();\r\n//Комментарий для проверки\r\nСуммаДляПодсказки(1, 22);\r\n";
            var first = client.Analyze(1, firstText);
            var outline = client.GetModuleSymbols(1);
            if (platformBin != null && !outline.Any(region => region.name == "Проверки" && region.children != null &&
                region.children.Any(symbol => symbol.name == "Проверка" && symbol.selectionRange != null &&
                    symbol.selectionRange.start.line == 1)))
                throw new InvalidOperationException("The outline must identify the declaration in the analyzed revision.");
            var second = client.Analyze(2, secondText);
            if (platformBin != null)
            {
                var call = new Position { line = Array.FindIndex(secondText.Split('\n'), line => line.StartsWith("ПроверкаДанных();")), character = 3 };
                var info = client.GetSymbolInfo(2, call);
                if (info.Definition == null || info.Definition.start.line != 1 ||
                    !info.Text.Contains("ПроверкаДанных"))
                    throw new InvalidOperationException("Local hover and definition must resolve the call.");
                var fixes = client.GetQuickFixes(2, second.diagnostics.Single(item => item.code == "SpaceAtStartComment"));
                if (fixes.Length == 0) throw new InvalidOperationException("Expected a local quick fix.");
                var formatting = client.FormatSelection(2, new Span { start = new Position { line = 3 },
                    end = new Position { line = 4 } }, true);
                if (formatting.Length == 0) throw new InvalidOperationException("Expected range formatting edits.");
                if (client.FormatModule(2, true).Length == 0)
                    throw new InvalidOperationException("Expected full-module formatting edits.");
                var occurrences = client.GetHighlights(2, call);
                if (!occurrences.Any(range => range.start.line == 1) || !occurrences.Any(range => range.start.line == call.line))
                    throw new InvalidOperationException("Highlights must cover the local declaration and call.");
                int signatureLine = secondText.Count(ch => ch == '\n') - 1;
                var signature = client.GetSignatureHelp(2, new Position { line = signatureLine, character = "СуммаДляПодсказки(1, 2".Length });
                if (signature == null || !signature.Label.Contains("СуммаДляПодсказки") || signature.Parameter != "Второе")
                    throw new InvalidOperationException("Expected the local signature and its active second parameter. Got: " +
                        (signature == null ? "no signature" : signature.Label + " / " + signature.Parameter));
                if (!client.GetModuleSymbols(2).Any(region => region.children != null &&
                    region.children.Any(symbol => symbol.name == "ПроверкаДанных")))
                    throw new InvalidOperationException("The outline must update after a rename.");
                try
                {
                    client.GetModuleSymbols(1);
                    throw new Exception("An obsolete revision was still accessible.");
                }
                catch (InvalidOperationException) { }
                string language = args.Length > 6 ? args[6] : "ru";
                if (!SpinWait.SpinUntil(() => log.Contains("BSL LS warmup completed (" + language + ")"), 10000))
                    throw new InvalidOperationException("Warmup did not produce the expected isolated report.");
                string expectedWord = language == "en" ? "calcuation" : "расчот";
                if (!first.diagnostics.Any(item => item.code == "Typo" && item.message.Contains(expectedWord)))
                    throw new InvalidOperationException("The editor report used the wrong dictionary.");
                if (first.diagnostics.Concat(second.diagnostics).Any(item => item.message.Contains("Неправелный") ||
                    item.message.Contains("резултат") || item.message.Contains("Eror") || item.message.Contains("recieve")))
                    throw new InvalidOperationException("A warmup diagnostic reached an editor report.");
            }
            if (first.serverPid == serverPid && first.serverPid == second.serverPid && first.revision == 1 && second.revision == 2
                && first.diagnostics.Any(item => item.code == "UnusedLocalMethod" && !string.IsNullOrWhiteSpace(item.explanation))
                && !second.diagnostics.Any(item => item.code == "UnusedLocalMethod")
                && first.diagnostics.Any(item => item.code == "Typo" && item.explanation == typoExplanation)
                && second.diagnostics.Any(item => item.code == "Typo")
                && first.diagnostics.Any(item => item.code == "DeprecatedMessage")
                && second.diagnostics.Any(item => item.code == "DeprecatedMessage"))
            {
                if (args.Contains("--parse-ranges")) CheckParseRanges(client);
                Console.WriteLine("LSP initialized before opening a module. The same JVM analyzed two revisions with Typo.");
                return 0;
            }
            throw new InvalidOperationException("Unexpected report or process for the two revisions.");
        }
    }
}
