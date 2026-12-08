using System.Security.Cryptography;
using System.Text;

namespace Sforge.Core.Locking;

/// <summary>What a locked item is.</summary>
public enum LockKind
{
    /// <summary>A test method tagged with an acceptance case id.</summary>
    Test,

    /// <summary>A member or type of the test code that a locked test uses (helper, fake, fixture).</summary>
    Helper,

    /// <summary>A test data file that a locked test reads.</summary>
    DataFile,
}

/// <summary>
/// One locked item (P-04): its key is stable across commits (<c>path::Type.Member</c> or a file path),
/// and its hash covers the content with whitespace and comments removed.
/// </summary>
public sealed record LockedItem(string Key, LockKind Kind, string Path, string Hash, string? CaseId)
{
    /// <summary>The short name used by <c>Sforge-Unlock</c> trailers: <c>Type.Member</c>, or the file path.</summary>
    public string Name => Key.Contains("::", StringComparison.Ordinal) ? Key[(Key.IndexOf("::", StringComparison.Ordinal) + 2)..] : Key;

    public static string HashOf(string normalized) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..16].ToLowerInvariant();

    /// <summary>Normalizes file text so encoding marks and line endings do not count as changes.</summary>
    public static string NormalizeText(string text) => text.TrimStart('﻿').Replace("\r\n", "\n");
}
