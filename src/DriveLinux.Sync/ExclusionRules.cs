using System.Text.RegularExpressions;

namespace DriveLinux.Sync;

/// <summary>A pattern refused as an exclusion rule, with the reason.</summary>
public sealed class ExclusionRuleException(string message) : Exception(message);

/// <summary>
/// A root's exclusion rules: paths relative to the root that are not synchronised in either direction. An object is
/// excluded when its own path or any folder above it matches a rule, so a rule over a folder covers everything in it.
/// </summary>
/// <remarks>
/// <para>
/// A rule is a pattern in the form of gitignore's commonest lines. A pattern with no slash inside it, such as
/// <c>node_modules</c> or <c>*.log</c>, matches a name at any depth. A pattern with a slash inside it, or a leading one,
/// such as <c>build/cache</c> or <c>/drafts</c>, is matched from the root. A trailing slash matches folders only. In a
/// name, <c>*</c> matches any run of characters and <c>?</c> one character; a segment of <c>**</c> matches any number of
/// folders. Every other character is literal, and a name matches only when the whole of it does, a final newline
/// included. A rule cannot begin with <c>!</c> or <c>#</c>, which gitignore reads as a negation and a comment.
/// </para>
/// <para>
/// A rule is matched in one walk along the path that carries every place in the rule the path could have reached so far,
/// so a rule of many <c>**</c> segments tests each of its segments at most once against each name rather than once for
/// every way of dividing the path among them. Each segment is matched by the non-backtracking engine, in time linear in
/// the name, so no pattern within a name can be made expensive either.
/// </para>
/// <para>
/// A rule matching every object is refused, because it would stop the whole root and the root has its own pause for
/// that; so are rules that name the root itself, step outside it with <c>..</c> or <c>.</c>, or hold a NUL.
/// </para>
/// </remarks>
public sealed class ExclusionRules
{
    /// <summary>The most rules a root may hold.</summary>
    public const int MostRules = 256;

    /// <summary>The longest pattern accepted, in characters.</summary>
    public const int LongestPattern = 1024;

    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(100);

    private readonly Rule[] _rules;

    private ExclusionRules(IReadOnlyList<string> patterns, Rule[] rules)
    {
        Patterns = patterns;
        _rules = rules;
    }

    public static ExclusionRules None { get; } = new([], []);

    /// <summary>Gets the rules as they were given, in order.</summary>
    public IReadOnlyList<string> Patterns { get; }

    public bool IsEmpty => _rules.Length == 0;

    /// <exception cref="ExclusionRuleException">A pattern is refused, with the reason.</exception>
    public static ExclusionRules Parse(IEnumerable<string> patterns)
    {
        var given = patterns.ToArray();
        if (given.Length > MostRules)
        {
            throw new ExclusionRuleException($"A synced folder can have up to {MostRules} exclusion rules");
        }

        if (given.Distinct(StringComparer.Ordinal).Count() != given.Length)
        {
            throw new ExclusionRuleException("This exclusion rule is listed twice");
        }

        return new ExclusionRules(given, [.. given.Select(Compile)]);
    }

    /// <summary>Whether the object at a path relative to the root, or any folder above it, matches a rule.</summary>
    public bool IsExcluded(string relativePath, bool isDirectory)
    {
        if (_rules.Length == 0 || string.IsNullOrEmpty(relativePath))
        {
            return false;
        }

        var segments = relativePath.Split('/');
        return _rules.Any(rule => rule.Matches(segments, isDirectory));
    }

    /// <summary>
    /// The shortest part of a path that a rule excludes: the object itself, or the highest folder above it that matches.
    /// Null when nothing on the path is excluded.
    /// </summary>
    public string? ExcludedAncestor(string relativePath, bool isDirectory)
    {
        if (_rules.Length == 0 || string.IsNullOrEmpty(relativePath))
        {
            return null;
        }

        var segments = relativePath.Split('/');
        var matched = _rules.Select(rule => rule.MatchedLengths(segments, isDirectory)).ToArray();
        for (var length = 1; length <= segments.Length; length++)
        {
            if (matched.Any(lengths => lengths[length]))
            {
                return string.Join('/', segments, 0, length);
            }
        }

        return null;
    }

    private static Rule Compile(string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            throw new ExclusionRuleException("Enter an exclusion rule");
        }

