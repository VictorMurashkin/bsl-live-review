using System;
using System.Collections.Generic;
using System.IO;

static class DiagnosticSettingsTest
{
    static void Require(bool expected, string label)
    {
        if (!expected) throw new InvalidOperationException(label);
    }

    public static void Main()
    {
        var catalog = DiagnosticRuleCatalog.Load();
        var length = catalog.Rules["LineLength"];
        Require(catalog.Rules.Count > 180, "full catalog");
        Require(length.Enabled && Array.IndexOf(length.Tags, "STANDARD") >= 0, "catalog metadata");
        Require((int)length.Parameters["maxLineLength"].Default == 120, "pinned default");
        var settings = new DiagnosticSettings();
        var localRule = catalog.Rules["MissingQueryParameter"];
        settings.SetMode(localRule, DiagnosticRuleMode.Disabled);
        Require(!settings.Copy(catalog).IsEnabled(localRule) && !settings.ToServerParameters(catalog).ContainsKey(localRule.Code),
            "save local checks without sending them to the language server");
        settings.SetParameter(length, "maxLineLength", 140);
        settings.SetMode(length, DiagnosticRuleMode.Disabled);
        Require(Equals(settings.ToServerParameters(catalog)["LineLength"], false), "disable wins over parameters");
        string folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string path = Path.Combine(folder, "settings.json");
        try
        {
            var typo = catalog.Rules["Typo"];
            Require(settings.AddIgnoredWord(catalog, "Первое"), "first word");
            Require(!settings.AddIgnoredWord(catalog, "Первое"), "duplicate");
            Require(!settings.AddIgnoredWord(catalog, "x,y") && !settings.AddIgnoredWord(catalog, "x y"), "single word");
            settings.SetParameter(typo, "caseInsensitive", true);
            Require(!settings.AddIgnoredWord(catalog, "первое"), "ignore case");
            Require(settings.AddIgnoredWord(catalog, "Second"), "second word");
            settings.Save(path);
            settings = DiagnosticSettings.Load(path, catalog);
            var parameters = (Dictionary<string, object>)settings.ToServerParameters(catalog)["Typo"];
            Require(Equals(parameters["userWordsToIgnore"], "Первое,Second"), "dictionary after restart");
            settings.SetMode(length, DiagnosticRuleMode.Default);
            var compiled = (Dictionary<string, object>)settings.ToServerParameters(catalog)["LineLength"];
            Require(Equals(compiled["maxLineLength"], 140), "disabled preference survives save/reload");
            foreach (var rule in catalog.Rules.Values)
                if (Array.IndexOf(rule.Tags, "STANDARD") >= 0) settings.SetMode(rule, DiagnosticRuleMode.Disabled);
            Require(Equals(settings.ToServerParameters(catalog)["LineLength"], false), "group operation");
            object ignored;
            Require(!length.TryParse("maxLineLength", "0", out ignored), "reject zero line length");
            Require(!length.TryParse("maxLineLength", "140.5", out ignored), "reject noninteger line length");
            Require(Equals(new DiagnosticSettings().ToServerParameters(catalog)["Typo"], true), "Typo enabled by default");
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
        Console.WriteLine("Diagnostic settings checks passed.");
    }
}