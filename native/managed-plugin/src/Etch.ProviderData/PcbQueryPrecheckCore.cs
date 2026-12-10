using System;
using System.Collections.Generic;

namespace Etch.ProviderData;

/// <summary>A pcb.query expression refused before any Altium call: <paramref name="Reason"/> is a stable
/// token, <paramref name="Position"/> the zero-based character index of the offending token.</summary>
public sealed record PcbQueryPrecheckFailure(string Reason, int Position, string? Token, string Message, string? Suggestion = null);

/// <summary>Lexical pre-check for AD26 PCB query expressions. AD26's HighlightByExpression can raise a modal
/// "Error" TMessageForm on expressions its non-modal IsExpressionValid accepts (job fbc6aaeb), so pcb.query
/// refuses every expression that is provably malformed before it touches Altium. The check is deliberately
/// conservative: it refuses only empty input, unbalanced quotes or parentheses, operators without an operand,
/// and schematic-only identifiers; anything it cannot prove wrong goes on to the native validator.</summary>
public static class PcbQueryPrecheckCore
{
    /// <summary>Schematic-only object keywords (no PCB object of that kind exists), case-insensitive, with the
    /// PCB keyword to use instead (null = no PCB equivalent). Reverse of config/sch-query-dialect.json's
    /// suggestions; a miss is still safe (native validator, then the declared Error-box route).</summary>
    public static readonly IReadOnlyDictionary<string, string?> SchematicOnly = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
    {
        ["IsSchComponent"] = "IsComponent",
        ["IsWire"] = "IsTrack",
        ["IsNetLabel"] = null,
        ["IsPowerObject"] = null,
        ["IsSheetSymbol"] = null,
        ["IsSheetEntry"] = null,
        ["IsBus"] = null,
        ["IsBusEntry"] = null,
        ["IsNoERC"] = null,
        ["IsHarnessConnector"] = null,
    };

    private static readonly HashSet<string> WordBinary = new(StringComparer.OrdinalIgnoreCase) { "And", "Or", "Xor", "Like", "Div", "Mod" };
    private static readonly HashSet<string> SymbolBinary = new(StringComparer.Ordinal) { "=", "<>", "<", ">", "<=", ">=", "&&", "||", "+", "*", "/" };

    private enum Kind { Operand, Binary, Unary, Open, Close, Comma, Minus }

    public static PcbQueryPrecheckFailure? Check(string? expression)
    {
        if (string.IsNullOrWhiteSpace(expression))
            return new("empty", 0, null, "The PCB query expression is empty.");
        var text = expression;
        var tokens = new List<(Kind Kind, int Position, string Text)>();
        var open = new Stack<int>();
        for (var i = 0; i < text.Length;)
        {
            var c = text[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c is '\'' or '"')
            {
                var start = i++;
                var closed = false;
                while (i < text.Length)
                {
                    if (text[i] == c)
                    {
                        if (i + 1 < text.Length && text[i + 1] == c) { i += 2; continue; }   // doubled quote = literal quote
                        i++; closed = true; break;
                    }
                    i++;
                }
                if (!closed)
                    return new("unbalanced_quote", start, c.ToString(), $"Unterminated {(c == '\'' ? "single" : "double")}-quoted text starting at character {start}.");
                tokens.Add((Kind.Operand, start, text[start..i]));
                continue;
            }
            if (c == '(')
            {
                open.Push(i);
                tokens.Add((Kind.Open, i, "("));
                i++;
                continue;
            }
            if (c == ')')
            {
                if (open.Count == 0)
                    return new("unbalanced_parenthesis", i, ")", $"Closing parenthesis at character {i} has no matching opening parenthesis.");
                var opened = open.Pop();
                var previous = tokens[^1];
                if (previous.Kind == Kind.Open && (tokens.Count < 2 || tokens[^2].Kind != Kind.Operand || !IsIdentifier(tokens[^2].Text)))
                    return new("empty_group", opened, "()", $"Empty parentheses at character {opened}.");
                if (previous.Kind is Kind.Binary or Kind.Unary or Kind.Minus or Kind.Comma)
                    return new("missing_operand", previous.Position, previous.Text, $"'{previous.Text}' at character {previous.Position} has no right operand.");
                tokens.Add((Kind.Close, i, ")"));
                i++;
                continue;
            }
            if (c == ',') { tokens.Add((Kind.Comma, i, ",")); i++; continue; }
            if (char.IsLetter(c) || c == '_')
            {
                var start = i;
                while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '_' || text[i] == '.')) i++;
                var word = text[start..i];
                if (SchematicOnly.TryGetValue(word, out var suggestion))
                    return new("unknown_identifier", start, word, suggestion is null
                        ? $"{word} is a schematic query keyword and is not valid in a PCB query."
                        : $"{word} is a schematic query keyword; use {suggestion} in a PCB query.", suggestion);
                var kind = WordBinary.Contains(word) ? Kind.Binary : string.Equals(word, "Not", StringComparison.OrdinalIgnoreCase) ? Kind.Unary : Kind.Operand;
                tokens.Add((kind, start, word));
                continue;
            }
            if (char.IsDigit(c))
            {
                var start = i;
                while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] == '.')) i++;   // 10mil, 0.3mm
                tokens.Add((Kind.Operand, start, text[start..i]));
                continue;
            }
            var two = i + 1 < text.Length ? text.Substring(i, 2) : "";
            if (SymbolBinary.Contains(two)) { tokens.Add((Kind.Binary, i, two)); i += 2; continue; }
            if (c == '-') { tokens.Add((Kind.Minus, i, "-")); i++; continue; }
            if (c == '!') { tokens.Add((Kind.Unary, i, "!")); i++; continue; }
            if (SymbolBinary.Contains(c.ToString())) { tokens.Add((Kind.Binary, i, c.ToString())); i++; continue; }
            i++;   // anything else is left to the native validator
        }
        if (open.Count > 0)
        {
            var opened = open.Pop();
            return new("unbalanced_parenthesis", opened, "(", $"Opening parenthesis at character {opened} is never closed.");
        }
        for (var k = 0; k < tokens.Count; k++)
        {
            var token = tokens[k];
            var before = k == 0 ? (Kind?)null : tokens[k - 1].Kind;
            if (token.Kind == Kind.Binary && (before is null or Kind.Open or Kind.Comma or Kind.Binary or Kind.Unary or Kind.Minus))
                return new("missing_operand", token.Position, token.Text, $"'{token.Text}' at character {token.Position} has no left operand.");
        }
        if (tokens.Count == 0)
            return null;
        var last = tokens[^1];
        if (last.Kind is Kind.Binary or Kind.Unary or Kind.Minus or Kind.Comma)
            return new("missing_operand", last.Position, last.Text, $"'{last.Text}' at character {last.Position} has no right operand.");
        return null;
    }

    private static bool IsIdentifier(string text) => text.Length > 0 && (char.IsLetter(text[0]) || text[0] == '_');
}
