using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Hi3Helper.Data
{
    /// <summary>
    /// A node of Valve's text KeyValues format: a key with either a string value or a set of
    /// child nodes. When sibling nodes share a key, only the first is kept.
    /// </summary>
    public sealed class SteamKeyValues
    {
        private static readonly SteamKeyValues[] EmptyChildren = [];

        private readonly Dictionary<string, SteamKeyValues> _children;

        internal SteamKeyValues(string key, string value, Dictionary<string, SteamKeyValues> children)
        {
            Key       = key;
            Value     = value;
            _children = children;
        }

        public string Key { get; }

        /// <summary>Unescaped value, or <see langword="null" /> when this node holds children.</summary>
        public string Value { get; }

        public bool IsObject => _children != null;

        /// <summary>Child nodes, or an empty sequence when this node holds a value.</summary>
        public IEnumerable<SteamKeyValues> Children => _children != null ? _children.Values : EmptyChildren;

        public bool TryGetChild(string key, out SteamKeyValues child)
        {
            if (_children == null)
            {
                child = null;
                return false;
            }

            return _children.TryGetValue(key, out child);
        }

        /// <summary>Unescaped value of a direct child, or <see langword="null" /> when absent.</summary>
        public string GetValue(string key) => TryGetChild(key, out SteamKeyValues child) ? child.Value : null;
    }

    /// <summary>
    /// Reader for Valve's text KeyValues format. Malformed input is reported through the
    /// return value, so a corrupt file degrades instead of throwing.
    /// </summary>
    public static class SteamKeyValuesParser
    {
        /// <summary>
        /// Nesting limit, mirroring the recursion guard in the reference implementation.
        /// Deeper input is reported as malformed instead of exhausting the stack.
        /// </summary>
        private const int MaxDepth = 100;

        private enum TokenKind
        {
            Open,
            Close,
            String
        }

        public static bool TryParseFile(string path, out SteamKeyValues root)
        {
            root = null;
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                return false;
            }

            try
            {
                return TryParse(File.ReadAllText(path), out root);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        public static bool TryParse(string text, out SteamKeyValues root)
        {
            root = null;
            if (text == null)
            {
                return false;
            }

            Scanner scanner = new(text.AsSpan());
            if (!scanner.TryReadToken(out TokenKind kind, out string key) || kind != TokenKind.String)
            {
                return false;
            }

            root = ParseNode(ref scanner, key, 0);
            return root != null;
        }

        private static SteamKeyValues ParseNode(ref Scanner scanner, string key, int depth)
        {
            if (depth > MaxDepth)
            {
                return null;
            }

            if (!scanner.TryReadToken(out TokenKind kind, out string token))
            {
                return null;
            }

            if (kind == TokenKind.String)
            {
                return new SteamKeyValues(key, token, null);
            }

            if (kind != TokenKind.Open)
            {
                return null;
            }

            Dictionary<string, SteamKeyValues> children = new(StringComparer.OrdinalIgnoreCase);
            while (true)
            {
                if (!scanner.TryReadToken(out TokenKind childKind, out string childKey))
                {
                    return null;
                }

                if (childKind == TokenKind.Close)
                {
                    break;
                }

                if (childKind != TokenKind.String)
                {
                    return null;
                }

                SteamKeyValues child = ParseNode(ref scanner, childKey, depth + 1);
                if (child == null)
                {
                    return null;
                }

                children.TryAdd(childKey, child);
            }

            return new SteamKeyValues(key, null, children);
        }

        private ref struct Scanner
        {
            private readonly ReadOnlySpan<char> _text;
            private          int                 _pos;

            public Scanner(ReadOnlySpan<char> text)
            {
                _text = text;
                _pos  = 0;
            }

            public bool TryReadToken(out TokenKind kind, out string token)
            {
                SkipTrivia();
                token = null;

                if (_pos >= _text.Length)
                {
                    kind = TokenKind.String;
                    return false;
                }

                char c = _text[_pos];
                switch (c)
                {
                    case '{':
                        _pos++;
                        kind = TokenKind.Open;
                        return true;
                    case '}':
                        _pos++;
                        kind = TokenKind.Close;
                        return true;
                    case '"':
                        _pos++;
                        kind = TokenKind.String;
                        return TryReadQuoted(out token);
                    default:
                        kind = TokenKind.String;
                        token = ReadUnquoted();
                        return true;
                }
            }

            private void SkipTrivia()
            {
                while (_pos < _text.Length)
                {
                    char c = _text[_pos];

                    if (char.IsWhiteSpace(c))
                    {
                        _pos++;
                        continue;
                    }

                    // Comment, runs to the end of the line.
                    if (c == '/' && _pos + 1 < _text.Length && _text[_pos + 1] == '/')
                    {
                        while (_pos < _text.Length && _text[_pos] != '\n')
                        {
                            _pos++;
                        }

                        continue;
                    }

                    // [$PLATFORM] conditional suffix.
                    if (c == '[')
                    {
                        while (_pos < _text.Length && _text[_pos] != ']')
                        {
                            _pos++;
                        }

                        if (_pos < _text.Length)
                        {
                            _pos++;
                        }

                        continue;
                    }

                    break;
                }
            }

            private bool TryReadQuoted(out string token)
            {
                StringBuilder builder = new();

                while (_pos < _text.Length)
                {
                    char c = _text[_pos++];
                    if (c == '"')
                    {
                        token = builder.ToString();
                        return true;
                    }

                    if (c == '\\' && _pos < _text.Length)
                    {
                        char escaped = _text[_pos++];
                        if (TryUnescape(escaped, out char unescaped))
                        {
                            builder.Append(unescaped);
                        }
                        else
                        {
                            // Unrecognised escape: keep both characters as written.
                            builder.Append('\\');
                            builder.Append(escaped);
                        }

                        continue;
                    }

                    builder.Append(c);
                }

                token = null;
                return false;
            }

            private string ReadUnquoted()
            {
                int start = _pos;
                while (_pos < _text.Length)
                {
                    char c = _text[_pos];
                    if (char.IsWhiteSpace(c) || c is '{' or '}' or '"')
                    {
                        break;
                    }

                    _pos++;
                }

                return _text[start.._pos].ToString();
            }

            private static bool TryUnescape(char c, out char unescaped)
            {
                switch (c)
                {
                    case 'n':  unescaped = '\n'; return true;
                    case 't':  unescaped = '\t'; return true;
                    case 'v':  unescaped = '\v'; return true;
                    case 'b':  unescaped = '\b'; return true;
                    case 'r':  unescaped = '\r'; return true;
                    case 'f':  unescaped = '\f'; return true;
                    case 'a':  unescaped = '\a'; return true;
                    case '\\': unescaped = '\\'; return true;
                    case '?':  unescaped = '?';  return true;
                    case '\'': unescaped = '\''; return true;
                    case '"':  unescaped = '"';  return true;
                    default:   unescaped = default; return false;
                }
            }
        }
    }
}
