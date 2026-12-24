using System.Text;

namespace Mason.Code;

/// <summary>How the words of a command are read. None: one program with its own word list. Unknown: any of the shells may
/// read it, or something else, so it is never plain.</summary>
public enum CodeRuleShell { None, Posix, PowerShell, CommandPrompt, Unknown }

/// <summary>A command the saved rules are asked about: its text, the shell that reads it, the folder it runs in and the
/// project. Words holds the program and its arguments when no shell reads them.</summary>
public sealed record CodeRuleCommand(string Text, CodeRuleShell Shell, string Folder, string Project, IReadOnlyList<string>? Words = null)
{
    /// <summary>One program with its own arguments, which no shell reads.</summary>
    public static CodeRuleCommand Program(string project, string folder, string executable, IReadOnlyList<string> arguments) =>
        new("", CodeRuleShell.None, folder, project, [executable, .. arguments]);
}

public enum CodeRuleAnswer { Ask, Allow, Deny }

/// <summary>What the saved rules say about a request, and the rule that says it. Offer is what "Always allow…" would save;
/// null when no rule could answer for the request.</summary>
public sealed record CodeRuleVerdict(CodeRuleAnswer Answer, CodeApprovalRule? Rule = null, bool Plain = true, string? Offer = null);

/// <summary>What the rules ask the computer: what PATH finds, which files and folders exist and which variables are set.
/// Tests give their own answers.</summary>
public class CodeRuleLookups
{
    public static readonly CodeRuleLookups Here = new();
    static string[] Endings => (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>The file a bare program name runs from PATH in this shell, or null. <paramref name="outside"/> leaves out
    /// the folders inside it.</summary>
    public virtual string? OnPath(string name, string folder, CodeRuleShell shell, string? outside = null)
    {
        var known = Endings.Select(e => name + e).ToArray();
        // Git Bash runs a file by its own name, or a program without its .exe. Without a shell Mason looks for programs first.
        string[][] passes = shell switch
        {
            CodeRuleShell.Posix => [[name, name + ".exe"]],
            CodeRuleShell.None => [[name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name : name + ".exe"], [.. Path.HasExtension(name) ? new[] { name } : known]],
            CodeRuleShell.PowerShell => [[.. Path.HasExtension(name) ? new[] { name } : [], name + ".ps1", .. known]],
            _ => [[.. Path.HasExtension(name) ? new[] { name } : [], .. known]]
        };
        foreach (var names in passes)
            foreach (var entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            {
                var place = entry.Trim().Trim('"');
                if (place.Length == 0) continue;
                try { place = Path.GetFullPath(place, folder); } catch (ArgumentException) { continue; }
                if (outside != null && CodeCommandRules.Within(outside, place)) continue;
                foreach (var file in names) if (File.Exists(Path.Combine(place, file))) return Path.Combine(place, file);
            }
        return null;
    }
    /// <summary>The file Command Prompt runs for a bare name because it is in this folder, or null.</summary>
    public virtual string? InFolder(string name, string folder)
    {
        if (Path.HasExtension(name) && File.Exists(Path.Combine(folder, name))) return Path.Combine(folder, name);
        return Endings.Select(e => Path.Combine(folder, name + e)).FirstOrDefault(File.Exists);
    }
    public virtual bool IsFile(string path) => File.Exists(path);
    public virtual bool CanEnter(string folder) => Directory.Exists(folder);
    /// <summary>The path with its links followed.</summary>
    public virtual string Real(string path) { try { return CodePaths.Physical(path); } catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or ArgumentException) { return path; } }
    public virtual bool IsSet(string variable) => Environment.GetEnvironmentVariable(variable) != null;
}

/// <summary>
/// Saved rules for commands (docs/design/review-fixes.md §1). A command is read the way its shell reads it. An allow rule
/// answers only for a plain command, where it is certain what runs; a deny rule also looks through the text of one that is
/// not plain. No recursion and one pass over the text, so a very long command costs nothing worth noticing.
/// </summary>
public static class CodeCommandRules
{
    public const int MaxRule = 400;
    const int MaxParts = 200;
    // A shell's own words: another command follows them.
    static readonly HashSet<string> OwnWords = ["!", "if", "then", "else", "elif", "while", "until", "for", "do", "case", "select", "function", "coproc", "[[", "time", "repeat", "foreach"];
    // Programs and built-ins that run what follows them.
    static readonly HashSet<string> Wrappers = ["sudo", "doas", "env", "nohup", "nice", "time", "command", "builtin", "exec", "eval", "xargs", "start", "call", "if", "for", "start-process", "invoke-expression",
        "timeout", "setsid", "stdbuf", "noglob", "nocorrect", "-", "source", ".", "saps", "iex", "return", "exit", "throw"];
    // Those of them that can run a built-in of bash, zsh or sh too.
    static readonly HashSet<string> PosixWrappers = ["command", "builtin", "exec", "noglob", "nocorrect", "-"];
    static readonly HashSet<string> Shells = ["sh", "bash", "zsh", "dash", "ksh", "ash", "fish", "csh", "tcsh", "cmd", "powershell", "pwsh"];
    // Built-ins after which later words no longer mean what they say: they run text, give a name a new meaning as
    // NAME=value does, or change how the shell reads the rest.
    static readonly HashSet<string> PosixChanges = ["eval", "trap", "export", "declare", "typeset", "readonly", "local", "float", "integer", "let", "read", "getopts", "mapfile", "readarray", "vared", "unset",
        "alias", "unalias", "hash", "unhash", "enable", "disable", "autoload", "functions", "unfunction", "zmodload", "shopt", "setopt", "unsetopt", "emulate",
        "private", "getln", "zstyle", "zformat", "zparseopts", "zregexparse", "history", "fc", "jobs", "compgen", "dirs"];
    // Built-ins that calculate with what they are given.
    static readonly HashSet<string> PosixCalculates = ["exit", "return", "shift", "break", "continue", "logout", "bye"];
    // The tests that do: of numbers, and whether a stream is a terminal.
    static readonly HashSet<string> PosixNumberTests = ["-eq", "-ne", "-lt", "-le", "-gt", "-ge", "-t"];
    static readonly HashSet<string> PowerShellChanges = ["invoke-expression", "iex", "set-alias", "sal", "new-alias", "nal", "import-alias", "ipal"];
    static readonly HashSet<string> PromptChanges = ["set", "path"];
    static readonly string[] Runnable = [".exe", ".cmd", ".bat", ".com", ".ps1"];

