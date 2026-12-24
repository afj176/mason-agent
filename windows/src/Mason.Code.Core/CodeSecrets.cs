using System.Text;

namespace Mason.Code;

/// <summary>Hides passwords, keys and tokens in text that leaves this computer (docs/design/review-fixes.md §12): the value
/// of a key that names a secret, however it is written, private keys, passwords in addresses, and the shapes of well-known
/// tokens. The key and everything around the value stay. The text is read once from start to end, so a long session takes
/// no longer than its length. macOS Secrets.swift and Linux core/secrets.cpp follow the same rules, and
/// shared/tests/sanitized-export.json checks all three.</summary>
public static class CodeSecrets
{
    public const string Hidden = "<redacted>";

    /// <summary>Longest name read as a key; anything longer is data.</summary>
    const int LongestKey = 128;
    /// <summary>Most backslashes before one quote: text quoted inside text, five times over.</summary>
    const int MostSlashes = 32;
    /// <summary>Longest value read for a key that may name no secret at all.</summary>
    const int LongestGuess = 256;
    /// <summary>How far the end of a text in three quotes is looked for.</summary>
    const int LongestBlock = 1 << 16;

    const string PrivateKeyMark = "-----BEGIN ";

    /// <summary>What a key's name says about its value.</summary>
    enum Names
    {
        Nothing,
        /// <summary>password, client_secret, API_KEY, accessToken…</summary>
        Secret,
        /// <summary>Authorization and Cookie: the value is the rest of the line.</summary>
        Header,
        /// <summary>pwd is a password in a connection string and a folder in a shell.</summary>
        Folder,
        /// <summary>DB_PASS is a password and tests_pass a number.</summary>
        Count,
        /// <summary>A key or token of some kind: only a value that looks random is a secret.</summary>
        Maybe,
        /// <summary>A field called value: the field beside it says what it holds.</summary>
        Beside
    }

    /// <summary>A program with an option for a password that has another meaning everywhere else.</summary>
    enum Programs
    {
        Other,
        Curl,
        SshPass,
        MySql,
        /// <summary>The word mysql where it need not be the program, until an option says who logs in.</summary>
        MaybeMySql
    }

    static readonly string[] SecretWords = ["password", "passwd", "passphrase", "secret", "apikey", "accesskey", "privatekey", "accountkey", "authkey",
        "signingkey", "encryptionkey", "masterkey", "subscriptionkey", "sharedkey", "servicekey"];
    static readonly string[] MaybeWords = ["key", "token", "auth", "credential"];

    /// <summary>Whether a field of this name holds a secret, for text whose fields are already apart.</summary>
    public static bool Named(string name) => name.Length <= LongestKey && Kind(name, 0, name.Length) is Names.Secret or Names.Header;
    /// <summary>The same with its value: DB_PASS and key may hold something else as well.</summary>
    public static bool Named(string name, string value) =>
        Named(name) || name.Length <= LongestKey && value.Length > 0 && Kind(name, 0, name.Length) is not Names.Nothing and var kind && Secret(kind, value, 0, value.Length);
    /// <summary>{"name": "API_KEY", "value": "…"}: whether a field says that the value beside it is a secret.</summary>
    public static bool NamesSecret(string field, string text) => Naming(field, 0, field.Length) && Said(text, 0, text.Length) != Names.Nothing;
    public static bool IsValue(string field) => Called(field, 0, field.Length, "value");

    public static string Hide(string text)
    {
        StringBuilder? made = null;
        int copied = 0, i = 0;
        void Replace(int from, int to, string with)
        {
            (made ??= new StringBuilder(text.Length)).Append(text, copied, from - copied).Append(with);
            copied = to;
        }
        // Values that are known before the search gets to them, the nearest last.
        var ahead = new List<(int From, int To, string With)>();
        int answered = -1, listed = 0;
        var program = Programs.Other;
        while (i < text.Length)
        {
            if (ahead.Count > 0 && i >= ahead[^1].From)
            {
                var (_, to, with) = ahead[^1];
                ahead.RemoveAt(ahead.Count - 1);
                if (i < to) { Replace(i, to, with); i = to; }
                continue;
            }
            char c = text[i];
            if (c == '-' && At(text, i, PrivateKeyMark))
            {
                var (from, to) = PrivateKey(text, i);
                if (to > from) Replace(from, to, Hidden);
                i = Math.Max(to, i + PrivateKeyMark.Length);
                continue;
            }
            if (c == ':' && At(text, i, "://") && i > 0 && char.IsAsciiLetterOrDigit(text[i - 1]))
            {
                var (from, to) = AddressPassword(text, i + 3);
                if (to > from) Replace(from, to, Hidden);
                i = Math.Max(to, i + 3);
                continue;
            }
            if (!NameChar(c))
            {
                if (c is '|' or ';' or '&' || c == '\n' && !At(text, i - 1, "\\") && !At(text, i - 2, "\\\r") || c == '\\' && LineBreak(text, i) > 0) program = Programs.Other;
                i++;
                continue;
            }
            int start = i;
            while (i < text.Length && NameChar(text[i])) i++;
            while (Token(text, start, i) is { } token)
            {
                Replace(token.From, token.From + token.Length, Hidden);
                start = token.From + token.Length;
            }
            if (i == start || i - start > LongestKey) continue;
            if ((Option(text, start, i, ref program) ?? Value(text, start, i) ?? Pair(text, start, i, ahead, ref answered)) is { } value)
            {
                Replace(value.From, value.To, value.With);
                i = value.To;
            }
            // A list is read once, not again for a name inside it.
            else if (start >= listed) listed = List(text, start, i, ahead);
        }
        return made == null ? text : made.Append(text, copied, text.Length - copied).ToString();
    }

    static bool NameChar(char c) => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.';
    static bool At(string text, int at, string word) => at >= 0 && at + word.Length <= text.Length && string.CompareOrdinal(text, at, word, 0, word.Length) == 0;
    static bool Blank(char c) => c is ' ' or '\t';

    // ---- keys and tokens that are known by their shape --------------------------------------------------------------------

    /// <summary>The lines between BEGIN and END of a private key. A key cut off before its END is hidden as far as it goes.</summary>
    static (int From, int To) PrivateKey(string text, int at)
    {
        if (!At(text, at, PrivateKeyMark)) return (at, at);
        int label = at + PrivateKeyMark.Length, end = text.IndexOf("-----", label, Math.Min(48, text.Length - label), StringComparison.Ordinal);
        if (end < 0 || text.AsSpan(label, end - label).IndexOf("PRIVATE KEY", StringComparison.Ordinal) < 0) return (at, at);
        int from = end + 5, next = text.IndexOf("-----", from, StringComparison.Ordinal);
        if (next >= 0 && At(text, next, "-----END")) return (from, next);
        int to = from;
        while (to < text.Length && (char.IsAsciiLetterOrDigit(text[to]) || text[to] is '+' or '/' or '=' or '\\' or ':' or ',' || char.IsWhiteSpace(text[to]))) to++;
        return (from, to);
    }

