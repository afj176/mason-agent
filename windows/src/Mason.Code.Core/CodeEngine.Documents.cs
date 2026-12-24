namespace Mason.Code;

public sealed partial class CodeEngine
{
    /// <summary>read_file for an image, a PDF or a notebook (docs/design/harness-parity.md §13). An image goes to a model
    /// that declares vision, after the step's results; otherwise a short note says what it is. PDFs and notebooks come
    /// back as numbered text, paged with offset and limit.</summary>
    async Task<CodeToolResult> ReadDocument(CodeWorkspace scope, string requested, string kind, int? offset, int? limit, CancellationToken ct)
    {
        if (offset is < 1) throw new ArgumentException("offset is the first line to read, counted from 1.");
        if (limit is < 1 or > 2000) throw new ArgumentException("limit is the number of lines to read, 1–2000.");
        var full = scope.Resolve(requested);
        var path = scope.Relative(full);
        if (!File.Exists(full)) throw new FileNotFoundException($"Workspace file {System.Text.Json.JsonSerializer.Serialize(path)} was not found. Consult the workspace inventory for its relative path.", path);
        long size = new FileInfo(full).Length;
        if (kind == "image")
        {
            if (size > CodeDocuments.ImageLimit) return new(CodeDocuments.TooLarge(path, size));
            if (model is not ICodeImageReader reader || !await reader.ReadsImages(ct)) return new(CodeDocuments.ImageNote(path, size));
            return new(CodeDocuments.ImageAttached(path, size)) { Image = CodeDocuments.DataUrl(path, await File.ReadAllBytesAsync(full, ct)), ImagePath = path };
        }
        if (size > 64 * 1024 * 1024) throw new InvalidDataException(path + " is larger than 64 MiB, too large to read.");
        var text = kind == "pdf" ? await CodeDocuments.PdfText(full, scope.Root, ct) : CodeDocuments.NotebookText(await File.ReadAllBytesAsync(full, ct));
        return new(CodeDocuments.Numbered(text, offset, limit));
    }
}