    public static bool IsCommandTool(string tool) => CodeSchema.Canonical(tool) is "run_command" or "run_shell" or "start_job" or "start_terminal";

    /// <summary>What the saved rules say about a command, deny first.</summary>
    public static CodeRuleVerdict Judge(IEnumerable<CodeApprovalRule> rules, string tool, CodeRuleCommand command, CodeRuleLookups? lookups = null)
    {
        CodeRuleVerdict As(CodeRuleShell shell) => new Question(command with { Shell = shell }, lookups ?? CodeRuleLookups.Here).Answer(rules, CodeSchema.Canonical(tool));
        // What one shell reads past, another may run.
        if (command.Shell == CodeRuleShell.Unknown)
            foreach (var shell in new[] { CodeRuleShell.Posix, CodeRuleShell.PowerShell, CodeRuleShell.CommandPrompt })
                if (As(shell) is { Answer: CodeRuleAnswer.Deny } refused) return refused;
        return As(command.Shell);
    }

    /// <summary>A rule's words: blanks separate them and quotes of either kind hold one together. The same in every shell.</summary>
    public static List<string> Words(string rule)
    {
        var words = new List<string>(); var word = new StringBuilder(); char quote = '\0';
        foreach (var c in rule)
        {
            if (quote != '\0') { if (c == quote) quote = '\0'; else word.Append(c); continue; }
            if (c is '"' or '\'') { quote = c; continue; }
            if (!char.IsWhiteSpace(c)) { word.Append(c); continue; }
            if (word.Length > 0) { words.Add(word.ToString()); word.Clear(); }
        }
        if (word.Length > 0) words.Add(word.ToString());
        return words;
    }

    /// <summary>Why this text can't be a rule for commands, or null when it can.</summary>
    public static string? Problem(string rule)
    {
        if (rule.Trim().Length == 0) return "Type the start of a command, such as git push.";
        if (rule.Length > MaxRule) return "A rule can have up to " + MaxRule + " characters.";
        char quote = '\0';
        foreach (var c in rule)
        {
            if (char.IsControl(c)) return "Put the rule on one line.";
            if (quote != '\0') { if (c == quote) quote = '\0'; }
            else if (c is '"' or '\'') quote = c;
            else if (c is ';' or '|' or '&' or '<' or '>' or '`') return "A rule names one command, without " + c + ".";
        }
        if (quote != '\0') return "A quote is not closed.";
        var words = Words(rule);
        if (words.Count == 0) return "Type the start of a command, such as git push.";
        if (words[^1] is "*" or "**") return "A rule covers every command that starts with it. Leave out the *.";
        return words[0].AsSpan().IndexOfAny("*?[$%=") >= 0 ? "Start the rule with a program's name, such as git." : null;
    }