    /// <summary>Where a private key ends as the value of something, with the line that closes it.</summary>
    static int KeyEnd(string text, int at)
    {
        var (from, to) = PrivateKey(text, at);
        if (to == from) return at;
        int close = At(text, to, "-----END") ? text.IndexOf("-----", to + 8, Math.Min(48, text.Length - to - 8), StringComparison.Ordinal) : -1;
        return close < 0 ? to : close + 5;
    }

    /// <summary>The password in scheme://user:password@host, or a key in the user's place.</summary>
    static (int From, int To) AddressPassword(string text, int at)
    {
        int colon = -1, sign = -1, i = at;
        for (; i < text.Length && !char.IsWhiteSpace(text[i]) && text[i] is not ('/' or '\\' or '"' or '\'' or '`' or '<' or '>'); i++)
        {
            if (text[i] == ':' && colon < 0) colon = i;
            else if (text[i] == '@') sign = i;
        }
        int user = colon >= 0 && colon < sign ? colon : sign;
        if (KeyAsUser(text, at, user)) return (at, sign);
        return colon >= 0 && sign > colon + 1 ? (colon + 1, sign) : (at, at);
    }

    static bool KeyAsUser(string text, int from, int to) => to - from >= 16 && (LooksMadeUp(text, from, to) || Token(text, from, to) != null);

    /// <summary>A token known by its shape, at the start of a word or after a mark inside it.</summary>
    static (int From, int Length)? Token(string text, int start, int end)
    {
        for (int i = start; i + 10 < end; i++)
        {
            if (i > start && char.IsAsciiLetterOrDigit(text[i - 1]) && i != start + Escape(text, start, end)) continue;
            char c = text[i];
            if (c is not ('s' or 'S' or 'g' or 'G' or 'x' or 'X' or 'A' or 'a' or 'h' or 'H' or 'n' or 'N' or 'r' or 'R' or 'e')) continue;
            // A web token's parts may hold - and _ themselves, so one starts a word or follows a dot.
            int length = c != 'e' ? Shape(text, i, end) : i == start || text[i - 1] is not ('-' or '_') ? WebToken(text, i, end) : 0;
            if (length > 0) return (i, length);
        }
        return null;
    }

    static int Shape(string text, int at, int end)
    {
        int Run(int from, int least, bool dash, bool underscore)
        {
            int to = from;
            while (to < end && (char.IsAsciiLetterOrDigit(text[to]) || dash && text[to] == '-' || underscore && text[to] == '_')) to++;
            return to - from >= least ? to - at : 0;
        }
        bool Is(string prefix) => at + prefix.Length <= end && string.Compare(text, at, prefix, 0, prefix.Length, StringComparison.OrdinalIgnoreCase) == 0;
        if (Is("sk-")) return Run(at + 3, 16, dash: true, underscore: true);
        if (Is("sk_live_") || Is("rk_live_")) return Run(at + 8, 16, false, false);
        if (Is("gh") && at + 4 < end && text[at + 3] == '_' && "pousrPOUSR".Contains(text[at + 2])) return Run(at + 4, 20, false, false);
        if (Is("github_pat_")) return Run(at + 11, 20, false, true);
        if (Is("glpat-")) return Run(at + 6, 20, true, true);
        if (Is("hf_")) return Run(at + 3, 20, false, false);
        if (Is("npm_")) return Run(at + 4, 20, false, false);
        if (Is("xox") && at + 5 < end && text[at + 4] == '-' && "abprABPR".Contains(text[at + 3])) return Run(at + 5, 10, true, false);
        // xapp-1-… is a token, xapp-symbolic-icons a package.
        if (Is("xapp-") && at + 7 < end && char.IsAsciiDigit(text[at + 5]) && text[at + 6] == '-') return Run(at + 7, 10, true, false);
        if (Is("AKIA")) return Run(at + 4, 16, false, false);
        // The words that start with Asia are not written in capitals with digits between them.
        if (At(text, at, "ASIA") && Run(at + 4, 16, false, false) is > 0 and var length)
        {
            var id = text.AsSpan(at, length);
            return id.IndexOfAnyInRange('a', 'z') < 0 && id.IndexOfAnyInRange('0', '9') >= 0 ? length : 0;
        }
        if (At(text, at, "AIza")) return Run(at + 4, 35, true, true);
        return 0;
    }

    /// <summary>header.payload.signature: the first two are JSON, which starts with eyJ in this writing.</summary>
    static int WebToken(string text, int at, int end)
    {
        int to = at;
        for (int part = 1; ; part++)
        {
            if (part < 3 && !At(text, to, "eyJ")) return 0;
            while (to < end && (char.IsAsciiLetterOrDigit(text[to]) || text[to] is '-' or '_')) to++;
            if (part == 3 || to >= end || text[to] != '.') return part > 1 ? to - at : 0;
            to++;
        }
    }

    /// <summary>How many letters at the start of a word belong to an escape before it: the n of \n, the u0022 of \u0022, the
    /// 20 of %20.</summary>
    static int Escape(string text, int start, int end)
    {
        if (start == 0) return 0;
        if (text[start - 1] == '\\')
        {
            if (text[start] is 'n' or 'r' or 't') return 1;
            if (text[start] == 'u' && end - start >= 5) return 5;
        }
        return text[start - 1] == '%' && end - start >= 2 ? 2 : 0;
    }

    // ---- keys with a value ----------------------------------------------------------------------------------------------

    static Names Kind(string text, int start, int end)
    {
        // DB_PASS2 and DB_PASS_2 say what DB_PASS says.
        while (end > start && !char.IsAsciiLetter(text[end - 1])) end--;
        Span<char> letters = stackalloc char[end - start];
        int n = 0;
        for (int i = start; i < end; i++) if (char.IsAsciiLetterOrDigit(text[i])) letters[n++] = char.ToLowerInvariant(text[i]);
        ReadOnlySpan<char> name = letters[..n];
        if (n < 3) return Names.Nothing;
        foreach (var word in SecretWords) if (name.IndexOf(word, StringComparison.Ordinal) >= 0) return Names.Secret;
        if (name.EndsWith("token", StringComparison.Ordinal)) return Names.Secret;
        if (name.EndsWith("authorization", StringComparison.Ordinal) || name.EndsWith("cookie", StringComparison.Ordinal)) return Names.Header;
        if (name.EndsWith("pwd", StringComparison.Ordinal) && !name.EndsWith("oldpwd", StringComparison.Ordinal)) return Names.Folder;
        if (name.EndsWith("pass", StringComparison.Ordinal) && end - start > 4 && (!char.IsAsciiLetterOrDigit(text[end - 5]) || char.IsAsciiLetterUpper(text[end - 4]) && char.IsAsciiLetterLower(text[end - 5]))) return Names.Count;
        foreach (var word in MaybeWords) if (name.IndexOf(word, StringComparison.Ordinal) >= 0) return Names.Maybe;
        return Names.Nothing;
    }

