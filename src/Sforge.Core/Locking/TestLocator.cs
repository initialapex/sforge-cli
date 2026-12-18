using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Sforge.Core.Locking;

/// <summary>A test tagged with an acceptance case id, as found in source.</summary>
public sealed record TaggedTest(string CaseId, string Path, string Name, string Framework);

/// <summary>
/// Finds the locked items in a set of source files (P-04): tagged test methods, the helpers they use
/// (transitively, within the test code), and the data files they name. C# is analyzed with Roslyn
/// syntax trees; C tests are found by name.
/// </summary>
public static partial class TestLocator
{
    [GeneratedRegex(@"[A-Za-z0-9_./\\-]+\.(json|xml|csv|txt|bin|hex|dat|yaml|yml|ini)", RegexOptions.IgnoreCase)]
    private static partial Regex DataFileLiteral();

    [GeneratedRegex(@"^[ \t]*(?:static[ \t]+)?(?:void|int|bool)[ \t]+(\w+)[ \t]*\([^;{]*\)[ \t]*\n?[ \t]*\{", RegexOptions.Multiline)]
    private static partial Regex CFunctionStart();

    /// <summary>
    /// The path rule of <see cref="TestScope"/>: a path segment that contains "test". It decides only for files
    /// outside every project folder when <c>testPaths</c> is not set.
    /// </summary>
    public static bool IsTestPath(string path) =>
        path.Replace('\\', '/').Split('/').SkipLast(1).Any(s => s.Contains("test", StringComparison.OrdinalIgnoreCase))
        || System.IO.Path.GetFileNameWithoutExtension(path).Contains("test", StringComparison.OrdinalIgnoreCase);

