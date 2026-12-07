using System.Text.Encodings.Web;
using System.Text.Json;

namespace RejoinPass.Services;

internal static class JsonFile
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Reads a JSON file. Null when there is none; an unreadable file is renamed to "*.bad".</summary>
    public static T? Read<T>(string path) where T : class
    {
        string text;
        try
        {
            if (!File.Exists(path)) return null;
            text = File.ReadAllText(path);
        }
        catch (Exception ex)
        {
            Log.Write($"[Json] Could not read {path}: {ex.Message}");
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(text, Options);
        }
        catch (Exception ex)
        {
            Log.Write($"[Json] {path} is damaged and was moved aside: {ex.Message}");
            try { File.Move(path, path + ".bad", overwrite: true); } catch { }
            return null;
        }
    }

    public static void Write<T>(string path, T value)
    {
        try
        {
            WriteAtomic(path, stream => JsonSerializer.Serialize(stream, value, Options));
        }
        catch (Exception ex)
        {
            Log.Write($"[Json] Could not write {path}: {ex.Message}");
        }
    }

    /// <summary>Writes to a temporary file, flushes it and replaces the target. Throws on failure.</summary>
    public static void WriteAtomic(string path, Action<Stream> write)
    {
        var tmp = path + ".tmp";
        using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            write(stream);
            stream.Flush(flushToDisk: true);
        }

        File.Move(tmp, path, overwrite: true);
    }
}

internal static class Log
{
    private static readonly object Gate = new();

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                var file = new FileInfo(AppPaths.DiagnosticLogFile);
                if (file.Exists && file.Length > 1024 * 1024) file.Delete();
                File.AppendAllText(AppPaths.DiagnosticLogFile, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}");
            }
            System.Diagnostics.Debug.WriteLine(message);
        }
        catch
        {
        }
    }
}
