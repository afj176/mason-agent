using System.Runtime.InteropServices;
using System.Text;
using Mason.Code;

/// <summary>docs/design/review-fixes.md §25: the letters of what a command prints, whichever of Windows' two code pages the
/// program writes in, and UTF-8 from Python.</summary>
static class OutputLetterChecks
{
    [DllImport("kernel32.dll")] static extern uint GetACP();
    [DllImport("kernel32.dll")] static extern uint GetOEMCP();

    public static async Task Run(string root, Action<bool, string> check)
    {
        root = Path.Combine(root, "output-letters"); Directory.CreateDirectory(root);
        static Encoding Page(int number) => CodePagesEncodingProvider.Instance.GetEncoding(number)!;
        (int Console, int Windows, string[] Lines)[] languages =
        [
            (850, 1252, ["Größe: 12 Dateien geändert", "GRÖSSE ÄNDERN", "Le numéro de série du volume est déjà utilisé.", "Où est la clé à molette ?", "¿Qué pasó mañana? ¡Olé!", "Non è stato possibile: però così", "Configuração não concluída", "Återställ filen på hårddisken", "størrelse på æble"]),
            (437, 1252, ["Größe: 12 Dateien geändert", "café, résumé, façade", "El Niño está aquí"]),
            (852, 1250, ["Zażółć gęślą jaźń", "Příliš žluťoučký kůň úpěl ďábelské ódy", "Árvíztűrő tükörfúrógép"]),
            (866, 1251, ["Том в устройстве C не имеет метки.", "Ошибка: файл не найден"]),
            (737, 1253, ["Ο τόμος στη μονάδα δίσκου C δεν έχει ετικέτα."]),
            (857, 1254, ["Birim Seri Numarası: ığüşöç İSTANBUL"]),
            (862, 1255, ["הכרך בכונן C ללא תווית."]),
        ];
        foreach (var (console, windows, lines) in languages)
            foreach (int page in new[] { console, windows })
            {
                var read = lines.Select(line => CodeOutputLetters.Read([Page(page).GetBytes(line)], Page(console), Page(windows))[0]).ToArray();
                check(read.SequenceEqual(lines), $"a line in code page {page} keeps its letters where the console has {console}: " + string.Join(" · ", read));
            }

        string[] Read(int page, params string[] lines) => CodeOutputLetters.Read(lines.Select(Page(page).GetBytes).ToArray(), Page(850), Page(1252));
        string[] unclear = ["Datenträger in Laufwerk C:", "más", "français"];
        check(Read(1252, [.. unclear, "Größe"]).SequenceEqual([.. unclear, "Größe"]) && Read(850, [.. unclear, "Größe"]).SequenceEqual([.. unclear, "Größe"]), "a line that reads as well both ways goes with the other lines");
        check(Read(850, unclear).SequenceEqual(unclear), "and with the console when they don't say either");

        string[] frames = ["├───src", "│   ├───Größe", "└───Änderungen", "╔══════╗", "║ Test ║", "║Name║", "│Name│Wert│", "══Titel══", "█████░░░░░ 50 %", "20 °C", "5 m³", "«Name»", "Nº 5"];
        var framed = frames.Select(line => Read(850, line)[0]).ToArray();
        check(framed.SequenceEqual(frames), "frames, tables and signs the console draws stay what they are: " + string.Join(" · ", framed.Except(frames)));
        var number = new byte[] { (byte)'1', (byte)'2', 0xFF, (byte)'3', (byte)'4', (byte)'5', (byte)' ', (byte)'o' };
        check(CodeOutputLetters.Read([number], Page(850), Page(1252))[0] == "12\u00a0345 o", "so does the blank inside a number in a list of files");
        var mixed = CodeOutputLetters.Read([Page(850).GetBytes("├───Größe"), Page(1252).GetBytes("Übergabe für Größe"), Page(850).GetBytes("Übergabe für Größe")], Page(850), Page(1252));
        check(mixed is ["├───Größe", "Übergabe für Größe", "Übergabe für Größe"], "one output can hold both: " + string.Join(" · ", mixed));

        // ── a real command ───────────────────────────────────────────────────────────────────
        var command = CodeCommand.ResolveExecutable("cmd.exe", root); int console0 = (int)GetOEMCP(), windows0 = (int)GetACP();
        if (console0 == 850 && windows0 == 1252 || console0 == 437 && windows0 == 1252)
        {
            File.WriteAllBytes(Path.Combine(root, "windows.txt"), Page(windows0).GetBytes("Größe über für\r\n"));
            File.WriteAllText(Path.Combine(root, "utf8.txt"), "Größe → 😀\r\n", new UTF8Encoding(false));
            var said = await CodeCommand.Run(command, ["/d", "/c", "echo Größe über für& type windows.txt& type utf8.txt"], root, default);
            check(said.Output.ReplaceLineEndings("\n") == "Größe über für\nGröße über für\nGröße → 😀\n", "Command Prompt, a file of Windows' own programs and UTF-8 in one command: " + said.Output.ReplaceLineEndings(" · "));
        }
        var before = Environment.GetEnvironmentVariable("PYTHONIOENCODING");
        try
        {
            Environment.SetEnvironmentVariable("PYTHONIOENCODING", null); Environment.SetEnvironmentVariable("MASON_CHECK_VALUE", "a=b ü 😀");
            var said = await CodeCommand.Run(command, ["/d", "/c", "echo %PYTHONIOENCODING%& if \"%MASON_CHECK_VALUE%\"==\"a=b ü 😀\" (echo kept) else echo lost"], root, default);
            check(said.Output.ReplaceLineEndings("\n") == "utf-8\nkept\n", "Python is told to write UTF-8, and the user's own environment is there: " + said.Output.ReplaceLineEndings(" · "));
            Environment.SetEnvironmentVariable("PYTHONIOENCODING", "latin-1");
            check((await CodeCommand.Run(command, ["/d", "/c", "echo %PYTHONIOENCODING%"], root, default)).Output.Trim() == "latin-1", "what the user has set for Python stays");
        }
        finally { Environment.SetEnvironmentVariable("PYTHONIOENCODING", before); Environment.SetEnvironmentVariable("MASON_CHECK_VALUE", null); }
    }
}