        if (pattern.Length > LongestPattern)
        {
            throw new ExclusionRuleException($"An exclusion rule can contain up to {LongestPattern} characters");
        }

        if (pattern.Contains('\0', StringComparison.Ordinal))
        {
            throw new ExclusionRuleException("An exclusion rule can't contain a NUL character");
        }

        // In gitignore's form a leading ! negates a pattern and a leading # makes the line a comment; taken literally here,
        // either would exclude something other than what its writer meant, so both are refused with the literal spelling.
        if (pattern[0] is '!' or '#')
        {
            throw new ExclusionRuleException($"A rule starting with {pattern[0]} means {(pattern[0] == '!' ? "a negation" : "a comment")} in gitignore. These rules don't support that. To exclude items named {pattern} at any depth, use **/{pattern}");
        }

        var directoryOnly = pattern.EndsWith('/');
        var anchored = pattern.StartsWith('/') || pattern.TrimEnd('/').TrimStart('/').Contains('/', StringComparison.Ordinal);
        var body = pattern.Trim('/');
        if (body.Length == 0)
        {
            throw new ExclusionRuleException($"The rule {pattern} names the synced folder itself. Pause the folder instead");
        }

        var segments = body.Split('/');
        if (segments.Any(segment => segment is "" or "." or ".."))
        {
            throw new ExclusionRuleException($"The rule {pattern} contains an empty name, . or ..");
        }

        if (segments.All(segment => segment.Trim('*').Length == 0))
        {
            throw new ExclusionRuleException($"The rule {pattern} matches every item. Pause the folder instead");
        }

        // Anchored at \A and \z, because $ also matches before a final newline, which a Linux name may end in.
        var compiled = segments.Select(segment => segment == "**" ? null : new Regex(
            @"\A" + Regex.Escape(segment).Replace(@"\*", "[^/]*", StringComparison.Ordinal).Replace(@"\?", "[^/]", StringComparison.Ordinal) + @"\z",
            RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
            MatchTimeout)).ToArray();
        return new Rule(compiled, anchored, directoryOnly);
    }

    /// <summary>One compiled rule; a null segment is <c>**</c>.</summary>
    private sealed record Rule(Regex?[] Segments, bool Anchored, bool DirectoryOnly)
    {
        public bool Matches(string[] path, bool isDirectory) => MatchedLengths(path, isDirectory).Skip(1).Any(matched => matched);

        /// <summary>
        /// For each number of a path's first segments, from none to all, whether the rule matches them as one object. A
        /// prefix shorter than the path is a folder above the object.
        /// </summary>
        public bool[] MatchedLengths(string[] path, bool isDirectory)
        {
            var matched = new bool[path.Length + 1];
            if (!Anchored)
            {
                for (var length = 1; length <= path.Length; length++)
                {
                    matched[length] = Segments.Length == 1 && Segments[0] is { } name && name.IsMatch(path[length - 1]);
                }
            }
            else
            {
                var reached = new bool[Segments.Length + 1];
                reached[0] = true;
                PassOverGlobstars(reached);
                for (var index = 0; index < path.Length; index++)
                {
                    var next = new bool[Segments.Length + 1];
                    for (var rule = 0; rule < Segments.Length; rule++)
                    {
                        if (!reached[rule])
                        {
                            continue;
                        }

                        if (Segments[rule] is not { } segment)
                        {
                            next[rule] = true;

                            // A final ** has now passed over at least one segment, which is all it asks.
                            next[rule + 1] |= rule == Segments.Length - 1;
                        }
                        else if (segment.IsMatch(path[index]))
                        {
                            next[rule + 1] = true;
                        }
                    }

                    PassOverGlobstars(next);
                    reached = next;
                    matched[index + 1] = reached[Segments.Length];
                }
            }

            if (DirectoryOnly && !isDirectory)
            {
                matched[path.Length] = false;
            }

            return matched;
        }

        /// <summary>
        /// A <c>**</c> may match no folder, so a place before one reaches the place after it as well; a final <c>**</c> matches
        /// what lies inside a folder and never the folder itself, as gitignore's does.
        /// </summary>
        private void PassOverGlobstars(bool[] reached)
        {
            for (var rule = 0; rule < Segments.Length - 1; rule++)
            {
                if (reached[rule] && Segments[rule] is null)
                {
                    reached[rule + 1] = true;
                }
            }
        }
    }
}
