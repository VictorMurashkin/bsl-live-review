using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Web.Script.Serialization;

enum DiagnosticRuleMode { Default, Enabled, Disabled }

sealed class DiagnosticParameter
{
    public string Kind { get; set; }
    public string Label { get; set; }
    public object Default { get; set; }

    internal bool TryParse(string text, out object value)
    {
        value = null;
        switch (Kind)
        {
            case "boolean":
                bool boolean;
                if (!bool.TryParse(text, out boolean)) return false;
                value = boolean;
                break;
            case "integer":
                int integer;
                if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out integer)) return false;
                value = integer;
                break;
            case "number":
                decimal number;
                if (!decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number)) return false;
                value = number;
                break;
            case "string":
                value = text;
                break;
            default:
                return false;
        }
        return true;
    }
}

sealed class DiagnosticRule
{
    public string Name { get; set; }
    public bool Enabled { get; set; }
    public string[] Tags { get; set; }
    public Dictionary<string, DiagnosticParameter> Parameters { get; set; }
    internal string Code { get; set; }
    internal string LocalExplanation { get; set; }

    internal bool TryParse(string name, string text, out object value)
    {
        value = null;
        return Parameters[name].TryParse(text, out value)
            && (Code != "LineLength" || name != "maxLineLength" || (int)value > 0);
    }
}

sealed class DiagnosticRuleCatalog
{
    internal readonly Dictionary<string, DiagnosticRule> Rules;

    DiagnosticRuleCatalog(Dictionary<string, DiagnosticRule> rules)
    {
        Rules = rules;
        foreach (var local in LocalQueries)
            rules.Add(local.Key, new DiagnosticRule { Name = local.Value[0], LocalExplanation = local.Value[1],
                Tags = new[] { "SQL" }, Enabled = true, Parameters = new Dictionary<string, DiagnosticParameter>() });
        foreach (var rule in rules) rule.Value.Code = rule.Key;
    }

    internal static readonly Dictionary<string, string[]> LocalQueries = new Dictionary<string, string[]> {
        { "MissingQueryParameter", new[] { "Не задан параметр запроса", "Имя встречается в тексте запроса. Задайте значение до выполнения запроса. Для вставки вызовов поставьте каретку в присваивание текста и выберите «Добавить параметры запроса…» в помощнике." } },
        { "RepeatedQueryParameter", new[] { "Параметр запроса задан повторно", "Следующий вызов заменяет предыдущее значение. Проверьте, нужна ли повторная установка до выполнения запроса." } },
        { "ExtraQueryParameter", new[] { "Лишний параметр запроса", "В статическом тексте запроса нет такого параметра. Проверьте написание имени и назначение вызова." } }
    };

    internal static DiagnosticRuleCatalog Load()
    {
        using (var stream = typeof(DiagnosticRuleCatalog).Assembly.GetManifestResourceStream("DiagnosticRules.json"))
        using (var reader = new StreamReader(stream))
            return new DiagnosticRuleCatalog(new JavaScriptSerializer()
                .Deserialize<Dictionary<string, DiagnosticRule>>(reader.ReadToEnd()));
    }
}

sealed class DiagnosticRulePreference
{
    public DiagnosticRuleMode Mode { get; set; }
    public Dictionary<string, object> Parameters { get; set; }

    public DiagnosticRulePreference() { Parameters = new Dictionary<string, object>(StringComparer.Ordinal); }
}

sealed class DiagnosticSettings
{
    internal static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BSL Live Review", "diagnostic-settings.json");
    readonly Dictionary<string, DiagnosticRulePreference> rules = new Dictionary<string, DiagnosticRulePreference>(StringComparer.Ordinal);

    DiagnosticRulePreference Preference(DiagnosticRule rule)
    {
        DiagnosticRulePreference preference;
        if (!rules.TryGetValue(rule.Code, out preference))
        {
            preference = new DiagnosticRulePreference();
            rules.Add(rule.Code, preference);
        }
        return preference;
    }

    internal DiagnosticRuleMode Mode(DiagnosticRule rule)
    {
        DiagnosticRulePreference preference;
        return rules.TryGetValue(rule.Code, out preference) ? preference.Mode : DiagnosticRuleMode.Default;
    }

    internal bool IsEnabled(DiagnosticRule rule)
    {
        var mode = Mode(rule);
        return mode == DiagnosticRuleMode.Default ? rule.Enabled || rule.Code == "Typo" : mode == DiagnosticRuleMode.Enabled;
    }

