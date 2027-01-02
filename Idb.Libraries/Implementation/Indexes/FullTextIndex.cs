// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using System.Globalization;
using System.Text;

namespace InterfaceDB.Engine.Indexes;

/// <summary>How a full-text clause combines its words. A trailing * matches a word prefix.</summary>
public enum WordMatch { All, Any }

internal readonly record struct WordTerm(string Word, bool Prefix);

// Documents and searches share one Unicode tokenizer. Repetitions never add
// a second posting. Query syntax is interpreted only while parsing a request.
internal static class WordAnalyzer
{
    internal const string Version = "words-nfc-upper-1";

    internal static string[] Words(string text, CancellationToken token, HashSet<string>? required = null)
    {
        var reader = new WordReader(text, token);
        if (required is not null)
        {
            // Reuse the parsed query strings. Ignore unrelated vocabulary before
            // allocating document strings, per-word postings or prefix entries.
            var wanted = required.GetAlternateLookup<ReadOnlySpan<char>>();
            HashSet<string>? matches = null;
            while (reader.TryRead(false, out var candidate, out _))
            {
                if (!wanted.TryGetValue(candidate, out var found)) continue;
                if (required.Count == 1) return [found];
                matches ??= new(StringComparer.Ordinal);
                if (matches.Add(found) && matches.Count == required.Count) break;
            }
            return matches?.ToArray() ?? [];
        }
        var words = new HashSet<string>(StringComparer.Ordinal);
        // Probe directly from the normalized text. Only distinct words need
        // a string that outlives this document.
        var lookup = words.GetAlternateLookup<ReadOnlySpan<char>>();
        while (reader.TryRead(false, out var word, out _)) lookup.Add(word);
        return words.ToArray();
    }

    internal static WordTerm[] Parse(string text, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 16384)
            throw new ArgumentException("A full-text clause requires 1 to 16384 characters.");
        var reader = new WordReader(text, token);
        var terms = new HashSet<WordTerm>();
        while (reader.TryRead(true, out var word, out bool prefix))
            if (terms.Add(new(word.ToString(), prefix)) && terms.Count > 64) break;
        if (terms.Count is 0 or > 64) throw new ArgumentException("A full-text clause requires 1 to 64 distinct words.");
        return terms.ToArray();
    }

    private struct WordReader
    {
        private readonly string _text;
        private readonly CancellationToken _token;
        private int _offset;
        private int _nextCheck;

        internal WordReader(string text, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            _text = text.Normalize(NormalizationForm.FormC).ToUpperInvariant();
            _token = token;
        }

        internal bool TryRead(bool query, out ReadOnlySpan<char> word, out bool prefix)
        {
            int start = -1;
            prefix = false;
            while (_offset < _text.Length)
            {
                var index = _offset;
                if (index >= _nextCheck)
                {
                    _token.ThrowIfCancellationRequested();
                    _nextCheck = index + 1024;
                }
                var c = _text[index];
                _offset++;
                bool part = char.IsAsciiLetterOrDigit(c);
                if (!char.IsAscii(c))
                {
                    var rune = Rune.GetRuneAt(_text, index);
                    _offset = index + rune.Utf16SequenceLength;
                    part = Rune.IsLetterOrDigit(rune) || start >= 0 &&
                        Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark;
                }
                if (part)
                {
                    if (start < 0) start = index;
                    continue;
                }
                if (query && c == '*')
                {
                    if (start < 0) throw new ArgumentException("A prefix requires a word before *.");
                    if (_offset < _text.Length && Rune.IsLetterOrDigit(Rune.GetRuneAt(_text, _offset)))
                        throw new ArgumentException("Use * only at the end of a search word.");
                    prefix = true;
                }
                if (start < 0) continue;
                word = _text.AsSpan(start, index - start);
                return true;
            }
            word = start >= 0 ? _text.AsSpan(start) : default;
            return start >= 0;
        }
    }
}

// Keep the hot exact lookup in a dictionary. Use the configured prefix
// provider (RadixForge in the managed engine) once per distinct term.
internal sealed class FullTextIndex(IPropertyIndexFactory factory) : IDisposable
{
    private readonly Dictionary<string, HashSet<string>> _postings = new(StringComparer.Ordinal);
    private readonly IPropertyIndex _lexicon = factory.Create(typeof(string), IndexFeatures.Prefix);

    // Cardinality only, borrowed under the owning store's read lock.
    internal int DocumentCount(string word) => _postings.TryGetValue(word, out var keys) ? keys.Count : 0;

