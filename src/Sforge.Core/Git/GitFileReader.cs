using System.Diagnostics;
using System.Text;

namespace Sforge.Core.Git;

/// <summary>Where file contents come from: a commit, the index, or the working tree.</summary>
public abstract record FileSource
{
    public sealed record Commit(string Sha) : FileSource;

    public sealed record Index : FileSource;

    public sealed record WorkingTree : FileSource;
}

/// <summary>Lists and reads files of a repository from a commit, the index, or the working tree.</summary>
public sealed class GitFileReader(GitRunner git)
{
    public IReadOnlyList<string> ListFiles(FileSource source)
    {
        var output = source switch
        {
            FileSource.Commit c => git.Run("ls-tree", "-r", "--name-only", "-z", c.Sha).StdOut,
            FileSource.Index => git.Run("ls-files", "-z").StdOut,
            _ => git.Run("ls-files", "-z", "--cached", "--others", "--exclude-standard").StdOut,
        };
        return output.Split('\0', StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>Reads the files; a path that does not exist in the source maps to null.</summary>
    public IReadOnlyDictionary<string, string?> Read(FileSource source, IEnumerable<string> paths)
    {
        var list = paths.Distinct(StringComparer.Ordinal).ToList();
        if (source is FileSource.WorkingTree)
        {
            return list.ToDictionary(p => p, p =>
            {
                var full = Path.Combine(git.WorkingDirectory, p);
                return File.Exists(full) ? File.ReadAllText(full) : null;
            }, StringComparer.Ordinal);
        }

        var prefix = source is FileSource.Commit c ? c.Sha : string.Empty;
        return ReadBatch(list.Select(p => (p, $"{prefix}:{p}")).ToList());
    }

    /// <summary>Reads many blobs through one <c>git cat-file --batch</c> process.</summary>
    private Dictionary<string, string?> ReadBatch(List<(string Path, string Spec)> items)
    {
        var result = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (items.Count == 0)
        {
            return result;
        }

        var info = new ProcessStartInfo("git", "cat-file --batch")
        {
            WorkingDirectory = git.WorkingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Cannot start git.");
        var stdout = process.StandardOutput.BaseStream;
        var stdin = process.StandardInput;
        stdin.NewLine = "\n";
        foreach (var (path, spec) in items)
        {
            stdin.WriteLine(spec);
            stdin.Flush();
            var header = ReadLine(stdout);
            if (header.EndsWith(" missing", StringComparison.Ordinal))
            {
                result[path] = null;
                continue;
            }

            var size = int.Parse(header[(header.LastIndexOf(' ') + 1)..], System.Globalization.CultureInfo.InvariantCulture);
            var buffer = new byte[size];
            var read = 0;
            while (read < size)
            {
                var n = stdout.Read(buffer, read, size - read);
                if (n <= 0)
                {
                    throw new EndOfStreamException("git cat-file ended early.");
                }

                read += n;
            }

            stdout.ReadByte(); // The line feed after each blob.
            result[path] = Encoding.UTF8.GetString(buffer);
        }

        stdin.Close();
        process.WaitForExit();
        return result;
    }

    private static string ReadLine(Stream stream)
    {
        var bytes = new List<byte>();
        int b;
        while ((b = stream.ReadByte()) >= 0 && b != '\n')
        {
            bytes.Add((byte)b);
        }

        return Encoding.UTF8.GetString(bytes.ToArray());
    }
}