    internal object Parameter(DiagnosticRule rule, string name)
    {
        DiagnosticRulePreference preference;
        object value;
        return rules.TryGetValue(rule.Code, out preference) && preference.Parameters.TryGetValue(name, out value)
            ? value : rule.Parameters[name].Default;
    }

    internal void SetMode(DiagnosticRule rule, DiagnosticRuleMode mode) { Preference(rule).Mode = mode; }

    internal void SetParameter(DiagnosticRule rule, string name, object value)
    {
        SetParameter(Preference(rule), rule, name, value);
    }

    static void SetParameter(DiagnosticRulePreference preference, DiagnosticRule rule, string name, object value)
    {
        if (Equals(rule.Parameters[name].Default, value)) preference.Parameters.Remove(name);
        else preference.Parameters[name] = value;
    }

    internal Dictionary<string, object> ToServerParameters(DiagnosticRuleCatalog catalog)
    {
        var parameters = new Dictionary<string, object>(StringComparer.Ordinal) { { "Typo", true } };
        foreach (var entry in rules)
        {
            var rule = catalog.Rules[entry.Key];
            if (rule.LocalExplanation != null) continue;
            var preference = entry.Value;
            if (!IsEnabled(rule))
            {
                if (preference.Mode == DiagnosticRuleMode.Disabled) parameters[rule.Code] = false;
            }
            else if (preference.Parameters.Count != 0)
                parameters[rule.Code] = new Dictionary<string, object>(preference.Parameters);
            else if (preference.Mode == DiagnosticRuleMode.Enabled)
                parameters[rule.Code] = true;
        }
        return parameters;
    }

    internal bool AddIgnoredWord(DiagnosticRuleCatalog catalog, string word)
    {
        if (string.IsNullOrEmpty(word)) return false;
        foreach (char c in word)
            if (char.IsWhiteSpace(c) || char.IsControl(c) || c == ',' || c == '"') return false;
        var rule = catalog.Rules["Typo"];
        var words = (string)Parameter(rule, "userWordsToIgnore") ?? "";
        var comparison = (bool)Parameter(rule, "caseInsensitive")
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var existing in words.Split(','))
            if (string.Equals(existing.Trim(), word, comparison)) return false;
        SetParameter(rule, "userWordsToIgnore", words.TrimEnd(' ', ',') +
            (words.TrimEnd(' ', ',').Length == 0 ? "" : ",") + word);
        return true;
    }

    internal DiagnosticSettings Copy(DiagnosticRuleCatalog catalog) { return Parse(Serialize(), catalog); }

    string Serialize()
    {
        var saved = new SortedDictionary<string, DiagnosticRulePreference>(StringComparer.Ordinal);
        foreach (var entry in rules)
            if (entry.Value.Mode != DiagnosticRuleMode.Default || entry.Value.Parameters.Count != 0)
                saved.Add(entry.Key, entry.Value);
        return new JavaScriptSerializer().Serialize(saved);
    }

    static DiagnosticSettings Parse(string text, DiagnosticRuleCatalog catalog)
    {
        var settings = new DiagnosticSettings();
        var saved = new JavaScriptSerializer().Deserialize<Dictionary<string, DiagnosticRulePreference>>(text);
        if (saved == null) return settings;
        foreach (var entry in saved)
        {
            DiagnosticRule rule;
            if (entry.Value == null || !catalog.Rules.TryGetValue(entry.Key, out rule)) continue;
            var preference = settings.Preference(rule);
            if (Enum.IsDefined(typeof(DiagnosticRuleMode), entry.Value.Mode)) preference.Mode = entry.Value.Mode;
            if (entry.Value.Parameters == null) continue;
            foreach (var parameter in entry.Value.Parameters)
            {
                object value;
                if (parameter.Value != null && rule.Parameters.ContainsKey(parameter.Key) &&
                    rule.TryParse(parameter.Key, Convert.ToString(parameter.Value, CultureInfo.InvariantCulture), out value))
                    SetParameter(preference, rule, parameter.Key, value);
            }
        }
        return settings;
    }

    internal static DiagnosticSettings Load(string path, DiagnosticRuleCatalog catalog)
    {
        try { return File.Exists(path) ? Parse(File.ReadAllText(path), catalog) : new DiagnosticSettings(); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
        return new DiagnosticSettings();
    }

    internal void Save(string path)
    {
        string directory = Path.GetDirectoryName(path);
        Directory.CreateDirectory(directory);
        string temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllText(temporary, Serialize());
            if (File.Exists(path)) File.Replace(temporary, path, null);
            else File.Move(temporary, path);
        }
        finally { File.Delete(temporary); }
    }
}