    /// <summary>The value written for the key between <paramref name="start"/> and <paramref name="end"/>, when the key names a
    /// secret and has one: name=value, name: value, "name": "value", --name value, set("name", "value"), &lt;name&gt;value&lt;/name&gt;.
    /// <paramref name="given"/> says what the value holds when another field does so.</summary>
    static (int From, int To, string With)? Value(string text, int start, int end, Names given = Names.Nothing)
    {
        Names Asked() => given != Names.Nothing ? given : Kind(text, start, end);
        int at = end;
        if (Marked(text, end) is > 0 and var marked) return Apart(text, start, end, marked, ':');
        bool quotedKey = Quote(text, at, false, out var keyMark);
        if (quotedKey)
        {
            at += keyMark.Length;
            if (at < text.Length && text[at] == ']') at++;
        }
        int blanks = at;
        while (at < text.Length && Blank(text[at])) at++;
        bool spaced = at > blanks, separated = false, listed = false, line = false;
        if (at >= text.Length) return null;
        // Bearer TOKEN says what it is without a key.
        if (spaced && !quotedKey && Word(text, start + Escape(text, start, end), end, "bearer"))
        {
            int stop = at; bool digit = false;
            while (stop < text.Length && (char.IsAsciiLetterOrDigit(text[stop]) || text[stop] is '.' or '_' or '~' or '+' or '/' or '=' or '-')) digit |= char.IsAsciiDigit(text[stop++]);
            return digit && stop - at >= 16 ? (at, stop, Hidden) : null;
        }
        bool missing = At(text, at, "||=") || At(text, at, "??=");
        if (text[at] is ':' or '=' or '：' || text[at] is '?' or '+' && At(text, at + 1, "=") || missing)
        {
            if (At(text, at, "::") || At(text, at, "://")) return null;
            line = text[at] is ':' or '：' || spaced;
            int first = at;
            if (missing) at += 3;
            while (at < text.Length && at - first < 3 && text[at] is ':' or '=' or '：' or '>' or '?' or '+') at++;
            separated = true;
        }
        else if (!quotedKey && Element(text, start, end, given) is { } inside) return inside;
        // process.env.API_KEY || "…", getenv("API_KEY") ?? "…"
        else if (Fallback(text, at) is > 0 and var literal && Quote(text, literal, true, out var open))
        {
            var (from, to) = Quoted(text, literal, open);
            return Likely(Asked(), text, from, to) ? (from, to, Hidden) : null;
        }
        else if (quotedKey && text[at] == ',' && (Before(text, start) == '(' || text[start] == '-')) { at++; listed = true; }
        else if (!spaced || quotedKey) return null;
        else if (text[start] != '-' || text[at] == '-')
        {
            // | API_KEY | … |, the API key is …, the API key is: …
            int next = text[at] == '|' ? at + 1 : Word(text, at, at + 2, "is") ? at + 2 : 0;
            if (next > at + 1 && At(text, next, ":")) next = Behind(text, next + 1);
            else if (next >= text.Length || !Blank(text[next])) next = 0;
            return next > 0 ? Apart(text, start, end, next, text[at]) : Following(text, start, end, at);
        }
        int value = at;
        while (value < text.Length && Blank(text[value])) value++;
        if (value >= text.Length) return null;
        // A curl login: -u name:password.
        if (Word(text, start, end, "-u") || Word(text, start, end, "--user")) return Login(text, value);
        var kind = Asked();
        if (kind == Names.Nothing) return null;

        // A command that goes on in the next line.
        if (text[value] == '\\' && NextLine(text, value + 1, 0) is > 0 and var more)
        {
            value = more;
            while (value < text.Length && Blank(text[value])) value++;
            if (value >= text.Length || text[value] is '-' or '\n' or '\r') return null;
        }
        // A long value may stand on the line below its key.
        if (text[value] is '\n' or '\r' or '\\')
        {
            int below = Below(text, value, out int slashes);
            // Inside a quoted text a quote with fewer backslashes than the line breaks ends that text.
            if (below > 0 && Quote(text, below, true, out var next) && (next.Sign != '"' || next.Slashes >= slashes)) value = below;
            else if (below > 0 && Alone(text, start, below, slashes) is var (from, to) && (Likely(kind, text, from, to) || kind == Names.Secret && Inner(text, start, from, to, slashes))) return (from, to, Hidden);
            else if (text[value] != '\\') return null;
        }
        if (separated && text[value] is '|' or '>' or '!' && Block(text, start, value, kind) is { } block) return block.To > 0 ? (block.From, block.To, Hidden) : null;
        // b"…", @"…", $"…": the letters belong to the text after them.
        int prefix = value;
        while (prefix < text.Length && prefix - value < 2 && (char.IsAsciiLetter(text[prefix]) || text[prefix] is '@' or '$')) prefix++;
        if (prefix > value && Quote(text, prefix, true, out _)) value = prefix;
        if (Quote(text, value, true, out var mark))
        {
            var (from, to) = Quoted(text, value, mark);
            // A private key goes on below the line its quote opens in.
            if (text.IndexOf(PrivateKeyMark, from, to - from, StringComparison.Ordinal) is >= 0 and var key) to = Math.Max(to, KeyEnd(text, key));
            if (kind == Names.Maybe) (from, to) = OneWord(text, (from, to));
            return to > from && Secret(kind, text, from, to) ? (from, to, Hidden) : null;
        }
        if (listed || !separated && kind != Names.Secret) return null;
        if (text[value] is '{' or '[' or '(' or '<' && !At(text, value, Hidden)) return null;
        // "Use --token to sign in": a short word after an option is a sentence going on.
        if (!separated && ShortWord(text, value)) return null;
        return Unquoted(text, start, value, kind, quotedKey ? keyMark : null, line);
    }

    /// <summary>What a field called name or key says: API_KEY and Auth:ClientSecret name a secret, a text of several words
    /// names nothing.</summary>
    static Names Said(string text, int from, int to)
    {
        if (to - from > LongestKey) return Names.Nothing;
        int word = to;
        while (word > from && NameChar(text[word - 1])) word--;
        for (int i = from; i < word; i++) if (char.IsWhiteSpace(text[i])) return Names.Nothing;
        return Kind(text, word, to);
    }