    internal void Add(string key, string[] words)
    {
        foreach (var word in words)
        {
            if (!_postings.TryGetValue(word, out var keys))
            {
                _postings.Add(word, keys = new(StringComparer.Ordinal));
                _lexicon.Add(word, word);
            }
            keys.Add(key);
        }
    }

    internal void Remove(string key, string[] words)
    {
        foreach (var word in words)
        {
            if (!_postings.TryGetValue(word, out var keys) || !keys.Remove(key))
                throw new InvalidDataException("A full-text posting is missing.");
            if (keys.Count != 0) continue;
            _lexicon.Remove(word, word);
            _postings.Remove(word);
        }
    }

    internal HashSet<string> Match(WordTerm[] terms, WordMatch mode, int maximum, CancellationToken token,
        IReadOnlySet<string>? visible = null, bool paged = false)
    {
        var sets = FindPostings(terms, mode, maximum, token, visible, paged);
        // A prefix expansion owns its already scoped and bounded union. Exact postings are borrowed.
        if (terms.Length == 1 && terms[0].Prefix)
        {
            token.ThrowIfCancellationRequested();
            return sets[0];
        }
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (sets.Count == 0) return result;
        if (mode == WordMatch.Any)
        {
            foreach (var set in sets) Union(result, set, maximum, token, visible, paged);
            return result;
        }
        sets.Sort(static (a, b) => a.Count.CompareTo(b.Count));
        bool smaller = visible is not null && visible.Count < sets[0].Count;
        foreach (var key in smaller ? visible! : sets[0])
        {
            token.ThrowIfCancellationRequested();
            if (!smaller && visible is not null && !visible.Contains(key)) continue;
            int i = smaller ? 0 : 1;
            while (i < sets.Count && sets[i].Contains(key)) i++;
            if (i == sets.Count && result.Add(key) && result.Count > maximum)
                throw Limit("The full-text candidate limit was exceeded.", paged);
        }
        return result;
    }

    // Borrow postings only under the owning read lock. An ordered page can probe a
    // handful of keys without enumerating or copying an entire common-word posting.
    internal Func<string, bool> Probe(WordTerm[] terms, WordMatch mode, int maximum, CancellationToken token,
        IReadOnlySet<string>? visible)
    {
        var sets = FindPostings(terms, mode, maximum, token, visible, paged: true);
        if (sets.Count == 0) return static _ => false;
        if (sets.Count == 1) return sets[0].Contains;
        bool any = mode == WordMatch.Any;
        if (!any) sets.Sort(static (a, b) => a.Count.CompareTo(b.Count));
        return key =>
        {
            foreach (var set in sets) if (set.Contains(key) == any) return any;
            return !any;
        };
    }

    private List<HashSet<string>> FindPostings(WordTerm[] terms, WordMatch mode, int maximum,
        CancellationToken token, IReadOnlySet<string>? visible, bool paged)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        var sets = new List<HashSet<string>>(terms.Length);
        foreach (var term in terms)
        {
            token.ThrowIfCancellationRequested();
            if (term.Prefix)
            {
                if (_lexicon.EstimateCount(SearchComparisonOperator.StartsWith, term.Word) > maximum)
                    throw Limit("The prefix exceeds the distinct-term limit.", paged);
                var expanded = _lexicon.Search(SearchComparisonOperator.StartsWith, term.Word)
                    ?? throw new NotSupportedException("The registered provider cannot search term prefixes.");
                var keys = new HashSet<string>(StringComparer.Ordinal);
                foreach (var word in expanded)
                {
                    token.ThrowIfCancellationRequested();
                    Union(keys, _postings[word], maximum, token, visible, paged);
                }
                sets.Add(keys);
            }
            else if (_postings.TryGetValue(term.Word, out var set)) sets.Add(set);
            else if (mode == WordMatch.All) return [];
        }
        return sets;
    }

    private static void Union(HashSet<string> result, HashSet<string> add, int limit, CancellationToken token,
        IReadOnlySet<string>? visible, bool paged)
    {
        bool smaller = visible is not null && visible.Count < add.Count;
        var check = smaller ? add : visible;
        foreach (var key in smaller ? visible! : add)
        {
            token.ThrowIfCancellationRequested();
            if (check is not null && !check.Contains(key)) continue;
            if (result.Add(key) && result.Count > limit)
                throw Limit("The full-text candidate limit was exceeded.", paged);
        }
    }

    private static InvalidOperationException Limit(string message, bool paged) => paged
        ? new InterfaceDB.Repositories.QueryBudgetExceededException(message) : new InvalidOperationException(message);

    internal void Clear() { _postings.Clear(); _lexicon.Clear(); }
    public void Dispose() { _postings.Clear(); _lexicon.Dispose(); }
}