    internal static bool Within(string folder, string path) =>
        path.Equals(folder, StringComparison.OrdinalIgnoreCase) || path.StartsWith(Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    static bool IsPath(string word) => word.AsSpan().IndexOfAny('/', '\\', ':') >= 0;

    static string File(string word) => word[(word.AsSpan().LastIndexOfAny('/', '\\', ':') + 1)..].TrimEnd('.', ' ') is { Length: > 0 } file ? file : word;

    /// <summary>A program's name without its folder and its .exe, .cmd, .bat, .com or .ps1.</summary>
    static string Name(string word)
    {
        var file = File(word);
        foreach (var ending in Runnable) if (file.Length > ending.Length && file.EndsWith(ending, StringComparison.OrdinalIgnoreCase)) { file = file[..^ending.Length]; break; }
        return file.ToLowerInvariant();
    }

    static bool Dash(char c) => c is '-' or '\u2013' or '\u2014' or '\u2015';

    /// <summary>Whether the shell at this word is given something to run besides a file of its own: any option, or nothing,
    /// which reads the commands from its input. Command Prompt and Windows PowerShell take plain words as a command too.</summary>
    static bool RunsText(List<string> words, int at)
    {
        var shell = Name(words[at]);
        if (!Shells.Contains(shell)) return false;
        if (shell is "cmd" or "powershell" || at + 1 == words.Count || words[at + 1].Length == 0) return true;
        return Dash(words[at + 1][0]) || words[at + 1][0] == '+' || shell == "pwsh" && words[at + 1][0] == '/';
    }

    // ---- reading ------------------------------------------------------------------------------------------------------

    /// <summary>One command of a line and what stands on either side of it: ';' (also for a line break), 'a' for
    /// &amp;&amp;, 'o' for ||, '|', and '&amp;' for one that runs beside the next.</summary>
    sealed record Part(List<string> Words, char Before, char After);

    sealed class Reader(string text, CodeRuleShell shell, CodeRuleLookups lookups)
    {
        readonly List<Part> parts = [];
        List<string> words = [];
        char before = ';';
        int at, named;

        bool Posix => shell == CodeRuleShell.Posix;
        bool PowerShell => shell == CodeRuleShell.PowerShell;
        bool Prompt => shell == CodeRuleShell.CommandPrompt;
        bool Has(int index, char c) => index >= 0 && index < text.Length && text[index] == c;

        /// <summary>The commands of the line, or null when it is not plain.</summary>
        public List<Part>? Read()
        {
            if (!Readable()) return null;
            while (at < text.Length)
            {
                char c = text[at];
                if (Blank()) continue;
                // A comment ends with its line, whatever is in it.
                if (c == '#' && !Prompt) { while (at < text.Length && text[at] != '\n') at++; continue; }
                if (c == '@' && Prompt && words.Count == 0) { at++; continue; }
                switch (c)
                {
                    case '\n': case ';':
                        at++; if (!End(c == '\n')) return null; continue;
                    case '|':
                        bool or = Has(at + 1, '|'); at += or || Posix && Has(at + 1, '&') ? 2 : 1;
                        if (!End(false, or ? 'o' : '|')) return null; continue;
                    case '&' when Has(at + 1, '&'):
                        at += 2; if (!End(false, 'a')) return null; continue;
                    case '&' when Posix && Has(at + 1, '>'):
                        at++; if (!Redirection()) return null; continue;
                    case '&' when PowerShell && words.Count == 0:
                        at++; continue; // calls the program that follows
                    case '&':
                        at++; if (!End(false, Prompt ? ';' : '&')) return null; continue;
                    case '<': case '>':
                        if (!Redirection()) return null; continue;
                }
                if (Word(words.Count == 0) is not { } word) return null;
                if (at < text.Length && text[at] is '<' or '>')
                {
                    // A number right before it is the stream it means.
                    bool stream = Posix ? word.Text.Length > 0 && word.Text.All(char.IsAsciiDigit) : word.Text.Length == 1 && (PowerShell ? word.Text[0] is '*' or >= '1' and <= '6' : char.IsAsciiDigit(word.Text[0]));
                    if (word.Bare && stream) { if (!Redirection()) return null; continue; }
                    // PowerShell takes a > inside a word as part of the word, and hands it on.
                    if (PowerShell) return null;
                }
                words.Add(word.Text);
            }
            return End(false) ? parts : null;
        }

        /// <summary>Passes over a blank, a joined line, or the first half of a line break.</summary>
        bool Blank()
        {
            char c = text[at];
            if (c is ' ' or '\t' or '\r' || PowerShell && c > '\x7f' && char.IsWhiteSpace(c)) { at++; return true; }
            if (Posix && c == '\\' && Has(at + 1, '\n')) { at += 2; return true; }
            return false;
        }

        /// <summary>Nothing in the text makes the shell see something else than what is written.</summary>
        bool Readable()
        {
            if (shell == CodeRuleShell.Unknown) return false;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c is >= ' ' and < '\x7f' or '\t' or '\n') continue;
                if (c == '\r' && !Posix && Has(i + 1, '\n')) continue;
                if (char.IsControl(c)) return false;
                if (PowerShell && c is >= '\u2018' and <= '\u201e') return false; // it reads curly quotes as quotes
                if (Prompt && (char.IsWhiteSpace(c) || c == '\u180e')) return false; // blanks to Command Prompt, not to the program
            }
            return !Prompt || !Expands();
        }

        /// <summary>Command Prompt puts the value of a set variable into the line before it reads the line, quotes or not.</summary>
        bool Expands()
        {
            int from = text.IndexOf('%');
            while (from >= 0 && text.IndexOf('%', from + 1) is > 0 and var to)
            {
                if (to - from is > 1 and < 300)
                {
                    var name = text[(from + 1)..to]; int colon = name.IndexOf(':');
                    if (name[0] == '=' || Set(name) || colon > 0 && Set(name[..colon])) return true;
                }
                from = to;
            }
            return false;
            bool Set(string name) => name.ToUpperInvariant() is "CD" or "DATE" or "TIME" or "RANDOM" or "ERRORLEVEL" or "CMDEXTVERSION" or "CMDCMDLINE" or "HIGHESTNUMANODENUMBER" or "__CD__" or "__APPDIR__" || lookups.IsSet(name);
        }

        /// <summary>Ends the current command; false when what it runs is not certain.</summary>
        bool End(bool line, char kind = ';')
        {
            if (words.Count == 0) { if (!line) before = kind; return true; } // a line may break after && and |
            if (parts.Count == MaxParts || !Certain(words, shell)) return false;
            parts.Add(new(words, before, kind));
            words = []; before = kind;
            return true;
        }

        /// <summary>Passes over a redirection to another stream or to nowhere; false for any other.</summary>
        bool Redirection()
        {
            char c = text[at++];
            if (PowerShell && c == '<') return false;
            if (c == '>' && Has(at, '>')) at++;
            if (Has(at, '&'))
            {
                at++;
                if (PowerShell || Prompt)
                {
                    while (Prompt && at < text.Length && text[at] is ' ' or '\t') at++;
                    return at < text.Length && char.IsAsciiDigit(text[at++]);
                }
                while (at < text.Length && Blank()) { }
                if (Word(false) is not { Text.Length: > 0 } stream) return false;
                var number = stream.Text[^1] == '-' ? stream.Text[..^1] : stream.Text;
                return number.All(char.IsAsciiDigit) || c == '>' && Nowhere(stream);
            }
            while (at < text.Length && Blank()) { }
            return Word(false) is { } file && Nowhere(file);
        }

        bool Nowhere((string Text, bool Bare) file) => shell switch
        {
            CodeRuleShell.Posix => file.Text == "/dev/null",
            CodeRuleShell.PowerShell => file.Bare && file.Text.Equals("$null", StringComparison.OrdinalIgnoreCase),
            _ => file.Text.Equals("NUL", StringComparison.OrdinalIgnoreCase)
        };

        /// <summary>The word that starts here, without its quotes, and whether it had none; null when it is not plain.</summary>
        (string Text, bool Bare)? Word(bool program) => Posix ? PosixWord(program) : PowerShell ? PowerShellWord() : PromptWord(program);

