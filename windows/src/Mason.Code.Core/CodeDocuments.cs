using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace Mason.Code;

/// <summary>A coding model that can say whether it reads images: what its server declares (llama.cpp /props
/// modalities.vision), the same declaration the visual check uses.</summary>
public interface ICodeImageReader
{
    Task<bool> ReadsImages(CancellationToken ct);
}

/// <summary>Images, PDFs and notebooks (docs/design/harness-parity.md §13), as on Linux and macOS: read_file returns an
/// image as an image when the model declares vision and a short text note otherwise; PDFs and notebooks come back as
/// text. A PDF is read with pdftotext when it is installed, else with Mason's own reader of the PDF's text operators
/// (no extra dependency: .NET's zlib reads the compressed page streams).</summary>
public static class CodeDocuments
{
    static readonly Dictionary<string, string> ImageTypes = new(StringComparer.OrdinalIgnoreCase) { [".png"] = "image/png", [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".gif"] = "image/gif", [".webp"] = "image/webp" };
    /// <summary>The largest picture sent to a model.</summary>
    public const int ImageLimit = 10 * 1024 * 1024;
    /// <summary>"image", "pdf", "notebook" or "" for any other file.</summary>
    public static string KindOf(string path)
    {
        var extension = Path.GetExtension(path);
        if (ImageTypes.ContainsKey(extension)) return "image";
        if (extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase)) return "pdf";
        if (extension.Equals(".ipynb", StringComparison.OrdinalIgnoreCase)) return "notebook";
        return "";
    }
    public static string DataUrl(string path, byte[] bytes) => "data:" + (ImageTypes.TryGetValue(Path.GetExtension(path), out var type) ? type : "image/png") + ";base64," + Convert.ToBase64String(bytes);
    static string Size(long bytes) => bytes < 1024 * 1024 ? Math.Max(1, bytes / 1024) + " KB" : (bytes / 1048576.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " MB";
    /// <summary>What read_file says beside an image it attached.</summary>
    public static string ImageAttached(string path, long bytes) => $"[{path}: an image, {Size(bytes)}. It is attached after these results for you to look at.]";
    /// <summary>What read_file says for an image the model cannot see.</summary>
    public static string ImageNote(string path, long bytes) =>
        $"[{path} is an image ({Path.GetExtension(path).TrimStart('.').ToUpperInvariant()}, {Size(bytes)}). This model does not declare image input, so it cannot be shown; ask the user what it shows if it matters.]";
    public static string TooLarge(string path, long bytes) => $"[{path} is an image of {Size(bytes)}, larger than the 10 MB a model is sent.]";
    /// <summary>The words that carry the pictures read_file returned, after the step's results.</summary>
    /// <summary>Images a request names with @path (relative to the project or absolute), at most 8 and 10 MB each.</summary>
    public static IReadOnlyList<string> RequestImages(string request, string root)
    {
        var found = new List<string>();
        foreach (System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(request, "(?<![\\w@])@(\"[^\"]+\"|\\S+)"))
        {
            var name = match.Groups[1].Value.Trim('"').TrimEnd('.', ',', ';', ':', ')', '!', '?');
            if (!ImageTypes.ContainsKey(Path.GetExtension(name))) continue;
            string path;
            try { path = Path.GetFullPath(Path.IsPathFullyQualified(name) ? name : Path.Combine(root, name)); } catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
            if (File.Exists(path) && new FileInfo(path).Length <= 10 * 1024 * 1024 && !found.Contains(path, StringComparer.OrdinalIgnoreCase)) found.Add(path);
            if (found.Count == 8) break;
        }
        return found;
    }
    public static string RequestImagesNote(IEnumerable<string> paths) => "[The request names images (" + string.Join(", ", paths.Select(Path.GetFileName)) + "), but this model does not declare that it can see images.]";
    public static string ImagesMessage(IEnumerable<string> paths)
    {
        var all = paths.ToArray();
        // computer-use.md §3: a screenshot from computer or check_page is named as one, not as a file read_file returned.
        if (all.Length > 0 && all.All(p => p is "computer screenshot" or "page screenshot")) return all.Length == 1 ? "The " + all[0] + " (latest)." : "The screenshots: " + string.Join(", ", all) + ".";
        return "The images read_file returned: " + string.Join(", ", all) + ".";
    }

    /// <summary>Text with numbered lines, from offset for limit lines (2,000 by default), saying how to read on.</summary>
    public static string Numbered(string text, int? offset, int? limit)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        if (lines.Length > 1 && lines[^1].Length == 0) lines = lines[..^1];
        int first = Math.Max(1, offset ?? 1), last = Math.Min(lines.Length, first - 1 + (limit ?? 2000));
        var shown = new StringBuilder();
        for (int i = first - 1; i < last; i++) shown.Append(i + 1).Append('\t').Append(lines[i].Length <= 4000 ? lines[i] : lines[i][..4000]).Append('\n');
        if (last < lines.Length) shown.Append($"[Lines {first}–{last} of {lines.Length}. Read more with offset={last + 1}.]");
        return shown.Length == 0 ? "(no text)" : shown.ToString().TrimEnd('\n');
    }

    /// <summary>A Jupyter notebook as text: each cell with its kind, its source and its text outputs.</summary>
    public static string NotebookText(byte[] bytes)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 64 }); }
        catch (JsonException) { throw new InvalidDataException("This .ipynb file is not a notebook Mason can read."); }
        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("cells", out var cells) || cells.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("This .ipynb file is not a notebook Mason can read.");
            static string Joined(JsonElement value) => value.ValueKind switch
            {
                JsonValueKind.String => value.GetString()!,
                JsonValueKind.Array => string.Concat(value.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString())),
                _ => ""
            };
            var parts = new List<string>();
            int index = 0;
            foreach (var cell in cells.EnumerateArray())
            {
                if (cell.ValueKind != JsonValueKind.Object) continue;
                index++;
                var kind = cell.TryGetProperty("cell_type", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : "code";
                var text = new StringBuilder($"[Cell {index} · {kind}]\n" + (cell.TryGetProperty("source", out var source) ? Joined(source) : "").Trim('\n', '\r'));
                if (cell.TryGetProperty("outputs", out var outputs) && outputs.ValueKind == JsonValueKind.Array)
                    foreach (var output in outputs.EnumerateArray())
                    {
                        if (output.ValueKind != JsonValueKind.Object) continue;
                        var shown = output.TryGetProperty("text", out var t) ? Joined(t) : "";
                        if (shown.Length == 0 && output.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
                        {
                            shown = data.TryGetProperty("text/plain", out var plain) ? Joined(plain) : "";
                            if (shown.Length == 0 && data.EnumerateObject().Any(p => p.Name.StartsWith("image/", StringComparison.Ordinal))) shown = "[an image output]";
                        }
                        if (shown.Length == 0 && output.TryGetProperty("ename", out var name) && name.ValueKind == JsonValueKind.String)
                            shown = name.GetString() + ": " + (output.TryGetProperty("evalue", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : "");
                        shown = shown.Trim('\n', '\r');
                        if (shown.Length > 0) text.Append("\n[Output]\n").Append(shown.Length <= 4000 ? shown : shown[..4000]);
                    }
                parts.Add(text.ToString());
            }
            return string.Join("\n\n", parts);
        }
    }

    /// <summary>pdftotext.exe on PATH; null when it is not installed.</summary>
    internal static string? PdfToText() => pdftotext.Value;
    static readonly Lazy<string?> pdftotext = new(() =>
    {
        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try { var candidate = Path.Combine(folder.Trim('"'), "pdftotext.exe"); if (File.Exists(candidate)) return candidate; }
            catch (ArgumentException) { }
        }
        return null;
    });

    /// <summary>A PDF's text, page by page with pdftotext when it is installed, otherwise from Mason's own reader.</summary>
    public static async Task<string> PdfText(string file, CancellationToken ct)
    {
        if (PdfToText() is { } tool)
        {
            var start = new ProcessStartInfo(tool) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true, StandardOutputEncoding = new UTF8Encoding(false) };
            foreach (var argument in new[] { "-layout", "-q", "-enc", "UTF-8", file, "-" }) start.ArgumentList.Add(argument);
            using var process = Process.Start(start);
            if (process != null)
            {
                using var stop = ct.Register(() => { try { process.Kill(true); } catch (InvalidOperationException) { } });
                _ = process.StandardError.ReadToEndAsync(CancellationToken.None);
                var text = await process.StandardOutput.ReadToEndAsync(ct);
                await process.WaitForExitAsync(ct);
                if (process.ExitCode == 0) return Pages(text.Split('\f'));
            }
        }
        var own = BuiltInText(await File.ReadAllBytesAsync(file, ct));
        if (own.Trim().Length == 0) throw new InvalidDataException("Mason could not find text in this PDF (it may be scanned pictures or use fonts Mason cannot map). Installing pdftotext (poppler) lets Mason read more PDFs.");
        return own;
    }
    static string Pages(IReadOnlyList<string> pages) => string.Join("\n\n", pages.Select((text, index) => (text: text.Trim(), index))
        .Where(p => p.text.Length > 0 || p.index == 0).Select(p => $"[Page {p.index + 1}]\n" + p.text));

    /// <summary>The text of a PDF's content streams: strings shown by Tj, TJ, ' and ", with line breaks where the text
    /// moves to a new line. Streams compressed with FlateDecode are inflated; other encodings are skipped.</summary>
    internal static string BuiltInText(byte[] pdf)
    {
        var raw = Encoding.Latin1.GetString(pdf);
        var pages = new List<string>();
        for (int at = raw.IndexOf("stream", StringComparison.Ordinal); at >= 0; at = raw.IndexOf("stream", at + 6, StringComparison.Ordinal))
        {
            if (at >= 3 && raw.AsSpan(at - 3, 3).SequenceEqual("end")) continue;
            int dictionary = raw.LastIndexOf("<<", at, StringComparison.Ordinal);
            int objectStart = raw.LastIndexOf(" obj", at, StringComparison.Ordinal);
            var header = dictionary >= 0 && dictionary > objectStart ? raw[dictionary..at] : "";
            int body = at + 6;
            if (body < raw.Length && raw[body] == '\r') body++;
            if (body < raw.Length && raw[body] == '\n') body++;
            int end = raw.IndexOf("endstream", body, StringComparison.Ordinal);
            if (end < 0) break;
            var bytes = pdf.AsSpan(body, end - body).ToArray();
            string content;
            if (header.Contains("/FlateDecode", StringComparison.Ordinal))
            {
                try
                {
                    using var input = new ZLibStream(new MemoryStream(bytes), CompressionMode.Decompress);
                    using var output = new MemoryStream();
                    var buffer = new byte[81920]; int read; long total = 0;
                    while ((read = input.Read(buffer)) > 0 && (total += read) < 64 * 1024 * 1024) output.Write(buffer, 0, read);
                    content = Encoding.Latin1.GetString(output.ToArray());
                }
                catch (InvalidDataException) { at = end; continue; }
            }
            else if (header.Contains("/Filter", StringComparison.Ordinal)) { at = end; continue; }
            else content = Encoding.Latin1.GetString(bytes);
            at = end;
            if (!content.Contains("BT", StringComparison.Ordinal) || !content.Contains("ET", StringComparison.Ordinal)) continue;
            var text = ContentText(content).Trim();
            if (text.Length > 0) pages.Add(text);
        }
        return Pages(pages);
    }

    static string ContentText(string content)
    {
        var text = new StringBuilder();
        var operands = new List<string>();
        bool inText = false;
        void NewLine() { if (text.Length > 0 && text[^1] != '\n') text.Append('\n'); }
        for (int i = 0; i < content.Length;)
        {
            char c = content[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c == '%') { while (i < content.Length && content[i] is not ('\n' or '\r')) i++; continue; }
            if (c == '(') { operands.Add(Literal(content, ref i)); continue; }
            if (c == '<' && i + 1 < content.Length && content[i + 1] != '<') { operands.Add(Hex(content, ref i)); continue; }
            if (c == '[')
            {
                // A TJ array: strings, and numbers that move the pen (a large gap is a space).
                var joined = new StringBuilder(); i++;
                while (i < content.Length && content[i] != ']')
                {
                    char d = content[i];
                    if (d == '(') joined.Append(Literal(content, ref i));
                    else if (d == '<') joined.Append(Hex(content, ref i));
                    else if (d is '-' or '.' || char.IsDigit(d))
                    {
                        int from = i; while (i < content.Length && (content[i] is '-' or '.' || char.IsDigit(content[i]))) i++;
                        if (double.TryParse(content[from..i], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var move) && move < -200) joined.Append(' ');
                    }
                    else i++;
                }
                i++;
                operands.Add(joined.ToString());
                continue;
            }
            int startToken = i;
            while (i < content.Length && !char.IsWhiteSpace(content[i]) && content[i] is not ('(' or '[' or '<' or '/' or '%') || i == startToken && content[i] == '/') i++;
            if (i == startToken) { i++; continue; }
            var token = content[startToken..i];
            switch (token)
            {
                case "BT": inText = true; operands.Clear(); break;
                case "ET": inText = false; NewLine(); operands.Clear(); break;
                case "Tj" or "TJ" when inText: if (operands.Count > 0) text.Append(operands[^1]); operands.Clear(); break;
                case "'" or "\"" when inText: NewLine(); if (operands.Count > 0) text.Append(operands[^1]); operands.Clear(); break;
                case "T*" when inText: NewLine(); operands.Clear(); break;
                case "Td" or "TD" when inText:
                    if (operands.Count >= 2 && double.TryParse(operands[^1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var y) && y != 0) NewLine();
                    else if (text.Length > 0 && text[^1] is not (' ' or '\n')) text.Append(' ');
                    operands.Clear(); break;
                case "Tm" when inText: NewLine(); operands.Clear(); break;
                default:
                    if (token.Length > 0 && (char.IsDigit(token[0]) || token[0] is '-' or '.' or '/')) operands.Add(token);
                    else operands.Clear();
                    break;
            }
        }
        return text.ToString();
    }

    static string Literal(string content, ref int i)
    {
        var output = new StringBuilder(); int depth = 0; i++;
        while (i < content.Length)
        {
            char c = content[i++];
            if (c == '\\' && i < content.Length)
            {
                char e = content[i++];
                switch (e)
                {
                    case 'n': output.Append('\n'); break;
                    case 'r': break;
                    case 't': output.Append('\t'); break;
                    case 'b': case 'f': break;
                    case '\r': if (i < content.Length && content[i] == '\n') i++; break;
                    case '\n': break;
                    default:
                        if (e is >= '0' and <= '7')
                        {
                            int value = e - '0';
                            for (int k = 0; k < 2 && i < content.Length && content[i] is >= '0' and <= '7'; k++) value = value * 8 + content[i++] - '0';
                            output.Append((char)(value & 0xFF));
                        }
                        else output.Append(e);
                        break;
                }
            }
            else if (c == '(') { depth++; output.Append(c); }
            else if (c == ')') { if (depth-- == 0) break; output.Append(c); }
            else output.Append(c);
        }
        return Decode(output.ToString());
    }

    static string Hex(string content, ref int i)
    {
        int end = content.IndexOf('>', i);
        if (end < 0) { i = content.Length; return ""; }
        var digits = new string(content[(i + 1)..end].Where(Uri.IsHexDigit).ToArray());
        i = end + 1;
        if (digits.Length % 2 == 1) digits += "0";
        var bytes = Convert.FromHexString(digits);
        return Decode(Encoding.Latin1.GetString(bytes));
    }

    /// <summary>A string in UTF-16 (with its byte-order mark, or two-byte codes whose high byte is zero) or a single-byte encoding.</summary>
    static string Decode(string latin)
    {
        if (latin.Length >= 2 && latin[0] == 'þ' && latin[1] == 'ÿ') return Encoding.BigEndianUnicode.GetString(Encoding.Latin1.GetBytes(latin[2..]));
        if (latin.Length >= 2 && latin.Length % 2 == 0 && Enumerable.Range(0, latin.Length / 2).All(k => latin[2 * k] == '\0' && latin[2 * k + 1] != '\0'))
            return Encoding.BigEndianUnicode.GetString(Encoding.Latin1.GetBytes(latin));
        return new string(latin.Where(ch => ch >= ' ' || ch is '\n' or '\t').ToArray());
    }
}
