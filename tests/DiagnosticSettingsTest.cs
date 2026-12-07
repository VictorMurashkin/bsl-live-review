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
        settings.SetParameter(length, "maxLineLength", 140);
        settings.SetMode(length, DiagnosticRuleMode.Disabled);
        Require(Equals(settings.ToServerParameters(catalog)["LineLength"], false), "disable wins over parameters");
        string folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string path = Path.Combine(folder, "settings.json");
        try
        {
            settings.Save(path);
            settings = DiagnosticSettings.Load(path, catalog);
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