        (string Text, bool Bare)? PosixWord(bool program)
        {
            var word = new StringBuilder(); bool bare = true;
            while (at < text.Length)
            {
                char c = text[at];
                if (program && word.Length == 0 && NamedTilde(bare)) word.Append("./");
                switch (c)
                {
                    case ' ': case '\t': case '\n': case ';': case '&': case '|': case '<': case '>': return (word.ToString(), bare);
                    case '\\':
                        if (at + 1 == text.Length) return null;
                        if (text[at + 1] != '\n') { word.Append(text[at + 1]); bare = false; }
                        at += 2; continue;
                    case '\'':
                        int close = text.IndexOf('\'', at + 1);
                        if (close < 0) return null;
                        word.Append(text, at + 1, close - at - 1); bare = false; at = close + 1; continue;
                    case '"':
                        bare = false; at++;
                        while (true)
                        {
                            if (at >= text.Length || text[at] == '`' || Computes("({[")) return null;
                            c = text[at++];
                            if (c == '"') break;
                            if (c == '\\' && at < text.Length && text[at] is '$' or '`' or '"' or '\\' or '\n') { if (text[at] != '\n') word.Append(text[at]); at++; continue; }
                            word.Append(c);
                        }
                        continue;
                    case '`': case '(': case ')': case '}': return null;
                    case '$' when Computes("({['\""): return null;
                    case '{':
                        // Git's own @{0} and @{upstream}. Braces that make several words are not plain.
                        int end = at + 1;
                        while (end < text.Length && (char.IsAsciiLetterOrDigit(text[end]) || text[end] is '-' or ':' or '.' or '/')) end++;
                        if (!Has(at - 1, '@') || !Has(end, '}') || text.AsSpan(at, end - at).IndexOf("..") >= 0) return null;
                        word.Append(text, at, end - at + 1); at = end + 1; continue;
                }
                word.Append(c); at++;
            }
            return (word.ToString(), bare);
        }

        /// <summary>Whether a $ here is more than a name: one of these follows it, or [ follows the name, where zsh calculates
        /// (and can set a variable). A joined line could hide either. $_ is the last word of the command before, so that one
        /// could say what this one does.</summary>
        bool Computes(string what)
        {
            if (text[at] != '$' || at + 1 == text.Length) return false;
            if (what.Contains(text[at + 1])) return true;
            int name = at + 1;
            while (name < text.Length && text[name] is '=' or '~' or '^' or '+' or '#') name++;
            if (Has(name, '_') && !(name + 1 < text.Length && (char.IsAsciiLetterOrDigit(text[name + 1]) || text[name + 1] == '_'))) return true;
            // One run of names is read once, however many of them it holds: $a$a$a…
            named = Math.Max(named, at + 1);
            while (named < text.Length && (char.IsAsciiLetterOrDigit(text[named]) || "_+=~^#*@?$!-".Contains(text[named]))) named++;
            return Has(named, '[') || Has(named, '\\') && Has(named + 1, '\n');
        }

        /// <summary>Whether a ~ starts the word but is the name of a folder there: only without quotes is it the home folder.</summary>
        bool NamedTilde(bool bare)
        {
            if (text[at] is '\\' or '"' or '\'') return Has(at + 1, '~');
            if (text[at] != '~') return false;
            int end = at + 1;
            while (end < text.Length && (char.IsAsciiLetterOrDigit(text[end]) || text[end] is '.' or '_' or '-' or '+')) end++;
            return !bare || end < text.Length && text[end] is '\\' or '"' or '\'';
        }

        (string Text, bool Bare)? PowerShellWord()
        {
            var word = new StringBuilder(); bool bare = true;
            while (at < text.Length)
            {
                char c = text[at];
                switch (c)
                {
                    case ' ': case '\t': case '\r': case '\n': case ';': case '&': case '|': case '<': case '>': return (word.ToString(), bare);
                    case '`': case '(': case ')': case '{': case '}': return null;
                    case '@' when Has(at + 1, '\'') || Has(at + 1, '"'): return null;
                    case '-' when Has(at + 1, '-') && Has(at + 2, '%'): return null; // the rest of the line goes to the program as it is
                    case '\'': case '"':
                        bool leads = bare && word.Length == 0; bare = false; at++;
                        while (true)
                        {
                            if (at >= text.Length || c == '"' && (text[at] == '`' || text[at] == '$' && (Has(at + 1, '(') || Has(at + 1, '{')))) return null;
                            if (text[at] != c) { word.Append(text[at++]); continue; }
                            if (!Has(at + 1, c)) break;
                            word.Append(c); at += 2;
                        }
                        at++;
                        if (leads) return (word.ToString(), false); // a word that starts with a quote ends with it
                        continue;
                }
                if (c > '\x7f' && char.IsWhiteSpace(c)) break;
                word.Append(c); at++;
            }
            return (word.ToString(), bare);
        }

        (string Text, bool Bare)? PromptWord(bool program)
        {
            var word = new StringBuilder(); bool bare = true;
            while (at < text.Length)
            {
                char c = text[at];
                switch (c)
                {
                    case ' ': case '\t': case '\r': case '\n': case ';': case '&': case '|': case '<': case '>': return (word.ToString(), bare);
                    case '^': case '(': case ')': return null;
                    case ',': case '=': case '/': if (program) return null; break; // it ends the program's name here
                    case '"':
                        int close = text.IndexOf('"', at + 1);
                        if (close < 0 || text.AsSpan(at, close - at).Contains('\n')) return null;
                        word.Append(text, at + 1, close - at - 1); bare = false; at = close + 1; continue;
                }
                word.Append(c); at++;
            }
            return (word.ToString(), bare);
        }
    }