    /// <summary>{"name": "API_KEY", "value": "…"}, &lt;add key="Password" value="…"/&gt;: a value whose name is what the field
    /// beside it says, in either order. A value that comes after its name goes to <paramref name="ahead"/>.</summary>
    static (int From, int To, string With)? Pair(string text, int start, int end, List<(int From, int To, string With)> ahead, ref int answered)
    {
        if (Called(text, start, end, "value"))
        {
            if (start == answered || Value(text, start, end, Names.Beside) is not { } value || Field(text, value.To, value: false) is not { } name) return null;
            var (from, to) = Given(text, Start(text, name.Start, name.End));
            return Said(text, from, to) is not Names.Nothing and var says && Secret(says, text, value.From, value.To) ? value : null;
        }
        if (!Naming(text, start, end) || Start(text, start, end) is not (> 0 and var at)) return null;
        var said = Given(text, at);
        var kind = Said(text, said.From, said.To);
        if (Field(text, said.To, value: true) is { } field)
        {
            answered = field.Start;
            if (kind != Names.Nothing && Value(text, field.Start, field.End, kind) is { } found) Keep(ahead, found);
        }
        // <string name="api_key">…</string>
        else if (InTag(text, start) && Inside(text, said.To) is var (from, to) && At(text, to, "</") && Likely(kind, text, from, to)) Keep(ahead, (from, to, Hidden));
        return null;
    }

    static void Keep(List<(int From, int To, string With)> ahead, (int From, int To, string With) value)
    {
        int at = ahead.Count;
        while (at > 0 && ahead[at - 1].From < value.From) at--;
        ahead.Insert(at, value);
    }

    /// <summary>Whether a field's text is what another one is called.</summary>
    static bool Naming(string text, int start, int end) => Called(text, start, end, "name") || Called(text, start, end, "key");

    /// <summary>Whether a name is this word or ends with it as a part of its own: value, ParameterValue, env.value.</summary>
    static bool Called(string text, int start, int end, string word)
    {
        int at = end - word.Length;
        return at >= start && char.ToLowerInvariant(text[end - 1]) == word[^1] && Word(text, at, end, word) && (at == start || at == start + Escape(text, start, end) || !char.IsAsciiLetterOrDigit(text[at - 1]) || char.IsAsciiLetterUpper(text[at]) && !char.IsAsciiLetterUpper(text[at - 1]));
    }

    /// <summary>The field called value, or else the one that names it, that comes next in the same object or element.</summary>
    static (int Start, int End)? Field(string text, int at, bool value)
    {
        int depth = 0;
        for (int i = at; i < text.Length && i - at < LongestGuess;)
        {
            char c = text[i];
            if (c is '{' or '[') depth++;
            if (c is '}' or ']' && --depth < 0 || c == '<' && At(text, i + 1, "/") || c == '/' && At(text, i + 1, ">")) return null;
            // In code a value has nothing to do with a name some lines below it.
            if (!value && c is ';' or '(' or ')') return null;
            if (!NameChar(c)) { i++; continue; }
            int start = i;
            while (i < text.Length && NameChar(text[i])) i++;
            // A dash starts the next entry of a list.
            if (c == '-' && i - start == 1 && LineStart(text, start)) return null;
            if (depth > 0 || Start(text, start, i) == 0) continue;
            if (Called(text, start, i, "value")) return value ? (start, i) : null;
            if (Naming(text, start, i)) return value ? null : (start, i);
        }
        return null;
    }

    /// <summary>Where the value of a key starts: after name=, name: or "name": and after &lt;name&gt;; 0 when it has none.</summary>
    static int Start(string text, int start, int end)
    {
        int at = end;
        if (Quote(text, at, false, out var mark)) at += mark.Length;
        else if (start > 0 && text[start - 1] == '<' && At(text, at, ">")) return at + 1;
        while (at < text.Length && Blank(text[at])) at++;
        if (at >= text.Length || text[at] is not (':' or '=') || At(text, at, "::") || At(text, at, "://")) return 0;
        for (int first = at; at < text.Length && at - first < LongestKey && (text[at] is ':' or '=' or '>' || Blank(text[at]));) at++;
        return at;
    }

    /// <summary>The value that starts here: what the quotes hold, or the text up to the next mark. It is empty when another
    /// word follows.</summary>
    static (int From, int To) Given(string text, int at)
    {
        if (Quote(text, at, true, out var mark)) return Quoted(text, at, mark);
        int to = at;
        while (to < text.Length && to - at <= LongestKey && (NameChar(text[to]) || text[to] is ':' or '/')) to++;
        int next = to;
        while (next < text.Length && Blank(text[next])) next++;
        return (at, next > to && next < text.Length && NameChar(text[next]) ? at : to);
    }

    /// <summary>"tokens": ["…", "…"], or one below the other after dashes: the texts of a list that can be what its key names.
    /// Returns how far the list was read.</summary>
    static int List(string text, int start, int end, List<(int From, int To, string With)> ahead)
    {
        int at = Start(text, start, end);
        if (at == 0 || at >= text.Length || text[at] is not ('[' or '\n' or '\r' or '\\') || Kind(text, start, end) is not (not Names.Nothing and var kind)) return 0;
        bool dashes = text[at] != '[';
        var items = new List<(int From, int To, string With)>();
        int i = dashes ? Below(text, at, out _) : at + 1, read = i;
        while (i > 0 && i < text.Length)
        {
            if (dashes && (text[i++] != '-' || i >= text.Length || !Blank(text[i]))) break;
            i = Past(text, i);
            int from = i, to = i, past;
            if (Quote(text, i, true, out var mark)) { (from, to) = Quoted(text, i, mark); past = Closed(text, to, mark); }
            else
            {
                while (to < text.Length && !char.IsWhiteSpace(text[to]) && text[to] is not (',' or ']' or '[' or '{' or '\\' or '"' or '\'')) to++;
                past = to;
            }
            read = past;
            if (Likely(kind, text, from, to)) items.Add((from, to, Hidden));
            if (dashes) { i = Below(text, past, out _); continue; }
            i = Past(text, past);
            if (past == from || i >= text.Length || text[i++] != ',') break;
        }
        for (int n = items.Count - 1; n >= 0; n--) Keep(ahead, items[n]);
        return read;
    }

    /// <summary>The text of an element named for a secret: &lt;password&gt;…&lt;/password&gt;, also with a prefix or attributes.</summary>
    static (int From, int To, string With)? Element(string text, int start, int end, Names given)
    {
        int open = start;
        if (open > 0 && text[open - 1] == ':') do open--; while (open > 0 && start - open <= LongestKey && NameChar(text[open - 1]));
        if (open == 0 || text[open - 1] != '<' || end >= text.Length || text[end] != '>' && !char.IsWhiteSpace(text[end]) || Inside(text, end) is not { } inside) return null;
        var kind = given != Names.Nothing ? given : Kind(text, start, end);
        if (given == Names.Nothing && kind == Names.Secret && open == start && text[end] == '>') return (inside.From, inside.To, Hidden);
        // With more in it than a name it may be a comparison or a type in code: a tag has one of the same name that closes it.
        if (!At(text, inside.To, "</") || string.CompareOrdinal(text, inside.To + 2, text, open, end - open) != 0) return null;
        return kind != Names.Nothing && (given == Names.Nothing ? Secret(kind, text, inside.From, inside.To) : Likely(kind, text, inside.From, inside.To)) ? (inside.From, inside.To, Hidden) : null;
    }

    static bool InTag(string text, int at)
    {
        for (int i = at; i > 0 && at - i < LongestGuess; i--) if (text[i - 1] is '<' or '>') return text[i - 1] == '<';
        return false;
    }

