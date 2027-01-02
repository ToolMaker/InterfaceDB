// Copyright (c) 2026 Ernie Gunning. All rights reserved.
//
// Licensed under the InterfaceDB Source-Available License 1.0.
// See LICENSE in the project root for license terms.
//
// https://github.com/ToolMaker/InterfaceDB

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace InterfaceDB.Tools.Designer;

public sealed record CodeSegment(string Text, string? Style);

public interface ICodeHighlighter
{
    IReadOnlyList<List<CodeSegment>> Highlight(string code);
}

/// <summary>Produces plain text segments. Razor encodes the text when rendering each line.</summary>
public sealed class CSharpHighlighter : ICodeHighlighter
{
    public IReadOnlyList<List<CodeSegment>> Highlight(string code)
    {
        var lines = new List<List<CodeSegment>> { new() };
        var source = code.ReplaceLineEndings("\n");
        if (source.Length > 150_000) { Append(source, null); return lines; }

        foreach (var token in SyntaxFactory.ParseTokens(source))
        {
            foreach (var trivia in token.LeadingTrivia) Append(trivia.ToFullString(), Color(trivia));
            string? style = token.IsKeyword() || token.IsContextualKeyword() ? "d-keyword" : token.Kind() switch
            {
                SyntaxKind.StringLiteralToken or SyntaxKind.CharacterLiteralToken or SyntaxKind.SingleLineRawStringLiteralToken
                    or SyntaxKind.MultiLineRawStringLiteralToken or SyntaxKind.NumericLiteralToken => "d-literal",
                SyntaxKind.IdentifierToken when token.Text.Length > 0 && char.IsUpper(token.Text[0]) => "d-identifier",
                _ => null
            };
            Append(token.Text, style);
            foreach (var trivia in token.TrailingTrivia) Append(trivia.ToFullString(), Color(trivia));
        }
        return lines;

        void Append(string text, string? style)
        {
            if (text.Length == 0) return;
            var pieces = text.Split('\n');
            for (int i = 0; i < pieces.Length; i++)
            {
                if (i > 0) lines.Add([]);
                if (pieces[i].Length > 0) lines[^1].Add(new(pieces[i], style));
            }
        }
    }

    private static string? Color(SyntaxTrivia t) => t.IsKind(SyntaxKind.WhitespaceTrivia) || t.IsKind(SyntaxKind.EndOfLineTrivia)
        ? null : "d-comment";
}
