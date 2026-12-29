using System;
using System.Collections.Generic;
using System.IO;

namespace CustomVnc;

// What the app remembers between runs, as name=value lines. Passwords are never saved.
class Settings
{
    static readonly string File_ = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.Create), "customVNC", "settings.txt");
    readonly Dictionary<string, string> values = new();

    public Settings()
    {
        try
        {
            foreach (string line in File.ReadAllLines(File_))
                if (line.IndexOf('=') is > 0 and var eq) values[line[..eq]] = line[(eq + 1)..];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public string this[string name, string fallback] => values.TryGetValue(name, out string? v) ? v : fallback;
    public bool Is(string name, bool fallback) => this[name, fallback.ToString()] == "True";

    public void Save(params (string Name, object Value)[] all)
    {
        foreach (var (name, value) in all) values[name] = value.ToString()!;
        var lines = new List<string>();
        foreach (var pair in values) lines.Add(pair.Key + "=" + pair.Value);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(File_)!);
            File.WriteAllLines(File_, lines);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