    /// <summary>Whether it is certain which program these words run.</summary>
    static bool Certain(List<string> words, CodeRuleShell shell)
    {
        var program = words[0];
        if (program.Length == 0) return false;
        if (shell != CodeRuleShell.None)
        {
            if (program[0] == '%' || program.AsSpan().IndexOfAny("*?[") >= 0 || shell != CodeRuleShell.CommandPrompt && program.Contains('$')) return false;
            // NAME=value, or NAME+=value. In zsh a number is such a name too.
            int equals = program.IndexOf('=');
            if (equals > 0 && (shell == CodeRuleShell.Posix || !char.IsAsciiDigit(program[0])) && program[..equals].TrimEnd('+').All(c => char.IsAsciiLetterOrDigit(c) || c == '_')) return false;
            // ~- and ~1 are folders the shell was in before, ~+ the one it is in.
            if (shell == CodeRuleShell.Posix && (OwnWords.Contains(program) || program[0] == '~' && program.Length > 1 && (program[1] is '+' or '-' || char.IsAsciiDigit(program[1])))) return false;
            if (shell == CodeRuleShell.PowerShell && words.Any(NamesDrive)) return false;
        }
        // Behind a program that runs what follows it, any later word may be the one that runs.
        int last = Wrappers.Contains(Name(program)) ? words.Count : 1, own = shell == CodeRuleShell.Posix && !PosixWrappers.Contains(program) ? 1 : last;
        for (int i = 0; i < last; i++)
            if (RunsText(words, i) || i < own && (Changes(words, i, shell) || shell == CodeRuleShell.Posix && Calculates(words, i))) return false;
        return true;
    }

    static bool Changes(List<string> words, int at, CodeRuleShell shell) => shell switch
    {
        CodeRuleShell.Posix => PosixChanges.Contains(words[at]) || words[at] == "set" && !words.Skip(at + 1).All(Harmless)
            // wait -p NAME gives a variable a value.
            || words[at] == "wait" && words.Skip(at + 1).Any(w => w.StartsWith('-') && w.Contains('p')),
        CodeRuleShell.PowerShell => PowerShellChanges.Contains(words[at].ToLowerInvariant()),
        CodeRuleShell.CommandPrompt => PromptChanges.Contains(words[at].ToLowerInvariant()),
        _ => false
    };

    /// <summary>The options of "set" that only stop or show: set -e, set -euo pipefail.</summary>
    static bool Harmless(string word) => word is "pipefail" or "errexit" or "nounset" or "xtrace" || word.Length > 1 && word[0] is '-' or '+' && word.AsSpan(1).IndexOfAnyExcept("euxo") < 0;

    /// <summary>Whether a built-in here works something out that is not just a number. zsh and ksh then run the command in
    /// path[$(…)] and set the variable in PATH=1, also from single quotes. In bash too, test -v runs the command in such an
    /// index.</summary>
    static bool Calculates(List<string> words, int at)
    {
        var given = words.Skip(at + 1).ToList();
        switch (words[at])
        {
            case var word when PosixCalculates.Contains(word): return !given.All(NumberOrOption);
            case "test": return given.Any(w => w.Contains('[')) || given.Any(PosixNumberTests.Contains) && !given.All(w => w == "!" || NumberOrOption(w));
            // Besides these, the options of print read a format, give a variable a value or look at the text in another way.
            case "print": return given.TakeWhile(w => w.Length > 1 && w[0] == '-' && w != "--").Any(w => w.AsSpan(1).IndexOfAnyExcept("nlr") >= 0);
            case "printf": break;
            default: return false;
        }
        if (given.Count > 0 && given[0] == "--") given.RemoveAt(0);
        else if (given.Count > 0 && given[0].StartsWith('-')) return true; // printf -v NAME gives a variable a value
        if (given.Count == 0) return false;
        // %s, %b, %q and %c take their argument as text. %d and a width of * calculate, and %n gives a variable a value.
        var format = given[0]; bool asText = !format.Contains('$');
        for (int i = format.IndexOf('%'); asText && i >= 0; i = format.IndexOf('%', i + 1))
        {
            i++;
            while (i < format.Length && (char.IsAsciiDigit(format[i]) || format[i] is '.' or '-' or '+' or ' ' or '#' or '\'')) i++;
            if (i == format.Length) break;
            asText = format[i] is 's' or 'b' or 'q' or 'c' or '%';
        }
        return !asText && !given.Skip(1).All(NumberOrOption);
    }

    /// <summary>A number that is written out, or one the shell keeps itself ($? is the last exit code), or an option.</summary>
    static bool NumberOrOption(string word)
    {
        if (word.Length == 2 && word[0] == '$') return word[1] is '?' or '#' or '$' or '!';
        int digits = word.Length > 0 && word[0] is '+' or '-' ? 1 : 0;
        return word.Length > digits && word.AsSpan(digits).IndexOfAnyExcept("0123456789.") < 0 || word.Length > 1 && word[0] == '-' && word.Skip(1).All(char.IsAsciiLetter);
    }

    /// <summary>PowerShell keeps aliases, functions and variables in drives that any file command can write to. $env:NAME only reads.</summary>
    static bool NamesDrive(string word)
    {
        if (!word.Contains(':')) return false;
        foreach (var drive in new[] { "alias:", "function:", "variable:", "env:" })
            for (int i = word.IndexOf(drive, StringComparison.OrdinalIgnoreCase); i >= 0; i = word.IndexOf(drive, i + 1, StringComparison.OrdinalIgnoreCase))
                if (i == 0 || word[i - 1] != '$') return true;
        return false;
    }

    // ---- answering ----------------------------------------------------------------------------------------------------

    /// <summary>A command that needs a rule, and the folder it runs in; null when that is not certain.</summary>
    readonly record struct Stand(List<string> Words, string? Folder);
    sealed record Ruled(CodeApprovalRule Rule, List<string> Words);

    sealed class Question(CodeRuleCommand command, CodeRuleLookups lookups)
    {
        readonly CodeRuleShell shell = command.Shell;
        readonly string project = Path.TrimEndingDirectorySeparator(Path.GetFullPath(command.Project));
        readonly Dictionary<(string Name, string Folder, bool Outside), string?> found = [];
        string? realProject;
        bool Posix => shell == CodeRuleShell.Posix;
        bool Prompt => shell == CodeRuleShell.CommandPrompt;
        bool AnyCase => shell is CodeRuleShell.PowerShell or CodeRuleShell.CommandPrompt;