    /// <summary>The text after the tag that ends behind <paramref name="at"/>, up to the next one.</summary>
    static (int From, int To)? Inside(string text, int at)
    {
        int close = text.IndexOfAny(['<', '>'], at, Math.Min(LongestGuess, text.Length - at));
        if (close < 0 || text[close] != '>' || text[close - 1] == '/') return null;
        int to = text.IndexOf('<', close);
        return to > close + 1 ? (close + 1, to) : null;
    }

    /// <summary>NAME || "…", NAME ?? "…", NAME or "…": where the text starts that is used when there is no NAME; 0 without one.</summary>
    static int Fallback(string text, int at)
    {
        int i = at;
        while (i < text.Length && i - at < 80 && (char.IsWhiteSpace(text[i]) || text[i] is ')' or ']')) i++;
        if (!At(text, i, "||") && !At(text, i, "??") && !At(text, i, "?:") && !At(text, i, "or ")) return 0;
        i += 2;
        while (i < text.Length && i - at < 80 && char.IsWhiteSpace(text[i])) i++;
        return Quote(text, i, true, out _) ? i : 0;
    }

    /// <summary>**Password:** …, **Password**: …, `API_KEY`: …: where the value of a name in bold or in a code span starts; 0
    /// for any other name.</summary>
    static int Marked(string text, int end)
    {
        int at = end;
        while (at < text.Length && text[at] is '*' or '`') at++;
        return at < text.Length && text[at] is ':' or '=' or '：' && Behind(text, at + 1) is var after && after > end + 1 ? after : 0;
    }

    /// <summary>Past the end of bold letters behind a colon, when a space or a line break follows; 0 otherwise.</summary>
    static int Behind(string text, int at)
    {
        if (At(text, at, "**")) at += 2;
        return at < text.Length && (Blank(text[at]) || text[at] is '\n' or '\r' || LineBreak(text, at) > 0) ? at : 0;
    }

    /// <summary>A value in a text for people, where other words may follow the name as well: **Password:** …, | API_KEY | … |, the
    /// API key is …</summary>
    static (int From, int To, string With)? Apart(string text, int start, int end, int at, char after)
    {
        while (at < text.Length && Blank(text[at])) at++;
        var kind = Kind(text, start, end);
        if (at >= text.Length || kind == Names.Nothing) return null;
        int slashes = 0, below = after != '|' && text[at] is '\n' or '\r' or '\\' ? Below(text, at, out slashes) : 0;
        if (below > 0) at = below;
        // One word behind the colon is the value, as it is for a name without marks around it.
        bool Fits(int from, int to) => after == ':' && below == 0 ? to > from && text.AsSpan(from, to - from).IndexOfAny(' ', '\t') < 0 && Secret(kind, text, from, to) : Likely(kind, text, from, to);
        if (Quote(text, at, true, out var mark)) return OneWord(text, Quoted(text, at, mark)) is var (from, to) && Fits(from, to) ? (from, to, Hidden) : null;
        if (Alone(text, start, at, slashes) is var (first, last) && Fits(first, last)) return (first, last, Hidden);
        if (below > 0 || Following(text, start, end, at) is not { } word) return null;
        int next = word.To;
        while (next < text.Length && Blank(text[next])) next++;
        char beyond = next < text.Length ? text[next] : '\n';
        // A value fills its cell of the table, and it is no key that has a value itself.
        return after == '|' ? beyond is '|' or '\n' or '\r' or '\\' or '"' ? word : null : beyond is '=' or ':' ? null : word;
    }

    /// <summary>The one word in a code block, whose first line may name a language; any other text as it is.</summary>
    static (int From, int To) OneWord(string text, (int From, int To) held)
    {
        int first = held.From;
        while (first < held.To && char.IsAsciiLetterOrDigit(text[first])) first++;
        int word = Below(text, first, out _), to = word;
        if (word == 0) return held;
        while (to < held.To && !char.IsWhiteSpace(text[to]) && LineBreak(text, to) == 0) to++;
        return to > word && Past(text, to) >= held.To ? (word, to) : held;
    }

    /// <summary>The word that stands alone on the line that starts here.</summary>
    static (int From, int To)? Alone(string text, int start, int at, int slashes)
    {
        // A diff or a mail puts the same mark in front of both lines.
        if (text[at] is '+' or '-' or '>' or '#' && Column(text, start, slashes, out char first) >= 0 && first == text[at])
            do at++; while (at < text.Length && Blank(text[at]));
        int to = at;
        while (to < text.Length && !char.IsWhiteSpace(text[to]) && !Quote(text, to, true, out _) && LineBreak(text, to) == 0) to++;
        int rest = to;
        while (rest < text.Length && Blank(text[rest])) rest++;
        bool alone = rest >= text.Length || text[rest] is '\n' or '\r' || rest > to && text[rest] == '#' || LineBreak(text, rest) > 0 ||
            rest == to && Quote(text, to, true, out var close) && (to + close.Length >= text.Length || !char.IsAsciiLetterOrDigit(text[to + close.Length]));
        return alone ? (at, to) : null;
    }

    /// <summary>Whether a word is the value of a YAML key in the line above it: the key starts its line, the word stands further in
    /// than the key, and it is neither a key nor code.</summary>
    static bool Inner(string text, int start, int from, int to, int slashes)
    {
        int column = Column(text, start, slashes, out _), i = from;
        while (i > 0 && Blank(text[i - 1])) i--;
        if (column < 0 || from - i <= column || to == from || text[from] is '#' or '-' or '*' or '&' || text[to - 1] is ':' or ',' or ';') return false;
        int letters = 0;
        for (int n = from; n < to; n++)
        {
            if (text[n] is '(' or ')' or '{' or '}' or '[' or ']' or '<' or '>' or '|' or '\\') return false;
            if (char.IsAscii(text[n])) letters++;
        }
        return letters >= 6;
    }

    /// <summary>Where the text goes on when it does so in a line below, and how many backslashes the line breaks have; 0 when it
    /// goes on in this line.</summary>
    static int Below(string text, int at, out int slashes)
    {
        slashes = 0;
        bool below = false;
        for (int i = at; i < text.Length && i - at < 80;)
        {
            if (char.IsWhiteSpace(text[i])) { below |= text[i++] is '\n' or '\r'; continue; }
            int mark = i;
            while (mark < text.Length && mark - i < MostSlashes && text[mark] == '\\') mark++;
            if (mark == i || mark >= text.Length || text[mark] is not ('n' or 'r' or 't')) return below ? i : 0;
            if (text[mark] != 't') { below = true; slashes = mark - i; }
            i = mark + 1;
        }
        return 0;
    }

    /// <summary>Past white space and line breaks.</summary>
    static int Past(string text, int at)
    {
        while (at < text.Length)
        {
            if (char.IsWhiteSpace(text[at])) at++;
            else if (LineBreak(text, at) is > 0 and var next) at = next;
            else break;
        }
        return at;
    }