    public static bool IsCSharp(string path) => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);

    public static bool IsC(string path) =>
        path.EndsWith(".c", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".h", StringComparison.OrdinalIgnoreCase);

    /// <summary>The case id as it appears in a C test name: <c>device-list.refresh</c> becomes <c>device_list_refresh</c>.</summary>
    public static string CName(string caseId) => caseId.Replace('.', '_').Replace('-', '_');

    /// <summary>All tagged tests in the test files (C# attributes; C names that contain a known case id).</summary>
    public static List<TaggedTest> FindTagged(IReadOnlyDictionary<string, string?> files, IReadOnlyCollection<string> knownCaseIds)
    {
        var result = new List<TaggedTest>();
        foreach (var (path, content) in files)
        {
            if (content is null)
            {
                continue;
            }

            if (IsCSharp(path))
            {
                var root = CSharpSyntaxTree.ParseText(content).GetRoot();
                foreach (var method in root.DescendantNodes().OfType<MethodDeclarationSyntax>())
                {
                    foreach (var (caseId, framework) in CaseIdsOf(method))
                    {
                        result.Add(new TaggedTest(caseId, path, MemberName(method), framework));
                    }
                }
            }
            else if (IsC(path))
            {
                foreach (var (name, _) in CFunctions(content))
                {
                    foreach (var id in knownCaseIds.Where(id => name.Contains(CName(id), StringComparison.Ordinal)))
                    {
                        result.Add(new TaggedTest(id, path, name, "c"));
                    }
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Builds the locked items of a snapshot from its test files (<see cref="TestScope"/>): tagged tests, their
    /// helpers, and their data files.
    /// </summary>
    public static List<LockedItem> Locate(IReadOnlyDictionary<string, string?> files, IReadOnlyCollection<string> knownCaseIds)
    {
        var items = new Dictionary<string, LockedItem>(StringComparer.Ordinal);
        var csharpFiles = files.Where(f => f.Value is not null && IsCSharp(f.Key))
            .ToDictionary(f => f.Key, f => CSharpSyntaxTree.ParseText(f.Value!).GetRoot(), StringComparer.Ordinal);

        // Every named declaration of the test code, for resolving helpers by name.
        var declarations = csharpFiles
            .SelectMany(f => f.Value.DescendantNodes().Where(IsNamedDeclaration).Select(n => (Path: f.Key, Node: n)))
            .ToList();

        var pending = new Queue<(string Path, SyntaxNode Node)>();
        foreach (var (path, root) in csharpFiles)
        {
            foreach (var method in root.DescendantNodes().OfType<MethodDeclarationSyntax>())
            {
                var ids = CaseIdsOf(method).Select(c => c.CaseId).ToList();
                if (ids.Count == 0)
                {
                    continue;
                }

                var key = $"{path}::{MemberName(method)}";
                items[key] = new LockedItem(key, LockKind.Test, path, HashNode(method), string.Join(",", ids));
                pending.Enqueue((path, method));
            }
        }

        // Helpers: follow the names that locked code uses to declarations of the test code.
        while (pending.Count > 0)
        {
            var (path, node) = pending.Dequeue();
            var used = node.DescendantNodes().OfType<SimpleNameSyntax>().Select(n => n.Identifier.Text)
                .ToHashSet(StringComparer.Ordinal);
            foreach (var (declPath, decl) in declarations)
            {
                var name = DeclaredName(decl);
                if (name is null || !used.Contains(name))
                {
                    continue;
                }

                var key = $"{declPath}::{MemberName(decl)}";
                if (items.ContainsKey(key) || decl.Ancestors().Any(a => a == node) || node.Ancestors().Contains(decl))
                {
                    continue;
                }

                items[key] = new LockedItem(key, LockKind.Helper, declPath, HashNode(decl), null);
                pending.Enqueue((declPath, decl));
            }

            foreach (var file in DataFilesNamedIn(node, path, files))
            {
                items.TryAdd(file, new LockedItem(file, LockKind.DataFile, file,
                    LockedItem.HashOf(LockedItem.NormalizeText(files[file]!)), null));
            }
        }

        // C tests: the whole function body; helpers of C tests are covered at file level.
        foreach (var (path, content) in files.Where(f => f.Value is not null && IsC(f.Key)))
        {
            foreach (var (name, body) in CFunctions(content!))
            {
                var ids = knownCaseIds.Where(id => name.Contains(CName(id), StringComparison.Ordinal)).ToList();
                if (ids.Count == 0)
                {
                    continue;
                }

                var key = $"{path}::{name}";
                items[key] = new LockedItem(key, LockKind.Test, path, LockedItem.HashOf(NormalizeC(body)), string.Join(",", ids));
                var whole = $"{path}";
                items.TryAdd(whole, new LockedItem(whole, LockKind.Helper, path, LockedItem.HashOf(NormalizeC(content!)), null));
            }
        }

        return items.Values.OrderBy(i => i.Key, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// The hash of each given item key in the files, found by the key itself instead of through the tagged tests: a C#
    /// <c>path::Type.Member</c> declaration, a C <c>path::function</c> or whole C file, or a data file by its path. The
    /// hashes are the ones <see cref="Locate"/> computes; a key that is not found is absent from the result. With
    /// several declarations of one name (overloads), the first one counts.
    /// </summary>
    public static Dictionary<string, string> HashesByKey(IReadOnlyDictionary<string, string?> files, IEnumerable<string> keys)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var group in keys.GroupBy(k => k.Split("::", 2)[0], StringComparer.Ordinal))
        {
            var path = group.Key;
            if (files.GetValueOrDefault(path) is not { } content)
            {
                continue;
            }

            var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
            if (IsCSharp(path))
            {
                foreach (var node in CSharpSyntaxTree.ParseText(content).GetRoot().DescendantNodes().Where(IsNamedDeclaration))
                {
                    hashes.TryAdd($"{path}::{MemberName(node)}", HashNode(node));
                }
            }
            else if (IsC(path))
            {
                hashes[path] = LockedItem.HashOf(NormalizeC(content));
                foreach (var (name, body) in CFunctions(content))
                {
                    hashes.TryAdd($"{path}::{name}", LockedItem.HashOf(NormalizeC(body)));
                }
            }
            else
            {
                hashes[path] = LockedItem.HashOf(LockedItem.NormalizeText(content));
            }

            foreach (var key in group.Where(hashes.ContainsKey))
            {
                result[key] = hashes[key];
            }
        }

        return result;
    }

    private static IEnumerable<(string CaseId, string Framework)> CaseIdsOf(MethodDeclarationSyntax method)
    {
        foreach (var attribute in method.AttributeLists.SelectMany(l => l.Attributes))
        {
            var name = attribute.Name.ToString();
            name = name[(name.LastIndexOf('.') + 1)..];
            if (name.EndsWith("Attribute", StringComparison.Ordinal))
            {
                name = name[..^"Attribute".Length];
            }

            var args = attribute.ArgumentList?.Arguments.Select(a => Literal(a.Expression)).ToList() ?? [];
            switch (name)
            {
                case "Trait" when args.Count == 2 && args[0] == "AC" && args[1] is not null:
                    yield return (args[1]!, "xunit");
                    break;
                case "Property" when args.Count == 2 && args[0] == "AC" && args[1] is not null:
                    yield return (args[1]!, "nunit");
                    break;
                case "TestCategory" when args.Count == 1 && args[0] is not null:
                    yield return (args[0]!, "mstest");
                    break;
            }
        }
    }

    private static string? Literal(ExpressionSyntax expression) =>
        expression is LiteralExpressionSyntax { Token.Value: string value } ? value : null;

    private static bool IsNamedDeclaration(SyntaxNode node) =>
        node is MethodDeclarationSyntax or PropertyDeclarationSyntax or FieldDeclarationSyntax
            or BaseTypeDeclarationSyntax or ConstructorDeclarationSyntax;

    private static string? DeclaredName(SyntaxNode node) => node switch
    {
        MethodDeclarationSyntax m => m.Identifier.Text,
        PropertyDeclarationSyntax p => p.Identifier.Text,
        FieldDeclarationSyntax f => f.Declaration.Variables.FirstOrDefault()?.Identifier.Text,
        BaseTypeDeclarationSyntax t => t.Identifier.Text,
        _ => null,
    };

    /// <summary><c>Type.Member</c>, or <c>Type</c> for a type; nested types are joined with dots.</summary>
    private static string MemberName(SyntaxNode node)
    {
        var types = node.AncestorsAndSelf().OfType<BaseTypeDeclarationSyntax>()
            .Select(t => t.Identifier.Text).Reverse().ToList();
        var own = node is BaseTypeDeclarationSyntax ? null : DeclaredName(node) ?? (node as ConstructorDeclarationSyntax)?.Identifier.Text;
        return string.Join(".", own is null ? types : types.Append(own));
    }

    /// <summary>Token texts joined by single spaces: comments and formatting do not change the hash.</summary>
    private static string HashNode(SyntaxNode node) =>
        LockedItem.HashOf(string.Join(" ", node.DescendantTokens().Select(t => t.Text)));

    private static IEnumerable<string> DataFilesNamedIn(SyntaxNode node, string path, IReadOnlyDictionary<string, string?> files)
    {
        var folder = System.IO.Path.GetDirectoryName(path)?.Replace('\\', '/') ?? string.Empty;
        foreach (var literal in node.DescendantTokens().Where(t => t.IsKind(SyntaxKind.StringLiteralToken)))
        {
            foreach (Match match in DataFileLiteral().Matches(literal.ValueText))
            {
                var name = match.Value.Replace('\\', '/').TrimStart('.', '/');
                var hit = files.Keys.FirstOrDefault(k =>
                    files[k] is not null
                    && (k.Equals(name, StringComparison.OrdinalIgnoreCase)
                        || k.Equals($"{folder}/{name}", StringComparison.OrdinalIgnoreCase)
                        || k.EndsWith("/" + name, StringComparison.OrdinalIgnoreCase)));
                if (hit is not null)
                {
                    yield return hit;
                }
            }
        }
    }

    /// <summary>C function definitions with their bodies, found by brace matching.</summary>
    internal static IEnumerable<(string Name, string Body)> CFunctions(string content)
    {
        var text = LockedItem.NormalizeText(content);
        foreach (Match match in CFunctionStart().Matches(text))
        {
            var start = match.Index + match.Length - 1;
            var depth = 0;
            for (var i = start; i < text.Length; i++)
            {
                depth += text[i] switch { '{' => 1, '}' => -1, _ => 0 };
                if (depth == 0)
                {
                    yield return (match.Groups[1].Value, text[match.Index..(i + 1)]);
                    break;
                }
            }
        }
    }

    /// <summary>C text without comments and with whitespace collapsed.</summary>
    private static string NormalizeC(string text)
    {
        var withoutBlock = Regex.Replace(text, @"/\*.*?\*/", " ", RegexOptions.Singleline);
        var withoutLine = Regex.Replace(withoutBlock, @"//[^\n]*", " ");
        var sb = new StringBuilder();
        foreach (var part in withoutLine.Split((char[])[' ', '\t', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries))
        {
            sb.Append(part).Append(' ');
        }

        return sb.ToString().TrimEnd();
    }
}
