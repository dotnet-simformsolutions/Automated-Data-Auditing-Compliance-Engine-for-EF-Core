namespace Simform.Data.Auditing.Internal;

/// <summary>
/// Matches property names against <see cref="AuditOptions.SensitivePropertyNames"/> by word, so
/// that <c>UserPassword</c>, <c>ResetToken</c>, <c>StripeApiKey</c> and <c>client_secret</c> are
/// caught by the entries <c>Password</c>, <c>Token</c>, <c>ApiKey</c> and <c>Secret</c>.
/// </summary>
/// <remarks>
/// <para>
/// A name is split into words at case changes (<c>ApiKey</c> → api, key; <c>APIKey</c> → api,
/// key), letter/digit boundaries and separators (<c>_</c>, <c>-</c>, <c>.</c>). It is sensitive when
/// some run of consecutive words, joined, equals a configured name with its separators removed.
/// Matching whole words rather than substrings is what keeps <c>Lessons</c> from matching
/// <c>Ssn</c>.
/// </para>
/// <para>
/// Word matching over-masks some names (<c>TokenCount</c>, <c>PasswordChangedAt</c>). That is the
/// safe direction for an append-only table, and <see cref="AuditOptions.NonSensitivePropertyNames"/>
/// exempts them by exact name. Only consulted when a plan is built, never on the save path.
/// </para>
/// </remarks>
internal static class SensitiveNameMatcher
{
    public static bool IsSensitive(string name, AuditOptions options)
    {
        for (var i = 0; i < options.NonSensitivePropertyNames.Count; i++)
        {
            if (string.Equals(options.NonSensitivePropertyNames[i], name, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        var words = SplitWords(name);

        for (var i = 0; i < options.SensitivePropertyNames.Count; i++)
        {
            var target = Normalize(options.SensitivePropertyNames[i]);
            if (target.Length > 0 && ContainsRun(words, target))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether consecutive words, concatenated, spell <paramref name="target"/> exactly.</summary>
    private static bool ContainsRun(List<string> words, string target)
    {
        for (var start = 0; start < words.Count; start++)
        {
            var length = 0;
            for (var end = start; end < words.Count; end++)
            {
                var word = words[end];
                if (length + word.Length > target.Length
                    || string.CompareOrdinal(target, length, word, 0, word.Length) != 0)
                {
                    break;
                }

                length += word.Length;
                if (length == target.Length)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Lower-cases and strips separators, so <c>Client_Secret</c> becomes <c>clientsecret</c>.</summary>
    private static string Normalize(string name)
    {
        var buffer = new char[name.Length];
        var length = 0;
        foreach (var c in name)
        {
            if (char.IsLetterOrDigit(c))
            {
                buffer[length++] = char.ToLowerInvariant(c);
            }
        }

        return new string(buffer, 0, length);
    }

    internal static List<string> SplitWords(string name)
    {
        var words = new List<string>();
        var start = -1;

        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (!char.IsLetterOrDigit(c))
            {
                Flush(i);
                continue;
            }

            if (start >= 0 && IsBoundary(name, i))
            {
                Flush(i);
            }

            if (start < 0)
            {
                start = i;
            }
        }

        Flush(name.Length);
        return words;

        void Flush(int end)
        {
            if (start >= 0)
            {
                words.Add(name[start..end].ToLowerInvariant());
                start = -1;
            }
        }
    }

    private static bool IsBoundary(string name, int i)
    {
        var previous = name[i - 1];
        var current = name[i];

        if (char.IsDigit(previous) != char.IsDigit(current))
        {
            return true;
        }

        if (char.IsLower(previous) && char.IsUpper(current))
        {
            return true;
        }

        // The last capital of an acronym starts the next word: "APIKey" → "API", "Key".
        return char.IsUpper(previous)
            && char.IsUpper(current)
            && i + 1 < name.Length
            && char.IsLower(name[i + 1]);
    }
}
