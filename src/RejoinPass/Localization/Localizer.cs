using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using RejoinPass.Services;

namespace RejoinPass.Localization;

/// <summary>A language file (JSON in the Language folder).</summary>
public sealed class LanguageFile
{
    /// <summary>BCP-47 code (for example "ja-JP"). Falls back to the file name when omitted.</summary>
    [JsonPropertyName("code")]
    public string Code { get; set; } = "";

    /// <summary>Name shown in the language picker, written in that language.</summary>
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    /// <summary>Bumped when a bundled file changes, so it replaces older extracted copies.</summary>
    [JsonPropertyName("version")]
    public int Version { get; set; }

    [JsonPropertyName("strings")]
    public Dictionary<string, string> Strings { get; set; } = new(StringComparer.Ordinal);
}

public sealed record LanguageInfo(string Code, string Name);

/// <summary>UI strings, read from the JSON files in the Language folder.</summary>
public sealed class Localizer : INotifyPropertyChanged
{
    public const string AutoCode = "auto";
    private const string FallbackCode = "en-US";
    private static readonly string[] Bundled = ["en-US", "ja-JP"];

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private readonly Dictionary<string, string> _fallback;
    private Dictionary<string, string> _strings;

    private Localizer()
    {
        ExtractBundledFiles();
        _fallback = ReadFile(Path.Combine(AppPaths.LanguageDir, FallbackCode + ".json"))?.Strings
                    ?? ReadEmbedded(FallbackCode)?.Strings
                    ?? new Dictionary<string, string>(StringComparer.Ordinal);
        Available = ScanAvailable();
        _strings = _fallback;
    }

    public static Localizer Instance { get; } = new();

    public event PropertyChangedEventHandler? PropertyChanged;

    public IReadOnlyList<LanguageInfo> Available { get; private set; }

    /// <summary>Used from XAML: <c>{Binding [World_RecentTitle], Source={StaticResource Loc}}</c></summary>
    public string this[string key] => Get(key);

    public string Get(string key)
    {
        if (_strings.TryGetValue(key, out var value) && !string.IsNullOrEmpty(value)) return value;
        return _fallback.TryGetValue(key, out var english) ? english : key;
    }

    public string Format(string key, params object?[] args)
    {
        try
        {
            return string.Format(CultureInfo.CurrentCulture, Get(key), args);
        }
        catch (FormatException)
        {
            return Get(key);
        }
    }

    /// <summary>Switches the language. "auto" follows the Windows display language.</summary>
    public void Apply(string? code)
    {
        var resolved = Resolve(code);
        var file = ReadFile(Path.Combine(AppPaths.LanguageDir, resolved + ".json")) ?? ReadEmbedded(resolved);
        _strings = file?.Strings ?? _fallback;

        Log.Write($"[Language] {resolved} ({_strings.Count} strings)");

        // Apply the language to WinUI's own strings
        try
        {
            Microsoft.Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride = resolved;
        }
        catch (Exception ex)
        {
            Log.Write($"[Language] Could not set WinUI's language: {ex.Message}");
        }

        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs("Item[]"));
    }

    public void RefreshAvailable() => Available = ScanAvailable();

    private string Resolve(string? code)
    {
        var codes = Available.Select(l => l.Code).ToList();
        if (!string.IsNullOrWhiteSpace(code) && !code.Equals(AutoCode, StringComparison.OrdinalIgnoreCase))
        {
            var exact = codes.FirstOrDefault(c => c.Equals(code, StringComparison.OrdinalIgnoreCase));
            if (exact != null) return exact;
        }

        var ui = CultureInfo.CurrentUICulture;
        return codes.FirstOrDefault(c => c.Equals(ui.Name, StringComparison.OrdinalIgnoreCase))
               ?? codes.FirstOrDefault(c => c.StartsWith(ui.TwoLetterISOLanguageName + "-", StringComparison.OrdinalIgnoreCase))
               ?? FallbackCode;
    }

    private static List<LanguageInfo> ScanAvailable()
    {
        var found = new List<LanguageInfo>();
        try
        {
            foreach (var path in Directory.EnumerateFiles(AppPaths.LanguageDir, "*.json"))
            {
                if (ReadFile(path) is not { } file) continue;
                var code = string.IsNullOrWhiteSpace(file.Code) ? Path.GetFileNameWithoutExtension(path) : file.Code;
                found.Add(new LanguageInfo(code, string.IsNullOrWhiteSpace(file.Name) ? code : file.Name));
            }
        }
        catch (Exception ex)
        {
            Log.Write($"[Language] Could not scan the language files: {ex.Message}");
        }

        if (found.Count == 0) found.Add(new LanguageInfo(FallbackCode, "English"));
        return found.DistinctBy(l => l.Code, StringComparer.OrdinalIgnoreCase)
            .OrderBy(l => l.Code, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static LanguageFile? ReadFile(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<LanguageFile>(File.ReadAllText(path), Options) : null;
        }
        catch (Exception ex)
        {
            Log.Write($"[Language] Could not read {Path.GetFileName(path)}: {ex.Message}");
            return null;
        }
    }

    private static LanguageFile? ReadEmbedded(string code)
    {
        try
        {
            using var stream = typeof(Localizer).Assembly.GetManifestResourceStream($"Language.{code}.json");
            return stream == null ? null : JsonSerializer.Deserialize<LanguageFile>(stream, Options);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Writes out the bundled languages, replacing older copies (lower version) of the same language.</summary>
    private static void ExtractBundledFiles()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.LanguageDir);
        }
        catch (Exception ex)
        {
            Log.Write($"[Language] Could not create the folder: {ex.Message}");
            return;
        }

        foreach (var code in Bundled)
        {
            var target = Path.Combine(AppPaths.LanguageDir, code + ".json");
            try
            {
                if (ReadEmbedded(code) is not { } embedded) continue;
                if (ReadFile(target) is { } existing && existing.Version >= embedded.Version) continue;

                using var stream = typeof(Localizer).Assembly.GetManifestResourceStream($"Language.{code}.json");
                if (stream == null) continue;
                using var output = File.Create(target);
                stream.CopyTo(output);
            }
            catch (Exception ex)
            {
                Log.Write($"[Language] Could not write {code}.json: {ex.Message}");
            }
        }
    }
}

/// <summary>Short form for looking up strings from code.</summary>
public static class L
{
    public static string Get(string key) => Localizer.Instance.Get(key);

    public static string Format(string key, params object?[] args) => Localizer.Instance.Format(key, args);
}