        public CodeRuleVerdict Answer(IEnumerable<CodeApprovalRule> rules, string tool)
        {
            var known = rules.Where(r => r.Tool == "*" || IsCommandTool(r.Tool)).Select(r => new Ruled(r, Words(r.Subject))).ToList();
            // A rule without words names nothing: it can refuse everything, but it allows nothing.
            if (known.FirstOrDefault(r => !r.Rule.Allow && r.Words.Count == 0) is { } any) return new(CodeRuleAnswer.Deny, any.Rule);
            var denied = known.Where(r => !r.Rule.Allow).ToLookup(r => Name(r.Words[0]));
            var allowed = known.Where(r => r.Rule.Allow && r.Words.Count > 0 && (r.Rule.Tool == "*" || CodeSchema.Canonical(r.Rule.Tool) == tool)).ToLookup(r => Name(r.Words[0]));

            var parts = command.Words is not { } given ? new Reader(command.Text, shell, lookups).Read()
                : given.Count > 0 && Certain([.. given], shell) ? [new Part([.. given], ';', ';')] : null;
            if (parts == null) return denied.Count > 0 && InText(denied) is { } named ? new(CodeRuleAnswer.Deny, named, false) : new(CodeRuleAnswer.Ask, Plain: false);
            if (denied.Count > 0) foreach (var part in parts) if (Refused(denied, part.Words) is { } rule) return new(CodeRuleAnswer.Deny, rule);

            CodeApprovalRule? first = null; string? offer = null; bool ask = false, ends = true;
            foreach (var stand in Stands(parts))
            {
                if (allowed[Name(stand.Words[0])].FirstOrDefault(r => Allows(r.Words, stand)) is { } rule) { first ??= rule.Rule; continue; }
                ask = true;
                // "Always allow…" ends the question only when every command that still needs a rule could get one.
                if (ends) { var next = Offer(stand); offer ??= next; ends = next != null; }
            }
            return ask || first == null ? new(CodeRuleAnswer.Ask, Offer: ends ? offer : null) : new(CodeRuleAnswer.Allow, first);
        }

        // ---- the folder ----

        /// <summary>The commands that need a rule. A cd to a folder that is written out and inside the project needs none;
        /// what follows it runs there.</summary>
        List<Stand> Stands(List<Part> parts)
        {
            var stands = new List<Stand>(); var left = new Stack<string?>();
            string? folder = Path.GetFullPath(command.Folder); bool open = false;
            foreach (var part in parts)
            {
                // After a cd that can fail, only && makes sure that the rest runs in the new folder.
                if (open && part.Before != 'a') { folder = null; left.Clear(); open = false; }
                var verb = AnyCase ? part.Words[0].ToLowerInvariant() : part.Words[0];
                if (shell == CodeRuleShell.None || !Moves(verb))
                {
                    stands.Add(new(part.Words, folder));
                    // "D:", "cd.." and "cd\x" move too, and so does a cd behind "command".
                    if (AnyCase && (verb.Length == 2 && verb[1] == ':' || verb.Length > 2 && verb.StartsWith("cd", StringComparison.Ordinal) && !char.IsLetterOrDigit(verb[2]) || verb.StartsWith("chdir", StringComparison.Ordinal))
                        || Wrappers.Contains(Name(verb)) && part.Words.Skip(1).Any(w => Moves(AnyCase ? w.ToLowerInvariant() : w))) folder = null;
                    continue;
                }
                bool back = verb is "popd" or "pop-location", keeps = verb is "pushd" or "push-location";
                var to = back ? part.Words.Count == 1 && left.Count > 0 ? left.Pop() : null : Target(part.Words, verb, folder);
                // pushd +1, pushd -n and popd +1 change what popd goes back to in ways of their own.
                if ((back || keeps) && to == null) left.Clear(); else if (keeps) left.Push(folder);
                bool dropped = to != null && Inside(to) && part.Before != '|' && part.After is ';' or 'a';
                if (!dropped) stands.Add(new(part.Words, folder));
                folder = part.Before is '|' or 'o' || part.After is not (';' or 'a') ? null : to;
                // Not every sh has pushd, popd and chdir.
                open = !dropped || part.Before == 'a' || Posix && verb != "cd" || !lookups.CanEnter(to!);
            }
            return stands;
        }

        bool Moves(string verb) => verb is "cd" or "pushd" or "popd" or "chdir" || shell == CodeRuleShell.PowerShell && verb is "set-location" or "sl" or "push-location" or "pop-location";

        /// <summary>The folder a cd goes to, when it is written out.</summary>
        string? Target(List<string> words, string verb, string? folder)
        {
            int at = 1;
            if (words.Count > 2 && (Prompt && words[1].Equals("/d", StringComparison.OrdinalIgnoreCase) || Posix && words[1] == "--" || shell == CodeRuleShell.PowerShell && words[1].ToLowerInvariant() is "-path" or "-literalpath")) at++;
            if (words.Count != at + 1 || words[at].Length == 0 || Dash(words[at][0]) || words[at][0] is '+' or '~' || words[at].AsSpan().IndexOfAny("$*?[") >= 0) return null;
            // cd looks for a bare name in the folders of CDPATH first.
            if (Posix && words[at].Split('/')[0] is not ("" or "." or "..") && lookups.IsSet("CDPATH")) return null;
            var to = Full(words[at], folder);
            // Command Prompt stays on its drive unless told otherwise.
            return Prompt && at == 1 && verb != "pushd" && to != null && !Equal(Path.GetPathRoot(to), Path.GetPathRoot(folder ?? "")) ? null : to;
        }

        bool Inside(string path) => Within(project, path) && Within(realProject ??= lookups.Real(project), lookups.Real(path));

