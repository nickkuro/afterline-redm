using System.Runtime.CompilerServices;
using System.Text;

namespace Afterline.Services;

// Reads chatlogs without blocking the capture writer. File.ReadLines and
// File.ReadAllLines(Async) open with FileShare.Read, which makes a concurrent
// append to the active chatlog fail with "being used by another process".
internal static class SharedFileReader
{
    public static StreamReader OpenText(string path, int bufferSize = 16 * 1024)
        => new(
            new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize,
                FileOptions.SequentialScan),
            Encoding.UTF8,
            detectEncodingFromByteOrderMarks: true);

    public static IEnumerable<string> ReadLines(string path)
    {
        using StreamReader reader = OpenText(path);
        while (reader.ReadLine() is { } line)
            yield return line;
    }

    public static async Task<string[]> ReadAllLinesAsync(string path, CancellationToken cancellationToken = default)
    {
        var lines = new List<string>();
        using StreamReader reader = OpenText(path);
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
            lines.Add(line);
        return lines.ToArray();
    }
}