    /// <summary>setx NAME value, login ana password value: only spaces stand between them, as between the words of a sentence,
    /// so the value has to look like one.</summary>
    static (int From, int To, string With)? Following(string text, int start, int end, int value)
    {
        int from = value, to = value;
        if (Quote(text, value, true, out var mark)) (from, to) = Quoted(text, value, mark);
        else
        {
            while (to < text.Length && to - value <= LongestGuess && !char.IsWhiteSpace(text[to]) && text[to] is not ('\\' or '"' or '\'' or '`' or '<' or '>' or '&' or ';' or ',' or '|')) to++;
            while (to > value && text[to - 1] is '.' or ':' or ')' or ']' or '}' or '!' or '?') to--;
        }
        if (!LooksMadeUp(text, from, to)) return null;
        var kind = Kind(text, start, end);
        return kind is Names.Secret or Names.Folder or Names.Count || kind == Names.Maybe && LooksRandom(text, from, to) ? (from, to, Hidden) : null;
    }

    /// <summary>One word no sentence has: small letters, capitals and digits together, or letters and digits in turn all
    /// through it.</summary>
    static bool LooksMadeUp(string text, int from, int to)
    {
        if (to - from is < 8 or > LongestGuess) return false;
        bool small = false, capital = false, digit = false, folders = false; int last = 0, changes = 0;
        for (int i = from; i < to; i++)
        {
            char c = text[i]; int kind;
            if (char.IsAsciiDigit(c)) { kind = 1; digit = true; }
            else if (char.IsAsciiLetterLower(c)) { kind = 2; small = true; }
            else if (char.IsAsciiLetterUpper(c)) { kind = 3; capital = true; }
            else if (c == '/') { folders = true; continue; }
            else if (c is '_' or '-' or '+' or '!' or '@' or '#' or '$' or '%' or '^' or '*' or '~' or '?' || c == '=' && (i + 1 == to || text[i + 1] == '=')) continue;
            else return false;
            if (kind != last && last != 0) changes++;
            last = kind;
        }
        if (!digit || !small && !capital) return false;
        return small && capital && (!folders || to - from >= 20) || to - from >= 16 && changes * 4 >= to - from;
    }

    /// <summary>Whether a word is the secret its name asks for, at a place where another word may stand as well: below its key,
    /// in a list, in an element. It has letters and digits, or looks random, and names no secret itself.</summary>
    static bool Likely(Names kind, string text, int from, int to)
    {
        if (to - from < 6 || kind == Names.Nothing || text[from] is '#' or '-' or '*') return false;
        bool random = LooksRandom(text, from, to, marks: true);
        if (random || kind == Names.Maybe) return random;
        if (!Secret(kind, text, from, to)) return false;
        bool digit = false;
        for (int i = from; i < to; i++)
        {
            char c = text[i];
            if (char.IsAsciiDigit(c)) digit = true;
            else if (!(char.IsAsciiLetter(c) || c is '_' or '-' or '+' or '!' or '@' or '#' or '$' or '%' or '^' or '*' or '~' or '?' or '&' || c == '=' && (i + 1 == to || text[i + 1] == '='))) return false;
        }
        return digit && (LooksMadeUp(text, from, to) || Said(text, from, to) == Names.Nothing);
    }

    static (int From, int To, string With)? Unquoted(string text, int start, int value, Names kind, Mark? key, bool line)
    {
        // Authorization and Cookie take the whole line; so does "name: value" and "name = value" on a line of its own.
        bool whole = kind == Names.Header || line && LineStart(text, start);
        // "name: value" inside quotes ends where they do.
        bool inside = key == null && (kind == Names.Header || start > 0 && text[start - 1] is '"' or '\'' or '`' || Escape(text, start, text.Length) == 5);
        int to = value;
        while (to < text.Length)
        {
            char c = text[to];
            if (c is '\n' or '\r' || c == '\\' && LineBreak(text, to) is > 0 and var past && (whole || KeyFollows(text, past))) break;
            if ((!whole || inside) && Quote(text, to, true, out _)) break;
            if (!whole && (char.IsWhiteSpace(c) || c == '<' && to > value || c is '&' or ';' or ',' or '|' && KeyFollows(text, to + 1))) break;
            to = c == '-' ? Math.Max(KeyEnd(text, to), to + 1) : to + 1;
            if (to - value > LongestGuess && kind is not (Names.Secret or Names.Header)) return null;
        }
        // os.environ["NAME"], open("file"): the text in the call is part of the value.
        if (to < text.Length && to > value && text[to - 1] is '(' or '[' && Quote(text, to, true, out var mark))
        {
            var (_, close) = Quoted(text, to, mark);
            to = Closed(text, close, mark);
        }
        // Basic and Token stand before the value, not for it.
        if (!whole && to < text.Length && text[to] == ' ' && (Word(text, value, to, "bearer") || Word(text, value, to, "basic") || Word(text, value, to, "token")))
        {
            to++;
            while (to < text.Length && !char.IsWhiteSpace(text[to]) && !Quote(text, to, true, out _)) to++;
        }
        while (to > value && (text[to - 1] is ',' or ';' or ')' or '}' or ']' || char.IsWhiteSpace(text[to - 1]))) to--;
        if (to == value || !Secret(kind, text, value, to)) return null;
        // A number under a quoted key is JSON: the text put in its place needs quotes of its own.
        bool number = key != null;
        for (int i = value; number && i < to; i++) number = char.IsAsciiDigit(text[i]) || text[i] is '.' or '-' or '+' or 'e' or 'E';
        // process.env.API_KEY || "…": what stands in for a missing value is part of it.
        if (!whole && Fallback(text, to) is > 0 and var literal && Quote(text, literal, true, out var open))
            to = Closed(text, Quoted(text, literal, open).To, open);
        return (value, to, number ? key!.Value.Text + Hidden + key.Value.Text : Hidden);
    }

    static bool ShortWord(string text, int at)
    {
        int i = at;
        while (i < text.Length && char.IsAsciiLetterLower(text[i])) i++;
        return i > at && i - at < 8 && (i == text.Length || char.IsWhiteSpace(text[i]) || text[i] is '.' or ',');
    }

    /// <summary>The password in name:password, or all of it when the name is an API key.</summary>
    static (int From, int To, string With)? Login(string text, int at)
    {
        if (at < text.Length && Quote(text, at, true, out var mark)) at += mark.Length;
        int colon = -1, to = at; bool digits = true;
        while (to < text.Length && !char.IsWhiteSpace(text[to]) && !Quote(text, to, true, out _))
        {
            if (text[to] == ':' && colon < 0) colon = to;
            else if (colon >= 0) digits &= char.IsAsciiDigit(text[to]);
            to++;
        }
        if (colon <= at) return null;
        if (KeyAsUser(text, at, colon)) return (at, to, Hidden);
        return to > colon + 1 && !digits ? (colon + 1, to, Hidden) : null;
    }