        /// <summary>The path a word names from this folder; null when that is not certain. A ~, and a folder only Git Bash
        /// knows, stay as they are written.</summary>
        string? Full(string word, string? folder)
        {
            if (word[0] == '~' && !Prompt) return word;
            if (Posix && word[0] == '/' && !word.StartsWith("//", StringComparison.Ordinal))
            {
                // Git Bash writes C:\ as /c/.
                if (word.Length == 1 || !char.IsAsciiLetter(word[1]) || word.Length > 2 && word[2] != '/') return word;
                word = word[1] + ":/" + (word.Length > 3 ? word[3..] : "");
            }
            // Not a path from here: the folder another drive was left in, or a drive of PowerShell.
            if (word.IndexOf(':') is >= 0 and var colon && (colon != 1 || word.Length == 2 || word[2] is not ('/' or '\\'))) return null;
            if (folder == null && !Path.IsPathFullyQualified(word)) return null;
            try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(word, folder ?? project)); } catch (ArgumentException) { return null; }
        }

        // ---- allow ----

        bool Allows(List<string> rule, Stand stand)
        {
            if (rule.Count > stand.Words.Count) return false;
            for (int i = 1; i < rule.Count; i++) if (!Same(rule[i], stand.Words[i])) return false;
            return Program(rule[0], stand.Words[0], stand.Folder) is { } runs && !ReadAgain(runs, stand.Words);
            // An option may mean something else in capitals: -d and -D.
            bool Same(string a, string b) => a.Equals(b, AnyCase && !a.StartsWith('-') ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }

        /// <summary>What this word runs (a file, or the name of a built-in) when the rule's program is the same; else null.</summary>
        string? Program(string ruled, string given, string? folder)
        {
            if (Name(ruled) != Name(given)) return null;
            if (IsPath(given))
            {
                if (Full(given, folder) is not { } file) return null;
                if (IsPath(ruled)) return Equal(Full(ruled, project), file) ? file : null;
                var named = Runs(ruled, project);
                // A file in the project that stands in for a program found elsewhere is not what a rule means.
                if (Within(project, file) && Find(ruled, project, true) != null) return null;
                return Equal(named, file) || named != null && Equal(Path.ChangeExtension(named, null), file) && !lookups.IsFile(file) ? named : null;
            }
            if (folder == null && Prompt) return null;
            var runs = Runs(given, folder ?? project);
            if (runs != null && Within(project, runs) && Find(given, folder ?? project, true) != null) return null;
            if (IsPath(ruled)) return runs != null && Equal(Full(ruled, project), runs) ? runs : null;
            var meant = Runs(ruled, project);
            return meant == null && runs == null ? Equal(ruled, given) ? given : null : Equal(meant, runs) ? runs : null;
        }

        static bool Equal(string? a, string? b) => a != null && a.Equals(b, StringComparison.OrdinalIgnoreCase);

        /// <summary>The file a bare name runs in this folder. Command Prompt looks in the folder itself before PATH.</summary>
        string? Runs(string name, string folder) => (Prompt ? lookups.InFolder(name, folder) : null) ?? Find(name, folder, false);

        string? Find(string name, string folder, bool outside)
        {
            outside |= shell == CodeRuleShell.None; // Mason looks past the project when it starts a program itself
            if (!found.TryGetValue((name, folder, outside), out var path)) found[(name, folder, outside)] = path = lookups.OnPath(name, folder, shell, outside ? project : null);
            return path;
        }

        /// <summary>A .cmd or .bat file reads its arguments once more, through Command Prompt, where these marks act.</summary>
        bool ReadAgain(string program, List<string> words)
        {
            bool script = program.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || program.EndsWith(".bat", StringComparison.OrdinalIgnoreCase)
                || Path.IsPathFullyQualified(program) && !lookups.IsFile(program) && (lookups.IsFile(program + ".cmd") || lookups.IsFile(program + ".bat"));
            return script && words.Skip(1).Any(w => w.AsSpan().IndexOfAny("&|<>^%()\"\r\n") >= 0);
        }

        // ---- deny ----

        CodeApprovalRule? Refused(ILookup<string, Ruled> rules, List<string> words)
        {
            // PowerShell hands a,b on as two words.
            if (shell == CodeRuleShell.PowerShell && words.Any(w => w.Contains(','))) words = words.SelectMany(w => w.Split(',', StringSplitOptions.RemoveEmptyEntries)).ToList();
            if (words.Count == 0) return null;
            if (Named(rules, words, 0) is { } first) return first;
            var program = Name(words[0]);
            // "bash build.sh" runs build.sh.
            if (Shells.Contains(program)) return words.Count > 1 ? Named(rules, words, 1) : null;
            if (!Wrappers.Contains(program)) return null;
            // A word with blanks may be a whole command: env -S "git push".
            if (words.Skip(1).Any(w => w.Any(char.IsWhiteSpace))) words = words.SelectMany(w => w.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToList();
            for (int i = 1; i < words.Count; i++) if (Named(rules, words, i) is { } later) return later;
            return null;
        }

        /// <summary>The rule whose words stand here. In zsh =git is the git it finds, and x='git push' in a text may run
        /// later as $x.</summary>
        CodeApprovalRule? Named(ILookup<string, Ruled> rules, List<string> words, int at, bool text = false)
        {
            foreach (var ruled in rules[Name(words[at])]) if (Follows(ruled.Words, words, at)) return ruled.Rule;
            int equals = words[at].IndexOf('=');
            if (equals >= 0 && (text || equals == 0 && Posix))
                foreach (var ruled in rules[Name(words[at][(equals + 1)..])]) if (Follows(ruled.Words, words, at)) return ruled.Rule;
            // Many programs give what follows ! to a shell: !git push.
            if (text && words[at].LastIndexOfAny(['!', '=']) is >= 0 and var sign)
                foreach (var ruled in rules[Name(words[at][(sign + 1)..])]) if (Follows(ruled.Words, words, at)) return ruled.Rule;
            // "del.\x" and "del/s" are Command Prompt's own del.
            if (Prompt && words[at].AsSpan().IndexOfAny("./\\:+[]") is > 0 and var end)
                foreach (var ruled in rules[words[at][..end].ToLowerInvariant()]) if (Follows(ruled.Words, words, at)) return ruled.Rule;
            return null;
        }

        /// <summary>Whether the rest of a rule's words follow. Options between them are passed over, each with a value of its
        /// own, so "git -C . push" is a git push.</summary>
        bool Follows(List<string> rule, List<string> words, int at)
        {
            int matched = 1, passed = 0; bool value = false;
            for (int i = at + 1; matched < rule.Count && i < words.Count && passed < 32; i++)
            {
                if (rule[matched].Equals(words[i], AnyCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) { matched++; value = false; continue; }
                passed++;
                if (words[i].StartsWith('-')) value = !words[i].Contains('=');
                else if (value) value = false;
                else return false;
            }
            return matched == rule.Count;
        }

        /// <summary>The rule whose words are somewhere in the text of a command that is not plain: without its quotes and the
        /// shell's escape character, cut where a new command could start.</summary>
        CodeApprovalRule? InText(ILookup<string, Ruled> rules)
        {
            var text = command.Words is { } given ? string.Join(' ', given) : command.Text;
            // Where \ escapes the next character it can also stand in a path.
            bool escapes = !AnyCase && text.Contains('\\');
            return Search(false) ?? (escapes ? Search(true) : null);

            CodeApprovalRule? Search(bool paths)
            {
                var words = new List<string>(); var word = new StringBuilder();
                for (int i = 0; i <= text.Length; i++)
                {
                    char c = i < text.Length ? text[i] : '\n', next = i + 1 < text.Length ? text[i + 1] : '\0';
                    bool cut = false, blank = false;
                    if (c == '\\' && !AnyCase || c == '^' && (Prompt || shell == CodeRuleShell.Unknown) || c == '`' && shell == CodeRuleShell.PowerShell)
                    {
                        bool joins = next == '\n' || next == '\r' && i + 2 < text.Length && text[i + 2] == '\n';
                        if (joins) i += next == '\n' ? 1 : 2;
                        if (joins && c == '`') blank = true;
                        else if (joins || c != '\\' || !paths) continue;
                        else c = '/';
                    }
                    else switch (c)
                    {
                        case '"': case '\'' when !Prompt: case >= '\u2018' and <= '\u201e': continue;
                        case '\r' when next != '\n': if (shell != CodeRuleShell.PowerShell) continue; cut = true; break; // the other shells drop it
                        case ';': case '|': case '&': case '(': case ')': case '{': case '}': case '<': case '>': case '`': case '\n': cut = true; break;
                        case ',': blank = true; break; // {git,push} is two words
                        case '=': blank = Prompt; break;
                        case '@' when Prompt && word.Length == 0: blank = true; break;
                        case '/' when Prompt: if (word.Length > 0) { words.Add(word.ToString()); word.Clear(); } break;
                        default: blank = char.IsWhiteSpace(c) || char.IsControl(c) || c == '\u180e'; break;
                    }
                    if (!cut && !blank) { word.Append(c); continue; }
                    if (word.Length > 0) { words.Add(word.ToString()); word.Clear(); }
                    if (!cut) continue;
                    for (int w = 0; w < words.Count; w++) if (Named(rules, words, w, true) is { } rule) return rule;
                    words.Clear();
                }
                return null;
            }
        }

        // ---- Always allow… ----

        /// <summary>What "Always allow…" would save for this command: the program and its first argument, when that is not an
        /// option. A program that runs another keeps all its words, and gets a rule only when they name the other one.</summary>
        string? Offer(Stand stand)
        {
            var given = stand.Words;
            if (Shown(given[0], stand.Folder) is not { } program) return null;
            bool wraps = Wrappers.Contains(Name(given[0]));
            if (wraps && !given.Skip(1).Any(w => w.Length > 0 && !Dash(w[0]) && !char.IsAsciiDigit(w[0]) && !w.Contains('='))) return null;
            var words = new List<string> { program };
            if (wraps) words.AddRange(given.Skip(1));
            else if (given.Count > 1 && given[1].Length > 0 && !Dash(given[1][0]) && (Posix || given[1][0] != '/')) words.Add(given[1]);
            while (true)
            {
                var rule = string.Join(' ', words.Select(Quoted));
                if (Problem(rule) == null && Allows(Words(rule), stand)) return rule;
                if (wraps || words.Count == 1) return null;
                words.RemoveAt(1);
            }
        }

        static string Quoted(string word) => word.Length > 0 && !word.Any(c => char.IsWhiteSpace(c) || c is '"' or '\'' or ';' or '|' or '&' or '<' or '>' or '`') ? word : word.Contains('"') ? "'" + word + "'" : "\"" + word + "\"";

        /// <summary>A program as a rule names it: the bare name when that runs the same file, else its path in the project.</summary>
        string? Shown(string word, string? folder)
        {
            if (folder == null && Prompt && !IsPath(word)) return null;
            var file = IsPath(word) ? Full(word, folder) : Runs(word, folder ?? project);
            if (file == null) return IsPath(word) ? null : word; // a built-in, or a program that is not there
            foreach (var bare in new[] { Path.GetFileNameWithoutExtension(word), Path.GetFileName(word) })
                if (bare.Length > 0 && Runs(bare, project) is { } same && (Equal(same, file) || Equal(Path.ChangeExtension(same, null), file) && !lookups.IsFile(file))) return bare;
            if (IsPath(word) && (word[0] is '~' or '/' || Path.IsPathFullyQualified(word) || Equal(folder, project))) return word;
            var path = Within(project, file) ? "./" + Path.GetRelativePath(project, file) : file;
            return Posix ? path.Replace('\\', '/') : path.Replace('/', '\\');
        }
    }
}
