using System.Text.Json;

namespace BehaviorLock.Tests;

/// <summary>Reads a profile file or a pending file that the guard wrote, as plain JSON.</summary>
internal static class WrittenFile
{
    /// <summary>
    /// Returns the keys of the file and their lists. Every file that the guard writes has the format key
    /// first. This checks it and leaves it out, so that a test sees the other keys only.
    /// </summary>
    public static Dictionary<string, string[]> Read(string path)
    {
        var file = JsonSerializer.Deserialize<Dictionary<string, string[]>>(File.ReadAllText(path))!;

        Assert.Equal(ProfileFile.FormatKey, file.Keys.First());
        Assert.Equal([$"{ProfileFile.CurrentFormat}"], file[ProfileFile.FormatKey]);

        file.Remove(ProfileFile.FormatKey);
        return file;
    }
}