    /// <summary>Whether a value can be the secret its key names. Words such as null and true never are.</summary>
    static bool Secret(Names kind, string text, int from, int to)
    {
        foreach (var word in (string[])["null", "true", "false", "none", "nil", "undefined"]) if (Word(text, from, to, word)) return false;
        switch (kind)
        {
            case Names.Folder: return !(text[from] is '/' or '\\' or '~' or '.' || to - from > 1 && char.IsAsciiLetter(text[from]) && text[from + 1] == ':');
            case Names.Count: for (int i = from; i < to; i++) if (!char.IsAsciiDigit(text[i])) return true; return false;
            case Names.Maybe: return LooksRandom(text, from, to);
            default: return true;
        }
    }

    /// <summary>curl -uana:…, mysql -p…, sshpass -p …: a password that only the program tells from the value of another option.</summary>
    static (int From, int To, string With)? Option(string text, int start, int end, ref Programs program)
    {
        if (text[start] != '-')
        {
            int name = start + Escape(text, start, end);
            if (name >= end || text[name] is not ('c' or 'C' or 's' or 'S' or 'm' or 'M')) return null;
            int stop = At(text, end - 4, ".exe") ? end - 4 : end;
            if (Word(text, name, stop, "curl")) program = Programs.Curl;
            else if (Word(text, name, stop, "sshpass")) program = Programs.SshPass;
            else if (Word(text, name, name + 5, "mysql") || Word(text, name, name + 7, "mariadb")) program = name > start || Leads(text, name) ? Programs.MySql : Programs.MaybeMySql;
            return null;
        }
        // An option starts a word of its command.
        if (program == Programs.Other || end < start + 2 || start > 0 && !char.IsWhiteSpace(text[start - 1]) && text[start - 1] is not ('"' or '\'' or '`')) return null;
        char letter = text[start + 1];
        int from = start + 2;
        if (program == Programs.Curl) return letter == 'u' && from < text.Length && !char.IsWhiteSpace(text[from]) ? Login(text, from) : null;
        if (program == Programs.MaybeMySql && (letter is 'u' or 'h' || Word(text, start, end, "--user") || Word(text, start, end, "--host"))) program = Programs.MySql;
        // In mysql -password … the option is a name of its own.
        if (letter != 'p' || program == Programs.MaybeMySql || Kind(text, start, end) != Names.Nothing && Kind(text, from, end) == Names.Nothing) return null;
        if (program == Programs.SshPass) while (from < text.Length && Blank(text[from])) from++;
        int to = from;
        if (Quote(text, from, true, out var mark)) (from, to) = Quoted(text, from, mark);
        else while (to < text.Length && !char.IsWhiteSpace(text[to]) && !Quote(text, to, true, out _) && LineBreak(text, to) == 0 && text[to] is not ('|' or ';' or '&' or ')' or '<' or '>')) to++;
        // -p3306:3306 is a port.
        for (int i = from; i < to; i++) if (char.IsAsciiLetter(text[i])) return (from, to, Hidden);
        return null;
    }

    /// <summary>Whether a program's name is the first word of its command.</summary>
    static bool Leads(string text, int name)
    {
        int i = name;
        while (i > 0 && name - i < LongestGuess && (NameChar(text[i - 1]) || text[i - 1] is '/' or '\\' or ':')) i--;
        while (i > 0 && name - i < LongestGuess && Blank(text[i - 1])) i--;
        return i == 0 || text[i - 1] is '\n' or '\r' or '|' or ';' or '&' or '(' or '`' or '$' or '#' or '>' or '%' or '"' or '\'';
    }

    /// <summary>Long, with small letters, capitals and digits mixed all through it, as a generated key is. Marks are the ones a
    /// key may have beside - and _, such as the dots between its parts.</summary>
    static bool LooksRandom(string text, int from, int to, bool marks = false)
    {
        if (to - from < 16) return false;
        bool small = false, capital = false, digit = false; int last = 0, changes = 0;
        for (int i = from; i < to; i++)
        {
            char c = text[i]; int kind;
            if (char.IsAsciiDigit(c)) { kind = 1; digit = true; }
            else if (char.IsAsciiLetterLower(c)) { kind = 2; small = true; }
            else if (char.IsAsciiLetterUpper(c)) { kind = 3; capital = true; }
            else if (c is '_' or '-' or '+' or '=' || marks && c > ' ' && c < 127 && c is not ('"' or '\'' or '`' or '(' or ')' or '[' or ']' or '{' or '}' or '<' or '>')) continue;
            else return false;
            if (kind != last && last != 0) changes++;
            last = kind;
        }
        return small && capital && digit && changes * 3 >= to - from;
    }

    // ---- quotes, also inside text that is itself quoted -------------------------------------------------------------------

    /// <summary>A quote as it is written: " alone, \" inside a JSON text, \\\" inside one in another, or \u0022.</summary>
    readonly record struct Mark(char Sign, int Slashes, bool Code)
    {
        public int Length => Slashes + (Code ? 5 : 1);
        public string Text => new string('\\', Slashes) + (Code ? Sign == '"' ? "u0022" : "u0027" : Sign.ToString());
    }

    static bool Quote(string text, int at, bool value, out Mark mark)
    {
        int slashes = at;
        while (slashes < text.Length && slashes - at < MostSlashes && text[slashes] == '\\') slashes++;
        slashes -= at;
        int sign = at + slashes;
        mark = default;
        if (sign >= text.Length) return false;
        if (text[sign] is '"' or '\'' || value && slashes == 0 && text[sign] == '`') { mark = new(text[sign], slashes, false); return true; }
        if (slashes > 0 && (At(text, sign, "u0022") || At(text, sign, "u0027"))) { mark = new(text[sign + 4] == '2' ? '"' : '\'', slashes, true); return true; }
        return false;
    }

    /// <summary>What stands between the quote at <paramref name="at"/> and the one that closes it, or the end of the line.</summary>
    static (int From, int To) Quoted(string text, int at, Mark mark)
    {
        int from = at + mark.Length, i = from;
        // """text""" opens with three, and may run over several lines.
        if (At(text, from, mark.Text + mark.Text))
        {
            from += mark.Length * 2; i = from;
            int close = text.IndexOf(mark.Text + mark.Text + mark.Text, from, Math.Min(LongestBlock, text.Length - from), StringComparison.Ordinal);
            if (close >= 0) return (from, close);
        }
        while (i < text.Length && text[i] is not ('\n' or '\r'))
        {
            if (text[i] == '\\' || text[i] == mark.Sign)
            {
                int slashes = i;
                while (slashes < text.Length && text[slashes] == '\\') slashes++;
                slashes -= i;
                bool closes = mark.Code ? At(text, i + slashes, mark.Text[mark.Slashes..]) : i + slashes < text.Length && text[i + slashes] == mark.Sign;
                // Each level of JSON doubles the backslashes, so the count says whether this quote ends the text or is in it.
                if (closes && (slashes < mark.Slashes || (slashes - mark.Slashes) % (2 * (mark.Slashes + 1)) == 0))
                    return (from, i + Math.Max(0, slashes - mark.Slashes));
                i += slashes + (closes ? mark.Length - mark.Slashes : slashes == 0 ? 1 : 0);
                continue;
            }
            i++;
        }
        return (from, i);
    }

    /// <summary>Behind the quote that closes a text, or where the text ends when none does.</summary>
    static int Closed(string text, int to, Mark mark) => At(text, to, mark.Text) ? to + mark.Length : to;

    /// <summary>The lines below a YAML block value (key: | or key: >), as far as they stand further in than the key. To is 0
    /// when none of them can be a secret; null when this is no block.</summary>
    static (int From, int To)? Block(string text, int start, int at, Names kind)
    {
        int i = at;
        // !!binary |
        if (text[i] == '!')
        {
            while (i < text.Length && i - at < 32 && !char.IsWhiteSpace(text[i])) i++;
            while (i < text.Length && Blank(text[i])) i++;
        }
        if (i >= text.Length || text[i] is not ('|' or '>')) return null;
        i++;
        for (int marks = 0; marks < 2 && i < text.Length && (char.IsAsciiDigit(text[i]) || text[i] is '-' or '+'); marks++) i++;
        while (i < text.Length && Blank(text[i])) i++;
        if (i < text.Length && text[i] == '#') for (int comment = i; i < text.Length && i - comment < LongestGuess && text[i] is not ('\n' or '\r' or '\\'); i++) ;
        // Inside a quoted text a line ends with \n, with more backslashes the deeper it is quoted.
        int slashes = 0;
        while (i + slashes < text.Length && slashes < MostSlashes && text[i + slashes] == '\\') slashes++;
        int line = NextLine(text, i, slashes), column = Column(text, start, slashes, out char first), from = 0, to = 0;
        if (line == 0 || column < 0) return null;
        while (line > 0)
        {
            int inside = line;
            // A diff puts a mark in front of the line.
            if (inside < text.Length && (text[inside] is '+' or '-' || text[inside] is '>' or '#' && text[inside] == first)) inside++;
            while (inside < text.Length && Blank(text[inside])) inside++;
            int next = 0, stop = inside;
            while (stop < text.Length && (next = NextLine(text, stop, slashes)) == 0)
            {
                int run = stop;
                while (run < text.Length && text[run] == '\\') run++;
                // The quote that ends the text around it has fewer backslashes than its line breaks.
                if (run < text.Length && text[run] == '"' && run - stop < slashes) break;
                stop = Math.Min(run + 1, text.Length);
            }
            if (stop > inside)
            {
                if (inside - line <= column) break;
                if (to == 0) from = inside;
                // Whether a key that may name no secret has one shows in the first line.
                if (to == 0 && kind is Names.Maybe or Names.Folder && !Secret(kind, text, from, stop)) return (0, 0);
                to = stop;
            }
            line = next;
        }
        return to == 0 || kind is not (Names.Maybe or Names.Folder) && !Secret(kind, text, from, to) ? (0, 0) : (from, to);
    }

    /// <summary>Where the next line starts when this one ends here, at a line break or, inside a quoted text, at \n with this
    /// many backslashes; 0 when it goes on.</summary>
    static int NextLine(string text, int at, int slashes)
    {
        if (at >= text.Length) return 0;
        if (slashes == 0) return text[at] == '\n' ? at + 1 : text[at] != '\r' ? 0 : At(text, at + 1, "\n") ? at + 2 : at + 1;
        int i = at;
        while (i < text.Length && i - at <= slashes && text[i] == '\\') i++;
        if (i - at != slashes || i >= text.Length || text[i] is not ('n' or 'r')) return 0;
        return text[i] == 'r' && At(text, i + 1, new string('\\', slashes) + "n") ? i + slashes + 2 : i + 1;
    }

    /// <summary>How far in the key stands, and what its line starts with; -1 when more than marks and spaces is before it.</summary>
    static int Column(string text, int start, int slashes, out char first)
    {
        first = '\0';
        if (Escape(text, start, text.Length) == 1) return 0;
        int i = start, column = 0;
        while (i > 0 && start - i < LongestGuess)
        {
            if (Blank(text[i - 1]) || text[i - 1] is '-' or '+' or '>' or '#' or '?') { first = text[--i]; column++; continue; }
            if (text[i - 1] is not ('"' or '\'')) break;
            int run = i - 1;
            while (run > 0 && text[run - 1] == '\\') run--;
            // The quote that opens the text around it, or one around the key itself.
            if (i - 1 - run < slashes) return column;
            i = run;
        }
        return i == 0 || text[i - 1] is '\n' or '\r' || text[i - 1] is 'n' or 'r' && i > 1 && text[i - 2] == '\\' ? column : -1;
    }

    /// <summary>Where the text goes on after a line break written as \n or \r, at any depth of quoting; 0 when there is none.</summary>
    static int LineBreak(string text, int at)
    {
        int i = at;
        while (i < text.Length && i - at < MostSlashes && text[i] == '\\') i++;
        return i > at && i < text.Length && text[i] is 'n' or 'r' ? i + 1 : 0;
    }

    static bool Word(string text, int from, int to, string word) =>
        to - from == word.Length && string.Compare(text, from, word, 0, word.Length, StringComparison.OrdinalIgnoreCase) == 0;

    /// <summary>The character before a quoted key's opening quote.</summary>
    static char Before(string text, int start)
    {
        int i = start - 1;
        if (i < 0 || text[i] is not ('"' or '\'')) return '\0';
        i--;
        while (i >= 0 && text[i] == '\\') i--;
        return i >= 0 ? text[i] : '\0';
    }

    /// <summary>Whether only marks and spaces stand between the start of the line and the key.</summary>
    static bool LineStart(string text, int start)
    {
        if (Escape(text, start, text.Length) == 1) return true;
        int i = start - 1;
        for (int seen = 0; i >= 0 && seen < 40 && text[i] is ' ' or '\t' or '-' or '+' or '>' or '#' or '"' or '\'' or '$' or '\\'; seen++) i--;
        return i < 0 || text[i] is '\n' or '\r' || text[i] is 'n' or 'r' && i > 0 && text[i - 1] == '\\';
    }

    /// <summary>Whether another key and its value start here, so the value before it ends.</summary>
    static bool KeyFollows(string text, int at)
    {
        int i = at;
        while (i < text.Length && i - at < 4 && Blank(text[i])) i++;
        if (i < text.Length && Quote(text, i, false, out var open)) i += open.Length;
        int name = i;
        while (i < text.Length && i - name < 64 && (NameChar(text[i]) || text[i] == ' ' && i > name)) i++;
        if (i == name) return false;
        if (i < text.Length && Quote(text, i, false, out var close)) i += close.Length;
        while (i < text.Length && Blank(text[i])) i++;
        return i < text.Length && text[i] is '=' or ':';
    }
}
